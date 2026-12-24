using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.App.Grading;
using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using TeachCraft.Shared;

namespace Homework.App;

public sealed record ScanOrderDuplexOption(ScanOrderDuplexMode Mode, string Label);
public sealed record ScanOrderPaperOption(ScanOrderPaperMode Mode, string Label);

/// <summary>
/// 「按扫描顺序打印留痕」弹窗视图模型：
/// 严格按原始扫描顺序（page.Index）预览、导出整份 PDF 或直连系统打印机打印；
/// 未匹配学生与未批改页面始终保留原页位，便于套打回原始纸质答卷。
/// </summary>
public sealed class ScanOrderPrintViewModel : ObservableObject, IDisposable
{
    private readonly HomeworkBatch _batch;
    private readonly GradingMarkStyle _markStyle;
    private readonly ISystemPrinterService _printerService;
    private ScanOrderAlignmentPlan _alignmentPlan;
    private readonly bool _renderPreviewBitmap;

    private IReadOnlyList<SystemPrinterInfo> _printers = [];
    private SystemPrinterInfo? _selectedPrinter;
    private ScanOrderContentMode _contentMode = ScanOrderContentMode.WithOriginalPage;
    private ScanOrderPageFilter _pageFilter = ScanOrderPageFilter.AllPages;
    private bool _padMissingEssayBacks = true;
    private ScanOrderDuplexOption _selectedDuplex;
    private ScanOrderPaperOption _selectedPaper;
    private decimal _copies = 1;
    private string _pageRangeText = string.Empty;
    private decimal _offsetXMm;
    private decimal _offsetYMm;
    private int _previewPosition;
    private Bitmap? _previewBitmap;
    private string _rangeError = string.Empty;
    private string _summaryLine = string.Empty;
    private string _statusText = string.Empty;
    private bool _isBusy;
    private int _progressPercent;

    public ScanOrderPrintViewModel(
        HomeworkBatch batch,
        GradingMarkStyle? markStyle = null,
        ISystemPrinterService? printerService = null,
        bool renderPreviewBitmap = true)
    {
        _batch = batch ?? throw new ArgumentNullException(nameof(batch));
        _markStyle = markStyle ?? GradingMarkStyle.Default;
        _printerService = printerService ?? SystemPrinterService.Default;
        _renderPreviewBitmap = renderPreviewBitmap;
        HasEssayEvaluationPages = _batch.Pages.Any(p => p.Kind == HomeworkPageKind.EssayEvaluation);
        EssayEvaluationPageCount = _batch.Pages.Count(p =>
            p.Kind == HomeworkPageKind.EssayEvaluation
            && p.EssayEvaluationMeta?.IsBlankPlaceholder != true);
        _alignmentPlan = ScanOrderPrintRenderer.BuildAlignedPlan(_batch, _pageFilter, _padMissingEssayBacks);

        DuplexOptions =
        [
            new(ScanOrderDuplexMode.Simplex, "单面打印"),
            new(ScanOrderDuplexMode.LongEdge, "双面（长边翻转）"),
            new(ScanOrderDuplexMode.ShortEdge, "双面（短边翻转）"),
        ];
        PaperOptions =
        [
            new(ScanOrderPaperMode.AutoMatchPage, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.AutoMatchPage)),
            new(ScanOrderPaperMode.A4, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.A4)),
            new(ScanOrderPaperMode.A3, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.A3)),
            new(ScanOrderPaperMode.A5, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.A5)),
            new(ScanOrderPaperMode.B4, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.B4)),
            new(ScanOrderPaperMode.B5, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.B5)),
            new(ScanOrderPaperMode.B5Iso, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.B5Iso)),
            new(ScanOrderPaperMode.K8, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.K8)),
            new(ScanOrderPaperMode.K8Small, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.K8Small)),
            new(ScanOrderPaperMode.K16, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.K16)),
            new(ScanOrderPaperMode.K16Small, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.K16Small)),
            new(ScanOrderPaperMode.Letter, ScanOrderPaperCatalog.Label(ScanOrderPaperMode.Letter)),
        ];
        _selectedDuplex = DuplexOptions[0];
        _selectedPaper = PaperOptions[0];

        var hasAnyGrading = _alignmentPlan.Slots.Any(s => s.Page?.Grading is { Count: > 0 });
        _statusText = _alignmentPlan.AutoPaddedBlankCount > 0
            ? $"已自动为 {_alignmentPlan.AutoPaddedBlankCount} 份暂无作文评价的原卷补齐空白背面占位，双面打印逐份对齐不出错。"
            : hasAnyGrading
                ? "所有页面均按原始扫描顺序排列，未匹配/未批改页保留原页位。"
                : "当前批次还没有批改结果，仍可按扫描顺序预览或导出原卷 PDF。";

        RefreshPrinters();
        RefreshSummary();
        RebuildPreview();
    }

    public HomeworkBatch Batch => _batch;
    public GradingMarkStyle MarkStyle => _markStyle;
    public IReadOnlyList<ScanOrderDuplexOption> DuplexOptions { get; }
    public IReadOnlyList<ScanOrderPaperOption> PaperOptions { get; }
    public int TotalPages => _alignmentPlan.Slots.Count;
    public bool HasEssayEvaluationPages { get; }
    public int EssayEvaluationPageCount { get; }
    public string AnnotationStyleSummary => _markStyle.Summary();
    public ScanOrderAlignmentPlan AlignmentPlan => _alignmentPlan;

    public bool PadMissingEssayBacks
    {
        get => _padMissingEssayBacks;
        set
        {
            if (!SetProperty(ref _padMissingEssayBacks, value)) return;
            RebuildPlan();
        }
    }

    public ScanOrderPageFilter PageFilter
    {
        get => _pageFilter;
        set
        {
            if (!SetProperty(ref _pageFilter, value)) return;
            RebuildPlan();
        }
    }

    private void RebuildPlan()
    {
        _alignmentPlan = ScanOrderPrintRenderer.BuildAlignedPlan(_batch, _pageFilter, _padMissingEssayBacks);
        _previewPosition = 0;
        OnPropertyChanged(nameof(IsFilterAllPages));
        OnPropertyChanged(nameof(IsFilterOriginalOnly));
        OnPropertyChanged(nameof(IsFilterEssayOnly));
        OnPropertyChanged(nameof(PageFilterDescription));
        OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(CanPrint));
        OnPropertyChanged(nameof(CanExportPdf));
        OnPropertyChanged(nameof(AlignmentPlan));
        OnPropertyChanged(nameof(ShowOverlayParityWarning));
        OnPropertyChanged(nameof(OverlayParityWarningText));
        OnPropertyChanged(nameof(ShowAutoAlignedInfo));
        OnPropertyChanged(nameof(AutoAlignedInfoText));
        OnPropertyChanged(nameof(HasSevereAlignmentRisk));
        RefreshSummary();
        NotifyPreviewNav();
        RebuildPreview();
    }

    public bool IsFilterAllPages => _pageFilter == ScanOrderPageFilter.AllPages;
    public bool IsFilterOriginalOnly => _pageFilter == ScanOrderPageFilter.OriginalPagesOnly;
    public bool IsFilterEssayOnly => _pageFilter == ScanOrderPageFilter.EssayEvaluationOnly;

    public string PageFilterDescription => _pageFilter switch
    {
        ScanOrderPageFilter.OriginalPagesOnly => "仅输出原始作业/试卷页（不含已插入的作文评价页），适合偶数页原卷先独立套打。",
        ScanOrderPageFilter.EssayEvaluationOnly => $"仅输出已插入的 {EssayEvaluationPageCount} 张有内容作文评价页（跳过留白占位），适合装入空白纸一次性批量打印。",
        _ => "按批次顺序输出全部页（原卷 + 紧随每生之后的作文评价或空白背面占位），适合双面打印/套打逐份对齐。",
    };

    public bool ShowAutoAlignedInfo =>
        HasEssayEvaluationPages
        && IsFilterAllPages
        && _padMissingEssayBacks
        && _alignmentPlan.AutoPaddedBlankCount > 0;

    public string AutoAlignedInfoText =>
        !ShowAutoAlignedInfo
            ? string.Empty
            : $"已自动补齐对齐：检测到 {_alignmentPlan.AutoPaddedBlankCount} 份原卷缺少作文评价（空白/未批改/未匹配或翻页奇数），已在对应背面补纯白占位页，双面打印逐份对齐不出错。";

    public bool HasSevereAlignmentRisk =>
        HasEssayEvaluationPages
        && IsFilterAllPages
        && ((!_padMissingEssayBacks && _alignmentPlan.MissingEvaluationPackets > 0)
            || _alignmentPlan.OverflowPacketCount > 0
            || _alignmentPlan.EvenOriginalPacketCount > 0
            || _alignmentPlan.HasStrayEvaluationPage
            || _alignmentPlan.UnmatchedInMultiPageCount > 0);

    public bool ShowOverlayParityWarning => HasSevereAlignmentRisk;

    public string OverlayParityWarningText
    {
        get
        {
            if (!ShowOverlayParityWarning) return string.Empty;
            var parts = new List<string>();
            if (!_padMissingEssayBacks && _alignmentPlan.MissingEvaluationPackets > 0)
                parts.Add($"有 {_alignmentPlan.MissingEvaluationPackets} 份原卷没有对应作文评价且未开启空白背面占位，直接双面打印会导致后续所有学生正反面全部错位");
            if (_alignmentPlan.EvenOriginalPacketCount > 0)
                parts.Add($"有 {_alignmentPlan.EvenOriginalPacketCount} 位学生原卷为偶数页（末页背面可能已有试题）");
            if (_alignmentPlan.OverflowPacketCount > 0)
                parts.Add($"有 {_alignmentPlan.OverflowPacketCount} 位学生的作文评价超过 1 页（套打回原纸时物理纸张只有 1 面背面）");
            if (_alignmentPlan.HasStrayEvaluationPage)
                parts.Add("存在未紧跟原卷的作文评价页，请先检查页序");
            if (_alignmentPlan.UnmatchedInMultiPageCount > 0)
                parts.Add($"有 {_alignmentPlan.UnmatchedInMultiPageCount} 页未匹配页属于多页批次，无法自动推断其页数奇偶性");

            var advice = !_padMissingEssayBacks && _alignmentPlan.MissingEvaluationPackets > 0
                ? "请勾选上方「自动补空白背面占位」，或分两次选「仅原卷」与「仅作文评价」打印。"
                : "建议分两次打印：先选「仅原卷」套打，再选「仅作文评价」用空白纸打印。";
            return $"对齐提醒：{string.Join("；", parts)}。{advice}";
        }
    }

    public IReadOnlyList<SystemPrinterInfo> Printers
    {
        get => _printers;
        private set
        {
            if (SetProperty(ref _printers, value))
            {
                OnPropertyChanged(nameof(HasPrinters));
                OnPropertyChanged(nameof(CanPrint));
                OnPropertyChanged(nameof(PrinterHintText));
            }
        }
    }

    public bool HasPrinters => _printers.Count > 0;

    public string PrinterHintText => HasPrinters
        ? "如打印机提示不支持双面，将按驱动默认设置回退。"
        : "未检测到可用打印机，仍可点击「导出整份 PDF…」保存后打开打印。";

    public SystemPrinterInfo? SelectedPrinter
    {
        get => _selectedPrinter;
        set
        {
            if (SetProperty(ref _selectedPrinter, value))
                OnPropertyChanged(nameof(CanPrint));
        }
    }

    public ScanOrderContentMode ContentMode
    {
        get => _contentMode;
        set
        {
            if (SetProperty(ref _contentMode, value))
            {
                OnPropertyChanged(nameof(IsWithOriginalPage));
                OnPropertyChanged(nameof(IsMarksOnlyOverlay));
                OnPropertyChanged(nameof(ContentModeDescription));
                OnPropertyChanged(nameof(PreviewMetaText));
                OnPropertyChanged(nameof(ShowOverlayParityWarning));
                OnPropertyChanged(nameof(OverlayParityWarningText));
                RebuildPreview();
            }
        }
    }

    public bool IsWithOriginalPage => _contentMode == ScanOrderContentMode.WithOriginalPage;
    public bool IsMarksOnlyOverlay => _contentMode == ScanOrderContentMode.MarksOnlyOverlay;

    public string ContentModeDescription => IsMarksOnlyOverlay
        ? "白底只打批改红笔痕；未批改页自动留白占位，放回原叠纸质答卷即可 1:1 套打且绝不错位。"
        : "保留原始扫描页画面并叠印批改留痕，直接打印出一叠全新批改后的纸质作业。";

    public ScanOrderDuplexOption SelectedDuplex
    {
        get => _selectedDuplex;
        set => SetProperty(ref _selectedDuplex, value);
    }

    public ScanOrderPaperOption SelectedPaper
    {
        get => _selectedPaper;
        set => SetProperty(ref _selectedPaper, value);
    }

    public decimal Copies
    {
        get => _copies;
        set => SetProperty(ref _copies, Math.Clamp(Math.Round(value), 1m, 99m));
    }

    public string PageRangeText
    {
        get => _pageRangeText;
        set
        {
            if (SetProperty(ref _pageRangeText, value))
                RefreshSummary();
        }
    }

    public decimal OffsetXMm
    {
        get => _offsetXMm;
        set => SetProperty(ref _offsetXMm, Math.Clamp(Math.Round(value, 1), -15m, 15m));
    }

    public decimal OffsetYMm
    {
        get => _offsetYMm;
        set => SetProperty(ref _offsetYMm, Math.Clamp(Math.Round(value, 1), -15m, 15m));
    }

    public string RangeError
    {
        get => _rangeError;
        private set
        {
            if (SetProperty(ref _rangeError, value))
            {
                OnPropertyChanged(nameof(HasRangeError));
                OnPropertyChanged(nameof(CanPrint));
                OnPropertyChanged(nameof(CanExportPdf));
            }
        }
    }

    public bool HasRangeError => !string.IsNullOrEmpty(_rangeError);

    public string SummaryLine
    {
        get => _summaryLine;
        private set => SetProperty(ref _summaryLine, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanPrint));
                OnPropertyChanged(nameof(CanExportPdf));
                OnPropertyChanged(nameof(CanClose));
            }
        }
    }

    public int ProgressPercent
    {
        get => _progressPercent;
        set => SetProperty(ref _progressPercent, Math.Clamp(value, 0, 100));
    }

    public bool CanPrint => !IsBusy && _alignmentPlan.Slots.Count > 0 && !HasRangeError && SelectedPrinter is not null;
    public bool CanExportPdf => !IsBusy && _alignmentPlan.Slots.Count > 0 && !HasRangeError;
    public bool CanClose => !IsBusy;

    public Bitmap? PreviewBitmap
    {
        get => _previewBitmap;
        private set
        {
            var old = _previewBitmap;
            if (!SetProperty(ref _previewBitmap, value)) return;
            old?.Dispose();
        }
    }

    public int PreviewPosition => _previewPosition;
    public bool CanPrevPreview => _previewPosition > 0;
    public bool CanNextPreview => _previewPosition < _alignmentPlan.Slots.Count - 1;

    public string PreviewTitle => _alignmentPlan.Slots.Count == 0
        ? "暂无页面"
        : $"扫描顺序第 {_previewPosition + 1} / {_alignmentPlan.Slots.Count} 页";

    public string PreviewMetaText
    {
        get
        {
            if (_alignmentPlan.Slots.Count == 0) return string.Empty;
            var slot = _alignmentPlan.Slots[_previewPosition];
            var student = slot.StudentId is { } sid ? _batch.Students.FirstOrDefault(s => s.Id == sid) : null;
            var who = student is null ? "未匹配学生（保留原页位）" : $"{student.Number} {student.Name}".Trim();
            if (slot.IsAutoBlankBackPlaceholder || slot.Page is null)
            {
                return $"{who}  ·  空白背面占位（自动补齐，防止双面打印错位）";
            }
            var page = slot.Page;
            if (page.Kind == HomeworkPageKind.EssayEvaluation)
            {
                var meta = page.EssayEvaluationMeta;
                if (meta?.IsBlankPlaceholder == true)
                    return $"{who}  ·  背面留白占位（对齐双面打印）";
                var modeLabel = meta?.PrintMode == EssayPrintMode.BlankPaper ? "空白纸评价" : "原卷背面评价";
                var pagePart = meta is { SheetPageCount: > 1 }
                    ? $"（第 {meta.SheetPageIndex}/{meta.SheetPageCount} 页）"
                    : string.Empty;
                return $"{who}  ·  作文评价页{pagePart}  ·  {modeLabel}";
            }
            var side = GradingTemplate.IsBackSidePage(_batch.Pages, page, _batch.ExpectedPagesPerStudent)
                ? "背面（隐藏统一角标）"
                : "正面";
            var graded = page.Grading is { Count: > 0 }
                ? $"已批改（{page.Grading.Count} 题）"
                : (IsMarksOnlyOverlay ? "未批改（套打留白占位）" : "未批改（保留原卷）");
            return $"{who}  ·  {side}  ·  {graded}";
        }
    }

    public void RefreshPrinters()
    {
        var previousName = _selectedPrinter?.Name;
        var list = _printerService.ListPrinters();
        Printers = list;
        SelectedPrinter = list.FirstOrDefault(p =>
                                  !string.IsNullOrEmpty(previousName) &&
                                  string.Equals(p.Name, previousName, StringComparison.OrdinalIgnoreCase))
                              ?? list.FirstOrDefault(p => p.IsDefault)
                              ?? list.FirstOrDefault();
    }

    public void PrevPreview()
    {
        if (!CanPrevPreview) return;
        _previewPosition--;
        NotifyPreviewNav();
        RebuildPreview();
    }

    public void NextPreview()
    {
        if (!CanNextPreview) return;
        _previewPosition++;
        NotifyPreviewNav();
        RebuildPreview();
    }

    public void ResetOffsets()
    {
        OffsetXMm = 0m;
        OffsetYMm = 0m;
    }

    public IReadOnlyList<int> ResolveSelectedPages() =>
        ScanOrderPageRangeParser.Parse(PageRangeText, _alignmentPlan.Slots.Count);

    public ScanOrderPrintOptions BuildPrintOptions() => new(
        PrinterName: SelectedPrinter?.Name,
        ContentMode: ContentMode,
        Duplex: SelectedDuplex.Mode,
        PaperMode: SelectedPaper.Mode,
        Copies: (int)Copies,
        PageRangeText: PageRangeText,
        OffsetXMm: (double)OffsetXMm,
        OffsetYMm: (double)OffsetYMm,
        PageFilter: PageFilter,
        PadMissingEssayBacks: PadMissingEssayBacks);

    public int RunPrint(IProgress<int>? progress, CancellationToken ct) =>
        _printerService.PrintBatch(_batch, _markStyle, BuildPrintOptions(), progress, ct);

    public void ExportPdf(string targetPath, IProgress<int>? progress, CancellationToken ct)
    {
        var pages = ResolveSelectedPages();
        ScanOrderPrintRenderer.WriteScanOrderPdf(
            _batch, targetPath, _markStyle, ContentMode, SelectedPaper.Mode,
            pages, (double)OffsetXMm, (double)OffsetYMm, progress, ct, PageFilter, PadMissingEssayBacks);
    }

    public void Dispose()
    {
        var old = _previewBitmap;
        _previewBitmap = null;
        old?.Dispose();
    }

    private void RefreshSummary()
    {
        try
        {
            var pages = ScanOrderPageRangeParser.Parse(PageRangeText, _alignmentPlan.Slots.Count);
            RangeError = string.Empty;
            var s = ScanOrderPrintRenderer.SummarizePlan(_alignmentPlan, pages);
            var blankPart = s.AutoBlankBackPages > 0 ? $" · 自动补留白 {s.AutoBlankBackPages}" : string.Empty;
            var skippedPart = s.SkippedPlaceholderPages > 0 ? $"（跳过留白 {s.SkippedPlaceholderPages}）" : string.Empty;
            SummaryLine = s.EssayEvaluationPages > 0 || s.AutoBlankBackPages > 0
                ? $"本次输出 {s.SelectedPages} / {s.TotalPages} 页{skippedPart} · 已批改原卷 {s.GradedPages} · 作文评价 {s.EssayEvaluationPages}{blankPart} · 未批改 {s.UngradedPages}"
                : $"本次输出 {s.SelectedPages} / {s.TotalPages} 页{skippedPart} · 已匹配 {s.MatchedPages} · 未匹配 {s.UnmatchedPages} · 已批改 {s.GradedPages} · 未批改 {s.UngradedPages}";
        }
        catch (HomeworkException ex)
        {
            RangeError = ex.Message;
            SummaryLine = $"共 {_alignmentPlan.Slots.Count} 页（请修正页码范围）";
        }
    }

    private void NotifyPreviewNav()
    {
        OnPropertyChanged(nameof(PreviewPosition));
        OnPropertyChanged(nameof(CanPrevPreview));
        OnPropertyChanged(nameof(CanNextPreview));
        OnPropertyChanged(nameof(PreviewTitle));
        OnPropertyChanged(nameof(PreviewMetaText));
    }

    private void RebuildPreview()
    {
        if (!_renderPreviewBitmap || _alignmentPlan.Slots.Count == 0)
        {
            PreviewBitmap = null;
            return;
        }

        try
        {
            var slot = _alignmentPlan.Slots[_previewPosition];
            using var sk = ScanOrderPrintRenderer.RenderSlotToOpaqueBitmap(
                _batch, slot, _markStyle, ContentMode, ScanOrderPrintRenderer.DefaultPreviewMaxEdge, GradingOptions.PdfDpi);
            PreviewBitmap = GradingPreviewBitmap.ToBitmap(sk);
        }
        catch (Exception ex)
        {
            PreviewBitmap = null;
            StatusText = ErrorText.Describe(ex, "生成打印预览");
        }
    }
}
