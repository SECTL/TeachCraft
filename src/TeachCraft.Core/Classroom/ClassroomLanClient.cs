using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;

namespace TeachCraft.Core.Classroom;

/// <summary>局域网直连协议常量（作为无外网教室的兜底通道，默认关闭）。</summary>
public static class ClassroomLanProtocol
{
    public const int DiscoveryPort = 53920;
    public const int LanPort = 53921;
    public const string BeaconMagic = "display";
    public const string TokenHeader = "X-Display-Token";
    public const string ProbePayload = "teachcraft-display-discover";
}

public sealed record DiscoveredClassroomDisplay(string Name, string Host, int Port, string Version)
{
    public string Endpoint => $"{Host}:{Port}";
}

public sealed record LanSubjectsResult(IReadOnlyList<string> Subjects);

public sealed record LanBoardResult(
    string ClassName,
    string Date,
    string Subject,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<ClassroomHomeworkEntry> Entries);

public sealed class ClassroomLanException : Exception
{
    public ClassroomLanException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int? StatusCode { get; }
}

public static class ClassroomLanEndpoint
{
    public static bool TryParse(string? raw, out string host, out int port)
    {
        host = string.Empty;
        port = ClassroomLanProtocol.LanPort;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var text = raw.Trim();
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = text[7..];
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) text = text[8..];
        var slash = text.IndexOf('/');
        if (slash >= 0) text = text[..slash];
        if (text.Length == 0) return false;

        var colon = text.LastIndexOf(':');
        if (colon > 0 && int.TryParse(text[(colon + 1)..], out var parsedPort) && parsedPort is > 0 and < 65536)
        {
            host = text[..colon].Trim();
            port = parsedPort;
        }
        else
        {
            host = text;
        }

        return host.Length > 0 && !host.Contains(' ');
    }
}

public interface IClassroomLanClient
{
    Task<IReadOnlyList<DiscoveredClassroomDisplay>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken ct = default);
    Task<LanSubjectsResult> FetchSubjectsAsync(string host, int port, string pairingCode, CancellationToken ct = default);
    Task<LanBoardResult> FetchBoardAsync(string host, int port, string pairingCode, string subject, string? date = null, CancellationToken ct = default);
}

/// <summary>
/// 教师端局域网直连客户端：零定时器、零轮询、仅在用户动作时发一次请求；
/// 配对码只放在 <c>X-Display-Token</c> 请求头，绝不进入 URL query。
/// </summary>
public sealed class ClassroomLanClient : IClassroomLanClient
{
    private readonly HttpClient _http;

    public ClassroomLanClient(HttpMessageHandler? handler = null)
    {
        _http = handler is null
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(5) }
            : new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };
    }

    public async Task<IReadOnlyList<DiscoveredClassroomDisplay>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(1);
        var found = new Dictionary<string, DiscoveredClassroomDisplay>(StringComparer.OrdinalIgnoreCase);
        using var udp = new UdpClient(0) { EnableBroadcast = true };
        var probe = Encoding.UTF8.GetBytes(ClassroomLanProtocol.ProbePayload);
        try
        {
            await udp.SendAsync(probe, probe.Length, new IPEndPoint(IPAddress.Broadcast, ClassroomLanProtocol.DiscoveryPort)).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return Array.Empty<DiscoveredClassroomDisplay>();
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(wait);
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                var json = Encoding.UTF8.GetString(result.Buffer);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("teachcraft", out var magic) || magic.GetString() != ClassroomLanProtocol.BeaconMagic)
                    continue;
                var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "教室端" : "教室端";
                var port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv) ? pv : ClassroomLanProtocol.LanPort;
                var version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
                var host = result.RemoteEndPoint.Address.ToString();
                found[$"{name}:{port}"] = new DiscoveredClassroomDisplay(name, host, port, version);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or JsonException)
            {
                break;
            }
        }

        return found.Values.ToArray();
    }

    public async Task<LanSubjectsResult> FetchSubjectsAsync(string host, int port, string pairingCode, CancellationToken ct = default)
    {
        var uri = new Uri($"http://{host}:{port}/subjects");
        using var req = BuildRequest(uri, pairingCode);
        using var res = await SendAsync(req, ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        var list = doc.RootElement.TryGetProperty("subjects", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToArray()
            : Array.Empty<string>();
        return new LanSubjectsResult(list);
    }

    public async Task<LanBoardResult> FetchBoardAsync(string host, int port, string pairingCode, string subject, string? date = null, CancellationToken ct = default)
    {
        var qs = $"subject={Uri.EscapeDataString(subject)}";
        if (!string.IsNullOrWhiteSpace(date))
            qs += $"&date={Uri.EscapeDataString(date)}";
        var uri = new Uri($"http://{host}:{port}/board?{qs}");
        using var req = BuildRequest(uri, pairingCode);
        using var res = await SendAsync(req, ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var dto = ClassroomSnapshotJson.Deserialize<LanBoardWire>(body)
            ?? throw new ClassroomLanException("教室端返回的数据无法识别。");
        return new LanBoardResult(
            dto.ClassName ?? string.Empty,
            dto.Date ?? DateTime.Today.ToString("yyyy-MM-dd"),
            dto.Subject ?? subject,
            dto.UpdatedAtUtc ?? DateTimeOffset.UtcNow,
            dto.Entries ?? Array.Empty<ClassroomHomeworkEntry>());
    }

    private static HttpRequestMessage BuildRequest(Uri uri, string pairingCode)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrWhiteSpace(pairingCode))
            req.Headers.TryAddWithoutValidation(ClassroomLanProtocol.TokenHeader, pairingCode.Trim().ToUpperInvariant());
        return req;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        HttpResponseMessage res;
        try
        {
            res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new ClassroomLanException("无法连接教室端，请确认局域网直连开关已开启且地址正确。", inner: ex);
        }

        if (res.StatusCode == HttpStatusCode.Unauthorized)
            throw new ClassroomLanException("配对码不正确或已失效，请在教室端核对 6 位配对码。", 401);
        if (res.StatusCode == HttpStatusCode.TooManyRequests)
            throw new ClassroomLanException("请求过于频繁，请稍候再试。", 429);
        if (res.StatusCode == HttpStatusCode.NotFound)
            throw new ClassroomLanException("教室端暂无该科目的提交记录。", 404);
        if (!res.IsSuccessStatusCode)
            throw new ClassroomLanException($"教室端返回错误（{(int)res.StatusCode}）。", (int)res.StatusCode);

        return res;
    }

    private sealed record LanBoardWire(
        string? ClassName,
        string? Date,
        string? Subject,
        DateTimeOffset? UpdatedAtUtc,
        IReadOnlyList<ClassroomHomeworkEntry>? Entries);
}

/// <summary>作业提交名单 Excel 导出（6 列契约：班级 / 日期 / 科目 / 姓名 / 状态 / 登记时间）。</summary>
public static class HomeworkBoardWorkbookExporter
{
    public static string SuggestedFileName(string className, string date)
    {
        var safeClass = string.IsNullOrWhiteSpace(className) ? "未命名班级" : className.Trim();
        var safeDate = string.IsNullOrWhiteSpace(date) ? DateTime.Today.ToString("yyyy-MM-dd") : date.Trim();
        return $"作业提交_{safeClass}_{safeDate}.xlsx";
    }

    public static void Export(LanBoardResult board, string path)
    {
        ArgumentNullException.ThrowIfNull(board);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("作业提交");
        string[] headers = ["班级", "日期", "科目", "姓名", "状态", "登记时间"];
        for (var c = 0; c < headers.Length; c++)
        {
            var cell = ws.Cell(1, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
        }

        for (var i = 0; i < board.Entries.Count; i++)
        {
            var e = board.Entries[i];
            var row = i + 2;
            ws.Cell(row, 1).Value = board.ClassName;
            ws.Cell(row, 2).Value = board.Date;
            ws.Cell(row, 3).Value = board.Subject;
            ws.Cell(row, 4).Value = e.StudentName;
            ws.Cell(row, 5).Value = e.State switch
            {
                "submitted" => "已交",
                "pending" => "待登记",
                _ => "未交",
            };
            ws.Cell(row, 6).Value = e.RecordedAtUtc is { } dt
                ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : string.Empty;
        }

        ws.Columns().AdjustToContents();
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{full}.{Guid.NewGuid():N}.tmp.xlsx";
        wb.SaveAs(tmp);
        File.Move(tmp, full, overwrite: true);
    }
}
