using System.Text.Json.Serialization;

namespace Homework.Core.Scanning;

/// <summary>eSCL 连接协议。</summary>
public enum EsclScheme
{
    Http,
    Https,
}

/// <summary>eSCL 请求设备返回的文档格式（MIME）。</summary>
public enum EsclDocumentFormat
{
    Jpeg,
    Png,
    Pdf,
}

/// <summary>eSCL 扫描用途（scan:Intent）。选 Auto 时不发送 Intent 标签，兼容性最好。</summary>
public enum EsclIntent
{
    Auto,
    Document,
    TextAndGraphic,
    Photo,
    Preview,
    Object,
}

/// <summary>eSCL 纸张尺寸。Auto 不发送 ScanRegions；Custom 使用自定义偏移与宽高（毫米）。</summary>
public enum EsclPageSize
{
    Auto,
    A4,
    A3,
    A5,
    B4,
    B5,
    EightK,
    SixteenK,
    Letter,
    Legal,
    Custom,
}

/// <summary>扫描完成后的方向校正。很多输稿器横向进纸，可按需要统一旋转。</summary>
public enum EsclRotateMode
{
    None,
    CounterClockwise90,
    Clockwise90,
    Rotate180,
}

/// <summary>eSCL 扫描件落盘与导入方式。</summary>
public enum EsclOutputMode
{
    IndividualFiles,
    MergedPdf,
}

/// <summary>eSCL XML 中声明的 pwg:Version。</summary>
public enum EsclProtocolVersion
{
    V20,
    V21,
    V25,
    V26,
    V263,
    Omit,
}

/// <summary>
/// 通用的 eSCL / Mopria（AirScan）网络扫描配置。
/// 不内置任何特定设备 IP、主机名、端口或型号；所有参数均可按实际扫描仪配置并持久化到本机偏好。
/// 认证密码不放入本类型，避免明文落盘。
/// </summary>
public sealed class EsclScanProfile
{
    public EsclScheme Scheme { get; set; } = EsclScheme.Http;

    /// <summary>扫描仪主机名或 IP 地址（也可直接粘贴完整 http(s):// 地址，会自动拆解）。默认留空。</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>端口号；留空（null）时按协议使用默认端口（HTTP=80，HTTPS=443）。</summary>
    public int? Port { get; set; }

    /// <summary>eSCL 服务根路径，通用默认值为 /eSCL。</summary>
    public string RootPath { get; set; } = "/eSCL";

    /// <summary>绕过系统代理直接访问局域网设备，默认开启。</summary>
    public bool BypassProxy { get; set; } = true;

    /// <summary>忽略 HTTPS 自签名证书校验；仅在局域网扫描仪使用自签名证书时由用户手动开启。</summary>
    public bool IgnoreCertificateErrors { get; set; }

    /// <summary>可选 HTTP Basic Auth 用户名；密码仅在当前会话内存中保留，不写入本机配置。</summary>
    public string Username { get; set; } = string.Empty;

    public ScanSource Source { get; set; } = ScanSource.FeederSingle;

    public EsclPageSize PageSize { get; set; } = EsclPageSize.A4;

    public double CustomXOffsetMm { get; set; }

    public double CustomYOffsetMm { get; set; }

    public double CustomWidthMm { get; set; } = 210;

    public double CustomHeightMm { get; set; } = 297;

    public int ResolutionDpi { get; set; } = 300;

    public ScanColorMode ColorMode { get; set; } = ScanColorMode.Color;

    public EsclIntent Intent { get; set; } = EsclIntent.Document;

    public EsclDocumentFormat DocumentFormat { get; set; } = EsclDocumentFormat.Jpeg;

    public ScanPageLimit PageLimit { get; set; } = ScanPageLimit.All;

    /// <summary>当页数限制为「全部页面」时的显式页数上限；留空时使用 <see cref="MaxSafetyPages"/>。</summary>
    public int? MaxPagesOverride { get; set; }

    public EsclRotateMode RotateMode { get; set; } = EsclRotateMode.None;

    public EsclOutputMode OutputMode { get; set; } = EsclOutputMode.IndividualFiles;

    /// <summary>自定义保存目录；留空时使用 %LOCALAPPDATA%\TeachCraft\Homework\Scans\&lt;时间戳&gt;。</summary>
    public string OutputDirectory { get; set; } = string.Empty;

    public int PdfJpegQuality { get; set; } = 92;

    public EsclProtocolVersion ProtocolVersion { get; set; } = EsclProtocolVersion.V20;

    /// <summary>是否同时发送 scan:DocumentFormatExt。Mopria / eSCL 2.1+ 建议开启，极少数旧设备可关闭。</summary>
    public bool IncludeDocumentFormatExt { get; set; } = true;

    /// <summary>是否在非 Auto 纸张下发送 pwg:ScanRegions。</summary>
    public bool IncludeScanRegions { get; set; } = true;

    /// <summary>单面输稿器是否显式发送 scan:Duplex=false（多数设备只需在双面时发送 true）。</summary>
    public bool SendDuplexFalseWhenSimplex { get; set; }

    /// <summary>任务结束或取消后是否尝试发送 DELETE 删除设备上的扫描任务。</summary>
    public bool DeleteJobWhenFinished { get; set; } = true;

    /// <summary>可选 JPEG 压缩因子（scan:CompressionFactor），留空时不发送。</summary>
    public int? CompressionFactor { get; set; }

    /// <summary>可选亮度（scan:Brightness），留空时不发送。</summary>
    public int? Brightness { get; set; }

    /// <summary>可选对比度（scan:Contrast），留空时不发送。</summary>
    public int? Contrast { get; set; }

    public int ConnectTimeoutSeconds { get; set; } = 5;

    public int StatusTimeoutSeconds { get; set; } = 5;

    public int CreateJobTimeoutSeconds { get; set; } = 25;

    public int DocumentTimeoutSeconds { get; set; } = 120;

    public int TransportRetryCount { get; set; } = 5;

    public int MaxWaitPolls { get; set; } = 150;

    public int PollIntervalMs { get; set; } = 800;

    public int MaxSafetyPages { get; set; } = 200;

    [JsonIgnore]
    public bool IsFeeder => Source != ScanSource.Flatbed;

    [JsonIgnore]
    public bool IsDuplex => Source == ScanSource.FeederDuplex;

    [JsonIgnore]
    public int EffectivePort => Port is >= 1 and <= 65535
        ? Port.Value
        : EsclProfileText.DefaultPort(Scheme);

    [JsonIgnore]
    public int EffectiveMaxPages
    {
        get
        {
            if (!IsFeeder || PageLimit == ScanPageLimit.FirstPage) return 1;
            if (MaxPagesOverride is > 0) return Math.Clamp(MaxPagesOverride.Value, 1, 1000);
            return Math.Clamp(MaxSafetyPages, 1, 1000);
        }
    }

    public EsclScanProfile Clone() => (EsclScanProfile)MemberwiseClone();

    public EsclScanProfile Normalized()
    {
        var clone = Clone();
        clone.Host = (clone.Host ?? string.Empty).Trim();
        clone.Username = (clone.Username ?? string.Empty).Trim();
        clone.OutputDirectory = (clone.OutputDirectory ?? string.Empty).Trim();
        clone.RootPath = NormalizeRootPath(clone.RootPath);

        if (clone.Port is <= 0 or > 65535)
            clone.Port = null;

        clone.ResolutionDpi = Math.Clamp(clone.ResolutionDpi, 75, 1200);
        if (!clone.IsFeeder)
            clone.PageLimit = ScanPageLimit.FirstPage;

        clone.CustomXOffsetMm = ClampFinite(clone.CustomXOffsetMm, 0, 2000, 0);
        clone.CustomYOffsetMm = ClampFinite(clone.CustomYOffsetMm, 0, 2000, 0);
        clone.CustomWidthMm = ClampFinite(clone.CustomWidthMm, 1, 2000, 210);
        clone.CustomHeightMm = ClampFinite(clone.CustomHeightMm, 1, 2000, 297);

        if (clone.MaxPagesOverride is <= 0)
            clone.MaxPagesOverride = null;
        else if (clone.MaxPagesOverride is > 1000)
            clone.MaxPagesOverride = 1000;

        clone.PdfJpegQuality = Math.Clamp(clone.PdfJpegQuality, 40, 100);
        clone.CompressionFactor = clone.CompressionFactor is int cf ? Math.Clamp(cf, 1, 100) : null;
        clone.Brightness = clone.Brightness is int br ? Math.Clamp(br, -1000, 1000) : null;
        clone.Contrast = clone.Contrast is int ct ? Math.Clamp(ct, -1000, 1000) : null;

        clone.ConnectTimeoutSeconds = Math.Clamp(clone.ConnectTimeoutSeconds, 1, 60);
        clone.StatusTimeoutSeconds = Math.Clamp(clone.StatusTimeoutSeconds, 1, 60);
        clone.CreateJobTimeoutSeconds = Math.Clamp(clone.CreateJobTimeoutSeconds, 5, 120);
        clone.DocumentTimeoutSeconds = Math.Clamp(clone.DocumentTimeoutSeconds, 15, 600);
        clone.TransportRetryCount = Math.Clamp(clone.TransportRetryCount, 0, 20);
        clone.MaxWaitPolls = Math.Clamp(clone.MaxWaitPolls, 10, 600);
        clone.PollIntervalMs = Math.Clamp(clone.PollIntervalMs, 200, 5000);
        clone.MaxSafetyPages = Math.Clamp(clone.MaxSafetyPages, 1, 1000);
        return clone;
    }

    public bool TryBuildBaseUri(out Uri? baseUri, out string error)
    {
        baseUri = null;
        var rawHost = (Host ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            error = "请先填写扫描仪主机名或 IP 地址。";
            return false;
        }

        var scheme = Scheme;
        var host = rawHost;
        var port = Port;
        var rootPath = NormalizeRootPath(RootPath);

        if (rawHost.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(rawHost, UriKind.Absolute, out var parsed)
                || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrWhiteSpace(parsed.Host))
            {
                error = "扫描仪地址格式无效，请输入主机名、IP 或 http(s):// 地址。";
                return false;
            }

            scheme = parsed.Scheme == Uri.UriSchemeHttps ? EsclScheme.Https : EsclScheme.Http;
            host = parsed.Host;
            if (!parsed.IsDefaultPort)
                port = parsed.Port;
            else if (Port is not (>= 1 and <= 65535))
                port = EsclProfileText.DefaultPort(scheme);

            if (!string.IsNullOrWhiteSpace(parsed.AbsolutePath) && parsed.AbsolutePath != "/")
                rootPath = NormalizeRootPath(parsed.AbsolutePath);
        }
        else if (rawHost.Contains('/', StringComparison.Ordinal))
        {
            var slash = rawHost.IndexOf('/');
            host = rawHost[..slash].Trim();
            var suffix = rawHost[slash..].Trim();
            if (!string.IsNullOrWhiteSpace(suffix) && suffix != "/")
                rootPath = NormalizeRootPath(suffix);
        }

        // 处理 IPv4:port 或 host:port（避免误拆裸 IPv6 地址）
        if (!host.StartsWith('[') && host.Count(c => c == ':') == 1)
        {
            var colon = host.LastIndexOf(':');
            var hostPart = host[..colon].Trim();
            var portPart = host[(colon + 1)..].Trim();
            if (!string.IsNullOrEmpty(hostPart) && int.TryParse(portPart, out var parsedPort))
            {
                if (parsedPort is < 1 or > 65535)
                {
                    error = "端口号必须在 1 到 65535 之间。";
                    return false;
                }

                host = hostPart;
                port = parsedPort;
            }
        }

        if (port is <= 0 or > 65535)
        {
            error = "端口号必须在 1 到 65535 之间。";
            return false;
        }

        var schemeText = scheme == EsclScheme.Https ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var effectivePort = port ?? EsclProfileText.DefaultPort(scheme);
        var hostType = Uri.CheckHostName(host.Trim('[', ']'));
        if (hostType == UriHostNameType.Unknown)
        {
            error = "扫描仪主机名或 IP 地址格式无效。";
            return false;
        }

        var formattedHost = hostType == UriHostNameType.IPv6
            ? $"[{host.Trim('[', ']')}]"
            : host;

        if (!Uri.TryCreate($"{schemeText}://{formattedHost}:{effectivePort}{rootPath}", UriKind.Absolute, out baseUri))
        {
            error = "无法组合扫描仪连接地址，请检查主机、端口与服务路径。";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>返回扫描区域（毫米）：(XOffsetMm, YOffsetMm, WidthMm, HeightMm)。Auto 返回 null。</summary>
    public (double XOffsetMm, double YOffsetMm, double WidthMm, double HeightMm)? GetScanRegionMm() =>
        PageSize switch
        {
            EsclPageSize.Auto => null,
            EsclPageSize.A4 => (0, 0, 210, 297),
            EsclPageSize.A3 => (0, 0, 297, 420),
            EsclPageSize.A5 => (0, 0, 148, 210),
            EsclPageSize.B4 => (0, 0, 250, 353),
            EsclPageSize.B5 => (0, 0, 176, 250),
            EsclPageSize.EightK => (0, 0, 270, 390),
            EsclPageSize.SixteenK => (0, 0, 195, 270),
            EsclPageSize.Letter => (0, 0, 215.9, 279.4),
            EsclPageSize.Legal => (0, 0, 215.9, 355.6),
            EsclPageSize.Custom => (
                ClampFinite(CustomXOffsetMm, 0, 2000, 0),
                ClampFinite(CustomYOffsetMm, 0, 2000, 0),
                ClampFinite(CustomWidthMm, 1, 2000, 210),
                ClampFinite(CustomHeightMm, 1, 2000, 297)),
            _ => (0, 0, 210, 297),
        };

    public static string NormalizeRootPath(string? rawPath)
    {
        var path = (rawPath ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(path))
            return "/eSCL";

        if (!path.StartsWith('/'))
            path = "/" + path;

        while (path.Length > 1 && path.EndsWith('/'))
            path = path[..^1];

        return path == "/" ? "/eSCL" : path;
    }

    public static int MillimetersToThreeHundredthsOfInches(double mm) =>
        Math.Max(0, (int)Math.Round(mm / 25.4 * 300.0, MidpointRounding.AwayFromZero));

    private static double ClampFinite(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

/// <summary>eSCL 常用预设、协议值映射与中文标签。</summary>
public static class EsclProfileText
{
    public static readonly int[] StandardResolutions = [75, 100, 150, 200, 300, 400, 600, 1200];

    public static int DefaultPort(EsclScheme scheme) => scheme == EsclScheme.Https ? 443 : 80;

    public static string SchemeLabel(EsclScheme scheme) => scheme == EsclScheme.Https ? "HTTPS" : "HTTP";

    public static string MimeType(EsclDocumentFormat format) => format switch
    {
        EsclDocumentFormat.Jpeg => "image/jpeg",
        EsclDocumentFormat.Png => "image/png",
        EsclDocumentFormat.Pdf => "application/pdf",
        _ => "image/jpeg",
    };

    public static string DocumentFormatLabel(EsclDocumentFormat format) => format switch
    {
        EsclDocumentFormat.Jpeg => "JPEG (image/jpeg)",
        EsclDocumentFormat.Png => "PNG (image/png)",
        EsclDocumentFormat.Pdf => "PDF (application/pdf)",
        _ => "JPEG (image/jpeg)",
    };

    public static string ColorModeWireValue(ScanColorMode mode) => mode switch
    {
        ScanColorMode.Color => "RGB24",
        ScanColorMode.Grayscale => "Grayscale8",
        ScanColorMode.BlackWhite => "BlackAndWhite1",
        _ => "RGB24",
    };

    public static string ColorModeLabel(ScanColorMode mode) => mode switch
    {
        ScanColorMode.Color => "彩色 (RGB24)",
        ScanColorMode.Grayscale => "灰度 (Grayscale8)",
        ScanColorMode.BlackWhite => "黑白 (BlackAndWhite1)",
        _ => "彩色 (RGB24)",
    };

    public static string IntentWireValue(EsclIntent intent) => intent switch
    {
        EsclIntent.Document => "Document",
        EsclIntent.TextAndGraphic => "TextAndGraphic",
        EsclIntent.Photo => "Photo",
        EsclIntent.Preview => "Preview",
        EsclIntent.Object => "Object",
        _ => string.Empty,
    };

    public static string IntentLabel(EsclIntent intent) => intent switch
    {
        EsclIntent.Auto => "默认（不发送 Intent）",
        EsclIntent.Document => "文档 (Document)",
        EsclIntent.TextAndGraphic => "图文 (TextAndGraphic)",
        EsclIntent.Photo => "照片 (Photo)",
        EsclIntent.Preview => "预览 (Preview)",
        EsclIntent.Object => "实物 (Object)",
        _ => "默认（不发送 Intent）",
    };

    public static string PageSizeLabel(EsclPageSize size) => size switch
    {
        EsclPageSize.Auto => "自动（不发送区域）",
        EsclPageSize.A4 => "A4（210×297 mm）",
        EsclPageSize.A3 => "A3（297×420 mm）",
        EsclPageSize.A5 => "A5（148×210 mm）",
        EsclPageSize.B4 => "B4（250×353 mm）",
        EsclPageSize.B5 => "B5（176×250 mm）",
        EsclPageSize.EightK => "8K（270×390 mm）",
        EsclPageSize.SixteenK => "16K（195×270 mm）",
        EsclPageSize.Letter => "Letter（215.9×279.4 mm）",
        EsclPageSize.Legal => "Legal（215.9×355.6 mm）",
        EsclPageSize.Custom => "自定义（mm）",
        _ => "A4（210×297 mm）",
    };

    public static string RotateModeLabel(EsclRotateMode mode) => mode switch
    {
        EsclRotateMode.None => "不旋转",
        EsclRotateMode.CounterClockwise90 => "逆时针 90°（横向转正）",
        EsclRotateMode.Clockwise90 => "顺时针 90°",
        EsclRotateMode.Rotate180 => "旋转 180°",
        _ => "不旋转",
    };

    public static string OutputModeLabel(EsclOutputMode mode) => mode switch
    {
        EsclOutputMode.IndividualFiles => "逐页文件（推荐，直接导入）",
        EsclOutputMode.MergedPdf => "合并为多页 PDF",
        _ => "逐页文件（推荐，直接导入）",
    };

    public static string ProtocolVersionWireValue(EsclProtocolVersion version) => version switch
    {
        EsclProtocolVersion.V20 => "2.0",
        EsclProtocolVersion.V21 => "2.1",
        EsclProtocolVersion.V25 => "2.5",
        EsclProtocolVersion.V26 => "2.6",
        EsclProtocolVersion.V263 => "2.63",
        _ => string.Empty,
    };

    public static string ProtocolVersionLabel(EsclProtocolVersion version) => version switch
    {
        EsclProtocolVersion.V20 => "2.0（最通用）",
        EsclProtocolVersion.V21 => "2.1",
        EsclProtocolVersion.V25 => "2.5",
        EsclProtocolVersion.V26 => "2.6",
        EsclProtocolVersion.V263 => "2.63",
        EsclProtocolVersion.Omit => "不发送 Version",
        _ => "2.0（最通用）",
    };
}
