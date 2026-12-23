using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Reporting;
using SkiaSharp;
using TeachCraft.Shared;

namespace Homework.App.Reporting;

public sealed record ReportOptionItem<T>(T Value, string Label);

/// <summary>作业级多批次汇总时的单批次勾选项。</summary>
public sealed partial class ReportBatchCheckItem : ObservableObject
{
    private readonly Action _onChanged;

    public ReportBatchCheckItem(HomeworkBatch batch, bool isIncluded, Action onChanged)
    {
        Batch = batch;
        _isIncluded = isIncluded;
        _onChanged = onChanged;
    }

    public HomeworkBatch Batch { get; }
    public Guid BatchId => Batch.Id;
    public string Name => Batch.Name;
    public string StateBadge => Batch.State == HomeworkBatchState.Committed ? "已提交" : "编辑中";
    public int GradedPageCount => Batch.Pages.Count(p => p.Kind != HomeworkPageKind.EssayEvaluation && p.Grading is { Count: > 0 });

    private bool _isIncluded;
    public bool IsIncluded
    {
        get => _isIncluded;
        set
        {
            if (SetProperty(ref _isIncluded, value))
                _onChanged();
        }
    }
}

/// <summary>普通试卷讲义「要讲的题目」手动勾选项。</summary>
public sealed class ReportQuestionCheckItem : ObservableObject
{
    private readonly Action _onChanged;
    private bool _isSelected;
    private bool _suppressCallback;

    public ReportQuestionCheckItem(ReportQuestionDetail detail, bool isSelected, Action onChanged)
    {
        Detail = detail;
        _isSelected = isSelected;
        _onChanged = onChanged;
    }

    public ReportQuestionDetail Detail { get; private set; }
    public string QuestionId => Detail.QuestionId;
    public string Label => Detail.DisplayLabel;
    public string RateBadge => $"正确率 {HomeworkReportText.FormatPercent(Detail.CorrectRate)} · 错 {Detail.WrongTotalCount}/{Detail.GradedCount}";
    public bool IsMajorityWrong => Detail.IsMajorityWrong;
    public string AdviceName => Detail.AdviceGroupName;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetProperty(ref _isSelected, value)) return;
            if (!_suppressCallback) _onChanged();
        }
    }

    public void SyncState(ReportQuestionDetail detail, bool selected)
    {
        Detail = detail;
        _suppressCallback = true;
        try
        {
            IsSelected = selected;
        }
        finally
        {
            _suppressCallback = false;
        }
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(RateBadge));
        OnPropertyChanged(nameof(IsMajorityWrong));
        OnPropertyChanged(nameof(AdviceName));
    }
}

/// <summary>
/// 「作业 / 批次报告」预览与打印窗口视图模型：
/// 统一持有讲义（普通试卷 / 作文）与独立小分表双页签状态、筛选选项、后台预览缓存与打印/导出命令。
/// </summary>
public sealed class BatchReportViewModel : ObservableObject, IDisposable
{
    private const string AllClassesLabel = "全部班级";

    private readonly IReadOnlyList<HomeworkBatch> _allBatches;
    private readonly GradingTemplate? _template;
    private readonly IReadOnlyList<string> _referencePaperPaths;
    private readonly ISystemPrinterService _printerService;
    private readonly bool _renderPreviewBitmap;
    private readonly DispatcherTimer? _previewDebounceTimer;
    private bool _disposed;
    private bool _suppressRefresh;
    private int _renderVersion;

    private HomeworkReportTab _activeTab;
    private HomeworkReportHandoutKind _selectedHandoutKind;
    private string _selectedClassFilter = AllClassesLabel;
    private ReportOptionItem<ReportQuestionFilterPreset> _selectedFilterPreset;
    private ReportOptionItem<ReportWrongListMajorityMode> _selectedMajorityMode;
    private ReportOptionItem<ReportPassRateMode> _selectedPassRateMode;
    private bool _useScoreRateForPaper;
    private bool _includeQuestionCrop;
    private ReportOptionItem<EssayTierPreset> _selectedEssayTierPreset;
    private decimal _essayHighlightMaxCount = 8;
    private bool _essayShortenStudentNumber = true;
    private ReportOptionItem<ScoreSheetCellMode> _selectedCellMode;
    private ReportOptionItem<ReportOrientation> _selectedOrientation;
    private HashSet<string>? _customQuestionIds;

    private IReadOnlyList<SystemPrinterInfo> _printers = [];
    private SystemPrinterInfo? _selectedPrinter;
    private ScanOrderDuplexOption _selectedDuplex;
    private decimal _copies = 1;
    private string _pageRangeText = string.Empty;
    private string _rangeError = string.Empty;

    private HomeworkReportData _reportData = null!;
    private IReadOnlyList<SKBitmap> _cachedHandoutBitmaps = [];
    private IReadOnlyList<SKBitmap> _cachedScoreSheetBitmaps = [];
    private int _previewPageIndex;
    private Bitmap? _previewBitmap;
    private bool _isRenderingPreview;
    private bool _isBusy;
    private int _progressPercent;
    private string _statusText = string.Empty;

    public BatchReportViewModel(
        HomeworkBatch batch,
        GradingTemplate? template = null,
        IReadOnlyList<string>? referencePaperPaths = null,
        ISystemPrinterService? printerService = null,
        bool renderPreviewBitmap = true,
        HomeworkReportTab initialTab = HomeworkReportTab.Handout,
        HomeworkReportHandoutKind? initialHandoutKind = null)
        : this(
            [batch ?? throw new ArgumentNullException(nameof(batch))],
            template,
            referencePaperPaths,
            printerService,
            renderPreviewBitmap,
            initialTab,
            initialHandoutKind,
            isAssignmentScope: false)
    {
    }

    public BatchReportViewModel(
        GradingTemplate template,
        IReadOnlyList<HomeworkBatch> batches,
        IReadOnlyList<string>? referencePaperPaths = null,
        ISystemPrinterService? printerService = null,
        bool renderPreviewBitmap = true,
        HomeworkReportTab initialTab = HomeworkReportTab.Handout,
        HomeworkReportHandoutKind? initialHandoutKind = null)
        : this(
            batches ?? throw new ArgumentNullException(nameof(batches)),
            template ?? throw new ArgumentNullException(nameof(template)),
            referencePaperPaths,
            printerService,
            renderPreviewBitmap,
            initialTab,
            initialHandoutKind,
            isAssignmentScope: true)
    {
    }

    private BatchReportViewModel(
        IReadOnlyList<HomeworkBatch> batches,
        GradingTemplate? template,
        IReadOnlyList<string>? referencePaperPaths,
        ISystemPrinterService? printerService,
        bool renderPreviewBitmap,
        HomeworkReportTab initialTab,
        HomeworkReportHandoutKind? initialHandoutKind,
        bool isAssignmentScope)
    {
        _allBatches = batches.ToList();
        _template = template;
        _referencePaperPaths = referencePaperPaths?.ToArray() ?? [];
        _printerService = printerService ?? SystemPrinterService.Default;
        _renderPreviewBitmap = renderPreviewBitmap;
        _activeTab = initialTab;
        IsAssignmentScope = isAssignmentScope;

        FilterPresetOptions =
        [
            new(ReportQuestionFilterPreset.MajorityWrong, "错的人占多数（>50%）"),
            new(ReportQuestionFilterPreset.Below60, "正确率 < 60%"),
            new(ReportQuestionFilterPreset.Below85, "正确率 < 85%"),
            new(ReportQuestionFilterPreset.All, "全部题目"),
        ];
        MajorityModeOptions =
        [
            new(ReportWrongListMajorityMode.AlwaysListWrong, "始终列出全部做错学生"),
            new(ReportWrongListMajorityMode.ShowCorrectWhenMajorityWrong, "过半错时仅列答对学生"),
        ];
        PassRateModeOptions =
        [
            new(ReportPassRateMode.Tier60To80, "合格档占比（60%~80%）"),
            new(ReportPassRateMode.Cumulative60Plus, "累计及格率（≥60%）"),
        ];
        EssayTierOptions =
        [
            new(EssayTierPreset.StandardABCD, "标准四档（A / B / C / D）"),
            new(EssayTierPreset.DetailedAPlusToD, "细分六档（A+~D）"),
        ];
        CellModeOptions =
        [
            new(ScoreSheetCellMode.Symbol, "对错符号（√ / ×）"),
            new(ScoreSheetCellMode.Score, "实得分"),
            new(ScoreSheetCellMode.SymbolAndScore, "符号 + 得分"),
        ];
        OrientationOptions =
        [
            new(ReportOrientation.Landscape, "A4 横向（推荐）"),
            new(ReportOrientation.Portrait, "A4 纵向"),
        ];
        DuplexOptions =
        [
            new(ScanOrderDuplexMode.Simplex, "单面打印"),
            new(ScanOrderDuplexMode.LongEdge, "双面（长边翻转）"),
            new(ScanOrderDuplexMode.ShortEdge, "双面（短边翻转）"),
        ];

        _selectedFilterPreset = FilterPresetOptions[0];
        _selectedMajorityMode = MajorityModeOptions[0];
        _selectedPassRateMode = PassRateModeOptions[0];
        _selectedEssayTierPreset = EssayTierOptions[0];
        _selectedCellMode = CellModeOptions[0];
        _selectedOrientation = OrientationOptions[0];
        _selectedDuplex = DuplexOptions[0];

        // 作业级多批次汇总默认勾选已提交批次（若没有已提交批次则全选）。
        var hasCommitted = _allBatches.Any(b => b.State == HomeworkBatchState.Committed);
        foreach (var b in _allBatches)
        {
            var included = !isAssignmentScope || !hasCommitted || b.State == HomeworkBatchState.Committed;
            BatchItems.Add(new ReportBatchCheckItem(b, included, OnBatchSelectionChanged));
        }

        if (Application.Current is not null && renderPreviewBitmap)
        {
            _previewDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
            _previewDebounceTimer.Tick += (_, _) =>
            {
                _previewDebounceTimer.Stop();
                _ = RenderActiveTabAsync();
            };
        }

        RefreshPrinters();

        _suppressRefresh = true;
        try
        {
            RebuildReportData();
            _selectedHandoutKind = initialHandoutKind ?? _reportData.DefaultHandoutKind;
            if (_selectedHandoutKind == HomeworkReportHandoutKind.Essay && !_reportData.HasEssayData)
                _selectedHandoutKind = HomeworkReportHandoutKind.Paper;
            RebuildReportData();
            SyncQuestionCheckItems();
            SyncClassFilterOptions();
        }
        finally
        {
            _suppressRefresh = false;
        }

        _statusText = _reportData.SourceBatchNames.Count > 1
            ? $"已汇总 {_reportData.SourceBatchNames.Count} 个批次，预览与导出完全同源。"
            : "预览与导出 PDF / Excel / 打印完全同源，全部在本机完成。";

        if (_renderPreviewBitmap)
            RebuildCurrentTabBitmapsSync();
    }

    public bool IsAssignmentScope { get; }
    public bool ShowBatchSelector => BatchItems.Count > 1;
    public ObservableCollection<ReportBatchCheckItem> BatchItems { get; } = [];
    public ObservableCollection<string> ClassFilterOptions { get; } = [];
    public ObservableCollection<ReportQuestionCheckItem> QuestionCheckItems { get; } = [];

    public IReadOnlyList<ReportOptionItem<ReportQuestionFilterPreset>> FilterPresetOptions { get; }
    public IReadOnlyList<ReportOptionItem<ReportWrongListMajorityMode>> MajorityModeOptions { get; }
    public IReadOnlyList<ReportOptionItem<ReportPassRateMode>> PassRateModeOptions { get; }
    public IReadOnlyList<ReportOptionItem<EssayTierPreset>> EssayTierOptions { get; }
    public IReadOnlyList<ReportOptionItem<ScoreSheetCellMode>> CellModeOptions { get; }
    public IReadOnlyList<ReportOptionItem<ReportOrientation>> OrientationOptions { get; }
    public IReadOnlyList<ScanOrderDuplexOption> DuplexOptions { get; }

    public HomeworkReportData ReportData => _reportData;
    public string WindowTitle => $"{_reportData.Title} · 报告预览";
    public string HeaderSummary => $"{_reportData.ClassLabel}  ·  实交 {_reportData.PaperHandout.SubmittedCount}/{_reportData.PaperHandout.TotalStudents} 人";
    public bool HasBothHandoutKinds => _reportData.HasEssayData && _reportData.HasPaperData;
    public bool CanIncludeQuestionCrop => _reportData.CanIncludeQuestionCrop && _referencePaperPaths.Count > 0;
    public string QuestionCropHint => CanIncludeQuestionCrop
        ? "仅裁取布置作业保存的空白原卷题图，绝不混入学生手写笔迹。"
        : "当前未保存空白原卷页图（或处于答题卡模式），默认按文字排版。";

    public HomeworkReportTab ActiveTab
    {
        get => _activeTab;
        set
        {
            if (!SetProperty(ref _activeTab, value)) return;
            _previewPageIndex = 0;
            RaiseTabVisibility();
            ValidatePageRange();
            UpdateDisplayedPreviewBitmap();
            if (_renderPreviewBitmap && CurrentTabBitmaps.Count == 0)
                RebuildCurrentTabBitmapsSync();
        }
    }

    public bool IsHandoutTab => _activeTab == HomeworkReportTab.Handout;
    public bool IsScoreSheetTab => _activeTab == HomeworkReportTab.ScoreSheet;
    public bool IsPaperHandoutSelected => _selectedHandoutKind == HomeworkReportHandoutKind.Paper;
    public bool IsEssayHandoutSelected => _selectedHandoutKind == HomeworkReportHandoutKind.Essay;
    public bool ShowPaperOptions => IsHandoutTab && IsPaperHandoutSelected;
    public bool ShowEssayOptions => IsHandoutTab && IsEssayHandoutSelected;
    public bool ShowScoreSheetOptions => IsScoreSheetTab;
    public bool ShowExportExcelButton => IsScoreSheetTab;

    public HomeworkReportHandoutKind SelectedHandoutKind
    {
        get => _selectedHandoutKind;
        set
        {
            if (value == HomeworkReportHandoutKind.Essay && !_reportData.HasEssayData) return;
            if (!SetProperty(ref _selectedHandoutKind, value)) return;
            _previewPageIndex = 0;
            RaiseTabVisibility();
            OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: false);
        }
    }

    public string SelectedClassFilter
    {
        get => _selectedClassFilter;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? AllClassesLabel : value;
            if (!SetProperty(ref _selectedClassFilter, next)) return;
            _previewPageIndex = 0;
            OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: true, syncQuestions: true);
        }
    }

    public ReportOptionItem<ReportQuestionFilterPreset> SelectedFilterPreset
    {
        get => _selectedFilterPreset;
        set
        {
            if (value is null || !SetProperty(ref _selectedFilterPreset, value)) return;
            _customQuestionIds = null;
            OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: false, syncQuestions: true);
        }
    }

    public ReportOptionItem<ReportWrongListMajorityMode> SelectedMajorityMode
    {
        get => _selectedMajorityMode;
        set
        {
            if (value is null || !SetProperty(ref _selectedMajorityMode, value)) return;
            OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: false);
        }
    }

    public ReportOptionItem<ReportPassRateMode> SelectedPassRateMode
    {
        get => _selectedPassRateMode;
        set
        {
            if (value is null || !SetProperty(ref _selectedPassRateMode, value)) return;
            OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: false);
        }
    }

    public bool UseScoreRateForPaper
    {
        get => _useScoreRateForPaper;
        set
        {
            if (!SetProperty(ref _useScoreRateForPaper, value)) return;
            OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: true, syncQuestions: true);
        }
    }

    public bool IncludeQuestionCrop
    {
        get => _includeQuestionCrop;
        set
        {
            if (!SetProperty(ref _includeQuestionCrop, value)) return;
            OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: false);
        }
    }

    public ReportOptionItem<EssayTierPreset> SelectedEssayTierPreset
    {
        get => _selectedEssayTierPreset;
        set
        {
            if (value is null || !SetProperty(ref _selectedEssayTierPreset, value)) return;
            OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: false);
        }
    }

    public decimal EssayHighlightMaxCount
    {
        get => _essayHighlightMaxCount;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 30);
            if (!SetProperty(ref _essayHighlightMaxCount, clamped)) return;
            OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: false);
        }
    }

    public bool EssayShortenStudentNumber
    {
        get => _essayShortenStudentNumber;
        set
        {
            if (!SetProperty(ref _essayShortenStudentNumber, value)) return;
            OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: false);
        }
    }

    public ReportOptionItem<ScoreSheetCellMode> SelectedCellMode
    {
        get => _selectedCellMode;
        set
        {
            if (value is null || !SetProperty(ref _selectedCellMode, value)) return;
            OnOptionsChanged(invalidateHandout: false, invalidateScoreSheet: true);
        }
    }

    public ReportOptionItem<ReportOrientation> SelectedOrientation
    {
        get => _selectedOrientation;
        set
        {
            if (value is null || !SetProperty(ref _selectedOrientation, value)) return;
            _previewPageIndex = 0;
            OnOptionsChanged(invalidateHandout: false, invalidateScoreSheet: true);
        }
    }

    public string LectureSelectionSummary =>
        $"已选讲 {_reportData.PaperHandout.SelectedLectureQuestions.Count} / {_reportData.PaperHandout.AllQuestions.Count} 题"
        + (_customQuestionIds is not null ? "（已手动调整）" : "（按预设自动筛选）");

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
        ? "如打印机提示不支持双面，将按驱动默认回退。"
        : "未检测到可用打印机，仍可导出 PDF 或 Excel。";

    public SystemPrinterInfo? SelectedPrinter
    {
        get => _selectedPrinter;
        set
        {
            if (SetProperty(ref _selectedPrinter, value))
                OnPropertyChanged(nameof(CanPrint));
        }
    }

    public ScanOrderDuplexOption SelectedDuplex
    {
        get => _selectedDuplex;
        set => SetProperty(ref _selectedDuplex, value);
    }

    public decimal Copies
    {
        get => _copies;
        set => SetProperty(ref _copies, Math.Clamp(Math.Round(value), 1, 99));
    }

    public string PageRangeText
    {
        get => _pageRangeText;
        set
        {
            if (SetProperty(ref _pageRangeText, value ?? string.Empty))
                ValidatePageRange();
        }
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
            }
        }
    }

    public bool HasRangeError => _rangeError.Length > 0;

    public Bitmap? PreviewBitmap
    {
        get => _previewBitmap;
        private set => SetProperty(ref _previewBitmap, value);
    }

    public bool IsRenderingPreview
    {
        get => _isRenderingPreview;
        private set => SetProperty(ref _isRenderingPreview, value);
    }

    public int CurrentPageCount => CurrentTabBitmaps.Count > 0 ? CurrentTabBitmaps.Count : EstimatePageCount();
    public string PreviewTitle => IsScoreSheetTab ? "小分表预览" : HomeworkReportText.HandoutKindLabel(_selectedHandoutKind) + "预览";
    public string PreviewPageText => $"第 {_previewPageIndex + 1} / {Math.Max(1, CurrentPageCount)} 页";
    public string PreviewPaperHint => IsScoreSheetTab
        ? HomeworkReportText.OrientationLabel(_selectedOrientation.Value)
        : "A4 纵向";
    public bool CanPrevPreview => _previewPageIndex > 0;
    public bool CanNextPreview => _previewPageIndex + 1 < CurrentPageCount;

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanExport));
                OnPropertyChanged(nameof(CanPrint));
                OnPropertyChanged(nameof(CanClose));
            }
        }
    }

    public int ProgressPercent
    {
        get => _progressPercent;
        set => SetProperty(ref _progressPercent, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public bool CanExport => !_isBusy;
    public bool CanPrint => !_isBusy && HasPrinters && SelectedPrinter is not null && !HasRangeError;
    public bool CanClose => !_isBusy;

    private IReadOnlyList<SKBitmap> CurrentTabBitmaps =>
        IsScoreSheetTab ? _cachedScoreSheetBitmaps : _cachedHandoutBitmaps;

    public void PrevPreview()
    {
        if (!CanPrevPreview) return;
        _previewPageIndex--;
        UpdateDisplayedPreviewBitmap();
    }

    public void NextPreview()
    {
        if (!CanNextPreview) return;
        _previewPageIndex++;
        UpdateDisplayedPreviewBitmap();
    }

    public void RefreshPrinters()
    {
        var list = _printerService.ListPrinters();
        Printers = list;
        if (SelectedPrinter is null || !list.Any(p => string.Equals(p.Name, SelectedPrinter.Name, StringComparison.OrdinalIgnoreCase)))
            SelectedPrinter = list.FirstOrDefault(p => p.IsDefault) ?? list.FirstOrDefault();
    }

    public void ResetQuestionSelectionToPreset()
    {
        _customQuestionIds = null;
        OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: false, syncQuestions: true);
    }

    public HomeworkReportOptions BuildOptions()
    {
        var classFilter = string.Equals(_selectedClassFilter, AllClassesLabel, StringComparison.Ordinal)
            ? null
            : _selectedClassFilter;

        var includedBatchIds = BatchItems
            .Where(b => b.IsIncluded)
            .Select(b => b.BatchId)
            .ToHashSet();

        return new HomeworkReportOptions(
            HandoutKindOverride: _selectedHandoutKind,
            ClassNameFilter: classFilter,
            QuestionFilterPreset: _selectedFilterPreset.Value,
            CustomQuestionIds: _customQuestionIds is null ? null : new HashSet<string>(_customQuestionIds, StringComparer.Ordinal),
            WrongListMajorityMode: _selectedMajorityMode.Value,
            IncludeQuestionCrop: _includeQuestionCrop && CanIncludeQuestionCrop,
            PassRateMode: _selectedPassRateMode.Value,
            UseScoreRateForPaper: _useScoreRateForPaper,
            ScoreSheetCellMode: _selectedCellMode.Value,
            ScoreSheetOrientation: _selectedOrientation.Value,
            EssayTierPreset: _selectedEssayTierPreset.Value,
            EssayHighlightMaxCount: (int)_essayHighlightMaxCount,
            EssayShowAllStudentsInScoreTable: true,
            EssayShortenStudentNumber: _essayShortenStudentNumber,
            IncludedBatchIds: includedBatchIds.Count > 0 ? includedBatchIds : null);
    }

    public string SuggestPdfFileName() => IsScoreSheetTab
        ? HomeworkFileNamer.ScoreSheetPdfFileName(_reportData.Title)
        : HomeworkFileNamer.HandoutPdfFileName(_reportData.Title, _selectedHandoutKind == HomeworkReportHandoutKind.Essay);

    public string SuggestExcelFileName() => HomeworkFileNamer.ScoreSheetExcelFileName(_reportData.Title);

    public int ExportCurrentPdf(string targetPath, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        var opts = BuildOptions();
        var protectedSources = CollectProtectedSources();
        progress?.Report(20);
        int pageCount;
        if (IsScoreSheetTab)
            pageCount = HomeworkReportPdfExporter.ExportScoreSheetPdf(_reportData, opts, targetPath, protectedSources, cancellationToken);
        else
            pageCount = HomeworkReportPdfExporter.ExportHandoutPdf(_reportData, opts, targetPath, _referencePaperPaths, protectedSources, cancellationToken);
        progress?.Report(100);
        return pageCount;
    }

    public void ExportScoreSheetExcel(string targetPath, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        var opts = BuildOptions();
        var protectedSources = CollectProtectedSources();
        progress?.Report(25);
        ScoreSheetExcelExporter.Export(_reportData, opts, targetPath, protectedSources, cancellationToken);
        progress?.Report(100);
    }

    public int RunPrint(IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        var opts = BuildOptions();
        IReadOnlyList<SKBitmap> fullResPages;
        ReportOrientation orientation;
        string docTitle;

        if (IsScoreSheetTab)
        {
            fullResPages = ScoreSheetRenderer.RenderPages(_reportData.ScoreSheet, opts, renderScale: 1f);
            orientation = opts.ScoreSheetOrientation;
            docTitle = $"知微_小分表_{_reportData.Title}";
        }
        else
        {
            fullResPages = _selectedHandoutKind == HomeworkReportHandoutKind.Essay && _reportData.EssayHandout is not null
                ? EssayHandoutRenderer.RenderPages(_reportData, opts, renderScale: 1f)
                : PaperHandoutRenderer.RenderPages(_reportData, opts, _referencePaperPaths, renderScale: 1f);
            orientation = ReportOrientation.Portrait;
            docTitle = $"知微_{HomeworkReportText.HandoutKindLabel(_selectedHandoutKind)}_{_reportData.Title}";
        }

        try
        {
            var printOpts = new ReportPrintOptions(
                SelectedPrinter?.Name,
                SelectedDuplex.Mode,
                (int)Copies,
                PageRangeText,
                orientation);
            return _printerService.PrintBitmaps(docTitle, fullResPages, printOpts, progress, cancellationToken);
        }
        finally
        {
            foreach (var bmp in fullResPages) bmp.Dispose();
        }
    }

    /// <summary>同步刷新当前页签预览图（供走查与单测调用）。</summary>
    public void RebuildCurrentTabBitmapsSync()
    {
        _previewDebounceTimer?.Stop();
        var opts = BuildOptions();
        var isSheet = IsScoreSheetTab;
        var rendered = RenderBitmapsForTab(_reportData, opts, isSheet, _referencePaperPaths, previewScale: 0.60f);
        SwapBitmaps(isSheet, rendered);
        ValidatePageRange();
        UpdateDisplayedPreviewBitmap();
    }

    private void OnBatchSelectionChanged()
    {
        if (_suppressRefresh) return;
        _previewPageIndex = 0;
        OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: true, syncQuestions: true, syncClasses: true);
    }

    private void OnQuestionItemToggled()
    {
        if (_suppressRefresh) return;
        _customQuestionIds = QuestionCheckItems
            .Where(item => item.IsSelected)
            .Select(item => item.QuestionId)
            .ToHashSet(StringComparer.Ordinal);
        _previewPageIndex = 0;
        OnOptionsChanged(invalidateHandout: true, invalidateScoreSheet: false);
    }

    private void OnOptionsChanged(
        bool invalidateHandout,
        bool invalidateScoreSheet,
        bool syncQuestions = false,
        bool syncClasses = false)
    {
        if (_suppressRefresh || _disposed) return;

        RebuildReportData();
        if (syncClasses) SyncClassFilterOptions();
        if (syncQuestions) SyncQuestionCheckItems();

        OnPropertyChanged(nameof(HeaderSummary));
        OnPropertyChanged(nameof(HasBothHandoutKinds));
        OnPropertyChanged(nameof(CanIncludeQuestionCrop));
        OnPropertyChanged(nameof(QuestionCropHint));
        OnPropertyChanged(nameof(LectureSelectionSummary));
        OnPropertyChanged(nameof(PreviewPaperHint));

        if (invalidateHandout) DisposeBitmapList(ref _cachedHandoutBitmaps);
        if (invalidateScoreSheet) DisposeBitmapList(ref _cachedScoreSheetBitmaps);

        if (!_renderPreviewBitmap)
        {
            ValidatePageRange();
            RaisePreviewPaging();
            return;
        }

        if (_previewDebounceTimer is not null)
        {
            _previewDebounceTimer.Stop();
            _previewDebounceTimer.Start();
        }
        else
        {
            RebuildCurrentTabBitmapsSync();
        }
    }

    private async Task RenderActiveTabAsync()
    {
        if (_disposed || !_renderPreviewBitmap) return;
        var token = ++_renderVersion;
        var snapshotData = _reportData;
        var snapshotOpts = BuildOptions();
        var isSheet = IsScoreSheetTab;
        var refs = _referencePaperPaths;

        IsRenderingPreview = true;
        try
        {
            var rendered = await Task.Run(() =>
                RenderBitmapsForTab(snapshotData, snapshotOpts, isSheet, refs, previewScale: 0.60f));

            if (_disposed || token != _renderVersion)
            {
                foreach (var bmp in rendered) bmp.Dispose();
                return;
            }

            SwapBitmaps(isSheet, rendered);
            ValidatePageRange();
            UpdateDisplayedPreviewBitmap();
        }
        catch (Exception ex)
        {
            if (!_disposed && token == _renderVersion)
                StatusText = ErrorText.Describe(ex, "刷新报告预览");
        }
        finally
        {
            if (!_disposed && token == _renderVersion)
                IsRenderingPreview = false;
        }
    }

    private static IReadOnlyList<SKBitmap> RenderBitmapsForTab(
        HomeworkReportData data,
        HomeworkReportOptions opts,
        bool isScoreSheet,
        IReadOnlyList<string> referencePaths,
        float previewScale)
    {
        if (isScoreSheet)
            return ScoreSheetRenderer.RenderPages(data.ScoreSheet, opts, renderScale: previewScale);

        var kind = opts.HandoutKindOverride ?? data.DefaultHandoutKind;
        return kind == HomeworkReportHandoutKind.Essay && data.EssayHandout is not null
            ? EssayHandoutRenderer.RenderPages(data, opts, renderScale: previewScale)
            : PaperHandoutRenderer.RenderPages(data, opts, referencePaths, renderScale: previewScale);
    }

    private void SwapBitmaps(bool isSheet, IReadOnlyList<SKBitmap> next)
    {
        if (isSheet)
        {
            DisposeBitmapList(ref _cachedScoreSheetBitmaps);
            _cachedScoreSheetBitmaps = next;
        }
        else
        {
            DisposeBitmapList(ref _cachedHandoutBitmaps);
            _cachedHandoutBitmaps = next;
        }

        if (_previewPageIndex >= CurrentTabBitmaps.Count)
            _previewPageIndex = Math.Max(0, CurrentTabBitmaps.Count - 1);
    }

    private void UpdateDisplayedPreviewBitmap()
    {
        var list = CurrentTabBitmaps;
        var previous = _previewBitmap;
        if (list.Count == 0)
        {
            PreviewBitmap = null;
        }
        else
        {
            _previewPageIndex = Math.Clamp(_previewPageIndex, 0, list.Count - 1);
            PreviewBitmap = GradingPreviewBitmap.ToBitmap(list[_previewPageIndex]);
        }
        previous?.Dispose();
        RaisePreviewPaging();
    }

    private void RebuildReportData()
    {
        var opts = BuildOptions();
        _reportData = _template is not null && IsAssignmentScope
            ? HomeworkReportBuilder.BuildForAssignment(_template, _allBatches, opts)
            : HomeworkReportBuilder.Build(_allBatches[0], _template, opts);
        OnPropertyChanged(nameof(ReportData));
    }

    private void SyncClassFilterOptions()
    {
        var keep = _selectedClassFilter;
        ClassFilterOptions.Clear();
        ClassFilterOptions.Add(AllClassesLabel);
        foreach (var cls in _reportData.AvailableClasses)
            ClassFilterOptions.Add(cls);
        if (!ClassFilterOptions.Contains(keep))
            _selectedClassFilter = AllClassesLabel;
        OnPropertyChanged(nameof(SelectedClassFilter));
    }

    private void SyncQuestionCheckItems()
    {
        var selectedIds = _reportData.PaperHandout.SelectedLectureQuestions
            .Select(q => q.QuestionId)
            .ToHashSet(StringComparer.Ordinal);
        var all = _reportData.PaperHandout.AllQuestions;

        QuestionCheckItems.Clear();
        foreach (var q in all)
            QuestionCheckItems.Add(new ReportQuestionCheckItem(q, selectedIds.Contains(q.QuestionId), OnQuestionItemToggled));
        OnPropertyChanged(nameof(LectureSelectionSummary));
    }

    private void ValidatePageRange()
    {
        if (string.IsNullOrWhiteSpace(_pageRangeText))
        {
            RangeError = string.Empty;
            return;
        }
        try
        {
            ScanOrderPageRangeParser.Parse(_pageRangeText, Math.Max(1, CurrentPageCount));
            RangeError = string.Empty;
        }
        catch (HomeworkException ex)
        {
            RangeError = ex.Message;
        }
    }

    private int EstimatePageCount()
    {
        if (IsScoreSheetTab)
            return ScoreSheetRenderer.PlanPagination(_reportData.ScoreSheet, _selectedOrientation.Value).Count > 0
                ? ScoreSheetRenderer.PlanPagination(_reportData.ScoreSheet, _selectedOrientation.Value)[^1].TotalPages
                : 1;
        return 1;
    }

    private IEnumerable<string> CollectProtectedSources() =>
        _allBatches.SelectMany(b => b.Pages.Select(p => p.SourcePath)).Where(p => !string.IsNullOrWhiteSpace(p));

    private void RaiseTabVisibility()
    {
        OnPropertyChanged(nameof(IsHandoutTab));
        OnPropertyChanged(nameof(IsScoreSheetTab));
        OnPropertyChanged(nameof(IsPaperHandoutSelected));
        OnPropertyChanged(nameof(IsEssayHandoutSelected));
        OnPropertyChanged(nameof(ShowPaperOptions));
        OnPropertyChanged(nameof(ShowEssayOptions));
        OnPropertyChanged(nameof(ShowScoreSheetOptions));
        OnPropertyChanged(nameof(ShowExportExcelButton));
        RaisePreviewPaging();
    }

    private void RaisePreviewPaging()
    {
        OnPropertyChanged(nameof(PreviewTitle));
        OnPropertyChanged(nameof(CurrentPageCount));
        OnPropertyChanged(nameof(PreviewPageText));
        OnPropertyChanged(nameof(PreviewPaperHint));
        OnPropertyChanged(nameof(CanPrevPreview));
        OnPropertyChanged(nameof(CanNextPreview));
    }

    private static void DisposeBitmapList(ref IReadOnlyList<SKBitmap> list)
    {
        if (list.Count == 0) return;
        foreach (var bmp in list) bmp.Dispose();
        list = [];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _previewDebounceTimer?.Stop();
        var prev = _previewBitmap;
        _previewBitmap = null;
        prev?.Dispose();
        DisposeBitmapList(ref _cachedHandoutBitmaps);
        DisposeBitmapList(ref _cachedScoreSheetBitmaps);
    }
}
