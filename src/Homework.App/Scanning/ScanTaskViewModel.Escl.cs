using System.Collections.ObjectModel;
using System.Globalization;
using Homework.Core;
using Homework.Core.Scanning;

namespace Homework.App.Scanning;

public sealed record EsclSchemeOption(EsclScheme Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record EsclPageSizeOption(EsclPageSize Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record EsclIntentOption(EsclIntent Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record EsclDocumentFormatOption(EsclDocumentFormat Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record EsclRotateOption(EsclRotateMode Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record EsclOutputModeOption(EsclOutputMode Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record EsclProtocolVersionOption(EsclProtocolVersion Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class ScanTaskViewModel
{
    private const int CustomResolutionValue = -1;
    private const int MaxEsclLogLines = 300;

    private readonly List<string> _esclLogLines = [];

    private CancellationTokenSource? _esclScanCts;
    private CancellationTokenSource? _esclCheckCts;
    private CancellationTokenSource? _esclDiscoverCts;

    private EsclSchemeOption? _selectedEsclScheme;
    private EsclDiscoveredDevice? _selectedEsclDiscoveredDevice;
    private ScanSourceOption? _selectedEsclSource;
    private EsclPageSizeOption? _selectedEsclPageSize;
    private ResolutionOption? _selectedEsclResolution;
    private ColorModeOption? _selectedEsclColorMode;
    private EsclIntentOption? _selectedEsclIntent;
    private EsclDocumentFormatOption? _selectedEsclDocumentFormat;
    private PageLimitOption? _selectedEsclPageLimit;
    private EsclRotateOption? _selectedEsclRotate;
    private EsclOutputModeOption? _selectedEsclOutputMode;
    private EsclProtocolVersionOption? _selectedEsclProtocolVersion;

    private string _esclHost = string.Empty;
    private string _esclPortText = string.Empty;
    private string _esclRootPath = "/eSCL";
    private bool _esclBypassProxy = true;
    private bool _esclIgnoreCertificateErrors;
    private string _esclUsername = string.Empty;
    // 密码仅保留在当前窗口会话内存中，绝不写入 scan-task.json。
    private string _esclPassword = string.Empty;

    private string _esclCustomXOffsetMmText = "0";
    private string _esclCustomYOffsetMmText = "0";
    private string _esclCustomWidthMmText = "210";
    private string _esclCustomHeightMmText = "297";
    private string _esclCustomResolutionText = "300";
    private string _esclMaxPagesOverrideText = string.Empty;
    private string _esclOutputDirectory = string.Empty;

    private bool _esclAdvancedExpanded;
    private bool _esclIncludeDocumentFormatExt = true;
    private bool _esclIncludeScanRegions = true;
    private bool _esclSendDuplexFalseWhenSimplex;
    private bool _esclDeleteJobWhenFinished = true;
    private string _esclPdfJpegQualityText = "92";
    private string _esclCompressionFactorText = string.Empty;
    private string _esclBrightnessText = string.Empty;
    private string _esclContrastText = string.Empty;
    private string _esclConnectTimeoutText = "5";
    private string _esclStatusTimeoutText = "5";
    private string _esclCreateJobTimeoutText = "25";
    private string _esclDocumentTimeoutText = "120";
    private string _esclTransportRetryText = "5";
    private string _esclMaxWaitPollsText = "150";
    private string _esclPollIntervalMsText = "800";
    private string _esclMaxSafetyPagesText = "200";

    private bool _isEsclScanning;
    private bool _isEsclChecking;
    private bool _isEsclDiscovering;
    private string _esclConnectionStatus = "填写扫描仪地址（或点「局域网发现」），再检测状态或开始扫描。";
    private string _esclCapabilitiesSummary = string.Empty;
    private string _esclScanStatus = "所有通用 eSCL 参数均已列出；留空的高级项不会发给设备。";
    private string _esclLogText = string.Empty;
    private string _esclLastOutputPath = string.Empty;
    private string _esclLastWorkingDirectory = string.Empty;

    // ----------------------------- 选项集合 -----------------------------

    public ObservableCollection<EsclDiscoveredDevice> EsclDiscoveredDevices { get; } = [];

    public ObservableCollection<EsclSchemeOption> EsclSchemeOptions { get; } =
    [
        new(EsclScheme.Http, EsclProfileText.SchemeLabel(EsclScheme.Http)),
        new(EsclScheme.Https, EsclProfileText.SchemeLabel(EsclScheme.Https)),
    ];

    public ObservableCollection<ScanSourceOption> EsclSourceOptions { get; } =
    [
        new(ScanSource.FeederSingle, ScanSettingsText.SourceLabel(ScanSource.FeederSingle)),
        new(ScanSource.FeederDuplex, ScanSettingsText.SourceLabel(ScanSource.FeederDuplex)),
        new(ScanSource.Flatbed, ScanSettingsText.SourceLabel(ScanSource.Flatbed)),
    ];

    public ObservableCollection<EsclPageSizeOption> EsclPageSizeOptions { get; } =
    [
        new(EsclPageSize.Auto, EsclProfileText.PageSizeLabel(EsclPageSize.Auto)),
        new(EsclPageSize.A4, EsclProfileText.PageSizeLabel(EsclPageSize.A4)),
        new(EsclPageSize.A3, EsclProfileText.PageSizeLabel(EsclPageSize.A3)),
        new(EsclPageSize.A5, EsclProfileText.PageSizeLabel(EsclPageSize.A5)),
        new(EsclPageSize.B4, EsclProfileText.PageSizeLabel(EsclPageSize.B4)),
        new(EsclPageSize.B5, EsclProfileText.PageSizeLabel(EsclPageSize.B5)),
        new(EsclPageSize.EightK, EsclProfileText.PageSizeLabel(EsclPageSize.EightK)),
        new(EsclPageSize.SixteenK, EsclProfileText.PageSizeLabel(EsclPageSize.SixteenK)),
        new(EsclPageSize.Letter, EsclProfileText.PageSizeLabel(EsclPageSize.Letter)),
        new(EsclPageSize.Legal, EsclProfileText.PageSizeLabel(EsclPageSize.Legal)),
        new(EsclPageSize.Custom, EsclProfileText.PageSizeLabel(EsclPageSize.Custom)),
    ];

    public ObservableCollection<ResolutionOption> EsclResolutionOptions { get; } = [];

    public ObservableCollection<ColorModeOption> EsclColorModeOptions { get; } =
    [
        new(ScanColorMode.Color, EsclProfileText.ColorModeLabel(ScanColorMode.Color)),
        new(ScanColorMode.Grayscale, EsclProfileText.ColorModeLabel(ScanColorMode.Grayscale)),
        new(ScanColorMode.BlackWhite, EsclProfileText.ColorModeLabel(ScanColorMode.BlackWhite)),
    ];

    public ObservableCollection<EsclIntentOption> EsclIntentOptions { get; } =
    [
        new(EsclIntent.Auto, EsclProfileText.IntentLabel(EsclIntent.Auto)),
        new(EsclIntent.Document, EsclProfileText.IntentLabel(EsclIntent.Document)),
        new(EsclIntent.TextAndGraphic, EsclProfileText.IntentLabel(EsclIntent.TextAndGraphic)),
        new(EsclIntent.Photo, EsclProfileText.IntentLabel(EsclIntent.Photo)),
        new(EsclIntent.Preview, EsclProfileText.IntentLabel(EsclIntent.Preview)),
        new(EsclIntent.Object, EsclProfileText.IntentLabel(EsclIntent.Object)),
    ];

    public ObservableCollection<EsclDocumentFormatOption> EsclDocumentFormatOptions { get; } =
    [
        new(EsclDocumentFormat.Jpeg, EsclProfileText.DocumentFormatLabel(EsclDocumentFormat.Jpeg)),
        new(EsclDocumentFormat.Png, EsclProfileText.DocumentFormatLabel(EsclDocumentFormat.Png)),
        new(EsclDocumentFormat.Pdf, EsclProfileText.DocumentFormatLabel(EsclDocumentFormat.Pdf)),
    ];

    public ObservableCollection<PageLimitOption> EsclPageLimitOptions { get; } =
    [
        new(ScanPageLimit.All, ScanSettingsText.PageLimitLabel(ScanPageLimit.All)),
        new(ScanPageLimit.FirstPage, ScanSettingsText.PageLimitLabel(ScanPageLimit.FirstPage)),
    ];

    public ObservableCollection<EsclRotateOption> EsclRotateOptions { get; } =
    [
        new(EsclRotateMode.None, EsclProfileText.RotateModeLabel(EsclRotateMode.None)),
        new(EsclRotateMode.CounterClockwise90, EsclProfileText.RotateModeLabel(EsclRotateMode.CounterClockwise90)),
        new(EsclRotateMode.Clockwise90, EsclProfileText.RotateModeLabel(EsclRotateMode.Clockwise90)),
        new(EsclRotateMode.Rotate180, EsclProfileText.RotateModeLabel(EsclRotateMode.Rotate180)),
    ];

    public ObservableCollection<EsclOutputModeOption> EsclOutputModeOptions { get; } =
    [
        new(EsclOutputMode.IndividualFiles, EsclProfileText.OutputModeLabel(EsclOutputMode.IndividualFiles)),
        new(EsclOutputMode.MergedPdf, EsclProfileText.OutputModeLabel(EsclOutputMode.MergedPdf)),
    ];

    public ObservableCollection<EsclProtocolVersionOption> EsclProtocolVersionOptions { get; } =
    [
        new(EsclProtocolVersion.V20, EsclProfileText.ProtocolVersionLabel(EsclProtocolVersion.V20)),
        new(EsclProtocolVersion.V21, EsclProfileText.ProtocolVersionLabel(EsclProtocolVersion.V21)),
        new(EsclProtocolVersion.V25, EsclProfileText.ProtocolVersionLabel(EsclProtocolVersion.V25)),
        new(EsclProtocolVersion.V26, EsclProfileText.ProtocolVersionLabel(EsclProtocolVersion.V26)),
        new(EsclProtocolVersion.V263, EsclProfileText.ProtocolVersionLabel(EsclProtocolVersion.V263)),
        new(EsclProtocolVersion.Omit, EsclProfileText.ProtocolVersionLabel(EsclProtocolVersion.Omit)),
    ];

    // ----------------------------- 连接属性 -----------------------------

    public EsclSchemeOption? SelectedEsclScheme
    {
        get => _selectedEsclScheme;
        set => SetProperty(ref _selectedEsclScheme, value);
    }

    public EsclDiscoveredDevice? SelectedEsclDiscoveredDevice
    {
        get => _selectedEsclDiscoveredDevice;
        set
        {
            if (!SetProperty(ref _selectedEsclDiscoveredDevice, value) || value is null)
                return;

            SelectedEsclScheme = EsclSchemeOptions.FirstOrDefault(o => o.Value == value.Scheme) ?? EsclSchemeOptions[0];
            EsclHost = value.Host;
            EsclPortText = value.Port.ToString(CultureInfo.InvariantCulture);
            EsclRootPath = value.RootPath;
            EsclConnectionStatus = $"已填入设备：{value.DisplayText}";
            if (!string.IsNullOrWhiteSpace(value.TxtSummary))
                EsclCapabilitiesSummary = $"mDNS 公告：{value.TxtSummary}";
        }
    }

    public string EsclHost
    {
        get => _esclHost;
        set => SetProperty(ref _esclHost, value);
    }

    public string EsclPortText
    {
        get => _esclPortText;
        set => SetProperty(ref _esclPortText, value);
    }

    public string EsclRootPath
    {
        get => _esclRootPath;
        set => SetProperty(ref _esclRootPath, value);
    }

    public bool EsclBypassProxy
    {
        get => _esclBypassProxy;
        set => SetProperty(ref _esclBypassProxy, value);
    }

    public bool EsclIgnoreCertificateErrors
    {
        get => _esclIgnoreCertificateErrors;
        set => SetProperty(ref _esclIgnoreCertificateErrors, value);
    }

    public string EsclUsername
    {
        get => _esclUsername;
        set => SetProperty(ref _esclUsername, value);
    }

    public string EsclPassword
    {
        get => _esclPassword;
        set => SetProperty(ref _esclPassword, value);
    }

    // ----------------------------- 扫描参数属性 -----------------------------

    public ScanSourceOption? SelectedEsclSource
    {
        get => _selectedEsclSource;
        set
        {
            if (!SetProperty(ref _selectedEsclSource, value)) return;
            if (value?.Value == ScanSource.Flatbed && SelectedEsclPageLimit?.Value == ScanPageLimit.All)
                SelectedEsclPageLimit = EsclPageLimitOptions.FirstOrDefault(o => o.Value == ScanPageLimit.FirstPage);
            OnPropertyChanged(nameof(CanChooseEsclPageLimit));
        }
    }

    public EsclPageSizeOption? SelectedEsclPageSize
    {
        get => _selectedEsclPageSize;
        set
        {
            if (!SetProperty(ref _selectedEsclPageSize, value)) return;
            OnPropertyChanged(nameof(IsEsclCustomPageSize));
        }
    }

    public bool IsEsclCustomPageSize => SelectedEsclPageSize?.Value == EsclPageSize.Custom;

    public string EsclCustomXOffsetMmText
    {
        get => _esclCustomXOffsetMmText;
        set => SetProperty(ref _esclCustomXOffsetMmText, value);
    }

    public string EsclCustomYOffsetMmText
    {
        get => _esclCustomYOffsetMmText;
        set => SetProperty(ref _esclCustomYOffsetMmText, value);
    }

    public string EsclCustomWidthMmText
    {
        get => _esclCustomWidthMmText;
        set => SetProperty(ref _esclCustomWidthMmText, value);
    }

    public string EsclCustomHeightMmText
    {
        get => _esclCustomHeightMmText;
        set => SetProperty(ref _esclCustomHeightMmText, value);
    }

    public ResolutionOption? SelectedEsclResolution
    {
        get => _selectedEsclResolution;
        set
        {
            if (!SetProperty(ref _selectedEsclResolution, value)) return;
            OnPropertyChanged(nameof(IsEsclCustomResolution));
        }
    }

    public bool IsEsclCustomResolution => SelectedEsclResolution?.Value == CustomResolutionValue;

    public string EsclCustomResolutionText
    {
        get => _esclCustomResolutionText;
        set => SetProperty(ref _esclCustomResolutionText, value);
    }

    public ColorModeOption? SelectedEsclColorMode
    {
        get => _selectedEsclColorMode;
        set => SetProperty(ref _selectedEsclColorMode, value);
    }

    public EsclIntentOption? SelectedEsclIntent
    {
        get => _selectedEsclIntent;
        set => SetProperty(ref _selectedEsclIntent, value);
    }

    public EsclDocumentFormatOption? SelectedEsclDocumentFormat
    {
        get => _selectedEsclDocumentFormat;
        set => SetProperty(ref _selectedEsclDocumentFormat, value);
    }

    public PageLimitOption? SelectedEsclPageLimit
    {
        get => _selectedEsclPageLimit;
        set
        {
            if (!SetProperty(ref _selectedEsclPageLimit, value)) return;
            OnPropertyChanged(nameof(CanChooseEsclMaxPagesOverride));
        }
    }

    public bool CanChooseEsclPageLimit => SelectedEsclSource?.Value != ScanSource.Flatbed;

    public bool CanChooseEsclMaxPagesOverride =>
        CanChooseEsclPageLimit && SelectedEsclPageLimit?.Value == ScanPageLimit.All;

    public string EsclMaxPagesOverrideText
    {
        get => _esclMaxPagesOverrideText;
        set => SetProperty(ref _esclMaxPagesOverrideText, value);
    }

    public EsclRotateOption? SelectedEsclRotate
    {
        get => _selectedEsclRotate;
        set => SetProperty(ref _selectedEsclRotate, value);
    }

    public EsclOutputModeOption? SelectedEsclOutputMode
    {
        get => _selectedEsclOutputMode;
        set => SetProperty(ref _selectedEsclOutputMode, value);
    }

    public string EsclOutputDirectory
    {
        get => _esclOutputDirectory;
        set => SetProperty(ref _esclOutputDirectory, value);
    }

    // ----------------------------- 协议与高级属性 -----------------------------

    public bool EsclAdvancedExpanded
    {
        get => _esclAdvancedExpanded;
        set
        {
            if (!SetProperty(ref _esclAdvancedExpanded, value)) return;
            OnPropertyChanged(nameof(EsclAdvancedToggleText));
        }
    }

    public string EsclAdvancedToggleText => EsclAdvancedExpanded ? "收起高级选项" : "展开高级选项";

    public EsclProtocolVersionOption? SelectedEsclProtocolVersion
    {
        get => _selectedEsclProtocolVersion;
        set => SetProperty(ref _selectedEsclProtocolVersion, value);
    }

    public bool EsclIncludeDocumentFormatExt
    {
        get => _esclIncludeDocumentFormatExt;
        set => SetProperty(ref _esclIncludeDocumentFormatExt, value);
    }

    public bool EsclIncludeScanRegions
    {
        get => _esclIncludeScanRegions;
        set => SetProperty(ref _esclIncludeScanRegions, value);
    }

    public bool EsclSendDuplexFalseWhenSimplex
    {
        get => _esclSendDuplexFalseWhenSimplex;
        set => SetProperty(ref _esclSendDuplexFalseWhenSimplex, value);
    }

    public bool EsclDeleteJobWhenFinished
    {
        get => _esclDeleteJobWhenFinished;
        set => SetProperty(ref _esclDeleteJobWhenFinished, value);
    }

    public string EsclPdfJpegQualityText
    {
        get => _esclPdfJpegQualityText;
        set => SetProperty(ref _esclPdfJpegQualityText, value);
    }

    public string EsclCompressionFactorText
    {
        get => _esclCompressionFactorText;
        set => SetProperty(ref _esclCompressionFactorText, value);
    }

    public string EsclBrightnessText
    {
        get => _esclBrightnessText;
        set => SetProperty(ref _esclBrightnessText, value);
    }

    public string EsclContrastText
    {
        get => _esclContrastText;
        set => SetProperty(ref _esclContrastText, value);
    }

    public string EsclConnectTimeoutText
    {
        get => _esclConnectTimeoutText;
        set => SetProperty(ref _esclConnectTimeoutText, value);
    }

    public string EsclStatusTimeoutText
    {
        get => _esclStatusTimeoutText;
        set => SetProperty(ref _esclStatusTimeoutText, value);
    }

    public string EsclCreateJobTimeoutText
    {
        get => _esclCreateJobTimeoutText;
        set => SetProperty(ref _esclCreateJobTimeoutText, value);
    }

    public string EsclDocumentTimeoutText
    {
        get => _esclDocumentTimeoutText;
        set => SetProperty(ref _esclDocumentTimeoutText, value);
    }

    public string EsclTransportRetryText
    {
        get => _esclTransportRetryText;
        set => SetProperty(ref _esclTransportRetryText, value);
    }

    public string EsclMaxWaitPollsText
    {
        get => _esclMaxWaitPollsText;
        set => SetProperty(ref _esclMaxWaitPollsText, value);
    }

    public string EsclPollIntervalMsText
    {
        get => _esclPollIntervalMsText;
        set => SetProperty(ref _esclPollIntervalMsText, value);
    }

    public string EsclMaxSafetyPagesText
    {
        get => _esclMaxSafetyPagesText;
        set => SetProperty(ref _esclMaxSafetyPagesText, value);
    }

    // ----------------------------- 状态与日志 -----------------------------

    public bool IsEsclScanning
    {
        get => _isEsclScanning;
        private set
        {
            if (!SetProperty(ref _isEsclScanning, value)) return;
            OnPropertyChanged(nameof(CanEsclScan));
            OnPropertyChanged(nameof(CanEsclCheck));
            OnPropertyChanged(nameof(CanEsclDiscover));
            OnPropertyChanged(nameof(EsclScanButtonText));
        }
    }

    public bool IsEsclChecking
    {
        get => _isEsclChecking;
        private set
        {
            if (!SetProperty(ref _isEsclChecking, value)) return;
            OnPropertyChanged(nameof(CanEsclCheck));
            OnPropertyChanged(nameof(EsclCheckButtonText));
        }
    }

    public bool IsEsclDiscovering
    {
        get => _isEsclDiscovering;
        private set
        {
            if (!SetProperty(ref _isEsclDiscovering, value)) return;
            OnPropertyChanged(nameof(CanEsclDiscover));
            OnPropertyChanged(nameof(EsclDiscoverButtonText));
        }
    }

    public bool CanEsclScan => !IsEsclScanning;

    public bool CanEsclCheck => !IsEsclScanning && !IsEsclChecking;

    public bool CanEsclDiscover => !IsEsclScanning && !IsEsclDiscovering;

    public string EsclScanButtonText => IsEsclScanning ? "正在扫描…" : "开始 eSCL 扫描";

    public string EsclCheckButtonText => IsEsclChecking ? "检测中…" : "检测状态 / 读取能力";

    public string EsclDiscoverButtonText => IsEsclDiscovering ? "发现中…" : "局域网发现";

    public string EsclConnectionStatus
    {
        get => _esclConnectionStatus;
        private set => SetProperty(ref _esclConnectionStatus, value);
    }

    public string EsclCapabilitiesSummary
    {
        get => _esclCapabilitiesSummary;
        private set
        {
            if (!SetProperty(ref _esclCapabilitiesSummary, value)) return;
            OnPropertyChanged(nameof(HasEsclCapabilitiesSummary));
        }
    }

    public bool HasEsclCapabilitiesSummary => !string.IsNullOrWhiteSpace(EsclCapabilitiesSummary);

    public bool HasEsclDiscoveredDevices => EsclDiscoveredDevices.Count > 0;

    public string EsclScanStatus
    {
        get => _esclScanStatus;
        private set => SetProperty(ref _esclScanStatus, value);
    }

    public string EsclLogText
    {
        get => _esclLogText;
        private set => SetProperty(ref _esclLogText, value);
    }

    public string EsclLastOutputPath
    {
        get => _esclLastOutputPath;
        private set
        {
            if (!SetProperty(ref _esclLastOutputPath, value)) return;
            OnPropertyChanged(nameof(HasEsclLastOutput));
        }
    }

    public bool HasEsclLastOutput => !string.IsNullOrWhiteSpace(EsclLastOutputPath);

    public string EsclLastWorkingDirectory
    {
        get => _esclLastWorkingDirectory;
        private set => SetProperty(ref _esclLastWorkingDirectory, value);
    }

    // ----------------------------- 操作 -----------------------------

    public void ToggleEsclAdvanced() => EsclAdvancedExpanded = !EsclAdvancedExpanded;

    public void ClearEsclLog()
    {
        _esclLogLines.Clear();
        EsclLogText = string.Empty;
    }

    public void ResetEsclOptionsToDefault()
    {
        var defaults = new EsclScanProfile
        {
            Scheme = SelectedEsclScheme?.Value ?? EsclScheme.Http,
            Host = EsclHost,
            Port = ParseOptionalPort(EsclPortText),
            RootPath = EsclRootPath,
            BypassProxy = EsclBypassProxy,
            IgnoreCertificateErrors = EsclIgnoreCertificateErrors,
            Username = EsclUsername,
        };
        ApplyEsclProfile(defaults);
        EsclScanStatus = "扫描参数与高级选项已重置为通用默认值。";
        AppendEsclLog("已重置扫描与协议参数为通用默认值（保留当前连接地址）。");
    }

    public async Task DiscoverEsclDevicesAsync()
    {
        if (IsEsclDiscovering || IsEsclScanning || _disposed) return;

        var cts = new CancellationTokenSource();
        _esclDiscoverCts = cts;
        IsEsclDiscovering = true;
        EsclConnectionStatus = "正在局域网中查找 eSCL / Mopria 扫描仪…";
        AppendEsclLog("开始发送 mDNS 发现查询（_uscan._tcp / _uscans._tcp）…");

        try
        {
            var found = await _esclClient.DiscoverAsync(TimeSpan.FromSeconds(2.5), cts.Token);
            if (_disposed || cts.IsCancellationRequested) return;

            EsclDiscoveredDevices.Clear();
            foreach (var device in found)
                EsclDiscoveredDevices.Add(device);
            OnPropertyChanged(nameof(HasEsclDiscoveredDevices));

            if (found.Count == 0)
            {
                EsclConnectionStatus = "未自动发现 eSCL 设备；请手动填写扫描仪 IP 或主机名。";
                AppendEsclLog("局域网发现结束：未收到 eSCL 公告（可检查防火墙或直接手动输入地址）。");
            }
            else
            {
                EsclConnectionStatus = $"发现 {found.Count} 台 eSCL 扫描仪，请在下拉列表选择。";
                AppendEsclLog($"发现 {found.Count} 台 eSCL 设备。");
                if (string.IsNullOrWhiteSpace(EsclHost))
                    SelectedEsclDiscoveredDevice = found[0];
            }
        }
        catch (OperationCanceledException)
        {
            EsclConnectionStatus = "已取消局域网发现。";
        }
        catch (Exception ex)
        {
            var msg = Describe(ex, "局域网发现");
            EsclConnectionStatus = msg;
            AppendEsclLog(msg);
        }
        finally
        {
            if (ReferenceEquals(_esclDiscoverCts, cts))
                _esclDiscoverCts = null;
            cts.Dispose();
            IsEsclDiscovering = false;
        }
    }

    public async Task CheckEsclStatusAsync()
    {
        if (IsEsclChecking || IsEsclScanning || _disposed) return;

        if (!TryBuildEsclProfile(out var profile, out var error))
        {
            EsclConnectionStatus = error;
            AppendEsclLog(error);
            return;
        }

        if (!profile.TryBuildBaseUri(out var baseUri, out var uriError) || baseUri is null)
        {
            EsclConnectionStatus = uriError;
            AppendEsclLog(uriError);
            return;
        }

        var cts = new CancellationTokenSource();
        _esclCheckCts = cts;
        IsEsclChecking = true;
        EsclConnectionStatus = $"正在连接 {baseUri} …";
        AppendEsclLog($"检测状态与能力：{baseUri}");

        try
        {
            var status = await _esclClient.GetStatusAsync(profile, EsclPassword, cts.Token);
            if (_disposed || cts.IsCancellationRequested) return;

            EsclConnectionStatus = status.Describe();
            AppendEsclLog($"状态：{EsclConnectionStatus}");

            var caps = await _esclClient.GetCapabilitiesAsync(profile, EsclPassword, cts.Token);
            if (_disposed || cts.IsCancellationRequested) return;

            if (caps is not null)
            {
                MergeReportedEsclResolutions(caps.Resolutions);
                EsclCapabilitiesSummary = $"设备能力：{caps.Summary()}";
                AppendEsclLog(EsclCapabilitiesSummary);
            }
            else
            {
                EsclCapabilitiesSummary = "未读取到 ScannerCapabilities；仍可使用下方全部通用选项手动扫描。";
                AppendEsclLog("未读取到设备能力 XML，保留全部通用选项。");
            }
        }
        catch (OperationCanceledException)
        {
            EsclConnectionStatus = "已取消检测。";
        }
        catch (Exception ex)
        {
            var msg = Describe(ex, "检测扫描仪状态");
            EsclConnectionStatus = msg;
            AppendEsclLog(msg);
        }
        finally
        {
            if (ReferenceEquals(_esclCheckCts, cts))
                _esclCheckCts = null;
            cts.Dispose();
            IsEsclChecking = false;
        }
    }

    public async Task EsclScanAsync()
    {
        if (IsEsclScanning || _disposed) return;

        if (!TryBuildEsclProfile(out var profile, out var error))
        {
            EsclScanStatus = error;
            AppendEsclLog(error);
            return;
        }

        if (!profile.TryBuildBaseUri(out var baseUri, out var uriError) || baseUri is null)
        {
            EsclScanStatus = uriError;
            AppendEsclLog(uriError);
            return;
        }

        var target = CaptureTarget();
        var cts = new CancellationTokenSource();
        _esclScanCts = cts;
        IsEsclScanning = true;
        EsclLastOutputPath = string.Empty;
        EsclLastWorkingDirectory = string.Empty;
        EsclScanStatus = "正在启动 eSCL 扫描任务…";

        var syncContext = SynchronizationContext.Current;
        void LogOnCaller(string message)
        {
            if (syncContext is not null)
                syncContext.Post(_ => AppendEsclLog(message), null);
            else
                AppendEsclLog(message);
        }

        var pageProgress = new Progress<int>(count =>
        {
            if (!_disposed)
                EsclScanStatus = $"已接收 {count} 页…";
        });

        AppendEsclLog(
            $"开始扫描：{baseUri} · {ScanSettingsText.SourceLabel(profile.Source)} · " +
            $"{EsclProfileText.PageSizeLabel(profile.PageSize)} · {profile.ResolutionDpi} dpi · " +
            $"{EsclProfileText.ColorModeLabel(profile.ColorMode)} · {EsclProfileText.DocumentFormatLabel(profile.DocumentFormat)} · " +
            $"{EsclProfileText.RotateModeLabel(profile.RotateMode)} · {EsclProfileText.OutputModeLabel(profile.OutputMode)}");

        try
        {
            var result = await _esclClient.ScanAsync(profile, EsclPassword, LogOnCaller, pageProgress, cts.Token);
            if (_disposed) return;

            if (result.PagePaths.Count == 0)
            {
                EsclScanStatus = result.Message.Replace('\n', ' ');
                AppendEsclLog(result.Message);
                return;
            }

            EsclLastWorkingDirectory = result.WorkingDirectory;
            EsclLastOutputPath = result.PagePaths.Count == 1 ? result.PagePaths[0] : result.WorkingDirectory;

            var (outcome, _) = await ImportPathsAsync(
                result.PagePaths,
                "eSCL 扫描件",
                () => target,
                next => target = next,
                CancellationToken.None);

            if (outcome is null)
            {
                EsclScanStatus = $"{result.Message} 导入已取消。";
                AppendEsclLog(EsclScanStatus);
                return;
            }

            EsclScanStatus = outcome.Success
                ? $"{result.Message} {outcome.Message}"
                : $"{result.Message} 但导入失败：{outcome.Message}";
            AppendEsclLog($"{EsclScanStatus}（保存位置：{EsclLastOutputPath}）");
        }
        catch (OperationCanceledException)
        {
            EsclScanStatus = "已取消 eSCL 扫描。";
            AppendEsclLog(EsclScanStatus);
        }
        catch (Exception ex)
        {
            var msg = Describe(ex, "eSCL 扫描");
            EsclScanStatus = msg;
            AppendEsclLog(msg);
        }
        finally
        {
            if (ReferenceEquals(_esclScanCts, cts))
                _esclScanCts = null;
            cts.Dispose();
            IsEsclScanning = false;
        }
    }

    public void CancelEsclScan()
    {
        if (_esclScanCts is null) return;
        _esclScanCts.Cancel();
        EsclScanStatus = "正在取消，等待当前页完成…";
        AppendEsclLog("已请求取消扫描，等待当前页完成…");
    }

    public bool TryBuildEsclProfile(out EsclScanProfile profile, out string error)
    {
        profile = new EsclScanProfile();

        int? port = null;
        if (!string.IsNullOrWhiteSpace(EsclPortText))
        {
            if (!int.TryParse(EsclPortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort)
                || parsedPort is < 1 or > 65535)
            {
                error = "端口必须是 1 到 65535 之间的整数（留空则使用默认端口 80 / 443）。";
                return false;
            }

            port = parsedPort;
        }

        int resolution;
        if (IsEsclCustomResolution)
        {
            if (!int.TryParse(EsclCustomResolutionText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out resolution)
                || resolution is < 75 or > 1200)
            {
                error = "自定义分辨率必须是 75 到 1200 之间的整数 dpi。";
                return false;
            }
        }
        else
        {
            resolution = SelectedEsclResolution?.Value ?? 300;
        }

        double xOffset = 0, yOffset = 0, widthMm = 210, heightMm = 297;
        if (IsEsclCustomPageSize)
        {
            if (!TryParseMm(EsclCustomXOffsetMmText, 0, 2000, out xOffset)
                || !TryParseMm(EsclCustomYOffsetMmText, 0, 2000, out yOffset)
                || !TryParseMm(EsclCustomWidthMmText, 1, 2000, out widthMm)
                || !TryParseMm(EsclCustomHeightMmText, 1, 2000, out heightMm))
            {
                error = "自定义尺寸（mm）无效：偏移需 ≥ 0，宽高需在 1 到 2000 之间。";
                return false;
            }
        }

        if (!TryParseOptionalInt(EsclMaxPagesOverrideText, 1, 1000, out var maxPagesOverride))
        {
            error = "最多页数必须是 1 到 1000 之间的整数（留空使用安全上限）。";
            return false;
        }

        if (!TryParseOptionalInt(EsclCompressionFactorText, 1, 100, out var compressionFactor))
        {
            error = "JPEG 压缩因子必须是 1 到 100 之间的整数（留空不发送）。";
            return false;
        }

        if (!TryParseOptionalInt(EsclBrightnessText, -1000, 1000, out var brightness))
        {
            error = "亮度必须是 -1000 到 1000 之间的整数（留空不发送）。";
            return false;
        }

        if (!TryParseOptionalInt(EsclContrastText, -1000, 1000, out var contrast))
        {
            error = "对比度必须是 -1000 到 1000 之间的整数（留空不发送）。";
            return false;
        }

        var pdfJpegQuality = ParseIntOrDefault(EsclPdfJpegQualityText, 92, 40, 100);
        var connectTimeout = ParseIntOrDefault(EsclConnectTimeoutText, 5, 1, 60);
        var statusTimeout = ParseIntOrDefault(EsclStatusTimeoutText, 5, 1, 60);
        var createJobTimeout = ParseIntOrDefault(EsclCreateJobTimeoutText, 25, 5, 120);
        var documentTimeout = ParseIntOrDefault(EsclDocumentTimeoutText, 120, 15, 600);
        var transportRetry = ParseIntOrDefault(EsclTransportRetryText, 5, 0, 20);
        var maxWaitPolls = ParseIntOrDefault(EsclMaxWaitPollsText, 150, 10, 600);
        var pollIntervalMs = ParseIntOrDefault(EsclPollIntervalMsText, 800, 200, 5000);
        var maxSafetyPages = ParseIntOrDefault(EsclMaxSafetyPagesText, 200, 1, 1000);

        profile = new EsclScanProfile
        {
            Scheme = SelectedEsclScheme?.Value ?? EsclScheme.Http,
            Host = EsclHost.Trim(),
            Port = port,
            RootPath = EsclScanProfile.NormalizeRootPath(EsclRootPath),
            BypassProxy = EsclBypassProxy,
            IgnoreCertificateErrors = EsclIgnoreCertificateErrors,
            Username = EsclUsername.Trim(),
            Source = SelectedEsclSource?.Value ?? ScanSource.FeederSingle,
            PageSize = SelectedEsclPageSize?.Value ?? EsclPageSize.A4,
            CustomXOffsetMm = xOffset,
            CustomYOffsetMm = yOffset,
            CustomWidthMm = widthMm,
            CustomHeightMm = heightMm,
            ResolutionDpi = resolution,
            ColorMode = SelectedEsclColorMode?.Value ?? ScanColorMode.Color,
            Intent = SelectedEsclIntent?.Value ?? EsclIntent.Document,
            DocumentFormat = SelectedEsclDocumentFormat?.Value ?? EsclDocumentFormat.Jpeg,
            PageLimit = SelectedEsclPageLimit?.Value ?? ScanPageLimit.All,
            MaxPagesOverride = maxPagesOverride,
            RotateMode = SelectedEsclRotate?.Value ?? EsclRotateMode.None,
            OutputMode = SelectedEsclOutputMode?.Value ?? EsclOutputMode.IndividualFiles,
            OutputDirectory = EsclOutputDirectory.Trim(),
            PdfJpegQuality = pdfJpegQuality,
            ProtocolVersion = SelectedEsclProtocolVersion?.Value ?? EsclProtocolVersion.V20,
            IncludeDocumentFormatExt = EsclIncludeDocumentFormatExt,
            IncludeScanRegions = EsclIncludeScanRegions,
            SendDuplexFalseWhenSimplex = EsclSendDuplexFalseWhenSimplex,
            DeleteJobWhenFinished = EsclDeleteJobWhenFinished,
            CompressionFactor = compressionFactor,
            Brightness = brightness,
            Contrast = contrast,
            ConnectTimeoutSeconds = connectTimeout,
            StatusTimeoutSeconds = statusTimeout,
            CreateJobTimeoutSeconds = createJobTimeout,
            DocumentTimeoutSeconds = documentTimeout,
            TransportRetryCount = transportRetry,
            MaxWaitPolls = maxWaitPolls,
            PollIntervalMs = pollIntervalMs,
            MaxSafetyPages = maxSafetyPages,
        }.Normalized();

        error = string.Empty;
        return true;
    }

    // ----------------------------- 内部初始化 -----------------------------

    private void InitializeEscl(EsclScanProfile? saved)
    {
        RebuildEsclResolutions(EsclProfileText.StandardResolutions);
        ApplyEsclProfile((saved ?? new EsclScanProfile()).Normalized());
    }

    private void ApplyEsclProfile(EsclScanProfile profile)
    {
        SelectedEsclScheme = EsclSchemeOptions.FirstOrDefault(o => o.Value == profile.Scheme) ?? EsclSchemeOptions[0];
        EsclHost = profile.Host;
        EsclPortText = profile.Port is int p ? p.ToString(CultureInfo.InvariantCulture) : string.Empty;
        EsclRootPath = profile.RootPath;
        EsclBypassProxy = profile.BypassProxy;
        EsclIgnoreCertificateErrors = profile.IgnoreCertificateErrors;
        EsclUsername = profile.Username;

        SelectedEsclSource = EsclSourceOptions.FirstOrDefault(o => o.Value == profile.Source) ?? EsclSourceOptions[0];
        SelectedEsclPageSize = EsclPageSizeOptions.FirstOrDefault(o => o.Value == profile.PageSize) ?? EsclPageSizeOptions[1];
        EsclCustomXOffsetMmText = profile.CustomXOffsetMm.ToString("0.#", CultureInfo.InvariantCulture);
        EsclCustomYOffsetMmText = profile.CustomYOffsetMm.ToString("0.#", CultureInfo.InvariantCulture);
        EsclCustomWidthMmText = profile.CustomWidthMm.ToString("0.#", CultureInfo.InvariantCulture);
        EsclCustomHeightMmText = profile.CustomHeightMm.ToString("0.#", CultureInfo.InvariantCulture);

        var presetDpi = EsclResolutionOptions.FirstOrDefault(o => o.Value == profile.ResolutionDpi);
        if (presetDpi is not null)
        {
            SelectedEsclResolution = presetDpi;
        }
        else
        {
            EsclCustomResolutionText = profile.ResolutionDpi.ToString(CultureInfo.InvariantCulture);
            SelectedEsclResolution = EsclResolutionOptions.FirstOrDefault(o => o.Value == CustomResolutionValue);
        }

        SelectedEsclColorMode = EsclColorModeOptions.FirstOrDefault(o => o.Value == profile.ColorMode) ?? EsclColorModeOptions[0];
        SelectedEsclIntent = EsclIntentOptions.FirstOrDefault(o => o.Value == profile.Intent) ?? EsclIntentOptions[1];
        SelectedEsclDocumentFormat = EsclDocumentFormatOptions.FirstOrDefault(o => o.Value == profile.DocumentFormat) ?? EsclDocumentFormatOptions[0];
        SelectedEsclPageLimit = EsclPageLimitOptions.FirstOrDefault(o => o.Value == profile.PageLimit) ?? EsclPageLimitOptions[0];
        EsclMaxPagesOverrideText = profile.MaxPagesOverride is int max ? max.ToString(CultureInfo.InvariantCulture) : string.Empty;
        SelectedEsclRotate = EsclRotateOptions.FirstOrDefault(o => o.Value == profile.RotateMode) ?? EsclRotateOptions[0];
        SelectedEsclOutputMode = EsclOutputModeOptions.FirstOrDefault(o => o.Value == profile.OutputMode) ?? EsclOutputModeOptions[0];
        EsclOutputDirectory = profile.OutputDirectory;

        SelectedEsclProtocolVersion = EsclProtocolVersionOptions.FirstOrDefault(o => o.Value == profile.ProtocolVersion) ?? EsclProtocolVersionOptions[0];
        EsclIncludeDocumentFormatExt = profile.IncludeDocumentFormatExt;
        EsclIncludeScanRegions = profile.IncludeScanRegions;
        EsclSendDuplexFalseWhenSimplex = profile.SendDuplexFalseWhenSimplex;
        EsclDeleteJobWhenFinished = profile.DeleteJobWhenFinished;
        EsclPdfJpegQualityText = profile.PdfJpegQuality.ToString(CultureInfo.InvariantCulture);
        EsclCompressionFactorText = profile.CompressionFactor is int cf ? cf.ToString(CultureInfo.InvariantCulture) : string.Empty;
        EsclBrightnessText = profile.Brightness is int br ? br.ToString(CultureInfo.InvariantCulture) : string.Empty;
        EsclContrastText = profile.Contrast is int ct ? ct.ToString(CultureInfo.InvariantCulture) : string.Empty;
        EsclConnectTimeoutText = profile.ConnectTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        EsclStatusTimeoutText = profile.StatusTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        EsclCreateJobTimeoutText = profile.CreateJobTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        EsclDocumentTimeoutText = profile.DocumentTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        EsclTransportRetryText = profile.TransportRetryCount.ToString(CultureInfo.InvariantCulture);
        EsclMaxWaitPollsText = profile.MaxWaitPolls.ToString(CultureInfo.InvariantCulture);
        EsclPollIntervalMsText = profile.PollIntervalMs.ToString(CultureInfo.InvariantCulture);
        EsclMaxSafetyPagesText = profile.MaxSafetyPages.ToString(CultureInfo.InvariantCulture);
    }

    private void RebuildEsclResolutions(IEnumerable<int> dpiValues)
    {
        var previousValue = SelectedEsclResolution?.Value;
        var merged = EsclProfileText.StandardResolutions
            .Concat(dpiValues.Where(v => v is >= 75 and <= 1200))
            .Distinct()
            .OrderBy(v => v)
            .ToList();

        EsclResolutionOptions.Clear();
        foreach (var dpi in merged)
            EsclResolutionOptions.Add(new ResolutionOption(dpi, $"{dpi} dpi"));
        EsclResolutionOptions.Add(new ResolutionOption(CustomResolutionValue, "自定义…"));

        if (previousValue is int prev)
            SelectedEsclResolution = EsclResolutionOptions.FirstOrDefault(o => o.Value == prev)
                                     ?? EsclResolutionOptions.FirstOrDefault(o => o.Value == 300);
    }

    private void MergeReportedEsclResolutions(IReadOnlyList<int> reported)
    {
        if (reported.Count == 0) return;
        RebuildEsclResolutions(reported);
    }

    private EsclScanProfile BuildEsclProfileOrFallback() =>
        TryBuildEsclProfile(out var profile, out _)
            ? profile
            : new EsclScanProfile
            {
                Scheme = SelectedEsclScheme?.Value ?? EsclScheme.Http,
                Host = EsclHost.Trim(),
                Port = ParseOptionalPort(EsclPortText),
                RootPath = EsclScanProfile.NormalizeRootPath(EsclRootPath),
                BypassProxy = EsclBypassProxy,
                IgnoreCertificateErrors = EsclIgnoreCertificateErrors,
                Username = EsclUsername.Trim(),
                Source = SelectedEsclSource?.Value ?? ScanSource.FeederSingle,
                PageSize = SelectedEsclPageSize?.Value ?? EsclPageSize.A4,
                ColorMode = SelectedEsclColorMode?.Value ?? ScanColorMode.Color,
                Intent = SelectedEsclIntent?.Value ?? EsclIntent.Document,
                DocumentFormat = SelectedEsclDocumentFormat?.Value ?? EsclDocumentFormat.Jpeg,
                PageLimit = SelectedEsclPageLimit?.Value ?? ScanPageLimit.All,
                RotateMode = SelectedEsclRotate?.Value ?? EsclRotateMode.None,
                OutputMode = SelectedEsclOutputMode?.Value ?? EsclOutputMode.IndividualFiles,
                OutputDirectory = EsclOutputDirectory.Trim(),
                ProtocolVersion = SelectedEsclProtocolVersion?.Value ?? EsclProtocolVersion.V20,
                IncludeDocumentFormatExt = EsclIncludeDocumentFormatExt,
                IncludeScanRegions = EsclIncludeScanRegions,
                SendDuplexFalseWhenSimplex = EsclSendDuplexFalseWhenSimplex,
                DeleteJobWhenFinished = EsclDeleteJobWhenFinished,
            }.Normalized();

    private void AppendEsclLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        var entry = $"[{DateTime.Now:HH:mm:ss}] {line}";
        _esclLogLines.Add(entry);
        while (_esclLogLines.Count > MaxEsclLogLines)
            _esclLogLines.RemoveAt(0);
        EsclLogText = string.Join(Environment.NewLine, _esclLogLines);
    }

    private void DisposeEscl()
    {
        _esclScanCts?.Cancel();
        _esclScanCts?.Dispose();
        _esclScanCts = null;
        _esclCheckCts?.Cancel();
        _esclCheckCts?.Dispose();
        _esclCheckCts = null;
        _esclDiscoverCts?.Cancel();
        _esclDiscoverCts?.Dispose();
        _esclDiscoverCts = null;
        _esclPassword = string.Empty;
    }

    private static int? ParseOptionalPort(string text)
    {
        if (int.TryParse((text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            && port is >= 1 and <= 65535)
            return port;
        return null;
    }

    private static bool TryParseOptionalInt(string text, int min, int max, out int? value)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            value = null;
            return true;
        }

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= min && parsed <= max)
        {
            value = parsed;
            return true;
        }

        value = null;
        return false;
    }

    private static bool TryParseMm(string text, double min, double max, out double value)
    {
        if (double.TryParse((text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed)
            && parsed >= min && parsed <= max)
        {
            value = parsed;
            return true;
        }

        value = 0;
        return false;
    }

    private static int ParseIntOrDefault(string text, int fallback, int min, int max) =>
        int.TryParse((text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, min, max)
            : fallback;
}
