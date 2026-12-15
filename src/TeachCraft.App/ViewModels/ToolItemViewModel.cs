using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Media.Imaging;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.Core.Tools;
using TeachCraft.Shared;

namespace TeachCraft.App.ViewModels;

public partial class ToolItemViewModel : ObservableObject
{
    public ToolKind Kind { get; }
    public string No { get; }
    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    /// <summary>点开卡片后展开的完整说明；工具 ID 未登记时为 null，此时不显示展开区。</summary>
    public ToolDescription? Detail { get; }
    public string Category { get; }
    public string CategoryLabel { get; }
    public string CategoryEn { get; }
    public string Glyph { get; }
    public string IoBadge { get; }
    public string IconPathData { get; }
    public string InputText { get; }
    public string OutputText { get; }

    public ObservableCollection<string> Files { get; } = new();
    public ObservableCollection<FileEntryViewModel> FileEntries { get; } = new();
    public IReadOnlyList<string> Formats { get; }
    public IReadOnlyList<string> WatermarkPositions { get; } = new[] { "右下角", "左下角", "右上角", "左上角", "居中" };
    public CertificateBatchDraft? Certificate { get; }

    [ObservableProperty] private string _selectedFormat = "PNG";
    [ObservableProperty] private double _quality = 85;
    [ObservableProperty] private decimal? _widthValue = 1600;
    [ObservableProperty] private decimal? _heightValue = 1000;
    [ObservableProperty] private decimal? _percentValue = 50;
    [ObservableProperty] private bool _keepAspect = true;
    [ObservableProperty] private decimal? _maxEdgeValue = 1600;
    [ObservableProperty] private string _watermarkText = "仅供教学使用";
    [ObservableProperty] private string _selectedWatermarkPosition = "右下角";
    [ObservableProperty] private double _watermarkScale = 1.0;
    [ObservableProperty] private double _watermarkOpacity = 0.8;
    [ObservableProperty] private string _pageRange = string.Empty;
    [ObservableProperty] private bool _keepLayout;
    [ObservableProperty] private decimal? _dpiValue = 150;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private Bitmap? _examPaperPreviewImage;
    [ObservableProperty] private string _examPaperPreviewCaption = string.Empty;
    [ObservableProperty] private string _examPaperPreviewDetail = string.Empty;
    [ObservableProperty] private string _examPaperPreviewEmptyText = "选择 PDF 后预览排版效果";
    [ObservableProperty] private bool _isExamPaperPreviewBusy;
    [ObservableProperty] private Bitmap? _certificatePreviewImage;
    [ObservableProperty] private bool _isCertificatePreviewBusy;
    [ObservableProperty] private string? _certificatePreviewError;
    [ObservableProperty] private string _certificatePreviewCaption = string.Empty;
    private CertificateDraftSignature? _certificateOutputSignature;
    private CertificateDraftSignature? _certificateRequestSignature;

    /// <summary>真的开始推进时才显示进度条：恒为 0% 的进度条看起来像死机（审计 P2-30）。</summary>
    [ObservableProperty] private bool _hasProgress;

    /// <summary>老师已点过「取消」，按钮据此切换文案。</summary>
    [ObservableProperty] private bool _cancelRequested;
    [ObservableProperty] private string _resultText = string.Empty;
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private bool _resultIsError;
    [ObservableProperty] private string? _lastOutputPath;
    [ObservableProperty] private bool _isDescriptionExpanded;

    public ToolItemViewModel(
        ToolKind kind,
        string no,
        string id,
        string name,
        string description,
        string category,
        string glyph,
        string inputText,
        string outputText,
        IEnumerable<string>? formats = null,
        ToolDescription? detail = null)
    {
        Kind = kind;
        No = no;
        Id = id;
        Name = name;
        Description = description;
        Detail = detail ?? ToolDescriptionCatalog.ForTool(id);
        Category = category;
        CategoryLabel = category switch
        {
            "image" => "图片处理",
            "teach" => "教学工具",
            _ => "格式工厂",
        };
        CategoryEn = category switch
        {
            "image" => "IMAGE",
            "teach" => "TEACH / CLASS",
            _ => "FILE / PDF",
        };
        Glyph = glyph;
        IoBadge = ResolveIoBadge(kind);
        IconPathData = ResolveIconPath(kind);
        InputText = inputText;
        OutputText = outputText;
        Formats = formats?.ToArray() ?? Array.Empty<string>();
        if (kind == ToolKind.CertificateBatch)
        {
            Certificate = new CertificateBatchDraft();
            Certificate.StateChanged += OnCertificateStateChanged;
        }

        if (Formats.Count > 0) SelectedFormat = Formats[0];
        if (kind == ToolKind.ImageResize)
        {
            WidthValue = null;
            HeightValue = null;
            PercentValue = 50;
        }
        if (kind == ToolKind.PdfToImages) DpiValue = 150;

        Files.CollectionChanged += OnFilesChanged;
    }

    /// <summary>点卡片或标题时调用：展开 / 收起说明。没有详情时不响应，避免出现空的白条。</summary>
    public void ToggleDescription()
    {
        if (Detail is null) return;
        IsDescriptionExpanded = !IsDescriptionExpanded;
    }

    public bool HasDetail => Detail is not null;

    /// <summary>展开区右上角的小标，随状态切换文案。</summary>
    public string DescriptionToggleLabel => IsDescriptionExpanded ? "收起说明" : "展开说明";

    /// <summary>读屏用的名称：把「按下会发生什么」说清楚，而不是只念一个工具名。</summary>
    public string DescriptionAccessibleName =>
        Detail is null ? Name : $"{Name}，{DescriptionToggleLabel}";

    public bool HasFiles => IsCertificateBatch ? Certificate!.HasBothInputs : Files.Count > 0;
    public bool CanRun => (IsCertificateBatch ? Certificate!.CanGenerate : HasFiles && (!IsTwoFile || Files.Count == 2)) && !IsBusy
        && (!IsExcelClassSplit || CanRunExcelClassSplit);
    public bool HasOutput => !string.IsNullOrEmpty(LastOutputPath);

    public Avalonia.Media.IBrush ResultBrush => ResultIsError
        ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#C6613F"))
        : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#3D3B36"));

    public string FileSummary => Files.Count switch
    {
        0 => "尚未选择文件",
        1 => Path.GetFileName(Files[0]),
        _ => $"{Files.Count} 个文件 · " + string.Join("、", Files.Take(2).Select(Path.GetFileName)) +
             (Files.Count > 2 ? " 等" : string.Empty),
    };

    public bool IsTwoFile => Kind == ToolKind.RosterCompare;
    public bool IsMultiFile => IsTwoFile || Kind is ToolKind.ImagesToPdf or ToolKind.PdfMerge;
    public bool IsExcelClassSplit => Kind == ToolKind.ExcelClassSplit;
    public bool IsExamPaperLayout => Kind == ToolKind.ExamPaperLayout;
    public bool IsCertificateBatch => Kind == ToolKind.CertificateBatch;
    public IReadOnlyList<string> ExamPaperLayoutModes { get; } = new[] { "2 合 1", "小册子" };
    public IReadOnlyList<string> ExamPaperDpiModes { get; } = new[] { "300 DPI", "600 DPI", "1200 DPI" };
    [ObservableProperty] private string _selectedExamPaperLayoutMode = "2 合 1";
    [ObservableProperty] private string _selectedExamPaperDpi = "600 DPI";
    private ExcelClassSplitPreview? _excelClassSplitPreview;
    public bool CanRunExcelClassSplit => IsExcelClassSplit && Files.Count == 1 && _excelClassSplitPreview is not null;
    public string ExcelClassSplitStatus { get; private set; } = "选择工作簿后先检测班级列。";

    public bool UsesOutputFolder => IsFolderOutput(Kind);

    public static bool IsFolderOutput(ToolKind kind) => kind is ToolKind.PdfToImages or ToolKind.ExcelClassSplit;

    public bool TrySelectExcelClassSplitInput(IReadOnlyList<string> paths)
    {
        if (!IsExcelClassSplit || paths.Count != 1) return false;

        var extension = Path.GetExtension(paths[0]);
        if (!extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".xls", StringComparison.OrdinalIgnoreCase)) return false;

        ReplaceFiles(paths);
        try
        {
            _excelClassSplitPreview = ExcelClassSplitter.Inspect(paths[0]);
            ExcelClassSplitStatus = $"已识别：{_excelClassSplitPreview.SheetName} · 班级列“{_excelClassSplitPreview.ClassColumnName}” · {_excelClassSplitPreview.ClassNames.Count} 个班级。";
        }
        catch (ToolboxException ex)
        {
            _excelClassSplitPreview = null;
            ExcelClassSplitStatus = ErrorText.Describe(ex, "读取这份 Excel");
        }
        OnPropertyChanged(nameof(CanRunExcelClassSplit));
        OnPropertyChanged(nameof(ExcelClassSplitStatus));
        return true;
    }

    public bool ShowFormat => Kind == ToolKind.ImageConvert;

    /// <summary>
    /// 画质滑块只在有损编码下有意义：PNG 无损，转换到 JPG/WebP 或压缩时才显示。
    /// 压缩工具也要看所选文件的格式——PNG 上拖画质滑块毫无变化，
    /// 老师会以为软件坏了（审计 P2-29）。
    /// </summary>
    public bool ShowQuality => Kind switch
    {
        ToolKind.ImageCompress => SelectedFileIsLossy,
        ToolKind.ImageConvert => SelectedFormat is "JPG" or "WebP",
        _ => false,
    };

    /// <summary>所选第一份文件的扩展名是否属于有损格式。没有文件时按有损处理（默认显示）。</summary>
    private bool SelectedFileIsLossy
    {
        get
        {
            if (Files.Count == 0) return true;
            var extension = Path.GetExtension(Files[0]).ToLowerInvariant();
            return extension is ".jpg" or ".jpeg" or ".webp";
        }
    }

    public bool ShowResize => Kind == ToolKind.ImageResize;
    public bool ShowCompress => Kind == ToolKind.ImageCompress;
    public bool ShowWatermark => Kind == ToolKind.ImageWatermark;
    public bool ShowPageRange => Kind == ToolKind.PdfSplit;

    /// <summary>DPI 只对 PDF 转图片有意义；PDF 转 Word 只有「保留版面」模式才用它。</summary>
    public bool ShowDpi => Kind == ToolKind.PdfToImages || (Kind == ToolKind.PdfToWord && KeepLayout);

    public bool ShowKeepLayout => Kind == ToolKind.PdfToWord;

    public bool ShowPlainNote => IsTwoFile || IsExamPaperLayout
        || Kind is ToolKind.WordToPdf or ToolKind.ImagesToPdf or ToolKind.PdfMerge;
    public bool ShowExamPaperLayout => IsExamPaperLayout;
    public bool ShowCertificateBatch => IsCertificateBatch;
    public bool HasCertificatePreview => CertificatePreviewImage is not null;
    public bool HasCertificatePreviewError => !string.IsNullOrEmpty(CertificatePreviewError);
    public bool ShowCertificatePreviewEmpty => !HasCertificatePreview && !IsCertificatePreviewBusy && !HasCertificatePreviewError;
    public string CertificatePreviewStatus => IsCertificatePreviewBusy
        ? HasCertificatePreview ? "正在更新预览…当前显示上一次预览。" : "正在生成预览…"
        : HasCertificatePreviewError ? CertificatePreviewError + (HasCertificatePreview ? " 当前显示上一次预览。" : string.Empty)
        : HasCertificatePreview ? "预览已更新 · 定位点不会导出。" : "选择底图后可预览并调整文字位置。";
    public bool IsCertificateOutputStale => IsCertificateBatch && HasOutput
        && _certificateOutputSignature != Certificate!.Signature;
    public string CertificateOutputFeedback => !HasOutput ? string.Empty
        : IsCertificateOutputStale ? "上次生成的 PDF · 设置已改变，需重新生成；仍可打开上次成品。"
        : "上次生成的 PDF · 与当前设置一致。";
    public bool HasExamPaperPreview => ExamPaperPreviewImage is not null;
    public bool ShowExamPaperPreviewEmpty => ExamPaperPreviewImage is null && !IsExamPaperPreviewBusy;
    public string ExamPaperDpiHint => SelectedExamPaperDpi switch
    {
        "300 DPI" => "普通打印清晰度，处理较快、文件较小。",
        "1200 DPI" => "高精度打印；A5 单页位图约 266 MiB，设备内存较小时建议选 300 或 600 DPI。",
        _ => "默认打印清晰度，适合大多数数码印刷设备。",
    };

    /// <summary>
    /// PDF 转 Word 的图片去向必须披露：文字模式只抽文本，图文并茂的通知转完图全没了，
    /// 而 word-pdf 那边有小注明说「图片暂不参与」，反方向一字不提（审计 P2-28）。
    /// </summary>
    public string PdfToWordNote => KeepLayout
        ? "版面模式：每页渲成图片嵌入，视觉保真但不可编辑。"
        : "文字模式：只提取可编辑文字，图片不会保留；需要图片请勾选「保留版面」。";

    public string PlainNote => Kind switch
    {
        ToolKind.WordToPdf => "保留标题、段落与表格；图片与页眉页脚暂不参与转换。",
        ToolKind.ImagesToPdf => "按选择顺序每页放一张图，A4 居中，长边自动适配。",
        ToolKind.PdfMerge => "按选择顺序拼接，页码范围可在合并后用“PDF 拆分提取”处理。",
        ToolKind.RosterCompare => ToolDescriptionCatalog.ForTool(Id)!.Features[0],
        ToolKind.ExamPaperLayout => $"{SelectedExamPaperLayoutMode} · 最终印刷清晰度 {SelectedExamPaperDpi}。输出为图像化 PDF；1200 DPI 单页临时图像可能占用数百 MB 内存。",
        ToolKind.CertificateBatch => Certificate?.StatusText ?? "请选择奖状底图和名单。",
        _ => string.Empty,
    };

    public string InputHint => IsExcelClassSplit ? "请选择一份 XLSX / XLS 工作簿" :
        IsTwoFile ? "请选择两份 TXT / XLSX / XLS 名单，可用上下箭头调整顺序" :
        IsMultiFile ? "可一次选择多个文件" : "支持 " + InputText;

    public ToolRequest ToRequest(string output)
    {
        if (IsCertificateBatch)
        {
            if (Certificate is null || !Certificate.CanGenerate)
                throw new ToolboxException(Certificate?.StatusText ?? "请先完成奖状生成设置。");
            _certificateRequestSignature = Certificate.Signature;
            return new ToolRequest
            {
                Kind = Kind,
                Inputs = new[] { Certificate.TemplatePath!, Certificate.RosterPath! },
                Output = output,
                CertificateWorksheet = Certificate.SelectedWorksheetName,
                CertificateHeaderRow = decimal.ToInt32(Certificate.HeaderRow),
                CertificateNameColumn = Certificate.SelectedNameColumn!.Index,
                CertificateAwardColumn = Certificate.SelectedAwardColumn!.Index,
                CertificatePlacement = Certificate.Placement,
            };
        }

        return new ToolRequest
        {
        Kind = Kind,
        Inputs = Files.ToArray(),
        Output = output,
        Format = SelectedFormat,
        Width = ToInt(WidthValue),
        Height = ToInt(HeightValue),
        Percent = PercentValue is > 0 ? (double)PercentValue.Value : null,
        KeepAspect = KeepAspect,
        Quality = (int)Math.Round(Quality),
        MaxEdge = ToInt(MaxEdgeValue),
        WatermarkText = WatermarkText,
        WatermarkPosition = SelectedWatermarkPosition switch
        {
            "左下角" => WatermarkPosition.BottomLeft,
            "右上角" => WatermarkPosition.TopRight,
            "左上角" => WatermarkPosition.TopLeft,
            "居中" => WatermarkPosition.Center,
            _ => WatermarkPosition.BottomRight,
        },
        WatermarkOpacity = WatermarkOpacity,
        WatermarkScale = WatermarkScale,
        PageRange = PageRange,
        KeepLayout = KeepLayout,
        Dpi = ToInt(DpiValue) ?? 150,
        LayoutMode = SelectedExamPaperLayoutMode == "小册子" ? "booklet" : "two-up",
        ExamPaperDpi = SelectedExamPaperDpi switch
        {
            "300 DPI" => 300,
            "1200 DPI" => 1200,
            _ => 600,
        },
        };
    }

    public string SuggestedFileName()
    {
        var source = IsCertificateBatch && Certificate?.RosterPath is { } roster
            ? Path.GetFileNameWithoutExtension(roster)
            : Files.Count > 0 ? Path.GetFileNameWithoutExtension(Files[0]) : "文件";
        var extension = Files.Count > 0 ? Path.GetExtension(Files[0]) : ".png";
        var safeExtension = extension.ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp"
            ? extension
            : ".png";

        return Kind switch
        {
            ToolKind.ImageConvert => $"{source}-转换.{SelectedFormat.ToLowerInvariant()}",
            ToolKind.ImageResize => $"{source}-缩放{safeExtension}",
            ToolKind.ImageCompress => $"{source}-压缩{safeExtension}",
            ToolKind.ImageWatermark => $"{source}-水印{safeExtension}",
            ToolKind.PdfToWord => $"{source}-转换.docx",
            ToolKind.WordToPdf => $"{source}.pdf",
            ToolKind.ImagesToPdf => "图片合成.pdf",
            ToolKind.PdfMerge => "合并结果.pdf",
            ToolKind.PdfSplit => $"{source}-提取.pdf",
            ToolKind.RosterCompare => $"{source}-核对报告.txt",
            ToolKind.ExamPaperLayout => $"{source}-排版.pdf",
            ToolKind.CertificateBatch => $"{source}-奖状.pdf",
            _ => $"{source}-输出",
        };
    }

    public void ReplaceFiles(IEnumerable<string> paths)
    {
        if (IsCertificateBatch)
        {
            Certificate!.AssignPaths(paths.ToArray(), out _);
            return;
        }
        Files.Clear();
        _excelClassSplitPreview = null;
        ExcelClassSplitStatus = IsExcelClassSplit ? "选择工作簿后先检测班级列。" : ExcelClassSplitStatus;
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase)) Files.Add(path);
        LastOutputPath = null;
        ResultText = string.Empty;
        HasResult = false;
        OnPropertyChanged(nameof(CanRunExcelClassSplit));
        OnPropertyChanged(nameof(ExcelClassSplitStatus));
    }

    public void AddFiles(IEnumerable<string> paths)
    {
        if (IsCertificateBatch)
        {
            Certificate!.AssignPaths(paths.ToArray(), out _);
            return;
        }
        foreach (var path in paths)
        {
            if (!Files.Contains(path, StringComparer.OrdinalIgnoreCase)) Files.Add(path);
        }
        LastOutputPath = null;
        ResultText = string.Empty;
        HasResult = false;
    }

    public void MoveFile(FileEntryViewModel entry, int delta)
    {
        var index = Files.IndexOf(entry.Path);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= Files.Count) return;
        Files.Move(index, target);
    }

    public void RemoveFile(FileEntryViewModel entry) => Files.Remove(entry.Path);

    private void RefreshEntries()
    {
        FileEntries.Clear();
        for (var i = 0; i < Files.Count; i++)
        {
            FileEntries.Add(new FileEntryViewModel(i + 1, Files[i]));
        }
    }

    private void OnFilesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshEntries();
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(CanRun));
        OnPropertyChanged(nameof(FileSummary));
        // 压缩工具的「画质」滑块跟着所选文件的格式显隐：PNG 上拖它毫无变化。
        OnPropertyChanged(nameof(ShowQuality));
    }

    private void OnCertificateStateChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(CanRun));
        OnPropertyChanged(nameof(FileSummary));
        OnPropertyChanged(nameof(PlainNote));
        OnPropertyChanged(nameof(HasOutput));
        NotifyCertificateOutput();
    }

    partial void OnCertificatePreviewImageChanged(Bitmap? oldValue, Bitmap? newValue)
    {
        oldValue?.Dispose();
        OnPropertyChanged(nameof(HasCertificatePreview));
        NotifyCertificatePreview();
    }

    public void BeginCertificatePreview()
    {
        CertificatePreviewError = null;
        IsCertificatePreviewBusy = true;
    }

    public void FinishCertificatePreview()
    {
        CertificatePreviewError = null;
        IsCertificatePreviewBusy = false;
    }

    public void FailCertificatePreview(string message)
    {
        CertificatePreviewError = "预览失败：" + message;
        IsCertificatePreviewBusy = false;
    }

    public void ClearCertificatePreview()
    {
        CertificatePreviewImage = null;
        CertificatePreviewCaption = string.Empty;
        CertificatePreviewError = null;
        IsCertificatePreviewBusy = false;
    }

    public void RecordCertificateOutput(string path)
    {
        _certificateOutputSignature = _certificateRequestSignature ?? Certificate?.Signature;
        LastOutputPath = path;
        NotifyCertificateOutput();
    }

    private void NotifyCertificatePreview()
    {
        OnPropertyChanged(nameof(HasCertificatePreviewError));
        OnPropertyChanged(nameof(ShowCertificatePreviewEmpty));
        OnPropertyChanged(nameof(CertificatePreviewStatus));
    }

    private void NotifyCertificateOutput()
    {
        OnPropertyChanged(nameof(IsCertificateOutputStale));
        OnPropertyChanged(nameof(CertificateOutputFeedback));
    }

    partial void OnIsCertificatePreviewBusyChanged(bool value) => NotifyCertificatePreview();
    partial void OnCertificatePreviewErrorChanged(string? value) => NotifyCertificatePreview();

    public bool TryAssignCertificateTemplate(string path) =>
        IsCertificateBatch && Certificate is not null && Certificate.AssignTemplate(path);

    public bool TryAssignCertificateRoster(string path) =>
        IsCertificateBatch && Certificate is not null && Certificate.AssignRoster(path);

    public bool AssignCertificatePaths(IReadOnlyList<string> paths, out string? error)
    {
        error = IsCertificateBatch ? null : "当前工具不接收奖状文件。";
        return IsCertificateBatch && Certificate is not null && Certificate.AssignPaths(paths, out error);
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (Certificate is { } draft) draft.IsBusy = value;
        OnPropertyChanged(nameof(CanRun));
    }

    partial void OnSelectedFormatChanged(string value)
    {
        OnPropertyChanged(nameof(ShowQuality));
    }

    partial void OnSelectedExamPaperLayoutModeChanged(string value) => OnPropertyChanged(nameof(PlainNote));

    partial void OnSelectedExamPaperDpiChanged(string value)
    {
        OnPropertyChanged(nameof(PlainNote));
        OnPropertyChanged(nameof(ExamPaperDpiHint));
    }

    partial void OnExamPaperPreviewImageChanged(Bitmap? oldValue, Bitmap? newValue)
    {
        oldValue?.Dispose();
        OnPropertyChanged(nameof(HasExamPaperPreview));
        OnPropertyChanged(nameof(ShowExamPaperPreviewEmpty));
    }

    partial void OnIsExamPaperPreviewBusyChanged(bool value) => OnPropertyChanged(nameof(ShowExamPaperPreviewEmpty));

    partial void OnKeepLayoutChanged(bool value)
    {
        // DPI 只在「保留版面」模式下起作用；PDF 转 Word 的披露文案也随之切换。
        OnPropertyChanged(nameof(ShowDpi));
        OnPropertyChanged(nameof(PdfToWordNote));
    }

    partial void OnLastOutputPathChanged(string? value)
    {
        if (IsCertificateBatch)
            _certificateOutputSignature = value is null ? null : _certificateRequestSignature ?? Certificate!.Signature;
        OnPropertyChanged(nameof(HasOutput));
        NotifyCertificateOutput();
    }

    partial void OnResultIsErrorChanged(bool value)
    {
        OnPropertyChanged(nameof(ResultBrush));
    }

    partial void OnIsDescriptionExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(DescriptionToggleLabel));
        OnPropertyChanged(nameof(DescriptionAccessibleName));
    }

    partial void OnWidthValueChanged(decimal? value)
    {
        if (value is > 0 && PercentValue is not null) PercentValue = null;
    }

    partial void OnHeightValueChanged(decimal? value)
    {
        if (value is > 0 && PercentValue is not null) PercentValue = null;
    }

    partial void OnPercentValueChanged(decimal? value)
    {
        if (value is > 0)
        {
            WidthValue = null;
            HeightValue = null;
        }
    }

    private static int? ToInt(decimal? value) => value is > 0 ? (int)Math.Round(value.Value) : null;

    private static string ResolveIoBadge(ToolKind kind) => kind switch
    {
        ToolKind.ImageConvert => "PNG ↔ JPG / WebP",
        ToolKind.ImageResize => "像素 / 百分比",
        ToolKind.ImageCompress => "画质 40–100",
        ToolKind.ImageWatermark => "五档落点",
        ToolKind.PdfToWord => "PDF → DOCX",
        ToolKind.WordToPdf => "DOCX → A4 PDF",
        ToolKind.ImagesToPdf => "多图 → PDF",
        ToolKind.PdfToImages => "PDF → 逐页 PNG",
        ToolKind.PdfMerge => "多份 PDF → 1",
        ToolKind.PdfSplit => "页码提取",
        ToolKind.RosterCompare => "两份名单核对",
        ToolKind.ExcelClassSplit => "XLSX → 按班分表",
        ToolKind.ExamPaperLayout => "2 合 1 / 小册子",
        ToolKind.CertificateBatch => "底图 + 名单 → PDF",
        _ => string.Empty,
    };

    private static string ResolveIconPath(ToolKind kind) => kind switch
    {
        ToolKind.ImageConvert => "M 2.2,2.8 H 10 V 10.6 H 2.2 Z M 8,7.4 H 15.8 V 15.2 H 8 Z M 12.5,3.4 H 15 V 5.9 M 15,3.4 L 12.4,6",
        ToolKind.ImageResize => "M 2.5,2.5 H 15.5 V 15.5 H 2.5 Z M 10.5,5.5 H 12.5 V 7.5 M 7.5,12.5 H 5.5 V 10.5 M 12.5,5.5 L 5.5,12.5",
        ToolKind.ImageCompress => "M 3,6.5 H 7 V 2.5 M 15,6.5 H 11 V 2.5 M 3,11.5 H 7 V 15.5 M 15,11.5 H 11 V 15.5",
        ToolKind.ImageWatermark => "M 2.5,3 H 15.5 V 15 H 2.5 Z M 5.5,11.5 L 12.5,6.5 M 6.2,7.2 H 8.4 M 9.8,11.4 H 12.4",
        ToolKind.PdfToWord => "M 3.2,2.5 H 9 L 12,5.5 V 15.5 H 3.2 Z M 10.5,11.5 H 15.5 M 13.5,9.5 L 15.5,11.5 L 13.5,13.5 M 5.5,7.5 H 9.5 M 5.5,10 H 8.5",
        ToolKind.WordToPdf => "M 4,2.5 H 10.5 L 14,6 V 15.5 H 4 Z M 10.5,2.5 V 6 H 14 M 6.5,9.2 H 11.5 M 6.5,12 H 10",
        ToolKind.ImagesToPdf => "M 2.5,4.5 H 12 V 15 H 2.5 Z M 6,4.5 V 2 H 15.5 V 12.5 H 12 M 4.2,12.2 L 6.5,9.9 L 8.2,11.5 L 9.7,10 L 11,11.4",
        ToolKind.PdfToImages => "M 2.5,2.5 H 8 V 8 H 2.5 Z M 10,2.5 H 15.5 V 8 H 10 Z M 2.5,10 H 8 V 15.5 H 2.5 Z M 10,10 H 15.5 V 15.5 H 10 Z",
        ToolKind.PdfMerge => "M 4,3 V 7.5 L 9,11 L 14,7.5 V 3 M 9,11 V 15.5 M 6.8,13.3 L 9,15.5 L 11.2,13.3",
        ToolKind.PdfSplit => "M 2.5,3 H 7.7 V 15 H 2.5 Z M 10.3,3 H 15.5 V 15 H 10.3 Z M 9,2 V 4.2 M 9,6.5 V 8.7 M 9,11 V 13.2 M 9,15 V 16.2",
        ToolKind.RosterCompare => "M 3,4.8 H 8 M 3,9 H 8 M 3,13.2 H 7 M 10.5,5 L 12,6.5 L 15,3.5 M 10.5,10.5 L 14.5,14.5 M 14.5,10.5 L 10.5,14.5",
        ToolKind.ExcelClassSplit => "M 2.5,2.5 H 15.5 V 7.5 H 2.5 Z M 9,7.5 V 10.5 M 4.5,10.5 H 13.5 M 4.5,10.5 V 12.5 M 9,10.5 V 12.5 M 13.5,10.5 V 12.5 M 2.5,12.5 H 6.5 V 15.5 H 2.5 Z M 7,12.5 H 11 V 15.5 H 7 Z M 11.5,12.5 H 15.5 V 15.5 H 11.5 Z",
        ToolKind.ExamPaperLayout => "M 2,3.5 H 16 V 14.5 H 2 Z M 9,3.5 V 14.5 M 4.2,6.8 H 6.8 M 4.2,9.2 H 6.8 M 11.2,6.8 H 13.8 M 11.2,9.2 H 13.8",
        ToolKind.CertificateBatch => "M 2.2,3 H 15.8 V 12.8 H 2.2 Z M 9.8,10.2 A 2,2 0 1 1 13.8,10.2 A 2,2 0 1 1 9.8,10.2 M 10.8,12.2 V 15.5 L 11.8,14.7 L 12.8,15.5 V 12.2 M 4.8,6.5 H 9.3 M 4.8,9 H 7.8",
        _ => "M 3,3 H 15 V 15 H 3 Z",
    };
}
