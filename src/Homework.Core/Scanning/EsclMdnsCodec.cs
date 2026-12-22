using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Homework.Core.Scanning;

/// <summary>通过局域网 mDNS（_uscan._tcp / _uscans._tcp）发现的 eSCL 扫描仪。</summary>
public sealed record EsclDiscoveredDevice(
    string Name,
    string Host,
    int Port,
    string RootPath,
    EsclScheme Scheme,
    string Model,
    string TxtSummary)
{
    public string DisplayText
    {
        get
        {
            var title = !string.IsNullOrWhiteSpace(Model) ? Model : Name;
            var scheme = Scheme == EsclScheme.Https ? "https" : "http";
            return $"{title}  ({scheme}://{Host}:{Port}{RootPath})";
        }
    }

    public override string ToString() => DisplayText;
}

/// <summary>
/// 纯 RFC 6762 mDNS 查询与响应编解码（无 Socket，便于单元测试）。
/// 仅查询标准 eSCL 服务类型 _uscan._tcp.local. 与 _uscans._tcp.local.。
/// </summary>
public static class EsclMdnsCodec
{
    public const string MulticastAddressText = "224.0.0.251";
    public const int MulticastPort = 5353;
    public const string UscanService = "_uscan._tcp.local.";
    public const string UscansService = "_uscans._tcp.local.";

    private const ushort TypeA = 1;
    private const ushort TypePtr = 12;
    private const ushort TypeTxt = 16;
    private const ushort TypeAaaa = 28;
    private const ushort TypeSrv = 33;
    private const ushort ClassIn = 1;
    private const ushort QuBit = 0x8000;

    public static byte[] BuildPtrQuery(string serviceName, bool requestUnicastResponse = true)
    {
        var buffer = new List<byte>(64);
        // Header: ID=0, Flags=0, QDCOUNT=1, ANCOUNT=0, NSCOUNT=0, ARCOUNT=0
        buffer.AddRange([0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        WriteDnsName(buffer, serviceName);
        WriteUInt16(buffer, TypePtr);
        WriteUInt16(buffer, (ushort)(ClassIn | (requestUnicastResponse ? QuBit : 0)));
        return [.. buffer];
    }

    public static IReadOnlyList<EsclDiscoveredDevice> ParseResponse(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 12)
            return [];

        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        // 只解析响应包（QR=1）
        if ((flags & 0x8000) == 0)
            return [];

        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(packet[4..6]);
        var anCount = BinaryPrimitives.ReadUInt16BigEndian(packet[6..8]);
        var nsCount = BinaryPrimitives.ReadUInt16BigEndian(packet[8..10]);
        var arCount = BinaryPrimitives.ReadUInt16BigEndian(packet[10..12]);

        var offset = 12;
        for (var i = 0; i < qdCount; i++)
        {
            if (!TryReadDnsName(packet, ref offset, out _))
                return [];
            if (offset + 4 > packet.Length)
                return [];
            offset += 4;
        }

        var ptrs = new List<(string Service, string Instance)>();
        var srvs = new Dictionary<string, (string Target, int Port)>(StringComparer.OrdinalIgnoreCase);
        var txts = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var ipv4 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ipv6 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var totalRecords = anCount + nsCount + arCount;
        for (var i = 0; i < totalRecords; i++)
        {
            if (!TryReadDnsName(packet, ref offset, out var owner))
                break;
            if (offset + 10 > packet.Length)
                break;

            var type = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            offset += 2;
            // class + cache-flush bit
            offset += 2;
            // TTL
            offset += 4;
            var rdLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            offset += 2;
            if (offset + rdLength > packet.Length)
                break;

            var rdStart = offset;
            var rdEnd = offset + rdLength;

            switch (type)
            {
                case TypePtr:
                {
                    var nameOffset = rdStart;
                    if (TryReadDnsName(packet, ref nameOffset, out var target)
                        && (owner.Equals(UscanService.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
                            || owner.Equals(UscansService.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)))
                    {
                        ptrs.Add((owner, target));
                    }
                    break;
                }
                case TypeSrv when rdLength >= 6:
                {
                    var port = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(rdStart + 4, 2));
                    var nameOffset = rdStart + 6;
                    if (TryReadDnsName(packet, ref nameOffset, out var target) && port > 0)
                        srvs[owner] = (target, port);
                    break;
                }
                case TypeTxt:
                {
                    var dict = ParseTxt(packet.Slice(rdStart, rdLength));
                    if (dict.Count > 0)
                        txts[owner] = dict;
                    break;
                }
                case TypeA when rdLength == 4:
                {
                    var addr = new IPAddress(packet.Slice(rdStart, 4)).ToString();
                    ipv4.TryAdd(owner, addr);
                    break;
                }
                case TypeAaaa when rdLength == 16:
                {
                    var addr = new IPAddress(packet.Slice(rdStart, 16)).ToString();
                    ipv6.TryAdd(owner, addr);
                    break;
                }
            }

            offset = rdEnd;
        }

        var devices = new List<EsclDiscoveredDevice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (service, instance) in ptrs)
        {
            if (!srvs.TryGetValue(instance, out var srv))
                continue;

            var scheme = service.StartsWith("_uscans.", StringComparison.OrdinalIgnoreCase)
                ? EsclScheme.Https
                : EsclScheme.Http;

            var host = ipv4.TryGetValue(srv.Target, out var v4)
                ? v4
                : ipv6.TryGetValue(srv.Target, out var v6)
                    ? v6
                    : srv.Target;

            if (string.IsNullOrWhiteSpace(host))
                continue;

            txts.TryGetValue(instance, out var txt);
            var rootPath = EsclScanProfile.NormalizeRootPath(
                txt is not null && txt.TryGetValue("rs", out var rs) ? rs : "/eSCL");
            var model = txt is not null && txt.TryGetValue("ty", out var ty) ? ty : string.Empty;
            var instanceShort = StripServiceSuffix(instance, service);
            var txtSummary = txt is not null && txt.Count > 0
                ? string.Join(" · ", txt
                    .Where(kv => kv.Key is "ty" or "pdl" or "cs" or "is" or "duplex" or "note")
                    .Select(kv => $"{kv.Key}={kv.Value}"))
                : string.Empty;

            var key = $"{scheme}|{host}|{srv.Port}|{rootPath}";
            if (!seen.Add(key))
                continue;

            devices.Add(new EsclDiscoveredDevice(
                instanceShort,
                host,
                srv.Port,
                rootPath,
                scheme,
                model,
                txtSummary));
        }

        return devices;
    }

    private static string StripServiceSuffix(string instance, string service)
    {
        var suffix = "." + service;
        return instance.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? instance[..^suffix.Length]
            : instance;
    }

    private static Dictionary<string, string> ParseTxt(ReadOnlySpan<byte> data)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (i < data.Length)
        {
            var len = data[i++];
            if (len == 0 || i + len > data.Length)
                break;

            var entry = Encoding.UTF8.GetString(data.Slice(i, len));
            i += len;

            var eq = entry.IndexOf('=');
            if (eq > 0)
            {
                var key = entry[..eq].Trim();
                var value = entry[(eq + 1)..].Trim();
                if (!string.IsNullOrEmpty(key))
                    result.TryAdd(key, value);
            }
        }

        return result;
    }

    private static void WriteDnsName(List<byte> buffer, string name)
    {
        foreach (var label in name.Trim('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length > 63)
                throw new ArgumentException($"DNS label too long: {label}", nameof(name));
            buffer.Add((byte)bytes.Length);
            buffer.AddRange(bytes);
        }

        buffer.Add(0);
    }

    private static void WriteUInt16(List<byte> buffer, ushort value)
    {
        buffer.Add((byte)(value >> 8));
        buffer.Add((byte)(value & 0xFF));
    }

    private static bool TryReadDnsName(ReadOnlySpan<byte> packet, ref int offset, out string name)
    {
        name = string.Empty;
        if (offset < 0 || offset >= packet.Length)
            return false;

        var labels = new List<string>();
        var cursor = offset;
        var jumped = false;
        var endOffset = offset;
        var jumps = 0;

        while (true)
        {
            if (cursor >= packet.Length)
                return false;

            var len = packet[cursor];
            if (len == 0)
            {
                if (!jumped)
                    endOffset = cursor + 1;
                break;
            }

            if ((len & 0xC0) == 0xC0)
            {
                if (cursor + 1 >= packet.Length)
                    return false;
                if (++jumps > 16)
                    return false;

                var ptr = ((len & 0x3F) << 8) | packet[cursor + 1];
                if (ptr >= packet.Length)
                    return false;

                if (!jumped)
                {
                    endOffset = cursor + 2;
                    jumped = true;
                }

                cursor = ptr;
                continue;
            }

            if ((len & 0xC0) != 0)
                return false;

            cursor++;
            if (cursor + len > packet.Length)
                return false;

            labels.Add(Encoding.UTF8.GetString(packet.Slice(cursor, len)));
            cursor += len;
        }

        offset = endOffset;
        name = string.Join(".", labels);
        return true;
    }
}
