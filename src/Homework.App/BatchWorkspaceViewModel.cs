using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.App.Grading;
using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Matching;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using Homework.Core.Roster;
using SkiaSharp;
using TeachCraft.Roster;
using TeachCraft.Shared;

namespace Homework.App;

/// <summary>向批次主界面批量插入或更新作文评价页的执行结果。</summary>
public sealed record EssayInsertOutcome(
    int StudentCount,
    int InsertedPageCount,
    int OverflowStudentCount,
    int BackPrintOverflowCount);

/// <summary>
/// 单个批次的编辑工作区：左侧页、右侧名单、匹配 / 撤销 / 筛选 / 导入 / 导出预览的单一入口。
/// <para>
/// 所有会改动批次的动作都走 <see cref="RecordChange"/>：先拍 before、执行、再拍 after，
/// 内容相同不入栈。名单替换是唯一例外——Core 的 LoadRoster 会换掉全部学生 Id，
/// 旧快照里的学生 Id 已不存在、Restore 必然拒绝，因此导入名单后清空撤销栈而不是记一条假撤销。
/// </para>
/// </summary>
public sealed class BatchWorkspaceViewModel : ObservableObject
{
    private const double FitViewportWidth = 1000;
    private const double FitViewportHeight = 700;

    private readonly HomeworkUndoStack _undo = new();
    private readonly IFillInEngine _fillInEngine;
    private readonly IRosterLibraryStore? _library;
    private readonly IEssayEvaluationSheetStore _essaySheetStore;
    private bool _lastGradingDetectedEssay;
    private bool _essayOverflowBannerDismissed;
    private bool _canUpgradeRoster;
    private string _rosterUpgradeHint = string.Empty;
    private List<PageItemViewModel> _allPages = [];
    private List<StudentRowViewModel> _allStudents = [];
    private PageThumbnailCache? _cache;
    private CancellationTokenSource? _hydrationCts;
    private Task _hydrationTask = Task.CompletedTask;
    private PageItemViewModel? _selectedPage;
    private StudentRowViewModel? _selectedStudent;
    private ClassFilterItemViewModel? _selectedClassFilter;
    private bool _showAllPages;
    private bool _showOnlyNeedsManualReview;
    private bool _showOnlyAiMatchNotes;
    private bool _suppressContentChanged;
    private bool _showExternalSyncBanner;
    private bool _isExternalSyncRunning;
    private bool _externalSyncIndeterminate;
    private int _externalSyncPercent;
    private string _externalSyncTitle = string.Empty;
    private string _externalSyncDetail = string.Empty;
    private string _externalSyncParallelBadge = string.Empty;
    private string _externalSyncFocusText = string.Empty;
    private string _externalSyncCountText = string.Empty;
    private string _externalSyncBreakdownText = string.Empty;
    private bool _followExternalAgentFocus = true;
    private bool _isExternalSyncLogExpanded = true;
    private int _externalBarCorrectCount;
    private int _externalBarPartialCount;
    private int _externalBarIncorrectCount;
    private int _externalBarOtherCount;
    private int _externalBarPendingCount;
    private string _selectedPageMatchCropPath = string.Empty;
    private CancellationTokenSource? _matchCropCts;
    private Task _matchCropTask = Task.CompletedTask;
    private StudentFilter _studentFilter = StudentFilter.Unmatched;
    private string _searchText = string.Empty;

    private static readonly IComparer<string> QuestionIdOrder = GradingStatistics.QuestionIdComparer;

    private enum StudentFilter
    {
        Unmatched,
        Matched,
        All,
    }
    private string _previewImagePath = string.Empty;
    private CancellationTokenSource? _previewCts;
    private Task _previewTask = Task.CompletedTask;
    private Guid? _previewPageId;
    private int _previewEdge;
    private int _pendingPreviewEdge;
    private double _zoomPercent = 100;
    private int _previewPixelWidth;
    private int _previewPixelHeight;
    private double _previewViewportWidth = FitViewportWidth;
    private double _previewViewportHeight = FitViewportHeight;
    private string _statusText = string.Empty;
    private NormalizedRect? _draftFillInRegion;
    private bool _isSelectingFillInRegion;
    private bool _applyRegionPerPage;
    private bool _autoFitPending = true;

    // 批改过程可视化：只在运行期间有效的实时状态；全部成员只在 UI 线程读写。
    private const int LiveEntryCap = 50;
    private bool _isGradingLive;
    private HashSet<Guid>? _livePageIds;
    private Dictionary<Guid, string> _livePageLabels = [];
    private int _livePageCount;
    private int _liveQuestionCount;
    private int _livePageIndex;
    private int _liveQuestionOrdinal;
    private int _liveCompleted;
    private Guid? _liveActivePageId;
    private string? _liveActiveQuestionId;
    private string _liveActiveQuestionLabel = string.Empty;
    private NormalizedRect? _liveActiveQuestionRect;
    private string _liveElapsedText = "00:00";
    private Stopwatch? _liveStopwatch;
    private GradingVerdictBreakdown _liveVerdictBreakdown = GradingVerdictBreakdown.Empty;
    private GradingCompletionSummary? _lastGradingSummary;
    private readonly Dictionary<Guid, List<GradingCanvasItem>> _livePreviewMarks = [];
    private IReadOnlyList<GradingResult> _previewGradingMarks = [];
    private IReadOnlyList<GradingCanvasItem> _canvasGradingItems = [];
    private bool _showGradingRegionFrames = true;
    private bool _isLiveLogExpanded = true;
    private string? _selectedGradingQuestionId;
    private bool _isReviewPanelExpanded;

    /// <summary>
    /// 并行批改的界面更新串行闸：无应用环境（单元测试）就地执行会落到工作线程，
    /// 用一把信号量把逐条更新排队，保证 ObservableCollection 与计数不被并发改写；
    /// 有应用环境时 Dispatcher 本身串行，这把锁只是无竞争地通过。
    /// </summary>
    private readonly SemaphoreSlim _liveUpdateGate = new(1, 1);

    /// <summary>
    /// <paramref name="library"/> 为 null 时完全不碰名单库（走查与测试就是这样）；
    /// 传了才登记「辑册引用了哪份名单的哪一版」，并允许界面提示有新版可升级。
    /// </summary>
    public BatchWorkspaceViewModel(
        HomeworkBatch batch,
        IFillInEngine? fillInEngine = null,
        IRosterLibraryStore? library = null,
        IEssayEvaluationSheetStore? essaySheetStore = null)
    {
        Batch = batch;
        _fillInEngine = fillInEngine ?? new SkiaFillInEngine();
        _library = library;
        _essaySheetStore = essaySheetStore ?? new FileEssayEvaluationSheetStore();
        Refresh();
        ReportLink();
        RefreshRosterLinkState();
    }

    public HomeworkBatch Batch { get; }

    public ObservableCollection<PageItemViewModel> PendingPages { get; } = [];
    public ObservableCollection<PageItemViewModel> MatchedPages { get; } = [];
    public ObservableCollection<PageItemViewModel> VisiblePages { get; } = [];
    public ObservableCollection<StudentRowViewModel> Students { get; } = [];
    public ObservableCollection<ClassFilterItemViewModel> ClassFilters { get; } = [];
    public ObservableCollection<PageItemViewModel> StudentPages { get; } = [];
    public ObservableCollection<GradingQuestionRowViewModel> GradingQuestions { get; } = [];
    public ObservableCollection<ExternalAgentLogItem> ExternalSyncEntries { get; } = [];
    public ObservableCollection<ExternalAgentStageItem> ExternalSyncStages { get; } = [];
    public ObservableCollection<ExternalAgentWorkerBadge> ExternalSyncWorkers { get; } = [];

    public string Title => $"{Batch.Name} · 共 {Batch.Pages.Count} 张";

    internal void RefreshTitle() => OnPropertyChanged(nameof(Title));

    /// <summary>待处理区头部标题：未筛选「待处理 · 共 N 页」，筛选后「待人工审查 · 共 N 题」。</summary>
    public string LeftHeader => _showOnlyNeedsManualReview
        ? $"待人工审查 · 共 {ManualReviewQuestionCount} 题"
        : $"待处理 · 共 {PendingPages.Count} 页";

    /// <summary>头部右上小标：页列表 PAGES，人工审查队列 REVIEW。</summary>
    public string LeftHeaderEyebrow => _showOnlyNeedsManualReview ? "REVIEW" : "PAGES";

    public bool HasPages => Batch.Pages.Count > 0;

    public bool ShowAllPages
    {
        get => _showAllPages;
        set
        {
            if (SetProperty(ref _showAllPages, value)) ApplyPageFilter();
        }
    }

    /// <summary>只看待人工审查：页列表与右侧逐题清单都只保留 NeedsManualReview 的项。</summary>
    public bool ShowOnlyNeedsManualReview
    {
        get => _showOnlyNeedsManualReview;
        set
        {
            if (!SetProperty(ref _showOnlyNeedsManualReview, value)) return;
            if (value && _showOnlyAiMatchNotes)
            {
                _showOnlyAiMatchNotes = false;
                OnPropertyChanged(nameof(ShowOnlyAiMatchNotes));
            }
            ApplyPageFilter();
            RefreshGradingQuestions();
        }
    }

    /// <summary>只看包含 AI 匹配建议或 AI 未命中原因备注的页，方便快速核对。</summary>
    public bool ShowOnlyAiMatchNotes
    {
        get => _showOnlyAiMatchNotes;
        set
        {
            if (!SetProperty(ref _showOnlyAiMatchNotes, value)) return;
            if (value && _showOnlyNeedsManualReview)
            {
                _showOnlyNeedsManualReview = false;
                OnPropertyChanged(nameof(ShowOnlyNeedsManualReview));
                RefreshGradingQuestions();
            }
            ApplyPageFilter();
        }
    }

    public bool HasAnyAiMatchNotes => Batch.Pages.Any(p => p.MatchSuggestion is not null);

    public string AiMatchNotesSummary =>
        PendingAiMatchSuggestionCount > 0
            ? $"查看待确认 ({PendingAiMatchSuggestionCount})"
            : "查看 AI 说明";

    public bool ShowExternalSyncBanner
    {
        get => _showExternalSyncBanner;
        private set => SetProperty(ref _showExternalSyncBanner, value);
    }

    public bool IsExternalSyncRunning
    {
        get => _isExternalSyncRunning;
        private set
        {
            if (SetProperty(ref _isExternalSyncRunning, value))
                OnPropertyChanged(nameof(ShowExternalSyncActionButton));
        }
    }

    public bool ExternalSyncIndeterminate
    {
        get => _externalSyncIndeterminate;
        private set => SetProperty(ref _externalSyncIndeterminate, value);
    }

    public int ExternalSyncPercent
    {
        get => _externalSyncPercent;
        private set => SetProperty(ref _externalSyncPercent, value);
    }

    public string ExternalSyncTitle
    {
        get => _externalSyncTitle;
        private set => SetProperty(ref _externalSyncTitle, value);
    }

    public string ExternalSyncDetail
    {
        get => _externalSyncDetail;
        private set => SetProperty(ref _externalSyncDetail, value);
    }

    public string ExternalSyncParallelBadge
    {
        get => _externalSyncParallelBadge;
        private set
        {
            if (SetProperty(ref _externalSyncParallelBadge, value))
                OnPropertyChanged(nameof(HasExternalSyncParallelBadge));
        }
    }

    public bool HasExternalSyncParallelBadge => !string.IsNullOrEmpty(_externalSyncParallelBadge);

    public string ExternalSyncFocusText
    {
        get => _externalSyncFocusText;
        private set
        {
            if (SetProperty(ref _externalSyncFocusText, value))
                OnPropertyChanged(nameof(HasExternalSyncFocusText));
        }
    }

    public bool HasExternalSyncFocusText => !string.IsNullOrEmpty(_externalSyncFocusText);

    public string ExternalSyncCountText
    {
        get => _externalSyncCountText;
        private set
        {
            if (SetProperty(ref _externalSyncCountText, value))
                OnPropertyChanged(nameof(HasExternalSyncCountText));
        }
    }

    public bool HasExternalSyncCountText => !string.IsNullOrEmpty(_externalSyncCountText);

    public string ExternalSyncBreakdownText
    {
        get => _externalSyncBreakdownText;
        private set
        {
            if (SetProperty(ref _externalSyncBreakdownText, value))
                OnPropertyChanged(nameof(HasExternalSyncBreakdownText));
        }
    }

    public bool HasExternalSyncBreakdownText => !string.IsNullOrEmpty(_externalSyncBreakdownText);

    public bool FollowExternalAgentFocus
    {
        get => _followExternalAgentFocus;
        set => SetProperty(ref _followExternalAgentFocus, value);
    }

    public bool IsExternalSyncLogExpanded
    {
        get => _isExternalSyncLogExpanded;
        set
        {
            if (SetProperty(ref _isExternalSyncLogExpanded, value))
            {
                OnPropertyChanged(nameof(ShowExternalSyncLogPanel));
                OnPropertyChanged(nameof(ExternalSyncLogToggleText));
            }
        }
    }

    public bool HasExternalSyncEntries => ExternalSyncEntries.Count > 0;

    public bool ShowExternalSyncLogPanel => HasExternalSyncEntries && IsExternalSyncLogExpanded;

    public string ExternalSyncLogToggleText => IsExternalSyncLogExpanded ? "收起流水 ▴" : "展开流水 ▾";

    public bool HasExternalSyncStages => ExternalSyncStages.Count > 0;
    public bool HasExternalSyncWorkers => ExternalSyncWorkers.Count > 0;

    public int ExternalBarCorrectCount
    {
        get => _externalBarCorrectCount;
        private set
        {
            if (SetProperty(ref _externalBarCorrectCount, value))
                OnPropertyChanged(nameof(HasExternalBreakdownBar));
        }
    }

    public int ExternalBarPartialCount
    {
        get => _externalBarPartialCount;
        private set
        {
            if (SetProperty(ref _externalBarPartialCount, value))
                OnPropertyChanged(nameof(HasExternalBreakdownBar));
        }
    }

    public int ExternalBarIncorrectCount
    {
        get => _externalBarIncorrectCount;
        private set
        {
            if (SetProperty(ref _externalBarIncorrectCount, value))
                OnPropertyChanged(nameof(HasExternalBreakdownBar));
        }
    }

    public int ExternalBarOtherCount
    {
        get => _externalBarOtherCount;
        private set
        {
            if (SetProperty(ref _externalBarOtherCount, value))
                OnPropertyChanged(nameof(HasExternalBreakdownBar));
        }
    }

    public int ExternalBarPendingCount
    {
        get => _externalBarPendingCount;
        private set
        {
            if (SetProperty(ref _externalBarPendingCount, value))
                OnPropertyChanged(nameof(HasExternalBreakdownBar));
        }
    }

    public bool HasExternalBreakdownBar =>
        _externalBarCorrectCount + _externalBarPartialCount + _externalBarIncorrectCount + _externalBarOtherCount + _externalBarPendingCount > 0;

    public string SelectedPageMatchCropPath
    {
        get => _selectedPageMatchCropPath;
        private set
        {
            if (SetProperty(ref _selectedPageMatchCropPath, value))
                OnPropertyChanged(nameof(HasSelectedPageMatchCrop));
        }
    }

    public bool HasSelectedPageMatchCrop => !string.IsNullOrEmpty(_selectedPageMatchCropPath);

    public bool IsSelectedPageExternalAgentActive => _selectedPage?.IsExternalAgentActive == true;

    public string SelectedPageExternalWorkerText
    {
        get
        {
            if (_selectedPage is not { IsExternalAgentActive: true } page)
                return string.Empty;

            var matchedWorker = ExternalSyncWorkers.FirstOrDefault(w => w.PageId == page.Id);
            return matchedWorker is not null
                ? $"WorkBuddy 子代理 {matchedWorker.WorkerId} · {matchedWorker.StatusText}"
                : "WorkBuddy Agent 正在分析本页";
        }
    }

    public bool ShowExternalSyncActionButton => !_isExternalSyncRunning && HasAnyAiMatchNotes;

    public int ManualReviewQuestionCount => _allPages.Sum(p => p.ManualReviewQuestionCount);

    public int SelectedPageManualReviewCount => _selectedPage?.ManualReviewQuestionCount ?? 0;

    public string ManualReviewSummary => $"共 {ManualReviewQuestionCount} 题待审查";

    public string SelectedPageManualReviewSummary => $"共 {SelectedPageManualReviewCount} 题待审查";

    public GradingVerdictBreakdown SelectedPageGradingBreakdown =>
        _selectedPage?.GradingBreakdown ?? GradingVerdictBreakdown.Empty;

    public int SelectedPageOtherCount =>
        SelectedPageGradingBreakdown.Blank + SelectedPageGradingBreakdown.Unreadable;

    public string SelectedPageGradingHeadline
    {
        get
        {
            if (_selectedPage is null || !_selectedPage.HasGrading) return string.Empty;
            var b = SelectedPageGradingBreakdown;
            return b.HasScore
                ? $"全对 {b.CorrectScore:0.##} / {b.TotalScore:0.##} 分 · 正确率 {b.AccuracyText}"
                : $"全对 {b.Correct} / {b.Total} 题 · 正确率 {b.AccuracyText}";
        }
    }

    public string? SelectedGradingQuestionId
    {
        get => _selectedGradingQuestionId;
        private set => SetProperty(ref _selectedGradingQuestionId, value);
    }

    public bool IsReviewPanelExpanded
    {
        get => _isReviewPanelExpanded;
        set => SetProperty(ref _isReviewPanelExpanded, value);
    }

    public bool HasSelectedPage => _selectedPage is not null;

    public bool HasSelectedPageGrading => _selectedPage?.HasGrading == true;

    public bool HasGradingQuestions => GradingQuestions.Count > 0;

    public bool ShowGradingEmptyState => _selectedPage is null || !_selectedPage.HasGrading;

    public string GradingEmptyText =>
        _selectedPage is null ? "请先选择一页作业。" : "本页还没有批改结果。";

    public bool ShowManualReviewEmptyState =>
        _selectedPage is not null && _selectedPage.HasGrading &&
        _showOnlyNeedsManualReview && GradingQuestions.Count == 0;

    public bool ShowPageFilterEmptyState =>
        (_showOnlyNeedsManualReview || _showOnlyAiMatchNotes) && VisiblePages.Count == 0;

    public string PageFilterEmptyText => _showOnlyNeedsManualReview
        ? "没有待人工审查的页。"
        : _showOnlyAiMatchNotes
            ? "当前没有带 AI 建议或说明的页。"
            : string.Empty;

    public PageItemViewModel? SelectedPage
    {
        get => _selectedPage;
        set => SetSelectedPage(value);
    }

    public StudentRowViewModel? SelectedStudent
    {
        get => _selectedStudent;
        set
        {
            if (!SetProperty(ref _selectedStudent, value)) return;
            OnPropertyChanged(nameof(HasSelectedStudent));
            OnPropertyChanged(nameof(SelectedStudentPagesTitle));
            RefreshStudentPages();
        }
    }

    public bool HasSelectedStudent => _selectedStudent is not null;

    public string SelectedStudentPagesTitle =>
        _selectedStudent is null ? string.Empty : $"{_selectedStudent.Name} 的作业页";

    /// <summary>每人应交页数；改它只影响判断与筛选，不改动已匹配的页。</summary>
    public decimal ExpectedPagesPerStudent
    {
        get => Batch.ExpectedPagesPerStudent;
        set
        {
            var pages = (int)decimal.Round(value);
            if (pages == Batch.ExpectedPagesPerStudent) return;
            if (Batch.State != HomeworkBatchState.Editing)
            {
                SetStatus("当前批次已结束编辑，不能修改。");
                OnPropertyChanged();
                return;
            }
            if (pages is < 1 or > 99)
            {
                SetStatus("每人应交页数必须在 1 到 99 之间。");
                OnPropertyChanged();
                return;
            }

            var before = Batch.ExpectedPagesPerStudent;
            RecordChange("设置应交页数", () => Batch.SetExpectedPages(pages));
            if (Batch.ExpectedPagesPerStudent == before)
            {
                OnPropertyChanged();
                return;
            }
            SetStatus($"每人应交页数已设为 {Batch.ExpectedPagesPerStudent} 页。");
        }
    }

    public ClassFilterItemViewModel? SelectedClassFilter
    {
        get => _selectedClassFilter;
        set
        {
            if (SetProperty(ref _selectedClassFilter, value)) ApplyStudentFilter();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value)) ApplyStudentFilter();
        }
    }

    public bool ShowOnlyUnmatchedStudents
    {
        get => _studentFilter == StudentFilter.Unmatched;
        set { if (value) SetStudentFilter(StudentFilter.Unmatched); }
    }

    public bool ShowOnlyMatchedStudents
    {
        get => _studentFilter == StudentFilter.Matched;
        set { if (value) SetStudentFilter(StudentFilter.Matched); }
    }

    public bool ShowAllStudents
    {
        get => _studentFilter == StudentFilter.All;
        set { if (value) SetStudentFilter(StudentFilter.All); }
    }

    private void SetStudentFilter(StudentFilter filter)
    {
        if (_studentFilter == filter) return;
        _studentFilter = filter;
        OnPropertyChanged(nameof(ShowOnlyUnmatchedStudents));
        OnPropertyChanged(nameof(ShowOnlyMatchedStudents));
        OnPropertyChanged(nameof(ShowAllStudents));
        ApplyStudentFilter();
    }

    public string PreviewImagePath
    {
        get => _previewImagePath;
        private set => SetProperty(ref _previewImagePath, value);
    }

    public double ZoomPercent
    {
        get => _zoomPercent;
        set
        {
            var clamped = ZoomMath.Clamp(value);
            if (SetProperty(ref _zoomPercent, clamped))
            {
                OnPropertyChanged(nameof(ZoomText));
                OnPropertyChanged(nameof(PreviewDisplayWidth));
                OnPropertyChanged(nameof(PreviewDisplayHeight));
                RequestHighResPreview();
            }
        }
    }

    public string ZoomText => ZoomMath.Format(ZoomPercent);

    /// <summary>选中页的原始像素尺寸。PDF 页缺尺寸时回落到预览图（缩略图 PNG）的解码尺寸。</summary>
    public int PreviewPixelWidth
    {
        get => _previewPixelWidth;
        private set => SetProperty(ref _previewPixelWidth, value);
    }

    public int PreviewPixelHeight
    {
        get => _previewPixelHeight;
        private set => SetProperty(ref _previewPixelHeight, value);
    }

    /// <summary>预览图在界面上的显示尺寸（DIP）= 原始像素 × 缩放比例，四舍五入。</summary>
    public double PreviewDisplayWidth =>
        Math.Round(PreviewPixelWidth * ZoomPercent / 100.0, MidpointRounding.AwayFromZero);

    public double PreviewDisplayHeight =>
        Math.Round(PreviewPixelHeight * ZoomPercent / 100.0, MidpointRounding.AwayFromZero);

    /// <summary>预览视口尺寸，由窗口在尺寸变化时写入，供「适应窗口」计算缩放。</summary>
    public double PreviewViewportWidth
    {
        get => _previewViewportWidth;
        set
        {
            SetProperty(ref _previewViewportWidth, value);
            TryAutoFit();
        }
    }

    public double PreviewViewportHeight
    {
        get => _previewViewportHeight;
        set
        {
            SetProperty(ref _previewViewportHeight, value);
            TryAutoFit();
        }
    }

    public bool CanUndo => _undo.CanUndo;
    public bool CanRedo => _undo.CanRedo;
    public string? UndoLabel => _undo.UndoLabel;
    public string? RedoLabel => _undo.RedoLabel;

    public int PendingCount => PendingPages.Count;
    public int MatchedCount => MatchedPages.Count;
    public int StudentsWithoutPagesCount => _allStudents.Count(s => s.IsUnmatched);
    public int IncompleteStudentsCount => _allStudents.Count(s => !s.IsComplete);
    public int MissingPageCount => _allStudents.Sum(s => s.MissingPages);

    public bool CanCommit => Batch.Pages.Count > 0
                             && Batch.UnmatchedCount == 0
                             && Batch.State == HomeworkBatchState.Editing;

    public string CommitBlockedReason
    {
        get
        {
            if (Batch.State != HomeworkBatchState.Editing)
                return "当前批次已结束编辑，不能提交。";
            if (Batch.Pages.Count == 0)
                return "还没有加入任何页。";
            if (Batch.UnmatchedCount > 0)
                return $"还有 {Batch.UnmatchedCount} 张未匹配，请匹配或删除后再提交。";
            return string.Empty;
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    // ----------------------------- 填涂区与框选 -----------------------------

    /// <summary>批次级填涂区代理；写入走 Core 的 SetFillInRegion，越界 / 非编辑态只报状态。</summary>
    public NormalizedRect? FillInRegion
    {
        get => Batch.FillInRegion;
        set
        {
            var previous = Batch.FillInRegion;
            try
            {
                Batch.SetFillInRegion(value);
            }
            catch (HomeworkException ex)
            {
                SetStatus(ErrorText.Describe(ex, "设置填涂区"));
            }
            if (Batch.FillInRegion != previous)
            {
                Refresh();
            }
            else
            {
                OnPropertyChanged();
                OnPropertyChanged(nameof(FillInRegionSummary));
            }
        }
    }

    /// <summary>填涂列数代理；未显式设置时回落到名单自动推断值，写入校验 1–12。</summary>
    public int FillInColumns
    {
        get => Batch.FillInColumns ?? Batch.AutoColumns();
        set
        {
            var previous = Batch.FillInColumns;
            try
            {
                Batch.SetFillInColumns(value);
            }
            catch (HomeworkException ex)
            {
                SetStatus(ErrorText.Describe(ex, "设置填涂列数"));
            }
            if (Batch.FillInColumns != previous)
            {
                Refresh();
            }
            else
            {
                OnPropertyChanged();
                OnPropertyChanged(nameof(FillInRegionSummary));
            }
        }
    }

    public string FillInRegionSummary =>
        Batch.FillInRegion is null ? "填涂区：未设置" : $"填涂区：已设置 · {FillInColumns} 列";

    public bool IsSelectingFillInRegion
    {
        get => _isSelectingFillInRegion;
        set
        {
            if (!SetProperty(ref _isSelectingFillInRegion, value)) return;
            OnPropertyChanged(nameof(ShowCanvasInspectionOverlay));
            OnPropertyChanged(nameof(ShowMatchRegionOverlay));
        }
    }

    /// <summary>框选控件双向绑定的草稿矩形；只有点「应用」才写回批次或单页。</summary>
    public NormalizedRect? DraftFillInRegion
    {
        get => _draftFillInRegion;
        set => SetProperty(ref _draftFillInRegion, value);
    }

    /// <summary>「仅本页」勾选状态；未选页时界面禁用，故 CanApplyPerPage 为 false。</summary>
    public bool ApplyRegionPerPage
    {
        get => _applyRegionPerPage;
        set => SetProperty(ref _applyRegionPerPage, value);
    }

    public bool CanApplyPerPage => SelectedPage is not null;

    public event EventHandler? AbandonRequested;

    /// <summary>批次内容发生变化（导入 / 匹配 / 识别 / 批改 / 区域 / 应交页 / 提交 / 放弃）；
    /// 外壳据此登记自动保存的脏批次。仅选中与筛选变化不触发。</summary>
    public event EventHandler? ContentChanged;

    // ----------------------------- 选择与预览 -----------------------------

    public void SelectPage(PageItemViewModel page) => SetSelectedPage(page);

    private void SetSelectedPage(PageItemViewModel? page)
    {
        var resolved = page is null ? null : _allPages.FirstOrDefault(p => p.Id == page.Id) ?? page;
        var pageChanged = _selectedPage?.Id != resolved?.Id;
        if (!ReferenceEquals(_selectedPage, resolved))
        {
            foreach (var item in _allPages) item.IsSelected = false;
            _selectedPage = resolved;
            if (resolved is not null) resolved.IsSelected = true;
            if (pageChanged)
            {
                _selectedGradingQuestionId = null;
                OnPropertyChanged(nameof(SelectedGradingQuestionId));
            }
            OnPropertyChanged(nameof(SelectedPage));
            OnPropertyChanged(nameof(CanApplyPerPage));
        }
        OnPropertyChanged(nameof(HasSelectedPage));
        OnPropertyChanged(nameof(ShowMatchRegionOverlay));
        OnPropertyChanged(nameof(HasSelectedPageGrading));
        OnPropertyChanged(nameof(HasSelectedPageAiMatchSuggestion));
        OnPropertyChanged(nameof(HasSelectedPageAiMatchNote));
        OnPropertyChanged(nameof(SelectedPageAiMatchBannerTitle));
        OnPropertyChanged(nameof(SelectedPageAiMatchCanvasHeadline));
        OnPropertyChanged(nameof(SelectedPageAiMatchSuggestionReason));
        OnPropertyChanged(nameof(GradingEmptyText));
        OnPropertyChanged(nameof(IsViewingLiveActivePage));
        OnPropertyChanged(nameof(ShowJumpToLivePage));
        OnPropertyChanged(nameof(ActiveLiveCanvasQuestion));
        OnPropertyChanged(nameof(IsSelectedPageExternalAgentActive));
        OnPropertyChanged(nameof(SelectedPageExternalWorkerText));
            RefreshGradingQuestions();
            RebuildPreviewGradingMarks();
            if (pageChanged && _isManualGrading && _selectedGradingTemplate?.HasMultiPageQuestions == true)
                RebuildManualQuestionRegions();
        if (pageChanged || string.IsNullOrEmpty(PreviewImagePath) || !File.Exists(PreviewImagePath))
            PreviewImagePath = _selectedPage?.ThumbnailPath ?? string.Empty;
        RefreshPreviewPixelDimensions();
        TryAutoFit();
        RequestHighResPreview();
        RequestMatchRegionCropPreview();
    }

    internal static int QuantizePreviewEdge(int pixelWidth, double displayWidth)
    {
        var desired = Math.Max(displayWidth * 1.5, Math.Min(pixelWidth, 2400));
        if (desired <= 2000) return 2000;
        if (desired <= 3200) return 3200;
        if (desired <= 4800) return 4800;
        return 6000;
    }

    private void RequestHighResPreview()
    {
        var page = _selectedPage?.Page;
        var cache = _cache;
        if (page is null || cache is null)
        {
            _previewCts?.Cancel();
            _previewCts?.Dispose();
            _previewCts = null;
            _previewPageId = null;
            _previewEdge = 0;
            _pendingPreviewEdge = 0;
            return;
        }

        var pageId = page.Id;
        var edge = QuantizePreviewEdge(PreviewPixelWidth, PreviewDisplayWidth);
        if (_previewPageId == pageId)
        {
            // 同一页在当前或更低清晰度档位内缩放时复用已解码的高清图，避免每帧重复取消与解码。
            if (edge <= _previewEdge) return;
            if (_previewCts is not null && edge <= _pendingPreviewEdge) return;
        }
        else
        {
            _previewPageId = pageId;
            _previewEdge = 0;
            _pendingPreviewEdge = 0;
        }

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        _pendingPreviewEdge = edge;
        var token = cts.Token;

        _previewTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(220, token);
                var cached = cache.FindPreview(page, edge);
                var path = string.IsNullOrEmpty(cached)
                    ? PageImporter.RenderPreview(page, cache, edge, token)
                    : cached;
                token.ThrowIfCancellationRequested();
                RunOnUi(() =>
                {
                    if (!token.IsCancellationRequested && ReferenceEquals(_previewCts, cts)
                        && _selectedPage?.Id == pageId)
                    {
                        _previewEdge = edge;
                        _pendingPreviewEdge = 0;
                        PreviewImagePath = path;
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception)
            {
                // 高清渲染失败时继续显示已有缩略图。
            }
        }, token);
    }

    /// <summary>
    /// 挂载本批次共用的缩略图 / 预览缓存。重开批次或从本机归档恢复时先复用目录里已有的
    /// 缩略图；本机原图还在但尚未生成当前会话缩略图的页在后台补渲，再回填胶片条与主预览。
    /// 绝不触发 <see cref="ContentChanged"/>，以免只打开浏览历史归档就误写回磁盘。
    /// </summary>
    public void AttachThumbnailCache(PageThumbnailCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        _hydrationCts?.Cancel();
        _hydrationCts?.Dispose();
        _hydrationCts = null;
        _cache = cache;

        var missing = new List<PageItemViewModel>();
        foreach (var item in _allPages)
        {
            if (!string.IsNullOrEmpty(item.ThumbnailPath) && File.Exists(item.ThumbnailPath))
                continue;

            var cached = FindThumbnail(cache, item.Page);
            if (!string.IsNullOrEmpty(cached))
                item.ThumbnailPath = cached;
            else
                missing.Add(item);
        }

        if (_selectedPage is { } selected)
        {
            if (string.IsNullOrEmpty(PreviewImagePath) || !File.Exists(PreviewImagePath))
            {
                PreviewImagePath = selected.ThumbnailPath;
                RefreshPreviewPixelDimensions();
                TryAutoFit();
            }
            RequestHighResPreview();
        }

        if (missing.Count > 0)
            HydrateMissingThumbnails(cache, missing);
    }

    /// <summary>返回首页或关闭工作区时中止尚未完成的后台缩略图与高清预览任务。</summary>
    public void CancelBackgroundWork()
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _pendingPreviewEdge = 0;

        _hydrationCts?.Cancel();
        _hydrationCts?.Dispose();
        _hydrationCts = null;

        _matchCropCts?.Cancel();
        _matchCropCts?.Dispose();
        _matchCropCts = null;
    }

    internal async Task WaitForBackgroundWorkAsync()
    {
        try
        {
            await Task.WhenAll(_hydrationTask, _previewTask, _matchCropTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void RequestMatchRegionCropPreview()
    {
        _matchCropCts?.Cancel();
        _matchCropCts?.Dispose();
        _matchCropCts = null;

        var selected = _selectedPage;
        var region = Batch.MatchRegion;
        if (selected is null || !selected.HasAiMatchNote || region is not { IsUsable: true } ||
            string.IsNullOrWhiteSpace(selected.Page.SourcePath) || !File.Exists(selected.Page.SourcePath))
        {
            SelectedPageMatchCropPath = string.Empty;
            return;
        }

        var cropDir = _cache is not null
            ? Path.Combine(_cache.SessionDirectory, "match-crops")
            : Path.Combine(Path.GetTempPath(), "TeachCraft", "HomeworkMatchCrops");
        var keyRaw = $"{selected.Page.SourcePath}|{selected.Page.SourcePageNumber}|{region.X:F4}|{region.Y:F4}|{region.Width:F4}|{region.Height:F4}";
        var hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyRaw))[..6]).ToLowerInvariant();
        var cropPath = Path.Combine(cropDir, $"{selected.Id:N}_{hashHex}.png");

        if (File.Exists(cropPath))
        {
            SelectedPageMatchCropPath = cropPath;
            return;
        }

        var page = selected.Page;
        var pageId = selected.Id;
        var cts = new CancellationTokenSource();
        _matchCropCts = cts;
        var token = cts.Token;

        _matchCropTask = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                using var decoded = PageImageDecoder.DecodePage(page, RosterMatchOptions.MaxEdge, RosterMatchOptions.PdfDpi);
                token.ThrowIfCancellationRequested();
                using var cropped = GradingRegionCropper.Crop(decoded.Bitmap, region, RosterMatchOptions.MarginRatio, 760);
                token.ThrowIfCancellationRequested();

                Directory.CreateDirectory(cropDir);
                var tmpPath = $"{cropPath}.{Guid.NewGuid():N}.tmp";
                using (var data = cropped.Encode(SKEncodedImageFormat.Png, 100))
                using (var stream = File.Create(tmpPath))
                {
                    data.SaveTo(stream);
                }
                File.Move(tmpPath, cropPath, overwrite: true);

                RunOnUi(() =>
                {
                    if (!token.IsCancellationRequested && ReferenceEquals(_matchCropCts, cts) && _selectedPage?.Id == pageId)
                        SelectedPageMatchCropPath = cropPath;
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception)
            {
                // 局部裁剪失败时仅隐藏截图，不影响主预览和文字原因展示。
            }
        }, token);
    }

    private void HydrateMissingThumbnails(PageThumbnailCache cache, List<PageItemViewModel> missing)
    {
        _hydrationCts?.Cancel();
        _hydrationCts?.Dispose();
        var cts = new CancellationTokenSource();
        _hydrationCts = cts;
        var token = cts.Token;

        var selectedId = _selectedPage?.Id;
        var ordered = missing
            .Select(item => (item.Id, item.Page))
            .OrderByDescending(entry => entry.Id == selectedId)
            .ToList();

        _hydrationTask = Task.Run(() =>
        {
            foreach (var (pageId, page) in ordered)
            {
                if (token.IsCancellationRequested) break;
                if (string.IsNullOrWhiteSpace(page.SourcePath) || !File.Exists(page.SourcePath))
                    continue;

                try
                {
                    var thumbPath = FindThumbnail(cache, page);
                    if (string.IsNullOrEmpty(thumbPath))
                    {
                        using var decoded = PageImageDecoder.DecodePage(
                            page, 1600, GradingOptions.PdfDpi);
                        token.ThrowIfCancellationRequested();
                        thumbPath = cache.SaveThumbnail(
                            page.SourcePath, page.SourcePageNumber, decoded.Bitmap);
                    }

                    var resolvedPath = thumbPath;
                    RunOnUi(() =>
                    {
                        if (token.IsCancellationRequested || !ReferenceEquals(_hydrationCts, cts)) return;
                        var current = _allPages.FirstOrDefault(p => p.Id == pageId);
                        if (current is not null &&
                            (string.IsNullOrEmpty(current.ThumbnailPath) || !File.Exists(current.ThumbnailPath)))
                        {
                            current.ThumbnailPath = resolvedPath;
                        }

                        if (_selectedPage?.Id == pageId &&
                            (string.IsNullOrEmpty(PreviewImagePath) || !File.Exists(PreviewImagePath)))
                        {
                            PreviewImagePath = resolvedPath;
                            RefreshPreviewPixelDimensions();
                            TryAutoFit();
                        }
                    });
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception)
                {
                    // 单页源文件失效或解码失败只保留占位，不影响其余页。
                }
            }
        }, token);
    }

    private void RefreshPreviewPixelDimensions()
    {
        var page = _selectedPage?.Page;
        int width = 0;
        int height = 0;
        if (page is not null)
        {
            width = page.PixelWidth;
            height = page.PixelHeight;
            if (width <= 0 || height <= 0)
            {
                var (previewWidth, previewHeight) = ReadPngSize(_selectedPage!.ThumbnailPath);
                if (width <= 0) width = previewWidth;
                if (height <= 0) height = previewHeight;
            }
        }

        PreviewPixelWidth = width;
        PreviewPixelHeight = height;
        OnPropertyChanged(nameof(PreviewDisplayWidth));
        OnPropertyChanged(nameof(PreviewDisplayHeight));
    }

    private static (int Width, int Height) ReadPngSize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return (0, 0);
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[24];
            if (stream.Read(header) < 24) return (0, 0);
            if (header[0] != 0x89 || header[1] != 0x50 || header[2] != 0x4E || header[3] != 0x47)
                return (0, 0);
            var width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.Slice(16, 4));
            var height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.Slice(20, 4));
            return (width > 0 ? width : 0, height > 0 ? height : 0);
        }
        catch
        {
            return (0, 0);
        }
    }

    public void ZoomIn() => ZoomPercent = ZoomMath.Step(ZoomPercent, 1);
    public void ZoomOut() => ZoomPercent = ZoomMath.Step(ZoomPercent, -1);

    /// <summary>滚轮缩放：设置任意百分比（仍经 Clamp），不走预设阶梯，也不触发自动适应。</summary>
    public void SetZoomPercent(double percent) => ZoomPercent = ZoomMath.Clamp(percent);

    /// <summary>
    /// 首次选中页且拿到有效视口时，若页面在 100% 下宽于视口就自动适应一次。
    /// 之后（换页、改窗口大小）不再自动干预，避免覆盖老师手动调好的缩放。
    /// </summary>
    private void TryAutoFit()
    {
        if (!_autoFitPending) return;
        if (SelectedPage is null || PreviewPixelWidth <= 0 || PreviewViewportWidth <= 0) return;
        if (PreviewDisplayWidth > PreviewViewportWidth) ZoomToFit();
        _autoFitPending = false;
    }

    public void ZoomToFit() =>
        ZoomPercent = ZoomMath.Fit(PreviewPixelWidth, PreviewPixelHeight,
            PreviewViewportWidth, PreviewViewportHeight);

    // ----------------------------- 编辑（统一入口） -----------------------------

    private void RecordChange(string label, Action action)
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return;
        }

        _manualCoalescePageId = null; // 其它改动结束了人工批改的合并会话。

        var before = Batch.Capture();
        try
        {
            action();
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "修改批次"));
            return;
        }

        var after = Batch.Capture();
        if (before.Equals(after)) return; // 内容没变不入栈（滑块 / 重复点击连发）。

        _undo.Record(label, before, after);
        Refresh();
        RaiseUndoRedo();
    }

    // ----------------------------- 逐页复核与改判 -----------------------------

    public void OverrideVerdict(string questionId, GradingVerdict verdict)
    {
        if (SelectedPage is null)
        {
            SetStatus("请先选择一页作业。");
            return;
        }
        OverrideVerdict(SelectedPage.Id, questionId, verdict);
    }

    /// <summary>
    /// 复制整份字典、只替换该题，再经 SetGrading 换掉整份结果；绝不原地改 page.Grading。
    /// 新结果清掉 Unstable / NeedsManualReview / ReviewReason 并置 IsManual，改判即视为老师确认。
    /// </summary>
    public void OverrideVerdict(Guid pageId, string questionId, GradingVerdict verdict)
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return;
        }

        IReadOnlyDictionary<string, GradingResult>? old;
        try
        {
            old = Batch.GradingsOf(pageId);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "改判"));
            return;
        }

        if (old is null || !old.TryGetValue(questionId, out var current))
        {
            SetStatus($"本页没有第 {questionId} 题的批改结果。");
            return;
        }

        var next = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
        foreach (var (key, value) in old) next[key] = value;
        next[questionId] = current with
        {
            Verdict = verdict,
            Unstable = false,
            NeedsManualReview = false,
            ReviewReason = null,
            IsManual = true,
        };

        if (GradingsEqual(old, next)) return;

        RecordChange($"改判第 {questionId} 题", () => Batch.SetGrading(pageId, next));
        SetStatus($"第 {questionId} 题已改判为「{GradingVerdictOption.LabelFor(verdict)}」。");
    }

    /// <summary>只清除选中页的批改结果；绝不调用批次级的 ClearGradings。</summary>
    public void ClearSelectedPageGrading()
    {
        if (SelectedPage is null)
        {
            SetStatus("请先选择一页作业。");
            return;
        }
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return;
        }

        var pageId = SelectedPage.Id;
        var old = Batch.GradingsOf(pageId);
        if (old is null || old.Count == 0)
        {
            SetStatus("本页还没有批改结果。");
            return;
        }

        RecordChange("清除本页批改", () =>
            Batch.SetGrading(pageId, new Dictionary<string, GradingResult>(StringComparer.Ordinal)));
        SetStatus("已清除本页批改结果。");
    }

    private static bool GradingsEqual(
        IReadOnlyDictionary<string, GradingResult> left,
        IReadOnlyDictionary<string, GradingResult> right)
    {
        if (left.Count != right.Count) return false;
        foreach (var (key, value) in left)
            if (!right.TryGetValue(key, out var other) ||
                !EqualityComparer<GradingResult>.Default.Equals(value, other))
                return false;
        return true;
    }

    private void RefreshGradingQuestions()
    {
        GradingQuestions.Clear();
        if (_selectedPage?.Page.Grading is { Count: > 0 } grading)
        {
            foreach (var pair in grading.OrderBy(p => p.Key, QuestionIdOrder))
            {
                if (_showOnlyNeedsManualReview && !pair.Value.NeedsManualReview) continue;
                var questionId = pair.Key;
                var selected = string.Equals(questionId, _selectedGradingQuestionId, StringComparison.Ordinal);
                GradingQuestions.Add(new GradingQuestionRowViewModel(
                    questionId, pair.Value, verdict => OverrideVerdict(questionId, verdict), selected));
            }
        }

        if (_selectedGradingQuestionId is not null &&
            GradingQuestions.All(q => !string.Equals(q.QuestionId, _selectedGradingQuestionId, StringComparison.Ordinal)))
        {
            _selectedGradingQuestionId = null;
            OnPropertyChanged(nameof(SelectedGradingQuestionId));
        }

        OnPropertyChanged(nameof(HasGradingQuestions));
        OnPropertyChanged(nameof(ShowGradingEmptyState));
        OnPropertyChanged(nameof(GradingEmptyText));
        OnPropertyChanged(nameof(ShowManualReviewEmptyState));
        OnPropertyChanged(nameof(SelectedPageManualReviewCount));
        OnPropertyChanged(nameof(SelectedPageManualReviewSummary));
        OnPropertyChanged(nameof(SelectedPageGradingBreakdown));
        OnPropertyChanged(nameof(SelectedPageOtherCount));
        OnPropertyChanged(nameof(SelectedPageGradingHeadline));
        OnPropertyChanged(nameof(ManualReviewQuestionCount));
        OnPropertyChanged(nameof(ManualReviewSummary));
        OnPropertyChanged(nameof(HasSelectedPageGrading));
        RebuildManualReviewQueue();
        OnPropertyChanged(nameof(PendingManualQuestionHint));
    }

    /// <summary>
    /// 判断点击目标学生是否会改变一页已有批改结果的归属：
    /// 仅在编辑态、目标学生未交齐、有选中页、选中页当前不属于该学生且存在有效批改结果时返回 true
    /// （同时覆盖直接跨学生改匹配与先撤回再匹配已有批改页）。
    /// </summary>
    public bool ShouldConfirmRematch(StudentRowViewModel? student)
    {
        if (student is null || Batch.State != HomeworkBatchState.Editing || student.IsComplete) return false;
        if (SelectedPage is null) return false;
        if (SelectedPage.Page.StudentId == student.Id) return false;
        return SelectedPage.Page.Grading is { Count: > 0 };
    }

    public void MatchStudent(StudentRowViewModel student)
    {
        if (student.IsComplete)
        {
            // 已交齐的学生不再接受新页；点它是为了查看并撤回。
            SelectedStudent = student;
            ShowAllPages = true;
            SetStatus($"「{student.Name}」已交齐 {student.PageCount} 页，可在下方撤回某一页。");
            return;
        }

        if (SelectedPage is null)
        {
            SetStatus("请先选择一页作业。");
            return;
        }

        if (SelectedPage.Page.StudentId == student.Id && SelectedPage.Page.MatchSuggestion is null)
            return;

        var pageId = SelectedPage.Id;
        var currentIndex = SelectedPage.Page.Index;
        var studentId = student.Id;
        var studentName = student.Name;

        RecordChange($"匹配 {studentName}", () => Batch.Rematch(pageId, studentId));
        if (Batch.State != HomeworkBatchState.Editing) return;

        // 自动前进到下一张未匹配的页：先找 Index 更大的，没有就回到开头。
        var pending = _allPages.Where(p => p.Page.StudentId is null).OrderBy(p => p.Page.Index).ToList();
        var next = pending.FirstOrDefault(p => p.Page.Index > currentIndex) ?? pending.FirstOrDefault();
        SetSelectedPage(next);
    }

    public void UnmatchSelected()
    {
        if (SelectedPage is null)
        {
            SetStatus("请先选择一页作业。");
            return;
        }
        var pageId = SelectedPage.Id;
        RecordChange("取消匹配", () => Batch.Unmatch(pageId));
    }

    /// <summary>撤回某一页的匹配；该页回到待处理，学生退回「未匹配」。</summary>
    public void UnmatchPage(PageItemViewModel page)
    {
        var studentId = page.Page.StudentId;
        RecordChange("撤回匹配", () => Batch.Unmatch(page.Id));
        if (studentId.HasValue)
            SelectedStudent = _allStudents.FirstOrDefault(s => s.Id == studentId.Value);
    }

    /// <summary>撤回某学生名下全部页的匹配（同时清理该生已生成的作文评价页）。</summary>
    public void UnmatchStudent(StudentRowViewModel student)
    {
        var origPages = Batch.OriginalPagesOf(student.Id).ToList();
        var evalPages = Batch.EssayEvaluationPagesOf(student.Id).ToList();
        if (origPages.Count == 0 && evalPages.Count == 0)
        {
            SetStatus($"「{student.Name}」还没有匹配的页。");
            return;
        }

        RecordChange($"撤回 {student.Name} 的全部页", () =>
        {
            if (evalPages.Count > 0) Batch.RemoveStudentEssayEvaluationPages(student.Id);
            foreach (var page in origPages) Batch.Unmatch(page.Id);
        });
        SelectedStudent = _allStudents.FirstOrDefault(s => s.Id == student.Id);
        SetStatus($"已撤回「{student.Name}」的 {origPages.Count} 页匹配。");
    }

    public void DeleteSelectedPage()
    {
        if (SelectedPage is null)
        {
            SetStatus("请先选择一页作业。");
            return;
        }
        var pageId = SelectedPage.Id;
        var index = SelectedPage.Page.Index;
        RecordChange("删除页", () => Batch.DeletePage(pageId));
        if (Batch.State != HomeworkBatchState.Editing) return;

        // 选中补上来的那一页；删的是末页则退到新的末页。
        var next = _allPages.FirstOrDefault(p => p.Page.Index == index) ?? _allPages.LastOrDefault();
        SetSelectedPage(next);
    }

    public void MoveSelectedPage(int delta)
    {
        if (SelectedPage is null)
        {
            SetStatus("请先选择一页作业。");
            return;
        }
        var pageId = SelectedPage.Id;
        RecordChange("移动页", () => Batch.MovePage(pageId, delta));
    }

    public void Undo()
    {
        _manualCoalescePageId = null;
        if (!_undo.CanUndo) return;
        var target = _undo.Undo(Batch.Capture());
        if (target is null) return;
        try
        {
            Batch.Restore(target);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "撤销"));
            return;
        }
        Refresh();
        RaiseUndoRedo();
    }

    public void Redo()
    {
        _manualCoalescePageId = null;
        if (!_undo.CanRedo) return;
        var target = _undo.Redo(Batch.Capture());
        if (target is null) return;
        try
        {
            Batch.Restore(target);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "重做"));
            return;
        }
        Refresh();
        RaiseUndoRedo();
    }

    // ----------------------------- 名单 -----------------------------

    /// <summary>统计重导名单前会被清空的已匹配页数、有效批改页数（忽略空字典）与老师人工改判处数。</summary>
    public (int MatchedPages, int GradedPages, int ManualOverrides) InspectRosterReplaceImpact()
    {
        var matchedPages = Batch.Pages.Count(p => p.StudentId is not null);
        var gradedPages = Batch.Pages.Count(p => p.Grading is { Count: > 0 });
        var manualOverrides = Batch.Pages
            .Where(p => p.Grading is { Count: > 0 })
            .Sum(p => p.Grading!.Values.Count(g => g.IsManual));
        return (matchedPages, gradedPages, manualOverrides);
    }

    public void ApplyRoster(RosterImportResult result)
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return;
        }
        var gradedPages = Batch.Pages.Count(p => p.Grading is { Count: > 0 });
        var previousLink = Batch.RosterLink;
        try
        {
            Batch.LoadRoster(result.Classes, result.Students);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "导入名单"));
            return;
        }

        // 文件 / 共享名单导入的名单不再对应名单库里的任何一版：引用必须解除。
        ClearLinkReference(previousLink);
        NotifyLinkChanged();
        RefreshRosterLinkState();

        // 学生 Id 全部换新，旧快照无法 Restore——清空撤销栈，不记假撤销。
        _undo.Clear();
        _manualCoalescePageId = null;
        LastGradingSummary = null;
        Refresh();
        RaiseUndoRedo();
        SetStatus(RosterSummary(result.Students.Count, result.Classes.Count, result.Warnings, result.SkippedRows)
                  + " " + RosterReloadNotice(gradedPages));
    }

    public void ApplyPaste(RosterPasteResult result)
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return;
        }
        var gradedPages = Batch.Pages.Count(p => p.Grading is { Count: > 0 });
        var previousLink = Batch.RosterLink;
        try
        {
            Batch.LoadRoster(result.Classes, result.Students);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "导入名单"));
            return;
        }

        // 粘贴导入的名单同样不再对应名单库里的任何一版：引用必须解除。
        ClearLinkReference(previousLink);
        NotifyLinkChanged();
        RefreshRosterLinkState();

        _undo.Clear();
        _manualCoalescePageId = null;
        LastGradingSummary = null;
        Refresh();
        RaiseUndoRedo();
        SetStatus(PasteSummary(result.Students.Count, result.Classes.Count, result.Errors)
                  + " " + RosterReloadNotice(gradedPages));
    }

    // ----------------------------- 名单库 -----------------------------

    /// <summary>本批次接的名单库；没接（走查 / 测试）时为 null，界面与视图模型都不碰名单库文件。</summary>
    public IRosterLibraryStore? Library => _library;

    /// <summary>当前名单引用的名单库版本；null 表示名单不是从名单库来的。</summary>
    public RosterLink? RosterLink => Batch.RosterLink;

    public bool HasRosterLink => Batch.RosterLink is not null;

    public string RosterLinkSummary => Batch.RosterLink is null
        ? string.Empty
        : $"名单库「{Batch.RosterLink.RosterName}」第 {Batch.RosterLink.Revision} 版";

    /// <summary>名单库里确实有比当前引用更新的版本，可以升级。</summary>
    public bool CanUpgradeRoster => _canUpgradeRoster;

    public string RosterUpgradeHint => _rosterUpgradeHint;

    public bool HasRosterUpgradeHint => _rosterUpgradeHint.Length > 0;

    /// <summary>
    /// 套用名单库里的某个版本：名单整体换掉（与导入名单同一条路，清空匹配与撤销栈），
    /// 并记下引用的是哪一版。名单库里的版本是空的时不改动任何东西——绝不悄悄把现有名单清空。
    /// </summary>
    public void ApplyLibraryRoster(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return;
        }

        if (snapshot.Entries.Count == 0)
        {
            SetStatus("名单库里这份名单是空的，没有套用。");
            return;
        }

        RosterImportResult result;
        try
        {
            result = HomeworkRosterLibrary.ToRosterImportResult(snapshot);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "从名单库选择名单"));
            return;
        }

        var previousLink = Batch.RosterLink;
        var gradedPages = Batch.Pages.Count(p => p.Grading is { Count: > 0 });
        try
        {
            Batch.LoadRoster(result.Classes, result.Students);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "从名单库选择名单"));
            return;
        }

        SetLink(snapshot.ToLink(), previousLink);

        // 学生 Id 全部换新，旧快照无法 Restore——清空撤销栈，不记假撤销。
        _undo.Clear();
        _manualCoalescePageId = null;
        LastGradingSummary = null;
        Refresh();
        RaiseUndoRedo();

        var warnings = HomeworkRosterLibrary.DroppedFieldsWarning(snapshot.Entries) is { } dropped
            ? new[] { dropped }
            : Array.Empty<string>();
        SetStatus($"已套用{RosterLinkSummary}。"
                  + RosterSummary(result.Students.Count, result.Classes.Count, warnings, 0)
                  + " " + RosterReloadNotice(gradedPages));
    }

    /// <summary>
    /// 把当前名单存入名单库之后调用：名单本身不变，只把引用改到刚存下的那一版。
    /// </summary>
    public void LinkLibraryRoster(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return;
        }

        if (Batch.Students.Count == 0)
        {
            SetStatus("当前没有名单，没有可存入名单库的内容。");
            return;
        }

        SetLink(snapshot.ToLink());
        Refresh(); // 触发 ContentChanged：2 秒自动保存把引用写进本机归档。
        SetStatus($"已存入名单库：「{snapshot.Name}」第 {snapshot.Revision} 版。");
    }

    /// <summary>
    /// 套用老师确认过的升级方案：延续的学生保留原有身份（页匹配还在），移除的连同页匹配一起删掉，新增的补进来。
    /// 方案不完整（没覆盖到每一位学生）时整份拒绝，当前名单保持原样。
    /// </summary>
    public void ApplyRosterUpgrade(RosterSnapshot target, RosterUpgradePlan plan)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(plan);

        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return;
        }

        if (Batch.RosterLink is not { } link || !link.IsSameRoster(target.RosterId))
        {
            SetStatus("当前名单不是从名单库的这份名单来的，没有升级。");
            return;
        }

        int unmatched;
        try
        {
            unmatched = Batch.ApplyRosterUpgrade(target, plan);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "升级名单"));
            return;
        }

        // 被移除的学生已不存在，旧快照里的学生 Id Restore 必然拒绝——清空撤销栈，不记假撤销。
        _undo.Clear();
        _manualCoalescePageId = null;
        LastGradingSummary = null;
        SetLink(target.ToLink());
        Refresh();
        RaiseUndoRedo();

        var tail = unmatched > 0
            ? $" 有 {unmatched} 页因学生被移除而失去匹配，请重新匹配。"
            : string.Empty;
        SetStatus($"已升级到第 {target.Revision} 版：{plan.Describe()}。{tail}".TrimEnd());
    }

    /// <summary>
    /// 重新看一眼名单库：有没有更新的版本、这份名单还在不在。只读，不写任何文件。
    /// </summary>
    public void RefreshRosterLinkState()
    {
        var hint = string.Empty;
        var canUpgrade = false;

        if (_library is not null && Batch.RosterLink is { } link)
        {
            try
            {
                if (_library.IsMissing(link))
                {
                    hint = "名单库里已经没有这份名单；当前名单不受影响，只是不能再升级。";
                }
                else if (_library.HasNewerRevision(link))
                {
                    canUpgrade = true;
                    hint = "名单库里有更新的版本，可以升级。";
                }
            }
            catch (Exception)
            {
                // 读名单库失败不影响当前名单：不给提示，也不假装能升级。
                hint = string.Empty;
                canUpgrade = false;
            }
        }

        if (!string.Equals(_rosterUpgradeHint, hint, StringComparison.Ordinal))
        {
            _rosterUpgradeHint = hint;
            OnPropertyChanged(nameof(RosterUpgradeHint));
            OnPropertyChanged(nameof(HasRosterUpgradeHint));
        }

        if (_canUpgradeRoster != canUpgrade)
        {
            _canUpgradeRoster = canUpgrade;
            OnPropertyChanged(nameof(CanUpgradeRoster));
        }
    }

    private void SetLink(RosterLink? link, RosterLink? previous = null)
    {
        previous ??= Batch.RosterLink;
        Batch.SetRosterLink(link);

        if (_library is not null)
        {
            if (previous is not null && (link is null || !previous.IsSameRoster(link.RosterId)))
                _library.ClearReference(HomeworkRosterLibrary.AppKey, previous.RosterId);
            if (link is not null)
                _library.ReportReference(link, HomeworkRosterLibrary.AppKey);
        }

        NotifyLinkChanged();
        RefreshRosterLinkState();
    }

    private void ReportLink()
    {
        if (_library is not null && Batch.RosterLink is { } link)
            _library.ReportReference(link, HomeworkRosterLibrary.AppKey);
    }

    private void ClearLinkReference(RosterLink? previous)
    {
        if (_library is not null && previous is not null)
            _library.ClearReference(HomeworkRosterLibrary.AppKey, previous.RosterId);
    }

    private void NotifyLinkChanged()
    {
        OnPropertyChanged(nameof(RosterLink));
        OnPropertyChanged(nameof(HasRosterLink));
        OnPropertyChanged(nameof(RosterLinkSummary));
    }

    // ----------------------------- 导入页 -----------------------------

    public bool ImportImages(
        IReadOnlyList<string> paths,
        PageThumbnailCache cache,
        IProgress<int>? progress,
        CancellationToken token)
    {
        try
        {
            var added = PageImporter.ImportImages(Batch, paths, cache, progress, token, out var warnings);
            _cache = cache;
            Refresh();
            SetStatus(ImportSummary(added.Count, warnings));
            return true;
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "导入图片"));
            return false;
        }
    }

    public bool ImportPdf(
        string path,
        PageThumbnailCache cache,
        int previewDpi,
        IProgress<int>? progress,
        CancellationToken token)
    {
        try
        {
            var added = PageImporter.ImportPdf(Batch, path, cache, previewDpi, progress, token, out var warnings);
            _cache = cache;
            Refresh();
            SetStatus(ImportSummary(added.Count, warnings));
            return true;
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "导入 PDF"));
            return false;
        }
    }

    // ----------------------------- 填涂识别 -----------------------------

    /// <summary>进入框选模式：草稿先填入当前页的有效区域，方便在旧区域上微调。</summary>
    public void StartFillInRegionSelection()
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改填涂区。");
            return;
        }

        DraftMatchRegion = null; // 两套框选共用同一个预览面，进填涂框选就退出匹配框选。
        IsSelectingMatchRegion = false;
        DraftFillInRegion = SelectedPage is null ? null : Batch.EffectiveFillInRegion(SelectedPage.Page);
        ApplyRegionPerPage = false;
        IsSelectingFillInRegion = true;
        SetStatus("在预览上拖动框选填涂数字格，完成后点「应用」。");
    }

    /// <summary>把草稿写回：勾选「仅本页」时只写当前页覆盖，否则写批次级区域。</summary>
    public void ApplyFillInRegion(bool perPage)
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改填涂区。");
            return;
        }

        if (DraftFillInRegion is null || !DraftFillInRegion.IsUsable)
        {
            SetStatus("请先框选一个有效的填涂区域。");
            return;
        }

        var region = DraftFillInRegion.Clamp();
        if (perPage && SelectedPage is not null)
        {
            try
            {
                Batch.SetPageFillInRegionOverride(SelectedPage.Id, region);
            }
            catch (HomeworkException ex)
            {
                SetStatus(ErrorText.Describe(ex, "应用填涂区"));
                return;
            }
            SetStatus("填涂区已应用到本页。");
        }
        else
        {
            try
            {
                Batch.SetFillInRegion(region);
            }
            catch (HomeworkException ex)
            {
                SetStatus(ErrorText.Describe(ex, "应用填涂区"));
                return;
            }
            SetStatus("填涂区已应用到全部页。");
        }

        IsSelectingFillInRegion = false;
        OnPropertyChanged(nameof(FillInRegion));
        OnPropertyChanged(nameof(FillInRegionSummary));
        Refresh();
    }

    public void CancelFillInRegion()
    {
        DraftFillInRegion = null;
        IsSelectingFillInRegion = false;
        SetStatus("已取消框选。");
    }

    /// <summary>清除批次区域与所有单页覆盖；区域不进撤销快照，故不记撤销步。</summary>
    public void ClearFillInRegion()
    {
        try
        {
            Batch.ClearAllFillInRegions();
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "清除填涂区"));
            return;
        }
        DraftFillInRegion = null;
        IsSelectingFillInRegion = false;
        OnPropertyChanged(nameof(FillInRegion));
        OnPropertyChanged(nameof(FillInRegionSummary));
        Refresh();
        SetStatus("已清除填涂区（含所有单页覆盖）。");
    }

    /// <summary>
    /// 逐页识别填涂并按学号唯一匹配。先算后写：全部页处理完且未取消才一次性写入，
    /// 整次运行只记一步撤销。检测失败 / 歧义 / 无匹配 / 已交齐的页只写识别原因，不写匹配。
    /// </summary>
    public async Task RunFillInRecognitionAsync(
        IProgress<int>? progress = null, CancellationToken token = default)
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能识别。");
            return;
        }

        var targets = Batch.Pages
            .Where(p => p.StudentId is null && p.Kind != HomeworkPageKind.EssayEvaluation)
            .OrderBy(p => p.Index)
            .ToList();
        if (targets.Count == 0)
        {
            SetStatus("没有待识别的页。");
            return;
        }

        var columns = Batch.FillInColumns ?? Batch.AutoColumns();
        if (columns < FillInOptions.MinColumns || columns > FillInOptions.MaxColumns)
        {
            SetStatus($"填涂列数 {columns} 无效，请重新设置。");
            return;
        }

        var classNames = Batch.Classes.ToDictionary(c => c.Id, c => c.Name);
        var expected = Batch.ExpectedPagesPerStudent;
        var assigned = new Dictionary<Guid, int>();
        var results = new List<(Guid PageId, PageRecognition Recognition, Guid? StudentId)>();

        await Task.Run(() =>
        {
            for (var i = 0; i < targets.Count; i++)
            {
                if (token.IsCancellationRequested) break;

                var page = targets[i];
                var now = DateTimeOffset.Now;
                var region = Batch.EffectiveFillInRegion(page);

                if (region is null || !region.IsUsable)
                {
                    results.Add((page.Id, new PageRecognition(
                        RecognitionMethod.FillIn, string.Empty, 0, "未设置填涂区", now), null));
                    progress?.Report((i + 1) * 100 / targets.Count);
                    continue;
                }

                FillInDetectionResult detection;
                try
                {
                    using var decoded = PageImageDecoder.DecodePage(
                        page, FillInOptions.RecognitionLongEdge, FillInOptions.PdfRecognitionDpi);
                    detection = _fillInEngine.Detect(decoded.Bitmap, region, columns);
                }
                catch (Exception ex)
                {
                    results.Add((page.Id, new PageRecognition(
                        RecognitionMethod.FillIn, string.Empty, 0, ErrorText.Describe(ex, "识别"), now), null));
                    progress?.Report((i + 1) * 100 / targets.Count);
                    continue;
                }

                var digits = string.Concat(detection.Digits.Select(d => d.ToString()));
                if (!detection.Succeeded)
                {
                    results.Add((page.Id, new PageRecognition(
                        RecognitionMethod.FillIn, digits, 0, detection.FailureReason, now), null));
                    progress?.Report((i + 1) * 100 / targets.Count);
                    continue;
                }

                var resolution = FillInNumberResolver.Resolve(digits, Batch.Students, classNames);
                Guid? matchedStudent = null;
                string? matchFailure = null;
                if (resolution.Status == FillInNumberStatus.Matched && resolution.StudentId.HasValue)
                {
                    var studentId = resolution.StudentId.Value;
                    var already = Batch.OriginalPagesOf(studentId).Count
                                  + (assigned.TryGetValue(studentId, out var n) ? n : 0);
                    if (already < expected)
                    {
                        matchedStudent = studentId;
                        assigned[studentId] = (assigned.TryGetValue(studentId, out var m) ? m : 0) + 1;
                    }
                    else
                    {
                        matchFailure = $"该生已交齐 {expected} 页";
                    }
                }
                else
                {
                    matchFailure = resolution.FailureReason;
                }

                results.Add((page.Id, new PageRecognition(
                    RecognitionMethod.FillIn, digits, 1, null, now, matchFailure), matchedStudent));
                progress?.Report((i + 1) * 100 / targets.Count);
            }
        });

        if (token.IsCancellationRequested)
        {
            SetStatus("已取消，未改动。");
            return;
        }

        var matched = 0;
        RecordChange("识别填涂", () =>
        {
            foreach (var (pageId, recognition, studentId) in results)
            {
                Batch.SetRecognition(pageId, recognition);
                if (!studentId.HasValue) continue;
                // 双保险：绝不覆盖已有匹配，也不给已交齐的学生加页。
                var page = Batch.Pages.FirstOrDefault(p => p.Id == pageId);
                if (page is null || page.StudentId is not null) continue;
                if (Batch.OriginalPagesOf(studentId.Value).Count >= expected) continue;
                Batch.Match(pageId, studentId.Value);
                matched++;
            }
        });

        SetStatus($"识别完成：{matched} 页匹配，{results.Count - matched} 页待处理。");
    }

    // ----------------------------- 提交 / 放弃 / 导出 -----------------------------

    public bool CanReopenForEditing => Batch.State == HomeworkBatchState.Committed;

    public bool IsCommitted => Batch.State == HomeworkBatchState.Committed;

    public bool CanOpenReport => Batch.Pages.Any(p => p.Kind != HomeworkPageKind.EssayEvaluation && p.Grading is { Count: > 0 })
                                 || (IsCommitted && Batch.Pages.Count > 0);

    public void ReopenForEditing()
    {
        if (Batch.State != HomeworkBatchState.Committed) return;
        try
        {
            Batch.ReopenForEditing();
            Refresh();
            RaiseUndoRedo();
            SetStatus("已重新打开批次编辑，可以继续补批超时题、改判或重新导出。");
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "重新打开编辑"));
        }
    }

    public void MarkCommitted()
    {
        try
        {
            Batch.Commit();
            Refresh();
            RaiseUndoRedo();
            SetStatus("批次已提交，可以导出了。");
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "提交批次"));
        }
    }

    public void Abandon()
    {
        if (Batch.State == HomeworkBatchState.Editing)
        {
            try
            {
                Batch.Abandon();
            }
            catch (HomeworkException ex)
            {
                SetStatus(ErrorText.Describe(ex, "放弃批次"));
                return;
            }
        }

        _undo.Clear();
        _manualCoalescePageId = null;
        _allPages.Clear();
        _allStudents.Clear();
        PendingPages.Clear();
        MatchedPages.Clear();
        VisiblePages.Clear();
        Students.Clear();
        StudentPages.Clear();
        ClassFilters.Clear();
        QuestionMajorQuestions.Clear();
        QuestionMajorCards.Clear();
        _questionMajorAllCards.Clear();
        _selectedQuestionMajorQuestionId = null;
        _selectedQuestionMajorCard = null;
        _questionMajorPage = 1;
        _selectedPage = null;
        _selectedStudent = null;
        _selectedClassFilter = null;
        _selectedGradingQuestionId = null;
        _isReviewPanelExpanded = false;
        _lastGradingSummary = null;
        _canvasGradingItems = [];
        BatchHotspots.Clear();
        ProgressRows.Clear();
        ProgressClassFilters.Clear();
        _progressAllRows.Clear();
        _isProgressView = false;
        _progressClassFilter = null;
        _progressSearchText = string.Empty;
        OnPropertyChanged(nameof(SelectedPage));
        OnPropertyChanged(nameof(SelectedStudent));
        OnPropertyChanged(nameof(SelectedClassFilter));
        OnPropertyChanged(nameof(SelectedGradingQuestionId));
        OnPropertyChanged(nameof(IsReviewPanelExpanded));
        OnPropertyChanged(nameof(LastGradingSummary));
        OnPropertyChanged(nameof(HasGradingCompletionSummary));
        OnPropertyChanged(nameof(CanvasGradingItems));
        OnPropertyChanged(nameof(HasBatchHotspots));
        OnPropertyChanged(nameof(BatchGradingBreakdown));
        OnPropertyChanged(nameof(BatchOtherCount));
        OnPropertyChanged(nameof(BatchAccuracyText));
        OnPropertyChanged(nameof(IsProgressView));
        OnPropertyChanged(nameof(ProgressClassFilter));
        OnPropertyChanged(nameof(ProgressSearchText));
        OnPropertyChanged(nameof(ShowProgressEmptyState));
        OnPropertyChanged(nameof(ShowProgressNotGradedState));
        OnPropertyChanged(nameof(ShowProgressTable));
        OnPropertyChanged(nameof(ShowProgressFilterEmptyState));
        OnPropertyChanged(nameof(ProgressSummary));
        CancelBackgroundWork();
        PreviewImagePath = string.Empty;
        RefreshPreviewPixelDimensions();
        RaiseDerived();
        RaiseUndoRedo();
        ContentChanged?.Invoke(this, EventArgs.Empty); // 放弃不走 Refresh，这里单独通知状态变化。
        AbandonRequested?.Invoke(this, EventArgs.Empty);
    }

    public HomeworkExportPlan BuildExportPlan(
        HomeworkExportOptions options,
        IFileProbe probe,
        DateTime? now = null)
    {
        try
        {
            return HomeworkExportPlanner.Build(Batch, options, probe, now);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "生成导出计划"));
            throw;
        }
    }

    public void SetStatus(string text) => RunOnUi(() => StatusText = text);

    // ----------------------------- 刷新与筛选 -----------------------------

    internal Action<Action>? DispatchToUiOverride { get; set; }

    private void RunOnUi(Action action)
    {
        if (DispatchToUiOverride is { } overrideDispatch)
        {
            overrideDispatch(action);
            return;
        }
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(action);
        else
            action();
    }

    private int _refreshQueued;

    private void Refresh()
    {
        if (DispatchToUiOverride is null && Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                RefreshCore();
            }, DispatcherPriority.Background);
            return;
        }
        RunOnUi(RefreshCore);
    }

    private void RefreshCore()
    {
        var oldPageId = _selectedPage?.Id;
        var oldStudentId = _selectedStudent?.Id;
        var oldFilterId = _selectedClassFilter?.ClassId;

        var studentById = Batch.Students.ToDictionary(s => s.Id);
        var classNameById = Batch.Classes.ToDictionary(c => c.Id, c => c.Name);
        var classOrder = Batch.Classes.Select((c, i) => (c.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var duplicateNames = Batch.Students
            .GroupBy(s => (s.ClassId, s.Name))
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

        var existingThumbs = _allPages
            .Where(p => !string.IsNullOrEmpty(p.ThumbnailPath) && File.Exists(p.ThumbnailPath))
            .ToDictionary(p => p.Id, p => p.ThumbnailPath);

        _allPages = Batch.Pages
            .OrderBy(p => p.Index)
            .Select(p =>
            {
                // 上面已确认存在，直接复用已知路径，避免每页两次 File.Exists 与目录枚举。
                var thumb = existingThumbs.TryGetValue(p.Id, out var preserved)
                    ? preserved
                    : FindThumbnail(_cache, p);
                return new PageItemViewModel(
                    p,
                    p.StudentId.HasValue && studentById.TryGetValue(p.StudentId.Value, out var s) ? s : null,
                    thumb);
            })
            .ToList();

        var pageCountByStudent = new Dictionary<Guid, int>();
        foreach (var page in Batch.Pages)
        {
            if (page.Kind == HomeworkPageKind.EssayEvaluation) continue;
            if (page.StudentId is not Guid sid) continue;
            pageCountByStudent[sid] = pageCountByStudent.TryGetValue(sid, out var count) ? count + 1 : 1;
        }

        _allStudents = Batch.Students
            .Select((s, rosterIndex) => (s, rosterIndex))
            .OrderBy(x => classOrder.TryGetValue(x.s.ClassId, out var ci) ? ci : int.MaxValue)
            .ThenBy(x => x.rosterIndex)
            .Select(x => new StudentRowViewModel(
                x.s,
                classNameById.TryGetValue(x.s.ClassId, out var cn) ? cn : string.Empty,
                pageCountByStudent.TryGetValue(x.s.Id, out var pageCount) ? pageCount : 0,
                Batch.ExpectedPagesPerStudent,
                duplicateNames.Contains((x.s.ClassId, x.s.Name))))
            .ToList();

        PendingPages.Clear();
        foreach (var page in _allPages.Where(p => p.Page.StudentId is null)) PendingPages.Add(page);

        MatchedPages.Clear();
        foreach (var page in _allPages.Where(p => p.Page.StudentId is not null)) MatchedPages.Add(page);

        ClassFilters.Clear();
        ClassFilters.Add(new ClassFilterItemViewModel(null));
        foreach (var cls in Batch.Classes) ClassFilters.Add(new ClassFilterItemViewModel(cls));
        _selectedClassFilter = ClassFilters.FirstOrDefault(f => f.ClassId == oldFilterId) ?? ClassFilters[0];
        OnPropertyChanged(nameof(SelectedClassFilter));

        ApplyPageFilter();
        ApplyStudentFilter();

        SetSelectedPage(oldPageId is null ? null : _allPages.FirstOrDefault(p => p.Id == oldPageId));
        _selectedStudent = oldStudentId is null ? null : _allStudents.FirstOrDefault(s => s.Id == oldStudentId);
        OnPropertyChanged(nameof(SelectedStudent));
        OnPropertyChanged(nameof(HasSelectedStudent));
        OnPropertyChanged(nameof(SelectedStudentPagesTitle));
        RefreshStudentPages();

        // 按题批的题目进度与卡片流都来自批次状态；任何一侧的改动经 Refresh 立刻反映到这里。
        RebuildQuestionMajorQuestions();
        RebuildQuestionMajorCards(_selectedQuestionMajorCard?.PageId, resetSelection: false);

        // 班级进度表的行同样来自批次状态；换模板由 ConfigureGrading / SelectedGradingTemplate 触发。
        RebuildProgressRows();

        // 总控 Agent 补批、改判或撤销后同步重算完成横幅计数（防止仍停留在旧的「请求超时 N」）。
        RefreshLastGradingSummary();

        RaiseDerived();
        if (!_suppressContentChanged)
            ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshStudentPages()
    {
        StudentPages.Clear();
        if (_selectedStudent is null) return;
        foreach (var page in _allPages.Where(p => p.Page.StudentId == _selectedStudent.Id).OrderBy(p => p.Page.Index))
            StudentPages.Add(page);
    }

    private void ApplyPageFilter()
    {
        VisiblePages.Clear();
        var source = _showOnlyNeedsManualReview
            ? _allPages.Where(p => p.ManualReviewQuestionCount > 0)
            : _showOnlyAiMatchNotes
                ? _allPages.Where(p => p.HasAiMatchNote)
                : ShowAllPages
                    ? _allPages
                    : _allPages.Where(p => p.Page.StudentId is null);
        foreach (var page in source.DistinctBy(p => p.Page.Id)) VisiblePages.Add(page);
        OnPropertyChanged(nameof(ShowPageFilterEmptyState));
        OnPropertyChanged(nameof(PageFilterEmptyText));
    }

    private void ApplyStudentFilter()
    {
        Students.Clear();
        IEnumerable<StudentRowViewModel> query = _allStudents;

        if (_selectedClassFilter?.ClassId is Guid classId)
            query = query.Where(s => s.Student.ClassId == classId);
        query = _studentFilter switch
        {
            StudentFilter.Unmatched => query.Where(s => !s.IsComplete),
            StudentFilter.Matched => query.Where(s => s.IsComplete),
            _ => query,
        };
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var q = SearchText.Trim();
            query = query.Where(s =>
                s.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Number.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.ClassName.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var student in query) Students.Add(student);
    }

    private void RaiseDerived()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(LeftHeader));
        OnPropertyChanged(nameof(LeftHeaderEyebrow));
        OnPropertyChanged(nameof(HasPages));
        OnPropertyChanged(nameof(HasRoster));
        OnPropertyChanged(nameof(HasAnyGrading));
        OnPropertyChanged(nameof(HasTemplate));
        OnPropertyChanged(nameof(IsGradingEnabled));
        OnPropertyChanged(nameof(IsAiMatchingEnabled));
        OnPropertyChanged(nameof(AiServiceStatusText));
        OnPropertyChanged(nameof(AnnotationSummaryText));
        OnPropertyChanged(nameof(AiMatchingInlineHint));
        OnPropertyChanged(nameof(ShowAiMatchingInlineHint));
        OnPropertyChanged(nameof(GradingInlineHint));
        OnPropertyChanged(nameof(ShowGradingInlineHint));
        OnPropertyChanged(nameof(IsFlowStep1Current));
        OnPropertyChanged(nameof(IsFlowStep1Done));
        OnPropertyChanged(nameof(IsFlowStep2Current));
        OnPropertyChanged(nameof(IsFlowStep2Done));
        OnPropertyChanged(nameof(IsFlowStep3Current));
        OnPropertyChanged(nameof(IsFlowStep3Done));
        OnPropertyChanged(nameof(IsFlowStep4Current));
        OnPropertyChanged(nameof(FlowNextActionHint));
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(MatchedCount));
        OnPropertyChanged(nameof(StudentsWithoutPagesCount));
        OnPropertyChanged(nameof(IncompleteStudentsCount));
        OnPropertyChanged(nameof(MissingPageCount));
        OnPropertyChanged(nameof(ExpectedPagesPerStudent));
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CanReopenForEditing));
        OnPropertyChanged(nameof(IsCommitted));
        OnPropertyChanged(nameof(CanOpenReport));
        OnPropertyChanged(nameof(CommitBlockedReason));
        OnPropertyChanged(nameof(FillInRegion));
        OnPropertyChanged(nameof(FillInColumns));
        OnPropertyChanged(nameof(FillInRegionSummary));
        OnPropertyChanged(nameof(MatchRegion));
        OnPropertyChanged(nameof(HasMatchRegion));
        OnPropertyChanged(nameof(ShowMatchRegionOverlay));
        OnPropertyChanged(nameof(ShowPreviewSummaryBadge));
        OnPropertyChanged(nameof(MatchRegionSummary));
        OnPropertyChanged(nameof(CanRunAiMatching));
        OnPropertyChanged(nameof(AiMatchingTip));
        OnPropertyChanged(nameof(CanStartMatchRegion));
        OnPropertyChanged(nameof(MatchRegionTip));
        OnPropertyChanged(nameof(PendingAiMatchSuggestionCount));
        OnPropertyChanged(nameof(HasAnyAiMatchNotes));
        OnPropertyChanged(nameof(AiMatchNotesSummary));
        OnPropertyChanged(nameof(ShowExternalSyncActionButton));
        OnPropertyChanged(nameof(HasSelectedPageAiMatchSuggestion));
        OnPropertyChanged(nameof(HasSelectedPageAiMatchNote));
        OnPropertyChanged(nameof(SelectedPageAiMatchBannerTitle));
        OnPropertyChanged(nameof(SelectedPageAiMatchCanvasHeadline));
        OnPropertyChanged(nameof(SelectedPageAiMatchSuggestionReason));
        OnPropertyChanged(nameof(CanCleanBlankPages));
        OnPropertyChanged(nameof(CleanBlankPagesTip));
        OnPropertyChanged(nameof(CanPairSequentialPages));
        OnPropertyChanged(nameof(PairSequentialPagesTip));
        OnPropertyChanged(nameof(ManualReviewQuestionCount));
        OnPropertyChanged(nameof(ManualReviewSummary));
        OnPropertyChanged(nameof(ShowPageFilterEmptyState));
        OnPropertyChanged(nameof(PageFilterEmptyText));
        OnPropertyChanged(nameof(ManualGradedCount));
        OnPropertyChanged(nameof(ManualTotalCount));
        OnPropertyChanged(nameof(ManualGradingProgress));
        OnPropertyChanged(nameof(CanOpenCloudArchive));
        OnPropertyChanged(nameof(CloudArchiveEntryTip));
        OnPropertyChanged(nameof(HasEssayGrading));
        OnPropertyChanged(nameof(HasEssayEvaluationPages));
        OnPropertyChanged(nameof(EssayOverflowStudentCount));
        OnPropertyChanged(nameof(HasEssayOverflowWarning));
        OnPropertyChanged(nameof(EssayOverflowBannerText));
        OnPropertyChanged(nameof(EffectiveEssayTraceSettings));
    }

    private void RaiseUndoRedo()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(UndoLabel));
        OnPropertyChanged(nameof(RedoLabel));
    }

    /// <summary>
    /// Core 的缩略图写入只返回路径给内部回滚表，不回传给调用方；这里按缓存的命名规则
    /// 「{文件名}_p{页码}_*.png」反查。找不到就留空，界面显示占位，不影响功能。
    /// </summary>
    private static string FindThumbnail(PageThumbnailCache? cache, HomeworkPage page)
    {
        if (cache is null) return string.Empty;
        try
        {
            var stem = Path.GetFileNameWithoutExtension(page.SourcePath);
            var invalid = Path.GetInvalidFileNameChars();
            stem = new string(stem.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
            if (string.IsNullOrEmpty(stem)) stem = "page";
            var prefix = $"{stem}_p{Math.Max(1, page.SourcePageNumber)}_";
            return Directory.EnumerateFiles(cache.SessionDirectory, prefix + "*.png").FirstOrDefault() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    // ----------------------------- 文案 -----------------------------

    private static string ImportSummary(int added, IReadOnlyList<string> warnings)
    {
        var head = $"已加入 {added} 页。";
        return warnings.Count == 0 ? head : head + " " + string.Join(" ", warnings);
    }

    private static string RosterSummary(int students, int classes, IReadOnlyList<string> warnings, int skipped)
    {
        var text = $"已导入 {classes} 个班级、{students} 名学生。";
        var reasons = SharedRosterImport.CountSkipReasons(warnings);
        if (reasons.Total > 0)
        {
            if (reasons.EmptyNameRows > 0) text += $" 空姓名 {reasons.EmptyNameRows} 行";
            if (reasons.DuplicateRows > 0) text += $" 重复学号或姓名 {reasons.DuplicateRows} 行";
            if (reasons.MissingRosters > 0) text += $" 名单缺失 {reasons.MissingRosters} 份";
            text += "。";
        }
        else if (skipped > 0)
        {
            // 普通名单导入的空姓名行不带告警，沿用原有话术。
            text += $" 跳过 {skipped} 行空姓名。";
        }

        if (warnings.Count > 0) text += " " + string.Join(" ", warnings);
        return text;
    }

    private static string PasteSummary(int students, int classes, IReadOnlyList<string> errors)
    {
        var text = $"已导入 {classes} 个班级、{students} 名学生。";
        return errors.Count == 0 ? text : text + " " + string.Join(" ", errors);
    }

    /// <summary>名单重导后的提示：旧识别与批改结果失效需重新处理；显式列数与新名单不符时追加确认提示。</summary>
    private string RosterReloadNotice(int gradedPages)
    {
        var text = "名单已更换，请重新识别。";
        if (Batch.FillInColumns is int columns)
        {
            var auto = Batch.AutoColumns();
            if (columns != auto)
                text += $" 当前列数 {columns} 与名单最长学号 {auto} 位不同，请确认模板列数。";
        }
        if (gradedPages > 0)
            text += $" 已一并清空 {gradedPages} 页批改结果，请重新批改。";
        return text;
    }

    // ----------------------------- AI 批改 -----------------------------

    private IReadOnlyList<GradingTemplate> _gradingTemplates = Array.Empty<GradingTemplate>();
    private GradingTemplate? _selectedGradingTemplate;
    private bool _gradingEnabled;
    private bool _aiMatchingEnabled;
    private HomeworkGradingSettings _gradingSettings = HomeworkGradingSettings.Default;
    private bool _isGradingSettingsOpen;
    private bool _isGradingWindowBusy;

    /// <summary>本机模板列表，来自 <see cref="IGradingTemplateStore.List"/>；由窗口在打开批次时注入。</summary>
    public IReadOnlyList<GradingTemplate> GradingTemplates
    {
        get => _gradingTemplates;
        private set
        {
            if (SetProperty(ref _gradingTemplates, value))
                OnPropertyChanged(nameof(GradingButtonTip));
        }
    }

    /// <summary>当前选中的批改模板；批改动作只用这一份，不另建临时模板。</summary>
    public GradingTemplate? SelectedGradingTemplate
    {
        get => _selectedGradingTemplate;
        set
        {
            if (!SetProperty(ref _selectedGradingTemplate, value)) return;
            RebuildManualQuestionRegions();
            RebuildQuestionMajorQuestions();
            RebuildQuestionMajorCards(_selectedQuestionMajorCard?.PageId, resetSelection: true);
            RebuildProgressRows(); // 总题数随模板变，进度行要跟着重算。
            OnPropertyChanged(nameof(CanRunGrading));
            OnPropertyChanged(nameof(GradingButtonTip));
            OnPropertyChanged(nameof(CanEnterManualGrading));
            OnPropertyChanged(nameof(ManualGradingTip));
            OnPropertyChanged(nameof(CanEnterQuestionMajor));
            OnPropertyChanged(nameof(QuestionMajorTip));
            OnPropertyChanged(nameof(ManualGradedCount));
            OnPropertyChanged(nameof(ManualTotalCount));
            OnPropertyChanged(nameof(ManualGradingProgress));
            OnPropertyChanged(nameof(HasTemplate));
            OnPropertyChanged(nameof(EffectiveMarkStyle));
            OnPropertyChanged(nameof(EffectiveGradingPolicy));
            OnPropertyChanged(nameof(AnnotationSummaryText));
            OnPropertyChanged(nameof(GradingInlineHint));
            OnPropertyChanged(nameof(ShowGradingInlineHint));
            OnPropertyChanged(nameof(IsFlowStep3Current));
            OnPropertyChanged(nameof(IsFlowStep3Done));
            OnPropertyChanged(nameof(IsFlowStep4Current));
            OnPropertyChanged(nameof(FlowNextActionHint));
            OnPropertyChanged(nameof(EffectiveEssayTraceSettings));
        }
    }

    /// <summary>开关关闭或没有模板时按钮置灰；两者都不满足才允许发起批改。</summary>
    public GradingMarkStyle? EffectiveMarkStyle =>
        _selectedGradingTemplate?.MarkStyle ?? _gradingSettings.DefaultMarkStyle;

    public GradingPolicy EffectiveGradingPolicy =>
        _selectedGradingTemplate?.Policy ?? _gradingSettings.DefaultPolicy ?? GradingPolicy.Default;

    /// <summary>本次批次是否包含至少一条已完成深度精批的作文报告（用于控制留痕设置条件页签与快捷入口）。</summary>
    public bool HasEssayGrading => Batch.HasAnyEssayEvaluationReport();

    /// <summary>本次批次是否已经向主界面插入了作文评价页。</summary>
    public bool HasEssayEvaluationPages => Batch.Pages.Any(p => p.Kind == HomeworkPageKind.EssayEvaluation);

    /// <summary>最近一次 AI 批改是否检测并精批到了作文题（仅此时自动弹出作文评价设置窗口）。</summary>
    public bool LastGradingDetectedEssay
    {
        get => _lastGradingDetectedEssay;
        private set => SetProperty(ref _lastGradingDetectedEssay, value);
    }

    /// <summary>当前已插入的作文评价页中内容超出 1 页的学生人数（不含留白占位页）。</summary>
    public int EssayOverflowStudentCount => Batch.Pages
        .Where(p => p.Kind == HomeworkPageKind.EssayEvaluation
                    && p.StudentId.HasValue
                    && p.EssayEvaluationMeta?.IsBlankPlaceholder != true
                    && p.EssayEvaluationMeta?.IsOverflow == true)
        .Select(p => p.StudentId!.Value)
        .Distinct()
        .Count();

    public bool HasEssayOverflowWarning => !_essayOverflowBannerDismissed && EssayOverflowStudentCount > 0;

    public string EssayOverflowBannerText
    {
        get
        {
            var count = EssayOverflowStudentCount;
            if (count <= 0) return string.Empty;
            var isBack = EffectiveEssayTraceSettings.PrintMode == EssayPrintMode.OriginalPaperBack;
            return isBack
                ? $"有 {count} 名学生的作文评价超过 1 页（已完整输出不缺字，但原卷背面仅能印 1 页）。点「调整作文评价…」可关闭「全文润色」/改紧凑排版，或切到「空白纸打印评价」。"
                : $"有 {count} 名学生的作文评价超过 1 页（已完整输出多页评价，内容无缺失）。如需压缩到 1 页，可点「调整作文评价…」精简栏目。";
        }
    }

    public void DismissEssayOverflowBanner()
    {
        if (_essayOverflowBannerDismissed) return;
        _essayOverflowBannerDismissed = true;
        OnPropertyChanged(nameof(HasEssayOverflowWarning));
    }

    public EssayEvaluationTraceSettings EffectiveEssayTraceSettings
    {
        get
        {
            if (Batch.EssayTraceSettings is { } batchSettings) return batchSettings;
            if (_selectedGradingTemplate?.EssayTraceSettings is { } tplSettings) return tplSettings;
            if (_gradingSettings.DefaultEssayTraceSettings is { } defSettings) return defSettings;
            var parity = HomeworkPaperSizeReader.AnalyzeBatchParity(Batch);
            return parity.RecommendedPrintMode == EssayPrintMode.OriginalPaperBack
                ? EssayEvaluationTraceSettings.DefaultForBack
                : EssayEvaluationTraceSettings.DefaultForBlankPaper;
        }
    }

    public void SetEssayTraceSettings(EssayEvaluationTraceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Batch.State != HomeworkBatchState.Editing) return;
        Batch.SetEssayTraceSettings(settings);
        OnPropertyChanged(nameof(EffectiveEssayTraceSettings));
        OnPropertyChanged(nameof(EssayOverflowBannerText));
    }

    public bool HasRoster => Batch.Students.Count > 0;
    public bool HasAnyGrading => Batch.Pages.Any(p => Batch.GradingsOf(p.Id) is { Count: > 0 });
    public bool HasTemplate => _selectedGradingTemplate is not null;
    public bool IsGradingEnabled => _gradingEnabled;
    public bool IsAiMatchingEnabled => _aiMatchingEnabled;
    public bool IsAnswerCardMode => _selectedGradingTemplate?.WorkMode == GradingWorkMode.AnswerCard;

    public string AiServiceStatusText => _gradingEnabled ? "已开启" : "未开启";

    public string AnnotationSummaryText
    {
        get
        {
            var style = EffectiveMarkStyle ?? GradingMarkStyle.Default;
            var policy = EffectiveGradingPolicy;
            return $"{GradingAnnotationText.SummaryDisplayLabel(style.SummaryDisplayMode)} · {GradingAnnotationText.MarkColorLabel(style.CorrectColor)}勾 · {GradingAnnotationText.SubjectiveStrategyLabel(policy.SubjectiveStrategy)}";
        }
    }

    public string AiMatchingInlineHint => !_aiMatchingEnabled
        ? "未开启，请点上方「批改设置」启用"
        : !HasMatchRegion
            ? "先框选姓名 / 学号区，再点「AI 匹配」"
            : string.Empty;

    public bool ShowAiMatchingInlineHint => HasPages && AiMatchingInlineHint.Length > 0;

    public string GradingInlineHint => !_gradingEnabled && _selectedGradingTemplate is null
        ? "先点上方「批改设置」与「布置作业…」"
        : !_gradingEnabled
            ? "未开启 AI，点上方「批改设置」启用（也可人工批改）"
            : _selectedGradingTemplate is null
                ? "先点上方「布置作业…」创建任务"
                : string.Empty;

    public bool ShowGradingInlineHint => HasPages && GradingInlineHint.Length > 0;

    public bool IsFlowStep1Current => !HasPages;
    public bool IsFlowStep1Done => HasPages;
    public bool IsFlowStep2Current => HasPages && (!HasRoster || Batch.UnmatchedCount > 0);
    public bool IsFlowStep2Done => HasPages && HasRoster && Batch.UnmatchedCount == 0;
    public bool IsFlowStep3Current => IsFlowStep2Done && !HasAnyGrading;
    public bool IsFlowStep3Done => HasAnyGrading;
    public bool IsFlowStep4Current => CanCommit && HasAnyGrading;

    public string FlowNextActionHint => !HasPages
        ? "下一步：导入作业页图片、PDF，或打开「扫描任务」"
        : !HasRoster
            ? "下一步：在右侧「导入名单」，再匹配学生"
            : Batch.UnmatchedCount > 0
                ? $"下一步：匹配剩余 {Batch.UnmatchedCount} 张作业页（填涂识别、AI 匹配或右侧点选）"
                : _selectedGradingTemplate is null
                    ? "下一步：点上方「布置作业…」新建任务，或直接「提交本批次」"
                    : !HasAnyGrading
                        ? "下一步：选择「AI 批改」「人工批改」或「按题批」（可先点「留痕设置…」）"
                        : "已完成批改，核对后点右上角「提交本批次」导出";

    public bool CanRunGrading => _gradingEnabled && _selectedGradingTemplate is not null;

    /// <summary>按钮悬浮提示：先说清为什么不能点，再说明将按哪份已布置作业批改。</summary>
    public string GradingButtonTip => !_gradingEnabled
        ? "未启用批改。请先在「批改设置」里打开开关。"
        : _selectedGradingTemplate is null
            ? "还没有布置作业，请先在「布置作业…」里新建。"
            : $"按作业「{_selectedGradingTemplate.Name}」批改已匹配的页。";

    /// <summary>注入本机批改设置与模板列表；按 Id 保留当前选择，模板被删时退回第一项。</summary>
    public void ConfigureGrading(HomeworkGradingSettings settings, IReadOnlyList<GradingTemplate> templates)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(templates);

        _gradingSettings = settings;
        _gradingEnabled = settings.Enabled;
        _aiMatchingEnabled = settings.AiMatchingEnabled;
        GradingTemplates = templates;

        var refreshedTemplate = _selectedGradingTemplate is not null
            ? templates.FirstOrDefault(t => t.Id == _selectedGradingTemplate.Id)
            : null;
        if (refreshedTemplate is not null)
            _selectedGradingTemplate = refreshedTemplate;
        else
            SelectedGradingTemplate = templates.FirstOrDefault();

        RebuildManualQuestionRegions();
        RebuildQuestionMajorQuestions();
        RebuildQuestionMajorCards(_selectedQuestionMajorCard?.PageId, resetSelection: true);
        RebuildProgressRows();
        OnPropertyChanged(nameof(CanRunGrading));
        OnPropertyChanged(nameof(GradingButtonTip));
        OnPropertyChanged(nameof(CanRunAiMatching));
        OnPropertyChanged(nameof(AiMatchingTip));
        OnPropertyChanged(nameof(CanEnterManualGrading));
        OnPropertyChanged(nameof(ManualGradingTip));
        OnPropertyChanged(nameof(CanEnterQuestionMajor));
        OnPropertyChanged(nameof(QuestionMajorTip));
        OnPropertyChanged(nameof(ManualGradedCount));
        OnPropertyChanged(nameof(ManualTotalCount));
        OnPropertyChanged(nameof(ManualGradingProgress));
        OnPropertyChanged(nameof(CanOpenCloudArchive));
        OnPropertyChanged(nameof(CloudArchiveEntryTip));
        OnPropertyChanged(nameof(HasTemplate));
        OnPropertyChanged(nameof(IsGradingEnabled));
        OnPropertyChanged(nameof(IsAiMatchingEnabled));
        OnPropertyChanged(nameof(AiServiceStatusText));
        OnPropertyChanged(nameof(EffectiveMarkStyle));
        OnPropertyChanged(nameof(EffectiveGradingPolicy));
        OnPropertyChanged(nameof(AnnotationSummaryText));
        OnPropertyChanged(nameof(ShowPreviewSummaryBadge));
        OnPropertyChanged(nameof(AiMatchingInlineHint));
        OnPropertyChanged(nameof(ShowAiMatchingInlineHint));
        OnPropertyChanged(nameof(GradingInlineHint));
        OnPropertyChanged(nameof(ShowGradingInlineHint));
        OnPropertyChanged(nameof(IsFlowStep3Current));
        OnPropertyChanged(nameof(IsFlowStep3Done));
        OnPropertyChanged(nameof(IsFlowStep4Current));
        OnPropertyChanged(nameof(FlowNextActionHint));
        OnPropertyChanged(nameof(EffectiveEssayTraceSettings));
    }

    /// <summary>批改设置编辑面板是否展开（识别工具区「批改设置」按钮切换；与批改状态无关，切换不丢状态）。</summary>
    public bool IsGradingSettingsOpen
    {
        get => _isGradingSettingsOpen;
        set => SetProperty(ref _isGradingSettingsOpen, value);
    }

    /// <summary>
    /// 宿主把窗口级忙碌推给工作区：忙碌中云存档入口按 <see cref="CloudArchivePolicy"/> 置灰。
    /// 只影响入口门控，不改任何批改状态。
    /// </summary>
    public bool IsGradingWindowBusy
    {
        get => _isGradingWindowBusy;
        set
        {
            if (!SetProperty(ref _isGradingWindowBusy, value)) return;
            OnPropertyChanged(nameof(CanOpenCloudArchive));
            OnPropertyChanged(nameof(CloudArchiveEntryTip));
            OnPropertyChanged(nameof(ShowBusyOverlay));
            OnPropertyChanged(nameof(ShowMatchRegionOverlay));
        }
    }

    /// <summary>云存档入口门控：与云存档窗口内的 ViewModel 共用 <see cref="CloudArchivePolicy.CanExport"/> 一份口径。</summary>
    public bool CanOpenCloudArchive =>
        CloudArchivePolicy.CanExport(_gradingSettings, HasPages, _isGradingWindowBusy);

    /// <summary>入口悬浮提示：先说清为什么置灰，再说明导出动作本身。</summary>
    public string CloudArchiveEntryTip => !_gradingSettings.CloudArchiveEnabled
        ? "云存档未开启。请先在「批改设置」里打开云存档开关。"
        : !HasPages
            ? "还没有试卷页，导入作业页后才能存档。"
            : _isGradingWindowBusy
                ? "正在处理，结束后再打开云存档。"
                : "把当前批次的试卷页与批改结果导出到老师选定的文件夹；当前服务不支持云端存储，不经过网络。";

    /// <summary>批改服务拒绝（401/403）的固定文案，与 HttpGradingEngine 一致；命中即整批中止。</summary>
    private const string GradingAuthRejectedText = "批改服务拒绝";

    /// <summary>批量批改的鉴权中止判定：与逐题路径的 catch 过滤器同一条口径。</summary>
    private static bool IsGradingAuthRejection(HomeworkException exception) =>
        exception.Message.Contains(GradingAuthRejectedText, StringComparison.Ordinal);

    // ----------------------------- 批改过程可视化 -----------------------------

    /// <summary>批改正在进行（横幅与实时标记的开关）；收尾一律翻回 false。</summary>
    public bool IsGradingLive
    {
        get => _isGradingLive;
        private set
        {
            if (!SetProperty(ref _isGradingLive, value)) return;
            OnPropertyChanged(nameof(ShowBusyOverlay));
            OnPropertyChanged(nameof(ShowMatchRegionOverlay));
            OnPropertyChanged(nameof(IsViewingLiveActivePage));
            OnPropertyChanged(nameof(ShowJumpToLivePage));
            OnPropertyChanged(nameof(ActiveLiveCanvasQuestion));
            OnPropertyChanged(nameof(ShowCanvasInspectionOverlay));
            OnPropertyChanged(nameof(ShowMatchRegionOverlay));
        }
    }

    /// <summary>全屏忙碌遮罩只在「忙但不是批改」时出现：批改期间画布必须保持可见可缩放。</summary>
    public bool ShowBusyOverlay => IsGradingWindowBusy && !IsGradingLive;

    public ObservableCollection<GradingLiveEntry> LiveGradingEntries { get; } = [];

    public int LivePageIndex => _livePageIndex;
    public int LivePageCount => _livePageCount;
    public int LiveQuestionIndex => _liveQuestionOrdinal;
    public int LiveQuestionCount => _liveQuestionCount;

    /// <summary>两级进度文案，如「第 3/25 页 · 第 2/16 题」；不在运行期为空。</summary>
    public string LiveGradingProgressText => _livePageCount == 0
        ? string.Empty
        : $"第 {_livePageIndex}/{_livePageCount} 页 · 第 {_liveQuestionOrdinal}/{_liveQuestionCount} 题";

    /// <summary>确定型进度：已完成题数 / 总题数（页数 × 每页题数）。</summary>
    public int LiveGradingValue => _liveCompleted;
    private int? _liveTotalQuestionsOverride;

    public int LiveGradingMaximum => _liveTotalQuestionsOverride ?? (_livePageCount * _liveQuestionCount);

    public string LivePercentText => LiveGradingMaximum <= 0
        ? "0%"
        : $"{Math.Round(100d * _liveCompleted / LiveGradingMaximum):0}%";

    public string LiveElapsedText => _liveElapsedText;

    public string LiveCurrentFocusText
    {
        get
        {
            if (_livePageCount == 0 || _liveActivePageId is not { } pageId) return string.Empty;
            var owner = _livePageLabels.GetValueOrDefault(pageId, string.Empty);
            return string.IsNullOrEmpty(_liveActiveQuestionId)
                ? owner
                : $"{owner} · 第 {_liveActiveQuestionId} 题";
        }
    }

    public GradingVerdictBreakdown LiveVerdictBreakdown => _liveVerdictBreakdown;
    public int LiveOtherCount => _liveVerdictBreakdown.Blank + _liveVerdictBreakdown.Unreadable;
    public int LivePendingCount => Math.Max(0, LiveGradingMaximum - _liveCompleted);

    public bool IsViewingLiveActivePage =>
        _isGradingLive && _selectedPage is not null && _liveActivePageId == _selectedPage.Id;

    public bool ShowJumpToLivePage =>
        _isGradingLive && _liveActivePageId is not null && !IsViewingLiveActivePage;

    public GradingCanvasActiveQuestion? ActiveLiveCanvasQuestion =>
        IsViewingLiveActivePage && _liveActiveQuestionRect is { } rect && _liveActiveQuestionId is { } qid
            ? new GradingCanvasActiveQuestion(
                qid,
                _liveActiveQuestionLabel,
                rect,
                _livePageIndex,
                _livePageCount,
                _liveQuestionOrdinal,
                _liveQuestionCount)
            : null;

    public bool IsLiveLogExpanded
    {
        get => _isLiveLogExpanded;
        set => SetProperty(ref _isLiveLogExpanded, value);
    }

    public void ToggleLiveLogExpanded() => IsLiveLogExpanded = !IsLiveLogExpanded;

    public void ToggleReviewPanelExpanded() => IsReviewPanelExpanded = !IsReviewPanelExpanded;

    public void ToggleShowGradingRegionFrames() => ShowGradingRegionFrames = !ShowGradingRegionFrames;

    public GradingCompletionSummary? LastGradingSummary
    {
        get => _lastGradingSummary;
        private set
        {
            if (!SetProperty(ref _lastGradingSummary, value)) return;
            OnPropertyChanged(nameof(HasGradingCompletionSummary));
            OnPropertyChanged(nameof(LastGradingOtherCount));
        }
    }

    public bool HasGradingCompletionSummary => _lastGradingSummary is not null;

    public int LastGradingOtherCount => _lastGradingSummary is { } s
        ? s.Breakdown.Blank + s.Breakdown.Unreadable
        : 0;

    public void DismissGradingSummary() => LastGradingSummary = null;

    private void RefreshLastGradingSummary()
    {
        if (_lastGradingSummary is not { } current) return;
        var gradedPages = Batch.Pages.Where(p => p.Grading is { Count: > 0 }).ToList();
        if (gradedPages.Count == 0)
        {
            LastGradingSummary = null;
            return;
        }

        var allResults = gradedPages.SelectMany(p => p.Grading!.Values).ToList();
        var breakdown = GradingVerdictBreakdown.FromResults(allResults);
        var timeoutCount = allResults.Count(GradingVerdictOption.IsTimeoutFailure);
        var serviceErrorCount = allResults.Count(GradingVerdictOption.IsServiceFailure);
        LastGradingSummary = new GradingCompletionSummary(
            gradedPages.Count, allResults.Count, current.Elapsed, breakdown, timeoutCount, serviceErrorCount);
    }

    /// <summary>批改完成后一键筛出所有待人工审查的页并跳到第一题。</summary>
    public void ReviewNeedsManualFromSummary()
    {
        LastGradingSummary = null;
        ShowOnlyNeedsManualReview = true;
        if (ManualReviewQueue.Count > 0)
            JumpToManualReview(ManualReviewQueue[0]);
    }

    /// <summary>批改进行中若用户切走看别的页，可点横幅里的跳转按钮回到正在批改的页。</summary>
    public void JumpToLiveActivePage()
    {
        if (_liveActivePageId is not { } pageId) return;
        var page = _allPages.FirstOrDefault(p => p.Id == pageId);
        if (page is not null) SetSelectedPage(page);
    }

    /// <summary>
    /// <summary>拖动总分 / 得分率 / 等级制角标后，原地刷新当前样式（不重建列表、不丢滚动与缩放）。</summary>
    public void ApplyMarkStyleInPlace(GradingMarkStyle style, GradingTemplate? updatedTemplate = null)
    {
        ArgumentNullException.ThrowIfNull(style);
        _gradingSettings = _gradingSettings with { DefaultMarkStyle = style };
        if (updatedTemplate is not null && _selectedGradingTemplate?.Id == updatedTemplate.Id)
            _selectedGradingTemplate = updatedTemplate;
        OnPropertyChanged(nameof(EffectiveMarkStyle));
        OnPropertyChanged(nameof(AnnotationSummaryText));
    }

    /// <summary>当前预览页的学生基础信息印章内容（姓名 / 学号）。</summary>
    public GradingStudentStampInfo? PreviewStudentStampInfo =>
        _selectedPage?.Student is { } student
            ? new GradingStudentStampInfo(student.Name, student.Number)
            : null;

    /// <summary>当前预览页所属学生的全部批改结果（跨正反面汇总），供正面统一角标与导出完全一致。</summary>
    public IReadOnlyList<GradingResult> PreviewSummaryResults =>
        _selectedPage is { } selected
            ? GradingTemplate.CollectStudentGradingResults(Batch.Pages, selected.Page)
            : [];

    /// <summary>当前预览页是否应展示汇总角标与学生基础信息（仅正面第 1 页展示，背面与作文评价页自动隐藏）。</summary>
    public bool ShowPreviewSummaryBadge =>
        _selectedPage is not null
        && !_selectedPage.IsEssayEvaluationPage
        && !GradingTemplate.IsBackSidePage(Batch.Pages, _selectedPage.Page, Batch.ExpectedPagesPerStudent);

    /// <summary>当前预览页要叠在画布上的标记：空闲时是已提交结果，批改中是该页已算出的实时结果。</summary>
    /// 每次变化都会通知，窗口据此重画透明标记层。
    /// </summary>
    public IReadOnlyList<GradingResult> PreviewGradingMarks => _previewGradingMarks;
    public bool HasPreviewGradingMarks => _previewGradingMarks.Count > 0;

    /// <summary>画布矢量交互叠加层使用的题目条目（带题号与标签）。</summary>
    public IReadOnlyList<GradingCanvasItem> CanvasGradingItems => _canvasGradingItems;

    public bool ShowGradingRegionFrames
    {
        get => _showGradingRegionFrames;
        set
        {
            if (!SetProperty(ref _showGradingRegionFrames, value)) return;
            OnPropertyChanged(nameof(ShowCanvasInspectionOverlay));
            OnPropertyChanged(nameof(ShowMatchRegionOverlay));
        }
    }

    /// <summary>只要画布上有已批结果或正在批改当前页（且未进填涂框选 / 人工点框模式），就显示矢量交互层。</summary>
    public bool ShowCanvasInspectionOverlay =>
        !_isSelectingFillInRegion && !_isManualGrading &&
        (_canvasGradingItems.Count > 0 || ActiveLiveCanvasQuestion is not null);

    /// <summary>画布点击或右侧卡片点击共用：同步选中某道题并在两侧高亮。</summary>
    public void SelectGradingQuestion(string? questionId)
    {
        var normalized = string.IsNullOrWhiteSpace(questionId) ? null : questionId;
        if (string.Equals(_selectedGradingQuestionId, normalized, StringComparison.Ordinal)) return;
        _selectedGradingQuestionId = normalized;
        foreach (var row in GradingQuestions)
            row.IsSelected = normalized is not null && string.Equals(row.QuestionId, normalized, StringComparison.Ordinal);
        OnPropertyChanged(nameof(SelectedGradingQuestionId));
    }

    private static GradingResult[] CommittedPreviewMarks(PageItemViewModel? page) =>
        page?.Page.Grading is { Count: > 0 } grading
            ? grading.OrderBy(p => p.Key, QuestionIdOrder).Select(p => p.Value).ToArray()
            : [];

    private IReadOnlyList<GradingCanvasItem> CommittedCanvasItems(PageItemViewModel? page)
    {
        if (page?.Page.Grading is not { Count: > 0 } grading) return [];
        var labels = _selectedGradingTemplate?.Questions.ToDictionary(q => q.Id, q => q.Label, StringComparer.Ordinal);
        return grading
            .OrderBy(p => p.Key, QuestionIdOrder)
            .Select(p => new GradingCanvasItem(
                p.Key,
                labels is not null && labels.TryGetValue(p.Key, out var label) ? label : $"第 {p.Key} 题",
                p.Value))
            .ToArray();
    }

    /// <summary>按当前选中页重建画布标记；批改中切到本轮页就显示该页已累积的实时结果（还没有就清空从头累积），非本轮页维持已提交结果。</summary>
    private void RebuildPreviewGradingMarks()
    {
        if (_isGradingLive && _selectedPage is not null && _livePageIds?.Contains(_selectedPage.Id) == true)
        {
            if (_livePreviewMarks.TryGetValue(_selectedPage.Id, out var bucket))
            {
                _canvasGradingItems = bucket.ToArray();
                _previewGradingMarks = bucket.Select(i => i.Result).ToArray();
            }
            else
            {
                _canvasGradingItems = [];
                _previewGradingMarks = [];
            }
        }
        else
        {
            _canvasGradingItems = CommittedCanvasItems(_selectedPage);
            _previewGradingMarks = CommittedPreviewMarks(_selectedPage);
        }
        OnPropertyChanged(nameof(PreviewGradingMarks));
        OnPropertyChanged(nameof(HasPreviewGradingMarks));
        OnPropertyChanged(nameof(PreviewStudentStampInfo));
        OnPropertyChanged(nameof(PreviewSummaryResults));
        OnPropertyChanged(nameof(ShowPreviewSummaryBadge));
        OnPropertyChanged(nameof(ShowMatchRegionOverlay));
        OnPropertyChanged(nameof(CanvasGradingItems));
        OnPropertyChanged(nameof(ShowCanvasInspectionOverlay));
    }

    private void NotifyLiveProgress()
    {
        OnPropertyChanged(nameof(LivePageIndex));
        OnPropertyChanged(nameof(LiveQuestionIndex));
        OnPropertyChanged(nameof(LiveGradingProgressText));
        OnPropertyChanged(nameof(LiveGradingValue));
        OnPropertyChanged(nameof(LiveGradingMaximum));
        OnPropertyChanged(nameof(LivePercentText));
        OnPropertyChanged(nameof(LiveElapsedText));
        OnPropertyChanged(nameof(LiveCurrentFocusText));
        OnPropertyChanged(nameof(LiveVerdictBreakdown));
        OnPropertyChanged(nameof(LiveOtherCount));
        OnPropertyChanged(nameof(LivePendingCount));
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";

    /// <summary>
    /// 批改循环里的界面更新：有 Avalonia 应用就投递到 UI 线程并等它执行完——
    /// 保证逐题更新严格先于收尾清空；无应用环境（单元测试）就地执行。
    /// </summary>
    private static Task RunOnUiAsync(Action update)
    {
        if (Application.Current is null)
        {
            update();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(update).GetTask();
    }

    /// <summary>并行批改的界面更新入口：先过串行闸再上 UI 线程，保证逐条更新互不交叠。</summary>
    private async Task RunOnUiSerialAsync(Action update)
    {
        await _liveUpdateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RunOnUiAsync(update).ConfigureAwait(false);
        }
        finally
        {
            _liveUpdateGate.Release();
        }
    }

    private void BeginLiveGrading(
        IReadOnlyList<HomeworkPage> targets,
        int questionCount,
        GradingTemplate template,
        IReadOnlySet<Guid> activePageIds,
        int preSkippedCount,
        int? totalQuestionsOverride = null)
    {
        RunOnUi(() =>
        {
            LastGradingSummary = null;
            IsGradingLive = true;
            _livePageIds = activePageIds.ToHashSet();
            _livePageLabels = targets.ToDictionary(
                p => p.Id,
                p => _allPages.FirstOrDefault(item => item.Id == p.Id)?.StatusText ?? p.UnknownLabel);
            _livePageCount = targets.Count;
            _liveQuestionCount = questionCount;
            _liveTotalQuestionsOverride = totalQuestionsOverride;
            _livePageIndex = 0;
            _liveQuestionOrdinal = 0;
            _liveCompleted = preSkippedCount;
            _liveActivePageId = null;
            _liveActiveQuestionId = null;
            _liveActiveQuestionLabel = string.Empty;
            _liveActiveQuestionRect = null;
            _liveElapsedText = "00:00";
            _liveStopwatch = Stopwatch.StartNew();
            _liveVerdictBreakdown = GradingVerdictBreakdown.Empty;
            foreach (var p in _allPages) p.IsLiveGradingTarget = false;
            _livePreviewMarks.Clear();
            var questionLabels = template.Questions.ToDictionary(q => q.Id, q => q.Label, StringComparer.Ordinal);
            foreach (var page in targets)
            {
                if (!activePageIds.Contains(page.Id)) continue;
                if (page.Grading is not { Count: > 0 } grading) continue;
                var manualItems = grading
                    .Where(kv => kv.Value.IsManual)
                    .OrderBy(kv => kv.Key, QuestionIdOrder)
                    .Select(kv => new GradingCanvasItem(
                        kv.Key,
                        questionLabels.TryGetValue(kv.Key, out var label) ? label : $"第 {kv.Key} 题",
                        kv.Value))
                    .ToList();
                if (manualItems.Count > 0)
                    _livePreviewMarks[page.Id] = manualItems;
            }
            LiveGradingEntries.Clear();
            OnPropertyChanged(nameof(LivePageCount));
            OnPropertyChanged(nameof(LiveQuestionCount));
            OnPropertyChanged(nameof(IsViewingLiveActivePage));
            OnPropertyChanged(nameof(ShowJumpToLivePage));
            OnPropertyChanged(nameof(ActiveLiveCanvasQuestion));
            NotifyLiveProgress();
            RebuildPreviewGradingMarks();
        });
    }

    private void UpdateLivePage(Guid pageId, int pageOrdinal)
    {
        if (!_isGradingLive) return;
        _livePageIndex = pageOrdinal;
        _liveQuestionOrdinal = 1;
        _liveActivePageId = pageId;
        _liveActiveQuestionId = null;
        _liveActiveQuestionLabel = string.Empty;
        _liveActiveQuestionRect = null;
        if (_liveStopwatch is not null) _liveElapsedText = FormatElapsed(_liveStopwatch.Elapsed);
        foreach (var p in _allPages) p.IsLiveGradingTarget = p.Id == pageId;
        OnPropertyChanged(nameof(IsViewingLiveActivePage));
        OnPropertyChanged(nameof(ShowJumpToLivePage));
        OnPropertyChanged(nameof(ActiveLiveCanvasQuestion));
        OnPropertyChanged(nameof(ShowCanvasInspectionOverlay));
        NotifyLiveProgress();
    }

    private void UpdateLiveQuestion(int questionOrdinal, GradingQuestion question)
    {
        if (!_isGradingLive) return;
        _liveQuestionOrdinal = questionOrdinal;
        _liveActiveQuestionId = question.Id;
        _liveActiveQuestionLabel = question.Label;
        _liveActiveQuestionRect = question.Rect;
        if (_liveStopwatch is not null) _liveElapsedText = FormatElapsed(_liveStopwatch.Elapsed);
        OnPropertyChanged(nameof(ActiveLiveCanvasQuestion));
        OnPropertyChanged(nameof(ShowCanvasInspectionOverlay));
        NotifyLiveProgress();
    }

    private void AppendLiveEntry(
        Guid pageId, int pageOrdinal, int questionOrdinal, GradingQuestion question, GradingResult result)
    {
        if (!_isGradingLive) return; // 收尾之后迟到的回调直接丢弃。
        // 进度先走：日志行出现时进度条必须已经数到这一题。
        _liveCompleted++;
        _liveVerdictBreakdown = _liveVerdictBreakdown.Add(result);
        if (_liveStopwatch is not null) _liveElapsedText = FormatElapsed(_liveStopwatch.Elapsed);
        NotifyLiveProgress();
        var liveEntry = new GradingLiveEntry(
            pageOrdinal, _livePageCount, questionOrdinal, _liveQuestionCount,
            _livePageLabels.GetValueOrDefault(pageId, string.Empty), question.Id,
            result.Verdict, result.NeedsManualReview, result.Unstable,
            result.StudentAnswer, result.Confidence, result.Reason);
        var insertAt = LiveGradingEntries.Count;
        while (insertAt > 0)
        {
            var prev = LiveGradingEntries[insertAt - 1];
            if (prev.PageIndex < liveEntry.PageIndex
                || (prev.PageIndex == liveEntry.PageIndex && prev.QuestionIndex <= liveEntry.QuestionIndex))
                break;
            insertAt--;
        }
        LiveGradingEntries.Insert(insertAt, liveEntry);
        if (LiveGradingEntries.Count > LiveEntryCap) LiveGradingEntries.RemoveAt(0);

        // 实时标记按页分桶：不管该页是否正在预览都先记下，只有该页正被预览才叠上画布——
        // 切换选中页后，别的页累积的标记不会漏到新页上。
        if (!_livePreviewMarks.TryGetValue(pageId, out var bucket))
            _livePreviewMarks[pageId] = bucket = [];
        bucket.Add(new GradingCanvasItem(question.Id, question.Label, result));
        if (_selectedPage?.Id != pageId) return;
        _canvasGradingItems = bucket.ToArray();
        _previewGradingMarks = bucket.Select(i => i.Result).ToArray();
        OnPropertyChanged(nameof(PreviewGradingMarks));
        OnPropertyChanged(nameof(HasPreviewGradingMarks));
        OnPropertyChanged(nameof(PreviewStudentStampInfo));
        OnPropertyChanged(nameof(PreviewSummaryResults));
        OnPropertyChanged(nameof(ShowPreviewSummaryBadge));
        OnPropertyChanged(nameof(ShowMatchRegionOverlay));
        OnPropertyChanged(nameof(CanvasGradingItems));
        OnPropertyChanged(nameof(ShowCanvasInspectionOverlay));
    }

    /// <summary>
    /// 仅当该页仍存在且该题未被老师在飞行中人工改判时，才把本次结果写入实时日志与画布；
    /// 已被人工改判时只推进完成计数，避免用即将被丢弃的模型结果覆画老师改判。
    /// </summary>
    private void AppendLiveEntryIfNotManual(
        Guid pageId, int pageOrdinal, int questionOrdinal, GradingQuestion question, GradingResult result)
    {
        if (!_isGradingLive) return;
        var currentPage = Batch.Pages.FirstOrDefault(p => p.Id == pageId);
        if (currentPage is null) return;
        if (currentPage.Grading is { } currentGrading &&
            currentGrading.TryGetValue(question.Id, out var currentResult) &&
            currentResult.IsManual)
        {
            _liveCompleted++;
            if (_liveStopwatch is not null) _liveElapsedText = FormatElapsed(_liveStopwatch.Elapsed);
            NotifyLiveProgress();
            return;
        }
        AppendLiveEntry(pageId, pageOrdinal, questionOrdinal, question, result);
    }

    private void EndLiveGrading()
    {
        RunOnUi(() =>
        {
            IsGradingLive = false;
            _livePageIds = null;
            _livePageLabels = [];
            _livePageCount = 0;
            _liveQuestionCount = 0;
            _livePageIndex = 0;
            _liveQuestionOrdinal = 0;
            _liveCompleted = 0;
            _liveActivePageId = null;
            _liveActiveQuestionId = null;
            _liveActiveQuestionLabel = string.Empty;
            _liveActiveQuestionRect = null;
            _liveElapsedText = "00:00";
            _liveStopwatch?.Stop();
            _liveStopwatch = null;
            _liveVerdictBreakdown = GradingVerdictBreakdown.Empty;
            foreach (var p in _allPages) p.IsLiveGradingTarget = false;
            _livePreviewMarks.Clear();
            LiveGradingEntries.Clear();
            OnPropertyChanged(nameof(LivePageCount));
            OnPropertyChanged(nameof(LiveQuestionCount));
            OnPropertyChanged(nameof(IsViewingLiveActivePage));
            OnPropertyChanged(nameof(ShowJumpToLivePage));
            OnPropertyChanged(nameof(ActiveLiveCanvasQuestion));
            NotifyLiveProgress();
            RebuildPreviewGradingMarks();
        });
    }

    /// <summary>
    /// 并行批改的运行态：取消与鉴权中止由任意工作批置位，主流程统一收口。
    /// volatile 保证排队中的工作批能及时看到置位，不再向模型发请求。
    /// </summary>
    private sealed class GradingRunState
    {
        public volatile bool Cancelled;
        public volatile string? AuthFailure;
    }

    /// <summary>并行批改的一个待批槽位：页身份 + 题目 + 裁片；裁片由整批收尾统一释放。</summary>
    private sealed record GradingSlot(
        Guid PageId, int PageOrdinal, GradingQuestion Question, int QuestionOrdinal, SKBitmap Crop);

    /// <summary>阶段二独立精批的作文任务：支持前置显式作文题与运行时 AI 自动识别升级的作文题。</summary>
    private sealed record EssayGradingJob(
        GradingSlot Slot,
        EssayGradingConfig Config,
        bool AlreadyCountedInProgress,
        GradingResult? FallbackResult);

    private void ReplaceLivePreviewMark(Guid pageId, GradingQuestion question, GradingResult result)
    {
        if (!_isGradingLive) return;
        if (!_livePreviewMarks.TryGetValue(pageId, out var bucket))
            _livePreviewMarks[pageId] = bucket = [];
        var idx = bucket.FindIndex(i => string.Equals(i.QuestionId, question.Id, StringComparison.Ordinal));
        var nextItem = new GradingCanvasItem(question.Id, question.Label, result);
        if (idx >= 0) bucket[idx] = nextItem;
        else bucket.Add(nextItem);
        if (_selectedPage?.Id != pageId) return;
        _canvasGradingItems = bucket.ToArray();
        _previewGradingMarks = bucket.Select(i => i.Result).ToArray();
        OnPropertyChanged(nameof(PreviewGradingMarks));
        OnPropertyChanged(nameof(HasPreviewGradingMarks));
        OnPropertyChanged(nameof(CanvasGradingItems));
        OnPropertyChanged(nameof(ShowCanvasInspectionOverlay));
    }

    /// <summary>
    /// 按所选作文评价设置生成全班作文评价页 PNG，并以单步可撤销操作插入到批次主界面每位学生的末页之后；
    /// 重复调用会原地替换旧评价页，绝不污染学生原始作业页或影响应交页数判定。
    /// </summary>
    public async Task<EssayInsertOutcome> ApplyEssayEvaluationPagesAsync(
        EssayEvaluationTraceSettings settings,
        IProgress<int>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能插入或更新作文评价页。");
            return new EssayInsertOutcome(0, 0, 0, 0);
        }

        var students = EssayEvaluationEditorViewModel.CollectEssayStudents(Batch, SelectedGradingTemplate);
        if (students.Count == 0)
        {
            SetStatus("当前批次没有已完成精批的作文评价报告。");
            return new EssayInsertOutcome(0, 0, 0, 0);
        }

        // 原卷背面留痕模式下：为空白未作答/失败/未批改的已匹配学生补插 1 页背面留白占位，确保双面打印逐份对齐不错位。
        var missingStudents = settings.PrintMode == EssayPrintMode.OriginalPaperBack
            ? EssayEvaluationEditorViewModel.CollectMissingEssayStudents(Batch, SelectedGradingTemplate)
            : [];
        var stalePlaceholderStudentIds = settings.PrintMode == EssayPrintMode.BlankPaper
            ? Batch.Pages
                .Where(p => p.Kind == HomeworkPageKind.EssayEvaluation
                            && p.EssayEvaluationMeta?.IsBlankPlaceholder == true
                            && p.StudentId.HasValue)
                .Select(p => p.StudentId!.Value)
                .Distinct()
                .Where(sid => students.All(s => s.StudentId != sid))
                .ToList()
            : [];

        var generated = new List<(Guid StudentId, IReadOnlyList<EssayInsertedPageSpec> Specs)>(students.Count + missingStudents.Count);
        var totalInsertedPages = 0;
        var placeholderPageCount = 0;
        var overflowStudents = 0;
        var backOverflowStudents = 0;
        var totalWork = students.Count + missingStudents.Count;
        var doneWork = 0;
        var cache = _cache;

        await Task.Run(() =>
        {
            for (var i = 0; i < students.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var st = students[i];
                var targetPaper = HomeworkPaperSizeReader.ResolveTargetPaper(settings, st.LastOriginalPage);
                using var rendered = EssayEvaluationSheetRenderer.Render(st.ToSheetContext(), settings, targetPaper);

                var specs = new List<EssayInsertedPageSpec>(rendered.Pages.Count);
                for (var p = 0; p < rendered.Pages.Count; p++)
                {
                    token.ThrowIfCancellationRequested();
                    var bmp = rendered.Pages[p];
                    var pageNo = p + 1;
                    var pngPath = _essaySheetStore.SaveSheetPng(Batch.Id, st.StudentId, pageNo, bmp, out var hash);
                    if (cache is not null)
                    {
                        try { cache.SaveThumbnail(pngPath, pageNo, bmp); }
                        catch { /* 缩略图失败时后台水合会自动补救 */ }
                    }

                    var meta = new EssayEvaluationPageMeta(
                        SourceQuestionId: st.QuestionId,
                        SheetPageIndex: pageNo,
                        SheetPageCount: rendered.Pages.Count,
                        PrintMode: settings.PrintMode,
                        IsOverflow: rendered.ExceedsSinglePage,
                        PaperSizeLabel: targetPaper.DisplayLabel,
                        IsBlankPlaceholder: false);
                    specs.Add(new EssayInsertedPageSpec(pngPath, bmp.Width, bmp.Height, hash, meta));
                }

                if (rendered.ExceedsSinglePage) overflowStudents++;
                if (rendered.IsBackPrintOverflow) backOverflowStudents++;
                totalInsertedPages += specs.Count;
                generated.Add((st.StudentId, specs));
                doneWork++;
                progress?.Report(doneWork * 100 / Math.Max(1, totalWork));
            }

            for (var i = 0; i < missingStudents.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var ms = missingStudents[i];
                var targetPaper = HomeworkPaperSizeReader.ResolveTargetPaper(settings, ms.LastOriginalPage);
                var header = string.IsNullOrWhiteSpace(ms.StudentNumber)
                    ? $"{ms.StudentName} · 作文评价"
                    : $"{ms.StudentNumber} {ms.StudentName} · 作文评价";
                using var bmp = EssayEvaluationSheetRenderer.RenderBlankPlaceholder(targetPaper, header, ms.Reason);
                var pngPath = _essaySheetStore.SaveSheetPng(Batch.Id, ms.StudentId, 1, bmp, out var hash);
                if (cache is not null)
                {
                    try { cache.SaveThumbnail(pngPath, 1, bmp); }
                    catch { /* 缩略图失败时后台水合会自动补救 */ }
                }

                var meta = new EssayEvaluationPageMeta(
                    SourceQuestionId: string.Empty,
                    SheetPageIndex: 1,
                    SheetPageCount: 1,
                    PrintMode: EssayPrintMode.OriginalPaperBack,
                    IsOverflow: false,
                    PaperSizeLabel: targetPaper.DisplayLabel,
                    IsBlankPlaceholder: true);
                generated.Add((ms.StudentId, [new EssayInsertedPageSpec(pngPath, bmp.Width, bmp.Height, hash, meta)]));
                placeholderPageCount++;
                doneWork++;
                progress?.Report(doneWork * 100 / Math.Max(1, totalWork));
            }
        }, token);

        if (token.IsCancellationRequested || Batch.State != HomeworkBatchState.Editing)
            return new EssayInsertOutcome(0, 0, 0, 0);

        RecordChange("插入作文评价页", () =>
        {
            Batch.SetEssayTraceSettings(settings);
            foreach (var sid in stalePlaceholderStudentIds)
                Batch.RemoveStudentEssayEvaluationPages(sid);
            foreach (var (studentId, specs) in generated)
                Batch.ReplaceStudentEssayEvaluationPages(studentId, specs);
        });

        _essayOverflowBannerDismissed = false;
        if (PendingPages.Count == 0 && !ShowAllPages && _allPages.Count > 0)
            ShowAllPages = true;

        OnPropertyChanged(nameof(HasEssayEvaluationPages));
        OnPropertyChanged(nameof(EssayOverflowStudentCount));
        OnPropertyChanged(nameof(HasEssayOverflowWarning));
        OnPropertyChanged(nameof(EssayOverflowBannerText));
        OnPropertyChanged(nameof(EffectiveEssayTraceSettings));

        var modeText = EssayEvaluationText.PrintModeLabel(settings.PrintMode);
        var placeholderPart = placeholderPageCount > 0
            ? $"，并为 {placeholderPageCount} 名暂无评价学生补插背面留白占位以对齐双面打印"
            : string.Empty;
        if (overflowStudents > 0)
        {
            var hint = settings.PrintMode == EssayPrintMode.OriginalPaperBack
                ? $"其中 {overflowStudents} 名学生评价超过 1 页（内容已完整输出不缺字，但背面仅能印 1 页，建议精简栏目或改用空白纸打印）"
                : $"其中 {overflowStudents} 名学生评价共占多页（内容已完整输出无缺失）";
            SetStatus($"已为 {students.Count} 名学生插入 {totalInsertedPages} 页作文评价（{modeText}）{placeholderPart}；{hint}。");
        }
        else
        {
            SetStatus($"已为 {students.Count} 名学生插入 {totalInsertedPages} 页作文评价（{modeText}）{placeholderPart}，可直接预览、导出或按扫描顺序打印留痕。");
        }

        return new EssayInsertOutcome(students.Count, totalInsertedPages + placeholderPageCount, overflowStudents, backOverflowStudents);
    }

    /// <summary>
    /// 并行批改已匹配页（todo 39）：先解码裁片，再按设置的请求单位与批大小分组成批
    /// （每批超过 <see cref="GradingOptions.MaxImagesPerRequest"/> 张自动拆小，
    /// 与确认弹窗共用 <see cref="GradingBatchPlanner"/> 一份口径），以
    /// <see cref="SemaphoreSlim"/>(最高并行数) 并发调 <see cref="IGradingEngine.GradeBatchAsync"/>；
    /// 复核模式下每批跑两次并按题合并 Unstable。
    /// 先算后写：全部题目处理完且未取消、未遇鉴权拒绝才一次性写入，整次运行只记一步撤销；
    /// 取消一个字节都不写；401/403 整批中止、排队中的批不再发；单题失败只记该题
    /// Unreadable 不中断。实时日志 / 进度按完成项经 UI 线程串行追加；
    /// 答案来源由模板拥有，ShowScore 由模板判分方式决定，均随结果走。
    /// </summary>
    public async Task RunGradingAsync(
        GradingTemplate template,
        IGradingEngine engine,
        HomeworkGradingSettings settings,
        IProgress<int>? progress,
        CancellationToken token,
        IReadOnlyList<ReferencePageImage>? referencePaperImages = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(settings);

        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能批改。");
            return;
        }

        LastGradingDetectedEssay = false;
        var targets = Batch.Pages
            .Where(p => p.StudentId is not null && p.Kind != HomeworkPageKind.EssayEvaluation)
            .OrderBy(p => p.Index)
            .ToList();
        if (targets.Count == 0)
        {
            SetStatus("没有已匹配的页，无法批改。");
            return;
        }

        settings = settings.Normalized();
        var runContext = new GradingRunContext(
            template.WorkMode,
            template.PaperContext,
            template.EssayConfig,
            template.DictationConfig,
            template.Policy ?? settings.DefaultPolicy,
            referencePaperImages);
        var showScore = template.ScoreMode == GradingScoreMode.Points;
        var questionCount = template.Questions.Count;
        var parallelism = Math.Clamp(
            settings.MaxParallelism,
            HomeworkGradingSettings.MaxParallelismMin,
            HomeworkGradingSettings.MaxParallelismMax);

        // 前置跳过已由老师人工确认（IsManual）的题与非本页页码的题：不裁图、不送模型；全批均已确认直接提示返回。
        var targetStudentIds = targets.ToDictionary(p => p.Id, p => p.StudentId!.Value);
        var studentPageNumbers = GradingTemplate.BuildStudentPageNumbers(targets);

        var pendingByPage = new Dictionary<Guid, List<(int Ordinal, GradingQuestion Question)>>(targets.Count);
        var skippedManualCount = 0;
        var totalPendingQuestions = 0;
        foreach (var target in targets)
        {
            var existing = Batch.Pages.FirstOrDefault(p => p.Id == target.Id)?.Grading;
            var pageQuestions = template.HasMultiPageQuestions
                ? template.QuestionsForPage(studentPageNumbers[target.Id])
                : template.Questions;
            var pending = new List<(int Ordinal, GradingQuestion Question)>(pageQuestions.Count);
            for (var qi = 0; qi < pageQuestions.Count; qi++)
            {
                var question = pageQuestions[qi];
                if (existing is not null && existing.TryGetValue(question.Id, out var prev) && prev.IsManual)
                {
                    skippedManualCount++;
                    continue;
                }
                pending.Add((qi + 1, question));
            }
            pendingByPage[target.Id] = pending;
            totalPendingQuestions += pending.Count;
        }

        if (questionCount > 0 && totalPendingQuestions == 0 && skippedManualCount > 0)
        {
            SetStatus("本批目标题目均已由老师人工确认，本次未重复调用 AI（如需重批请先清除对应页批改）。");
            return;
        }

        var activeLivePageIds = questionCount == 0
            ? targets.Select(p => p.Id).ToHashSet()
            : targets.Where(p => pendingByPage[p.Id].Count > 0).Select(p => p.Id).ToHashSet();

        var results = targets.ToDictionary(
            p => p.Id, _ => new Dictionary<string, GradingResult>(StringComparer.Ordinal));
        var runState = new GradingRunState();
        var stateLock = new object();
        var remainingPerPage = targets.ToDictionary(p => p.Id, p => pendingByPage[p.Id].Count);
        var completedPages = new HashSet<Guid>();
        var pagesDone = 0;
        var runClock = Stopwatch.StartNew();

        // 页完成即上报一次百分比；未完成页不重复上报，且在锁内按严格递增顺序上报，避免并发收尾出现 100 → 50 倒序。
        void MarkPageCompleted(Guid pageId)
        {
            lock (stateLock)
            {
                remainingPerPage[pageId] = 0;
                if (completedPages.Add(pageId))
                {
                    pagesDone++;
                    var percent = pagesDone * 100 / targets.Count;
                    progress?.Report(percent);
                }
            }
        }

        // 单题完成：该页全部题都完成才算页完成。
        void MarkItemDone(Guid pageId)
        {
            lock (stateLock)
            {
                if (!remainingPerPage.TryGetValue(pageId, out var left) || left <= 0) return;
                remainingPerPage[pageId] = left - 1;
                if (left - 1 == 0) MarkPageCompleted(pageId);
            }
        }

        var allCrops = new List<SKBitmap>();
        try
        {
            BeginLiveGrading(
                targets,
                questionCount,
                template,
                activeLivePageIds,
                skippedManualCount,
                template.HasMultiPageQuestions ? totalPendingQuestions + skippedManualCount : null);

            await Task.Run(async () =>
            {
                // ---- 阶段一：解码 + 裁片。每页只解码一次；全部题目均已人工确认的页直接跳过，
                // 显式作文题（或整卷作文模式）按 2200px 高清裁图直接分流至阶段二作文精批通道；
                // 解码失败的页仅对待批题逐题记 Unreadable，裁切失败的题单独记，都不进批、不影响其余题目。
                var pageSlots = new List<(HomeworkPage Page, int PageOrdinal, List<GradingSlot> Slots)>();
                var essayJobs = new List<EssayGradingJob>();
                var targetsById = targets.ToDictionary(p => p.Id);
                for (var i = 0; i < targets.Count; i++)
                {
                    if (token.IsCancellationRequested) { runState.Cancelled = true; return; }

                    var page = targets[i];
                    var pageOrdinal = i + 1;
                    var pendingQuestions = pendingByPage[page.Id];
                    if (questionCount > 0 && pendingQuestions.Count == 0)
                    {
                        MarkPageCompleted(page.Id);
                        pageSlots.Add((page, pageOrdinal, []));
                        continue;
                    }

                    await RunOnUiSerialAsync(() => UpdateLivePage(page.Id, pageOrdinal)).ConfigureAwait(false);

                    var slots = new List<GradingSlot>();
                    try
                    {
                        using var decoded = PageImageDecoder.DecodePage(
                            page, settings.MaxEdge, GradingOptions.PdfDpi);
                        foreach (var (ordinal, question) in pendingQuestions)
                        {
                            if (token.IsCancellationRequested) { runState.Cancelled = true; return; }

                            try
                            {
                                var isUpfrontEssay = GradingQuestionEssayClassifier.ShouldGradeAsEssayUpfront(template, question);
                                var maxEdgeCap = isUpfrontEssay
                                    ? GradingOptions.EssayCropMaxEdge
                                    : GradingOptions.GradingCropMaxEdge;
                                var cropMaxEdge = Math.Min(Math.Max(1, settings.MaxEdge), maxEdgeCap);
                                var crop = GradingRegionCropper.Crop(
                                    decoded.Bitmap, question.Rect, settings.RegionMargin, cropMaxEdge);
                                allCrops.Add(crop);
                                var slot = new GradingSlot(page.Id, pageOrdinal, question, ordinal, crop);
                                if (isUpfrontEssay)
                                {
                                    var cfg = GradingQuestionEssayClassifier.ResolveEssayConfig(template, question);
                                    essayJobs.Add(new EssayGradingJob(slot, cfg, AlreadyCountedInProgress: false, FallbackResult: null));
                                }
                                else
                                {
                                    slots.Add(slot);
                                }
                            }
                            catch (Exception ex)
                            {
                                var unreadable = GradingResult.Unreadable(ErrorText.Describe(ex, "批改"))
                                    with { Rect = question.Rect, Score = question.Score, ShowScore = showScore };
                                lock (stateLock) results[page.Id][question.Id] = unreadable;
                                var captured = unreadable;
                                await RunOnUiSerialAsync(() =>
                                {
                                    UpdateLiveQuestion(ordinal, question);
                                    AppendLiveEntryIfNotManual(page.Id, pageOrdinal, ordinal, question, captured);
                                }).ConfigureAwait(false);
                                MarkItemDone(page.Id);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        runState.Cancelled = true;
                        return;
                    }
                    catch (Exception ex)
                    {
                        // 整页解码失败：仅对待批题逐题记 Unreadable，已人工确认的题不被覆写，不中断整批。
                        var reason = ErrorText.Describe(ex, "批改");
                        foreach (var (ordinal, question) in pendingQuestions)
                        {
                            var unreadable = GradingResult.Unreadable(reason)
                                with { Rect = question.Rect, Score = question.Score, ShowScore = showScore };
                            lock (stateLock) results[page.Id][question.Id] = unreadable;
                            var captured = unreadable;
                            await RunOnUiSerialAsync(() =>
                            {
                                UpdateLiveQuestion(ordinal, question);
                                AppendLiveEntryIfNotManual(page.Id, pageOrdinal, ordinal, question, captured);
                            }).ConfigureAwait(false);
                        }
                        MarkPageCompleted(page.Id);
                    }

                    pageSlots.Add((page, pageOrdinal, slots));
                }

                if (runState.Cancelled) return;

                // 每页 0 题的模板没有可批项：照旧写入空结果并推进页进度。
                if (questionCount == 0)
                {
                    foreach (var target in targets) MarkPageCompleted(target.Id);
                    return;
                }

                // ---- 阶段二：按请求单位分成单元（Question=每道题 / Page=每页 /
                // Paper=每份试卷），单元按批大小连续分组，组内拉平后按每请求上限拆小
                // ——与确认弹窗的 GradingBatchPlanner.PlanBatchSizes 同一条切分逻辑。
                List<List<GradingSlot>> unitSlots;
                if (settings.BatchUnit == GradingBatchUnit.Page)
                {
                    unitSlots = pageSlots
                        .Where(entry => entry.Slots.Count > 0)
                        .Select(entry => entry.Slots)
                        .ToList();
                }
                else if (settings.BatchUnit == GradingBatchUnit.Paper)
                {
                    var slotsByPageId = pageSlots.ToDictionary(e => e.Page.Id, e => e.Slots);
                    unitSlots = targets
                        .GroupBy(p => targetStudentIds[p.Id])
                        .Select(group => group.SelectMany(p => slotsByPageId[p.Id]).ToList())
                        .Where(groupSlots => groupSlots.Count > 0)
                        .ToList();
                }
                else
                {
                    unitSlots = pageSlots
                        .SelectMany(entry => entry.Slots.Select(slot => new List<GradingSlot> { slot }))
                        .ToList();
                }

                var batchSize = Math.Clamp(
                    settings.BatchSize, HomeworkGradingSettings.BatchSizeMin, HomeworkGradingSettings.BatchSizeMax);
                var subBatches = new List<List<GradingSlot>>();
                for (var start = 0; start < unitSlots.Count; start += batchSize)
                {
                    var end = Math.Min(start + batchSize, unitSlots.Count);
                    var current = new List<GradingSlot>();
                    for (var unit = start; unit < end; unit++)
                    {
                        foreach (var slot in unitSlots[unit])
                        {
                            current.Add(slot);
                            if (current.Count == GradingOptions.MaxImagesPerRequest)
                            {
                                subBatches.Add(current);
                                current = [];
                            }
                        }
                    }
                    if (current.Count > 0) subBatches.Add(current);
                }

                var batchDone = new bool[subBatches.Count];
                var frontier = 0;

                async Task ProcessSubBatchAsync(IReadOnlyList<GradingSlot> batch, int batchIndex, bool updateHeaderOnStart)
                {
                    if (token.IsCancellationRequested) { runState.Cancelled = true; return; }
                    if (runState.AuthFailure is not null) return; // 已鉴权中止：排队的批不再发。

                    if (updateHeaderOnStart)
                    {
                        var first = batch[0];
                        await RunOnUiSerialAsync(() =>
                        {
                            UpdateLivePage(first.PageId, first.PageOrdinal);
                            UpdateLiveQuestion(first.QuestionOrdinal, first.Question);
                        }).ConfigureAwait(false);
                    }

                    var items = batch
                        .Select(slot => new GradingBatchItem(slot.PageId, slot.PageOrdinal, slot.Question, slot.Crop))
                        .ToList();

                    IReadOnlyList<GradingBatchResult>? firstPass = null;
                    Exception? batchFailure = null;
                    try
                    {
                        firstPass = await engine
                            .GradeBatchWithContextAsync(items, template.AnswerSource, runContext, token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        runState.Cancelled = true;
                        return;
                    }
                    catch (HomeworkException ex) when (IsGradingAuthRejection(ex))
                    {
                        runState.AuthFailure = ex.UserFacingMessage;
                        return;
                    }
                    catch (Exception ex)
                    {
                        batchFailure = ex;
                    }

                    var firstByQuestion = new Dictionary<(Guid PageId, string QuestionId), GradingResult>();
                    if (firstPass is not null)
                    {
                        foreach (var item in firstPass)
                            firstByQuestion[(item.PageId, item.QuestionId)] = item.Result;
                    }

                    Dictionary<(Guid PageId, string QuestionId), GradingResult>? secondByQuestion = null;
                    var secondFailed = false;
                    if (batchFailure is null && settings.DoublePass)
                    {
                        try
                        {
                            var secondPass = await engine
                                .GradeBatchWithContextAsync(items, template.AnswerSource, runContext, token)
                                .ConfigureAwait(false);
                            secondByQuestion = [];
                            foreach (var item in secondPass)
                                secondByQuestion[(item.PageId, item.QuestionId)] = item.Result;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            runState.Cancelled = true;
                            return;
                        }
                        catch (HomeworkException ex) when (IsGradingAuthRejection(ex))
                        {
                            runState.AuthFailure = ex.UserFacingMessage;
                            return;
                        }
                        catch (Exception)
                        {
                            // 第二遍没能完成印证：第一遍结论已可信，不推翻，只按不一致进人工复核。
                            secondFailed = true;
                        }
                    }

                    foreach (var slot in batch)
                    {
                        GradingResult result;
                        if (batchFailure is not null)
                        {
                            result = GradingResult.Unreadable(ErrorText.Describe(batchFailure, "批改"))
                                with { Rect = slot.Question.Rect, Score = slot.Question.Score, ShowScore = showScore };
                        }
                        else if (!firstByQuestion.TryGetValue((slot.PageId, slot.Question.Id), out var graded))
                        {
                            result = GradingResult.Unreadable("模型未返回该题结果")
                                with { Rect = slot.Question.Rect, Score = slot.Question.Score, ShowScore = showScore };
                        }
                        else if (settings.DoublePass)
                        {
                            GradingResult? second = null;
                            if (secondByQuestion is not null)
                                secondByQuestion.TryGetValue((slot.PageId, slot.Question.Id), out second);
                            graded = secondFailed
                                ? graded with { Unstable = true }
                                : MergeDoublePass(graded, second);
                            result = WithMappedAnswerRect(
                                    graded, slot.Question.Rect, settings.RegionMargin,
                                    slot.Crop, slot.Question, template.WorkMode == GradingWorkMode.AnswerCard)
                                with { ShowScore = showScore, MaxScore = slot.Question.Score };
                        }
                        else
                        {
                            result = WithMappedAnswerRect(
                                    graded, slot.Question.Rect, settings.RegionMargin,
                                    slot.Crop, slot.Question, template.WorkMode == GradingWorkMode.AnswerCard)
                                with { ShowScore = showScore, MaxScore = slot.Question.Score };
                        }

                        lock (stateLock) results[slot.PageId][slot.Question.Id] = result;
                        var captured = result;
                        await RunOnUiSerialAsync(() => AppendLiveEntryIfNotManual(
                            slot.PageId, slot.PageOrdinal, slot.QuestionOrdinal, slot.Question, captured))
                            .ConfigureAwait(false);
                        MarkItemDone(slot.PageId);
                    }

                    if (!updateHeaderOnStart)
                    {
                        GradingSlot? nextFrontier = null;
                        lock (stateLock)
                        {
                            batchDone[batchIndex] = true;
                            var prevFrontier = frontier;
                            while (frontier < subBatches.Count && batchDone[frontier])
                                frontier++;
                            if (frontier != prevFrontier && frontier < subBatches.Count && subBatches[frontier].Count > 0)
                                nextFrontier = subBatches[frontier][0];
                        }
                        if (nextFrontier is { } nf)
                        {
                            await RunOnUiSerialAsync(() =>
                            {
                                UpdateLivePage(nf.PageId, nf.PageOrdinal);
                                UpdateLiveQuestion(nf.QuestionOrdinal, nf.Question);
                            }).ConfigureAwait(false);
                        }
                    }
                }

                if (subBatches.Count > 0 && subBatches[0].Count > 0)
                {
                    var head = subBatches[0][0];
                    await RunOnUiSerialAsync(() =>
                    {
                        UpdateLivePage(head.PageId, head.PageOrdinal);
                        UpdateLiveQuestion(head.QuestionOrdinal, head.Question);
                    }).ConfigureAwait(false);
                }

                if (parallelism == 1)
                {
                    // 最高并行 1：严格按规划顺序执行，保持逐题实时日志与取消语义与单批改完全一致。
                    for (var bi = 0; bi < subBatches.Count; bi++)
                    {
                        if (runState.Cancelled || runState.AuthFailure is not null) break;
                        if (token.IsCancellationRequested) { runState.Cancelled = true; break; }
                        await ProcessSubBatchAsync(subBatches[bi], bi, updateHeaderOnStart: true).ConfigureAwait(false);
                    }
                }
                else if (subBatches.Count > 0)
                {
                    // 固定并发工作池按 FIFO 顺序（0, 1, 2…）拉取子批：直接调用异步方法使前 N 批按 0→1→2 严格顺序发车，
                    // 避免 Task.Run 线程调度抢跑乱序；顶部进度页号按最早未完成前沿单调递增，不来回跳号。
                    var nextIndex = -1;
                    var workerCount = Math.Min(parallelism, subBatches.Count);
                    async Task RunWorkerAsync()
                    {
                        while (!token.IsCancellationRequested && !runState.Cancelled && runState.AuthFailure is null)
                        {
                            var idx = Interlocked.Increment(ref nextIndex);
                            if (idx >= subBatches.Count) break;
                            await ProcessSubBatchAsync(subBatches[idx], idx, updateHeaderOnStart: false).ConfigureAwait(false);
                        }
                    }
                    var workers = Enumerable.Range(0, workerCount).Select(_ => RunWorkerAsync()).ToArray();
                    try
                    {
                        await Task.WhenAll(workers).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        runState.Cancelled = true;
                    }
                }

                // ---- 阶段二 B：运行时自动识别的作文题升级（IsEssay == null 且常规批改返回 is_essay: true）
                if (!runState.Cancelled && runState.AuthFailure is null && !token.IsCancellationRequested)
                {
                    var autoDetectedByPage = new Dictionary<Guid, List<(GradingSlot Slot, GradingResult Previous)>>();
                    foreach (var entry in pageSlots)
                    {
                        foreach (var slot in entry.Slots)
                        {
                            if (slot.Question.IsEssay is not null) continue;
                            GradingResult? prevResult;
                            lock (stateLock)
                                results[slot.PageId].TryGetValue(slot.Question.Id, out prevResult);
                            if (prevResult is null || !prevResult.IsEssay
                                || prevResult.Verdict == GradingVerdict.Blank
                                || prevResult.EssayReport is not null)
                                continue;

                            if (!autoDetectedByPage.TryGetValue(slot.PageId, out var list))
                                autoDetectedByPage[slot.PageId] = list = [];
                            list.Add((slot, prevResult));
                        }
                    }

                    foreach (var (pageId, detectedList) in autoDetectedByPage)
                    {
                        if (token.IsCancellationRequested) { runState.Cancelled = true; break; }
                        if (!targetsById.TryGetValue(pageId, out var page)) continue;
                        try
                        {
                            using var decoded = PageImageDecoder.DecodePage(
                                page, settings.MaxEdge, GradingOptions.PdfDpi);
                            var essayMaxEdge = Math.Min(Math.Max(1, settings.MaxEdge), GradingOptions.EssayCropMaxEdge);
                            foreach (var (slot, prevResult) in detectedList)
                            {
                                var hiCrop = GradingRegionCropper.Crop(
                                    decoded.Bitmap, slot.Question.Rect, settings.RegionMargin, essayMaxEdge);
                                allCrops.Add(hiCrop);
                                var upgradedSlot = slot with { Crop = hiCrop };
                                var cfg = GradingQuestionEssayClassifier.ResolveEssayConfig(template, slot.Question);
                                essayJobs.Add(new EssayGradingJob(upgradedSlot, cfg, AlreadyCountedInProgress: true, FallbackResult: prevResult));
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            runState.Cancelled = true;
                            break;
                        }
                        catch (Exception)
                        {
                            // 重裁失败时保留一阶段常规结果，不中断整批。
                        }
                    }
                }

                // ---- 阶段二 C：独立高分辨率作文深度精批（单篇独立调用 GradeEssayAsync，生成完整 EssayEvaluationReport）
                if (essayJobs.Count > 0 && !runState.Cancelled && runState.AuthFailure is null && !token.IsCancellationRequested)
                {
                    async Task ProcessEssayJobAsync(EssayGradingJob job)
                    {
                        if (token.IsCancellationRequested) { runState.Cancelled = true; return; }
                        if (runState.AuthFailure is not null) return;

                        var slot = job.Slot;
                        await RunOnUiSerialAsync(() =>
                        {
                            UpdateLivePage(slot.PageId, slot.PageOrdinal);
                            UpdateLiveQuestion(slot.QuestionOrdinal, slot.Question with
                            {
                                Label = $"作文精批 · {slot.Question.Label}",
                            });
                        }).ConfigureAwait(false);

                        GradingResult? essayResult = null;
                        Exception? essayFailure = null;
                        try
                        {
                            essayResult = await engine
                                .GradeEssayAsync(slot.Crop, slot.Question, job.Config, runContext, token)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            runState.Cancelled = true;
                            return;
                        }
                        catch (HomeworkException ex) when (IsGradingAuthRejection(ex))
                        {
                            runState.AuthFailure = ex.UserFacingMessage;
                            return;
                        }
                        catch (Exception ex)
                        {
                            essayFailure = ex;
                        }

                        GradingResult finalResult;
                        if (essayFailure is not null || essayResult is null)
                        {
                            finalResult = job.FallbackResult ?? (GradingResult.Unreadable(
                                essayFailure is not null ? ErrorText.Describe(essayFailure, "作文精批") : "模型未返回作文评阅结果")
                                with { Rect = slot.Question.Rect, Score = slot.Question.Score, ShowScore = showScore, IsEssay = true });
                        }
                        else
                        {
                            finalResult = WithMappedAnswerRect(essayResult, slot.Question.Rect, settings.RegionMargin)
                                with
                                {
                                    ShowScore = showScore,
                                    MaxScore = slot.Question.Score,
                                    IsEssay = true,
                                };
                        }

                        lock (stateLock) results[slot.PageId][slot.Question.Id] = finalResult;
                        var captured = finalResult;
                        if (job.AlreadyCountedInProgress)
                        {
                            await RunOnUiSerialAsync(() => ReplaceLivePreviewMark(slot.PageId, slot.Question, captured))
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            await RunOnUiSerialAsync(() => AppendLiveEntryIfNotManual(
                                slot.PageId, slot.PageOrdinal, slot.QuestionOrdinal, slot.Question, captured))
                                .ConfigureAwait(false);
                            MarkItemDone(slot.PageId);
                        }
                    }

                    if (parallelism == 1)
                    {
                        for (var ei = 0; ei < essayJobs.Count; ei++)
                        {
                            if (runState.Cancelled || runState.AuthFailure is not null) break;
                            if (token.IsCancellationRequested) { runState.Cancelled = true; break; }
                            await ProcessEssayJobAsync(essayJobs[ei]).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        var nextEssay = -1;
                        var workerCount = Math.Min(parallelism, essayJobs.Count);
                        async Task RunEssayWorkerAsync()
                        {
                            while (!token.IsCancellationRequested && !runState.Cancelled && runState.AuthFailure is null)
                            {
                                var idx = Interlocked.Increment(ref nextEssay);
                                if (idx >= essayJobs.Count) break;
                                await ProcessEssayJobAsync(essayJobs[idx]).ConfigureAwait(false);
                            }
                        }
                        var essayWorkers = Enumerable.Range(0, workerCount).Select(_ => RunEssayWorkerAsync()).ToArray();
                        try
                        {
                            await Task.WhenAll(essayWorkers).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            runState.Cancelled = true;
                        }
                    }
                }
            });

            if (runState.Cancelled || token.IsCancellationRequested)
            {
                SetStatus("已取消，未改动。");
                return;
            }

            if (runState.AuthFailure is not null)
            {
                SetStatus(runState.AuthFailure);
                return;
            }

            if (Batch.State != HomeworkBatchState.Editing)
            {
                SetStatus("当前批次已结束编辑，不能修改。");
                return;
            }

            runClock.Stop();
            var preservedManualCount = 0;
            var summaryPages = new List<IReadOnlyDictionary<string, GradingResult>>();
            var pagesToWrite = new List<(Guid PageId, IReadOnlyDictionary<string, GradingResult> Merged)>();

            foreach (var target in targets)
            {
                var page = Batch.Pages.FirstOrDefault(p => p.Id == target.Id);
                if (page is null) continue; // 批改中途被删的页安全跳过，避免抛未捕获异常。

                var existing = page.Grading;
                var wasFullySkippedUpfront = questionCount > 0 && pendingByPage[target.Id].Count == 0;
                if (wasFullySkippedUpfront)
                {
                    // 整页模板题均在前置阶段因 IsManual 跳过：保持原样不写回，仅计入完成摘要与保留数。
                    if (existing is { Count: > 0 })
                    {
                        summaryPages.Add(existing);
                        preservedManualCount += existing.Values.Count(r => r.IsManual);
                    }
                    continue;
                }

                var merged = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
                foreach (var (questionId, graded) in results[target.Id])
                    merged[questionId] = graded;

                if (existing is not null)
                {
                    foreach (var (questionId, prev) in existing)
                    {
                        if (!prev.IsManual) continue;
                        merged[questionId] = prev;
                        preservedManualCount++;
                    }
                }

                summaryPages.Add(merged);
                if (existing is null || !GradingsEqual(existing, merged))
                    pagesToWrite.Add((target.Id, merged));
            }

            var pageCount = summaryPages.Count;
            var questionTotal = summaryPages.Sum(r => r.Count);
            var allSummaryResults = summaryPages.SelectMany(r => r.Values).ToList();
            var summaryBreakdown = GradingVerdictBreakdown.FromResults(allSummaryResults);
            var timeoutCount = allSummaryResults.Count(GradingVerdictOption.IsTimeoutFailure);
            var serviceErrorCount = allSummaryResults.Count(GradingVerdictOption.IsServiceFailure);

            if (pagesToWrite.Count > 0)
            {
                RecordChange("AI 批改", () =>
                {
                    foreach (var (pageId, merged) in pagesToWrite)
                    {
                        var page = Batch.Pages.FirstOrDefault(p => p.Id == pageId);
                        if (page is null) continue;
                        if (page.Grading is not null && GradingsEqual(page.Grading, merged)) continue;
                        Batch.SetGrading(pageId, merged);
                    }
                });
            }

            LastGradingSummary = new GradingCompletionSummary(
                pageCount, questionTotal, runClock.Elapsed, summaryBreakdown, timeoutCount, serviceErrorCount);
            LastGradingDetectedEssay = allSummaryResults.Any(r => r.EssayReport is not null);
            if (LastGradingDetectedEssay) _essayOverflowBannerDismissed = false;
            OnPropertyChanged(nameof(HasEssayGrading));
            var statusParts = new List<string>();
            if (LastGradingDetectedEssay) statusParts.Add("含深度作文精批");
            if (preservedManualCount > 0) statusParts.Add($"保留老师改判 {preservedManualCount} 处");
            if (timeoutCount > 0) statusParts.Add($"其中 {timeoutCount} 题请求超时，可点「总 Agent 解决超时」排查补批");
            else if (serviceErrorCount > 0) statusParts.Add($"其中 {serviceErrorCount} 题服务异常，可点「总 Agent 处理异常」排查补批");
            SetStatus(statusParts.Count > 0
                ? $"批改完成：{pageCount} 页、{questionTotal} 题（{string.Join("；", statusParts)}）。"
                : $"批改完成：{pageCount} 页、{questionTotal} 题。");
        }
        finally
        {
            foreach (var crop in allCrops) crop.Dispose();
            EndLiveGrading();
        }
    }

    // ----------------------------- 复核模式（两遍批改） -----------------------------

    /// <summary>两遍合并：一致取第一次且 Unstable=false；不一致或第二遍缺失保留第一次判定与内容，仅置 Unstable=true。</summary>
    private static GradingResult MergeDoublePass(GradingResult first, GradingResult? second) =>
        second is not null && first.Verdict == second.Verdict && SameAnswer(first.StudentAnswer, second.StudentAnswer)
            ? first with
            {
                Unstable = false,
                AnswerRect = first.AnswerRect ?? second.AnswerRect,
                SubMarks = first.SubMarks ?? second.SubMarks,
            }
            : first with
            {
                Unstable = true,
                AnswerRect = first.AnswerRect ?? second?.AnswerRect,
                SubMarks = first.SubMarks ?? second?.SubMarks,
            };

    /// <summary>
    /// 把裁图内的答案定位坐标（含分小问 <see cref="GradingResult.SubMarks"/>）换算为整页归一化坐标，
    /// 让留痕直接落在学生答案与各小题答案上；假引擎或未返回坐标时安全回退。
    /// </summary>
    internal static GradingResult WithMappedAnswerRect(
        GradingResult result,
        NormalizedRect questionRect,
        double marginRatio,
        SKBitmap? crop = null,
        GradingQuestion? question = null,
        bool answerCardMode = false)
    {
        var isChoiceBlock = answerCardMode && question is not null && result.SubMarks is { Count: >= 2 } &&
                            (result.IsObjective == true ||
                             GradingChoiceBubbleLocator.LooksLikeChoiceBlock(question) ||
                             GradingChoiceBubbleLocator.LooksLikeChoiceResult(result));

        if (isChoiceBlock)
        {
            var mappedTopChoice = result.Verdict == GradingVerdict.Blank || result.AnswerRect is not { IsUsableSubMark: true } ansChoice
                ? null
                : GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, ansChoice);
            var mappedSubsChoice = crop is not null
                ? GradingChoiceBubbleLocator.LocateAndMapSubMarks(crop, question!, marginRatio, result.SubMarks!)
                : result.SubMarks!
                    .Select(sub => sub.Verdict == GradingVerdict.Blank || sub.AnswerRect is not { IsUsableSubMark: true } subAns
                        ? sub with { AnswerRect = null }
                        : sub with { AnswerRect = GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, subAns) })
                    .ToArray();
            return result with
            {
                AnswerRect = mappedTopChoice,
                SubMarks = mappedSubsChoice,
                IsObjective = result.IsObjective ?? true,
            };
        }

        if (crop is not null && question is not null && !result.IsEssay)
        {
            var (refinedTop, refinedSubs) = GradingBlankAnswerLocator.RefineAndMapFillInMarks(
                crop, question, marginRatio, result);
            return result with { AnswerRect = refinedTop, SubMarks = refinedSubs };
        }

        var mappedTop = result.Verdict == GradingVerdict.Blank || result.AnswerRect is not { IsUsableSubMark: true } ans
            ? null
            : GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, ans);

        IReadOnlyList<GradingSubMark>? mappedSubs = null;
        if (result.SubMarks is { Count: > 0 } subs)
        {
            mappedSubs = subs
                .Select(sub => sub.Verdict == GradingVerdict.Blank || sub.AnswerRect is not { IsUsableSubMark: true } subAns
                    ? sub with { AnswerRect = null }
                    : sub with { AnswerRect = GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, subAns) })
                .ToArray();
        }

        return result with { AnswerRect = mappedTop, SubMarks = mappedSubs };
    }

    /// <summary>作答归一化：去首尾空白、忽略大小写后比较；未作答与空串视为一致。</summary>
    private static bool SameAnswer(string? left, string? right) =>
        string.Equals(left?.Trim() ?? string.Empty, right?.Trim() ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);

    // ----------------------------- AI 匹配（姓名 / 学号区域框选 + 读取） -----------------------------

    private NormalizedRect? _draftMatchRegion;
    private bool _isSelectingMatchRegion;
    private bool _autoPairContinuationAfterAiMatch;

    /// <summary>AI 匹配服务拒绝（401/403）的固定文案标记，与 HttpGradingEngine 的「{label}服务拒绝」一致；命中即整批中止。</summary>
    private const string MatchAuthRejectedText = "匹配服务拒绝";

    /// <summary>
    /// 批次级匹配区域：老师框选的姓名 / 学号位置，供 AI 匹配裁切；与填涂区一样不进撤销快照。
    /// </summary>
    public NormalizedRect? MatchRegion => Batch.MatchRegion;

    public bool HasMatchRegion => Batch.MatchRegion is not null;

    /// <summary>
    /// 预览画布上是否展示只读的姓名 / 学号匹配框：
    /// 处于框选草稿、正在 AI 批改、人工批改、当前页已有批改留痕，或当前页属于学生第 2 页及以上（背面）时均自动隐藏，
    /// 避免在答题卡背面或批改画面上叠加无关的姓名框。
    /// </summary>
    public bool ShowMatchRegionOverlay
    {
        get
        {
            if (!HasMatchRegion || IsSelectingMatchRegion || IsGradingLive || IsManualGrading)
                return false;
            if (HasPreviewGradingMarks)
                return false;
            if (_selectedPage is not { } selected)
                return false;
            if (selected.IsEssayEvaluationPage)
                return false;
            return !IsSelectedPageBackSide(selected.Page);
        }
    }

    private bool IsSelectedPageBackSide(HomeworkPage page) =>
        GradingTemplate.IsBackSidePage(Batch.Pages, page, Batch.ExpectedPagesPerStudent);

    public string MatchRegionSummary =>
        Batch.MatchRegion is null ? "匹配区域：未框选" : "匹配区域：已框选";

    public bool IsSelectingMatchRegion
    {
        get => _isSelectingMatchRegion;
        private set
        {
            if (!SetProperty(ref _isSelectingMatchRegion, value)) return;
            OnPropertyChanged(nameof(ShowMatchRegionOverlay));
        }
    }

    /// <summary>框选控件双向绑定的草稿矩形；只有点「应用」才写回批次。</summary>
    public NormalizedRect? DraftMatchRegion
    {
        get => _draftMatchRegion;
        set => SetProperty(ref _draftMatchRegion, value);
    }

    /// <summary>有页、开了「启用 AI 匹配」且已框选区域，按钮才放开。</summary>
    public bool CanRunAiMatching => HasPages && _aiMatchingEnabled && HasMatchRegion;

    /// <summary>按钮悬浮提示：先说清为什么不能点，再说清发送边界（只送框选裁片）。</summary>
    public string AiMatchingTip => !_aiMatchingEnabled
        ? "未启用 AI 匹配。请先在「批改设置」里打开「启用 AI 匹配」开关。"
        : !HasPages
            ? "还没有作业页，导入后才能匹配。"
            : !HasMatchRegion
                ? "先点「框选匹配区域」框出姓名 / 学号的位置。"
                : "只发送老师框选的姓名 / 学号区域，不含题目与整页。";

    /// <summary>「框选匹配区域」按钮门槛：批次还在编辑且有作业页。</summary>
    public bool CanStartMatchRegion => Batch.State == HomeworkBatchState.Editing && HasPages;

    /// <summary>按钮悬浮提示：不能点时说清原因，能点时说清怎么用、只送哪一块。</summary>
    public string MatchRegionTip => Batch.State != HomeworkBatchState.Editing
        ? "批次已结束编辑，不能修改匹配区域。"
        : !HasPages
            ? "先导入作业页，再框选匹配区域。"
            : "在预览上框出姓名 / 学号的位置，AI 匹配只发送这一块裁片。";

    /// <summary>进入匹配区域框选：草稿预填当前区域方便微调；与填涂框选互斥（共用同一预览面）。</summary>
    public void StartMatchRegionSelection()
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改匹配区域。");
            return;
        }

        // 导入页后默认不选页；没选中但有页时自动选第一页，别让老师点了没反应。
        if (SelectedPage is null && _allPages.Count > 0)
        {
            SetSelectedPage(_allPages.OrderBy(p => p.Page.Index).First());
        }

        if (SelectedPage is null)
        {
            SetStatus("先导入作业页，再框选匹配区域。");
            return;
        }

        IsSelectingFillInRegion = false;
        DraftFillInRegion = null;
        DraftMatchRegion = Batch.MatchRegion;
        IsSelectingMatchRegion = true;
        SetStatus("在预览上拖动框选姓名 / 学号的位置，完成后点「应用」。");
    }

    /// <summary>把草稿写回批次级匹配区域；与填涂区一样不进撤销快照，不记撤销步。</summary>
    public void ApplyMatchRegion()
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改匹配区域。");
            return;
        }

        if (DraftMatchRegion is null || !DraftMatchRegion.IsUsable)
        {
            SetStatus("请先框选一个有效的姓名 / 学号区域。");
            return;
        }

        try
        {
            Batch.SetMatchRegion(DraftMatchRegion.Clamp());
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "应用匹配区域"));
            return;
        }

        IsSelectingMatchRegion = false;
        OnPropertyChanged(nameof(MatchRegion));
        OnPropertyChanged(nameof(HasMatchRegion));
        OnPropertyChanged(nameof(ShowMatchRegionOverlay));
        OnPropertyChanged(nameof(ShowPreviewSummaryBadge));
        OnPropertyChanged(nameof(MatchRegionSummary));
        OnPropertyChanged(nameof(CanRunAiMatching));
        OnPropertyChanged(nameof(AiMatchingTip));
        RequestMatchRegionCropPreview();
        SetStatus("匹配区域已保存：AI 匹配只会发送这一块裁片。");
    }

    public void CancelMatchRegionSelection()
    {
        DraftMatchRegion = null;
        IsSelectingMatchRegion = false;
        SetStatus("已取消框选。");
    }

    /// <summary>
    /// AI 匹配主流程：只处理未匹配页，按 <see cref="HomeworkGradingSettings.MaxParallelism"/>
    /// 与批改共用同一套 <see cref="SemaphoreSlim"/> 并发调度；先解码并按批次匹配区域裁出姓名 / 学号裁片
    /// 交给读取器（它只看得见裁片，不知道整页），再按名单解析。先算后写：全部页处理完且
    /// 未取消、未遇鉴权拒绝才按页序号确定性一次性写入，整次运行只记一步撤销；取消一个字节都不写；
    /// 401/403 立即中止并取消排队请求；单页失败只记该页未匹配与原因不中断整批。
    /// 直接命中直接匹配；模糊命中先匹配再置「待确认」建议；未命中 / 歧义 / 超应交页数 /
    /// 单页失败留待人工，原因写在页级备注（NeedsConfirmation=false，不计入待确认数）。
    /// </summary>
    public async Task RunAiMatchingAsync(
        IRosterMatchReader reader,
        HomeworkGradingSettings settings,
        IProgress<int>? progress,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(settings);

        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能匹配。");
            return;
        }

        if (Batch.MatchRegion is not { } region || !region.IsUsable)
        {
            SetStatus("请先点「框选匹配区域」框出姓名 / 学号的位置。");
            return;
        }

        var targets = Batch.Pages
            .Where(p => p.StudentId is null && p.Kind != HomeworkPageKind.EssayEvaluation)
            .OrderBy(p => p.Index)
            .ToList();
        if (targets.Count == 0)
        {
            SetStatus("没有待匹配的页。");
            return;
        }

        settings = settings.Normalized();
        var parallelism = Math.Clamp(
            settings.MaxParallelism,
            HomeworkGradingSettings.MaxParallelismMin,
            HomeworkGradingSettings.MaxParallelismMax);
        var expected = Batch.ExpectedPagesPerStudent;
        var classes = Batch.Classes.ToList();
        var roster = Batch.Students.ToList();
        var existingCounts = Batch.Pages
            .Where(p => p.StudentId is not null && p.Kind != HomeworkPageKind.EssayEvaluation)
            .GroupBy(p => p.StudentId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());
        var decisions = new RosterMatchDecision?[targets.Count];
        var cancelled = false;
        string? authFailure = null;

        await Task.Run(async () =>
        {
            var stateLock = new object();
            var pdfDecodeLock = new object();
            var progressLock = new object();
            var completedCount = 0;
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);

            bool HasAborted()
            {
                lock (stateLock) return cancelled || authFailure is not null;
            }

            void MarkCancelled()
            {
                lock (stateLock) cancelled = true;
            }

            void RecordAuthFailure(string message)
            {
                lock (stateLock) authFailure ??= message;
                try { runCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            void ReportItemCompleted()
            {
                lock (progressLock)
                {
                    completedCount++;
                    progress?.Report(completedCount * 100 / targets.Count);
                }
            }

            async Task ProcessPageAsync(int index, SemaphoreSlim? gate)
            {
                if (gate is not null)
                {
                    try
                    {
                        await gate.WaitAsync(runCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        MarkCancelled();
                        return;
                    }
                    catch (OperationCanceledException) when (runCts.IsCancellationRequested)
                    {
                        return;
                    }
                }

                try
                {
                    if (token.IsCancellationRequested) { MarkCancelled(); return; }
                    if (HasAborted()) return;

                    var page = targets[index];
                    try
                    {
                        using var crop = CropMatchRegionForPage(page, region, pdfDecodeLock, runCts.Token);
                        decisions[index] = await RosterMatchResolver.ResolveWithClassPriorityAsync(
                            reader, crop, classes, roster,
                            id => existingCounts.GetValueOrDefault(id), expected, runCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        MarkCancelled();
                        return;
                    }
                    catch (OperationCanceledException) when (runCts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (HomeworkException ex) when (
                        ex.Message.Contains(MatchAuthRejectedText, StringComparison.Ordinal))
                    {
                        RecordAuthFailure(ex.UserFacingMessage);
                        return;
                    }
                    catch (Exception ex)
                    {
                        // 单页失败只记该页未匹配与原因，不中断整批。
                        decisions[index] = new RosterMatchDecision(
                            null, RosterMatchStatus.Unmatched, false, ErrorText.Describe(ex, "AI 匹配"));
                    }

                    if (!HasAborted() && !token.IsCancellationRequested)
                        ReportItemCompleted();
                }
                finally
                {
                    gate?.Release();
                }
            }

            if (parallelism == 1)
            {
                // 最高并行 1：严格按页序号顺序执行，保持取消与鉴权中断语义完全确定。
                for (var i = 0; i < targets.Count; i++)
                {
                    if (HasAborted()) break;
                    if (token.IsCancellationRequested) { MarkCancelled(); break; }
                    await ProcessPageAsync(i, null).ConfigureAwait(false);
                }
            }
            else
            {
                using var gate = new SemaphoreSlim(parallelism, parallelism);
                try
                {
                    await Task.WhenAll(Enumerable.Range(0, targets.Count).Select(i => ProcessPageAsync(i, gate)))
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    MarkCancelled();
                }
            }
        });

        if (cancelled || token.IsCancellationRequested)
        {
            SetStatus("已取消，未改动。");
            return;
        }

        if (authFailure is not null)
        {
            SetStatus(authFailure);
            return;
        }

        var matched = 0;
        var suggested = 0;
        var autoPaired = 0;
        var pairAfter = _autoPairContinuationAfterAiMatch && expected >= 2;
        RecordChange("AI 匹配", () =>
        {
            for (var i = 0; i < targets.Count; i++)
            {
                var decision = decisions[i];
                if (decision is null) continue;
                var pageId = targets[i].Id;

                if (decision.StudentId is not { } studentId)
                {
                    Batch.SetMatchSuggestion(pageId, new PageMatchSuggestion(false, decision.Reason));
                    continue;
                }

                // 双保险：绝不覆盖已有匹配，也不给已交齐的学生加页。
                var page = Batch.Pages.FirstOrDefault(p => p.Id == pageId);
                if (page is null || page.StudentId is not null) continue;
                if (Batch.OriginalPagesOf(studentId).Count >= expected)
                {
                    Batch.SetMatchSuggestion(pageId, new PageMatchSuggestion(
                        false, "AI 读到的学生已达应交页数上限，请人工匹配。"));
                    continue;
                }

                // Batch.Match 会清掉建议标记，模糊命中必须在匹配之后重新写入待确认标记。
                Batch.Match(pageId, studentId);
                if (decision.Status == RosterMatchStatus.Suggested)
                {
                    Batch.SetMatchSuggestion(pageId, new PageMatchSuggestion(true, decision.Reason));
                    suggested++;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(decision.Reason))
                        Batch.SetMatchSuggestion(pageId, new PageMatchSuggestion(false, decision.Reason));
                    matched++;
                }
            }

            if (pairAfter)
            {
                var plan = SequentialContinuationPlanner.Plan(Batch, expected);
                foreach (var item in plan.Assignments)
                {
                    Batch.Match(item.PageId, item.StudentId);
                    autoPaired++;
                }
            }
        });

        var unmatched = Math.Max(0, targets.Count - matched - suggested - autoPaired);
        var pairSuffix = autoPaired > 0 ? $" · 顺延 {autoPaired} 页" : string.Empty;
        var summaryMsg = $"AI 匹配完成：直接匹配 {matched} 页 · 待确认 {suggested} 页{pairSuffix} · 未匹配 {unmatched} 页。";
        SetStatus(summaryMsg);

        if (PendingPages.Count == 0 && !ShowAllPages && _allPages.Count > 0)
            ShowAllPages = true;

        ClearExternalActivePages();
        ExternalSyncEntries.Clear();
        ExternalSyncStages.Clear();
        ExternalSyncWorkers.Clear();
        OnPropertyChanged(nameof(HasExternalSyncEntries));
        OnPropertyChanged(nameof(ShowExternalSyncLogPanel));
        OnPropertyChanged(nameof(HasExternalSyncStages));
        OnPropertyChanged(nameof(HasExternalSyncWorkers));
        ExternalSyncIndeterminate = false;
        ExternalSyncParallelBadge = string.Empty;
        ExternalSyncFocusText = string.Empty;
        ExternalSyncCountText = string.Empty;
        ExternalSyncBreakdownText = string.Empty;
        ExternalBarCorrectCount = matched + autoPaired;
        ExternalBarPartialCount = suggested;
        ExternalBarIncorrectCount = 0;
        ExternalBarOtherCount = unmatched;
        ExternalBarPendingCount = 0;
        ExternalSyncPercent = 100;
        IsExternalSyncRunning = false;
        ExternalSyncTitle = "AI 匹配完成";
        ExternalSyncDetail = $"直接匹配 {matched} 页 · 待确认 {suggested} 页{pairSuffix} · 未匹配 {unmatched} 页";
        ShowExternalSyncBanner = true;
        OnPropertyChanged(nameof(ShowExternalSyncActionButton));
        OnPropertyChanged(nameof(IsSelectedPageExternalAgentActive));
        OnPropertyChanged(nameof(SelectedPageExternalWorkerText));

        if (suggested > 0 && _allPages.FirstOrDefault(p => p.HasAiMatchSuggestion) is { } firstSuggested)
        {
            EnsurePageVisibleInFilter(firstSuggested);
            SetSelectedPage(firstSuggested);
        }
        else
        {
            RequestMatchRegionCropPreview();
        }
    }

    /// <summary>解锁单页并裁出姓名 / 学号区域位图；PDF 页渲染经专用锁进入以免并发调用 PDFium 产生原生竞争。</summary>
    private static SKBitmap CropMatchRegionForPage(
        HomeworkPage page, NormalizedRect region, object pdfDecodeLock, CancellationToken token)
    {
        DecodedPageImage decoded;
        if (page.Kind == HomeworkPageKind.PdfPage)
        {
            lock (pdfDecodeLock)
            {
                token.ThrowIfCancellationRequested();
                decoded = PageImageDecoder.DecodePage(
                    page, RosterMatchOptions.MaxEdge, RosterMatchOptions.PdfDpi);
            }
        }
        else
        {
            token.ThrowIfCancellationRequested();
            decoded = PageImageDecoder.DecodePage(
                page, RosterMatchOptions.MaxEdge, RosterMatchOptions.PdfDpi);
        }

        using (decoded)
        {
            return GradingRegionCropper.Crop(
                decoded.Bitmap, region, RosterMatchOptions.MarginRatio, RosterMatchOptions.MaxEdge);
        }
    }

    /// <summary>是否开启「AI 匹配后自动将紧随的未匹配背面顺延给上一位学生」（仅在每人应交 ≥ 2 页时生效）。</summary>
    public bool AutoPairContinuationAfterAiMatch
    {
        get => _autoPairContinuationAfterAiMatch;
        set => SetProperty(ref _autoPairContinuationAfterAiMatch, value);
    }

    /// <summary>仍待老师确认的 AI 匹配建议页数；提交前用它拦截提醒（直接读批次，单一事实来源）。</summary>
    public int PendingAiMatchSuggestionCount =>
        Batch.Pages.Count(p => p.MatchSuggestion is { NeedsConfirmation: true });

    public bool HasSelectedPageAiMatchSuggestion => SelectedPage?.HasAiMatchSuggestion == true;

    /// <summary>选中页是否有任何 AI 匹配备注（含待确认建议，以及 AI 未命中 / 超限说明）。</summary>
    public bool HasSelectedPageAiMatchNote => SelectedPage?.HasAiMatchNote == true;

    public string SelectedPageAiMatchBannerTitle =>
        HasSelectedPageAiMatchSuggestion ? "AI 匹配建议" : "AI 匹配说明";

    public string SelectedPageAiMatchCanvasHeadline =>
        SelectedPage is { HasAiMatchSuggestion: true } row
            ? $"AI 建议 · {row.Student?.Name ?? row.Label}"
            : "AI 匹配说明";

    public string SelectedPageAiMatchSuggestionReason =>
        SelectedPage?.AiMatchSuggestionReason ?? string.Empty;

    /// <summary>从画布预览或左栏跳转查看下一条需要确认（优先）或带 AI 说明的页面。</summary>
    public void JumpToNextAiSuggestion()
    {
        var candidates = _allPages
            .Where(p => p.HasAiMatchNote)
            .OrderByDescending(p => p.HasAiMatchSuggestion)
            .ThenBy(p => p.Page.Index)
            .ToList();

        if (candidates.Count == 0)
        {
            SetStatus("当前批次没有待确认或带 AI 备注的页面。");
            return;
        }

        var currentIndex = _selectedPage is null
            ? -1
            : candidates.FindIndex(p => p.Id == _selectedPage.Id);
        var next = candidates[(currentIndex + 1) % candidates.Count];
        EnsurePageVisibleInFilter(next);
        SetSelectedPage(next);
    }

    public void DismissExternalSyncBanner()
    {
        ClearExternalActivePages();
        ExternalSyncStages.Clear();
        ExternalSyncWorkers.Clear();
        ExternalBarCorrectCount = 0;
        ExternalBarPartialCount = 0;
        ExternalBarIncorrectCount = 0;
        ExternalBarOtherCount = 0;
        ExternalBarPendingCount = 0;
        OnPropertyChanged(nameof(HasExternalSyncStages));
        OnPropertyChanged(nameof(HasExternalSyncWorkers));
        OnPropertyChanged(nameof(IsSelectedPageExternalAgentActive));
        OnPropertyChanged(nameof(SelectedPageExternalWorkerText));
        ShowExternalSyncBanner = false;
        IsExternalSyncRunning = false;
        ExternalSyncIndeterminate = false;
        OnPropertyChanged(nameof(ShowExternalSyncActionButton));
    }

    public void ToggleExternalSyncLogExpanded() =>
        IsExternalSyncLogExpanded = !IsExternalSyncLogExpanded;

    public void SelectExternalLogPage(Guid? pageId)
    {
        if (pageId is not { } pid) return;
        var target = _allPages.FirstOrDefault(p => p.Id == pid);
        if (target is null) return;
        EnsurePageVisibleInFilter(target);
        SetSelectedPage(target);
    }

    public void SelectExternalWorkerPage(Guid? pageId) => SelectExternalLogPage(pageId);

    /// <summary>由总控 Agent 调用：定位工作区到指定页与可选题号。</summary>
    public bool FocusPageAndQuestion(Guid pageId, string? questionId = null)
    {
        var target = _allPages.FirstOrDefault(p => p.Id == pageId);
        if (target is null) return false;
        EnsurePageVisibleInFilter(target);
        SetSelectedPage(target);
        if (!string.IsNullOrWhiteSpace(questionId))
            SelectGradingQuestion(questionId.Trim());
        return true;
    }

    /// <summary>由总控 Agent 调用：把一次批改/匹配变更作为单步可撤销记录原子写回批次。</summary>
    public bool ApplyExternalMutation(string undoLabel, Action<HomeworkBatch> mutate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(undoLabel);
        ArgumentNullException.ThrowIfNull(mutate);
        if (Batch.State != HomeworkBatchState.Editing) return false;
        RecordChange(undoLabel, () => mutate(Batch));
        return true;
    }

    internal static GradingResult CombineDoublePass(GradingResult first, GradingResult? second) =>
        MergeDoublePass(first, second);

    /// <summary>接收 WorkBuddy MCP 子代理实时上报的进度与步骤（不改写批次快照）。</summary>
    public void ApplyExternalProgressSignal(ExternalBatchSyncSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (signal.BatchId != Batch.Id) return;

        ApplyExternalSignalTelemetry(signal);

        if (IsExternalSyncRunning && FollowExternalAgentFocus)
        {
            var focusId = signal.HighlightPageId ?? signal.ActivePageIds?.FirstOrDefault();
            if (focusId is { } fid &&
                _allPages.FirstOrDefault(p => p.Id == fid) is { } focusTarget &&
                !ReferenceEquals(_selectedPage, focusTarget))
            {
                EnsurePageVisibleInFilter(focusTarget);
                SetSelectedPage(focusTarget);
            }
        }

        SetStatus(signal.SummaryText);
    }

    /// <summary>
    /// 把外部进程（如 TeachCraft.Mcp / WorkBuddy）写入本机的最新快照实时同步到已打开的工作区，
    /// 不触发 <see cref="ContentChanged"/>，避免 2 秒自动保存计时器覆写外部更新。
    /// </summary>
    public void RefreshFromExternalSnapshot(HomeworkBatchSnapshot snapshot, ExternalBatchSyncSignal? signal = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Id != Batch.Id) return;

        _suppressContentChanged = true;
        try
        {
            Batch.ApplyExternalSnapshot(snapshot);
            RefreshCore();

            if (_allPages.Count > 0 && PendingPages.Count == 0 && !ShowAllPages)
                ShowAllPages = true;

            PageItemViewModel? focusTarget = null;
            if (signal?.HighlightPageId is { } highlightId)
                focusTarget = _allPages.FirstOrDefault(p => p.Id == highlightId);
            focusTarget ??= _allPages.FirstOrDefault(p => p.HasAiMatchSuggestion);
            if (_selectedPage is null)
                focusTarget ??= VisiblePages.FirstOrDefault();

            if (focusTarget is not null)
            {
                EnsurePageVisibleInFilter(focusTarget);
                SetSelectedPage(focusTarget);
            }
            else if (_selectedPage is { } current)
            {
                SetSelectedPage(current);
            }
        }
        finally
        {
            _suppressContentChanged = false;
        }

        if (_cache is { } cache)
        {
            var missing = _allPages
                .Where(p => string.IsNullOrEmpty(p.ThumbnailPath) || !File.Exists(p.ThumbnailPath))
                .ToList();
            if (missing.Count > 0)
                HydrateMissingThumbnails(cache, missing);
        }

        if (signal is not null)
        {
            ApplyExternalSignalTelemetry(signal);
            SetStatus(signal.SummaryText);
        }
        else
        {
            SetStatus("已自动同步本机最新归档变更。");
        }

        // 外部归档可能换了名单库引用：重新登记并刷新升级提示（只读名单库，不写任何文件）。
        ReportLink();
        NotifyLinkChanged();
        RefreshRosterLinkState();
    }

    private void ApplyExternalSignalTelemetry(ExternalBatchSyncSignal signal)
    {
        var isRunning = signal.IsRunning || signal.Action is "match-progress" or "grade-progress" or "tool-progress";
        IsExternalSyncRunning = isRunning;
        ExternalSyncIndeterminate = isRunning && signal.TotalCount <= 0;
        ExternalSyncPercent = signal.TotalCount > 0
            ? Math.Clamp((int)Math.Round(signal.CompletedCount * 100.0 / signal.TotalCount), 0, 100)
            : (isRunning ? 0 : 100);

        ExternalSyncTitle = !string.IsNullOrWhiteSpace(signal.CurrentStepTitle)
            ? signal.CurrentStepTitle
            : signal.Action switch
            {
                "match-progress" => "WorkBuddy 正在并行匹配姓名",
                "grade-progress" => "WorkBuddy 正在并行 AI 批改",
                "tool-progress" => "WorkBuddy 正在读取或准备本机数据",
                "match" => "WorkBuddy AI 匹配已实时同步",
                "grade" => "WorkBuddy AI 批改已实时同步",
                _ => "WorkBuddy 协同处理",
            };
        ExternalSyncDetail = signal.SummaryText;
        ExternalSyncParallelBadge = signal.ParallelAgentCount > 0
            ? $"{signal.ParallelAgentCount} 路子代理并行"
            : string.Empty;
        ExternalSyncFocusText = signal.CurrentFocusLabel?.Trim() ?? string.Empty;
        ExternalSyncCountText = signal.TotalCount > 0
            ? $"{Math.Clamp(signal.CompletedCount, 0, signal.TotalCount)} / {signal.TotalCount}"
            : string.Empty;
        ExternalSyncBreakdownText = BuildExternalBreakdownText(signal);

        HashSet<Guid>? activeSet = null;
        if (isRunning)
        {
            if (signal.ActivePageIds is { Count: > 0 } activeIds)
                activeSet = activeIds.ToHashSet();
            else if (signal.HighlightPageId is { } hid)
                activeSet = [hid];
        }
        foreach (var page in _allPages)
            page.IsExternalAgentActive = activeSet is not null && activeSet.Contains(page.Id);

        ExternalSyncEntries.Clear();
        if (signal.RecentEntries is { Count: > 0 } entries)
        {
            foreach (var entry in entries)
            {
                if (entry is not null)
                    ExternalSyncEntries.Add(ExternalAgentLogItem.FromEntry(entry));
            }
        }
        OnPropertyChanged(nameof(HasExternalSyncEntries));
        OnPropertyChanged(nameof(ShowExternalSyncLogPanel));

        UpdateExternalStagesAndWorkers(signal, isRunning);
        UpdateExternalBreakdownBar(signal);
        OnPropertyChanged(nameof(IsSelectedPageExternalAgentActive));
        OnPropertyChanged(nameof(SelectedPageExternalWorkerText));
        RequestMatchRegionCropPreview();

        ShowExternalSyncBanner = true;
        OnPropertyChanged(nameof(ShowExternalSyncActionButton));
    }

    private void UpdateExternalStagesAndWorkers(ExternalBatchSyncSignal signal, bool isRunning)
    {
        ExternalSyncStages.Clear();
        var activeStage = signal.Phase switch
        {
            "reading" => 0,
            "cropping" => 1,
            "matching" or "grading" or "tool" => 2,
            "done" => 3,
            "error" => 2,
            _ => isRunning ? 2 : 3,
        };
        if (!isRunning && signal.Phase != "error")
            activeStage = 3;

        var stepDefs = new (string Index, string Label)[]
        {
            ("1", "读批次"),
            ("2", "裁区域"),
            ("3", signal.Action is "grade" or "grade-progress" ? "并行批改" : "并行识别"),
            ("4", "实时同步"),
        };

        for (var i = 0; i < stepDefs.Length; i++)
        {
            var (idx, label) = stepDefs[i];
            var isDone = !isRunning && signal.Phase != "error" ? true : i < activeStage;
            var isActive = isRunning && i == activeStage;
            var isErr = signal.Phase == "error" && i == activeStage;

            var bg = isErr ? ExternalAgentWorkerBadge.ErrorBg
                : isDone ? ExternalAgentWorkerBadge.SuccessBg
                : isActive ? ExternalAgentWorkerBadge.WarningBg
                : ExternalAgentWorkerBadge.NeutralBg;
            var border = isErr ? ExternalAgentWorkerBadge.ErrorBorder
                : isDone ? ExternalAgentWorkerBadge.SuccessBorder
                : isActive ? ExternalAgentWorkerBadge.WarningBorder
                : ExternalAgentWorkerBadge.NeutralBorder;
            var fg = isErr ? ExternalAgentWorkerBadge.ErrorFg
                : isDone ? ExternalAgentWorkerBadge.SuccessFg
                : isActive ? ExternalAgentWorkerBadge.WarningFg
                : ExternalAgentWorkerBadge.NeutralFg;
            var badgeText = isDone && !isActive ? "✓" : idx;
            ExternalSyncStages.Add(new ExternalAgentStageItem(badgeText, label, bg, border, fg));
        }
        OnPropertyChanged(nameof(HasExternalSyncStages));

        ExternalSyncWorkers.Clear();
        if (signal.Workers is { Count: > 0 } workers)
        {
            foreach (var w in workers)
            {
                if (w is not null)
                    ExternalSyncWorkers.Add(ExternalAgentWorkerBadge.FromWorker(w));
            }
        }
        else if (isRunning && signal.ActivePageIds is { Count: > 0 } activeIds)
        {
            var actionText = signal.Phase == "cropping"
                ? "裁剪区域中…"
                : signal.Action == "grade-progress" ? "AI 批改中…" : "识别姓名中…";
            var idx = 0;
            foreach (var pid in activeIds.Take(8))
            {
                idx++;
                var targetPage = _allPages.FirstOrDefault(p => p.Id == pid);
                ExternalSyncWorkers.Add(ExternalAgentWorkerBadge.FromWorker(
                    new ExternalSubagentWorker($"W{idx}", targetPage?.Label ?? $"第 {idx} 页", actionText, "running", pid)));
            }
        }
        else if (isRunning && signal.ParallelAgentCount > 0)
        {
            var status = signal.Action == "grade-progress" ? "并行批改分片中…" : "并行识别分片中…";
            for (var i = 0; i < Math.Min(6, signal.ParallelAgentCount); i++)
            {
                ExternalSyncWorkers.Add(ExternalAgentWorkerBadge.FromWorker(
                    new ExternalSubagentWorker($"W{i + 1}", Batch.Name, status, "running")));
            }
        }
        OnPropertyChanged(nameof(HasExternalSyncWorkers));
    }

    private void UpdateExternalBreakdownBar(ExternalBatchSyncSignal signal)
    {
        if (signal.MatchedCount > 0 || signal.SuggestedCount > 0 || signal.UnmatchedCount > 0 ||
            signal.Action is "match" or "match-progress")
        {
            var matched = Math.Max(0, signal.MatchedCount);
            var suggested = Math.Max(0, signal.SuggestedCount);
            var unmatched = Math.Max(0, signal.UnmatchedCount);
            var total = Math.Max(signal.TotalCount, matched + suggested + unmatched);
            ExternalBarCorrectCount = matched;
            ExternalBarPartialCount = suggested;
            ExternalBarIncorrectCount = 0;
            ExternalBarOtherCount = unmatched;
            ExternalBarPendingCount = Math.Max(0, total - matched - suggested - unmatched);
            return;
        }

        if (signal.GradedCount > 0 || signal.Action is "grade" or "grade-progress")
        {
            var graded = Math.Max(0, signal.GradedCount);
            var total = Math.Max(signal.TotalCount, graded);
            ExternalBarCorrectCount = graded;
            ExternalBarPartialCount = 0;
            ExternalBarIncorrectCount = 0;
            ExternalBarOtherCount = 0;
            ExternalBarPendingCount = Math.Max(0, total - graded);
            return;
        }

        ExternalBarCorrectCount = 0;
        ExternalBarPartialCount = 0;
        ExternalBarIncorrectCount = 0;
        ExternalBarOtherCount = 0;
        ExternalBarPendingCount = 0;
    }

    private static string BuildExternalBreakdownText(ExternalBatchSyncSignal signal)
    {
        var parts = new List<string>(4);
        if (signal.MatchedCount > 0 || signal.SuggestedCount > 0 || signal.UnmatchedCount > 0 ||
            signal.Action is "match" or "match-progress")
        {
            parts.Add($"直接匹配 {signal.MatchedCount}");
            parts.Add($"待确认 {signal.SuggestedCount}");
            parts.Add($"未匹配 {signal.UnmatchedCount}");
        }
        if (signal.GradedCount > 0 || signal.Action is "grade" or "grade-progress")
        {
            parts.Add($"已批改 {signal.GradedCount} 页");
        }
        return string.Join(" · ", parts);
    }

    private void ClearExternalActivePages()
    {
        foreach (var page in _allPages)
            page.IsExternalAgentActive = false;
    }

    private void EnsurePageVisibleInFilter(PageItemViewModel page)
    {
        if (VisiblePages.Any(p => p.Id == page.Id)) return;
        if (_showOnlyNeedsManualReview && page.ManualReviewQuestionCount == 0)
        {
            _showOnlyNeedsManualReview = false;
            OnPropertyChanged(nameof(ShowOnlyNeedsManualReview));
            RefreshGradingQuestions();
        }
        if (_showOnlyAiMatchNotes && !page.HasAiMatchNote)
        {
            _showOnlyAiMatchNotes = false;
            OnPropertyChanged(nameof(ShowOnlyAiMatchNotes));
        }
        if (page.Page.StudentId is not null && !ShowAllPages)
        {
            _showAllPages = true;
            OnPropertyChanged(nameof(ShowAllPages));
        }
        ApplyPageFilter();
    }

    /// <summary>确认选中页的 AI 建议：保留匹配、清掉待确认标记，走 RecordChange 可撤销。</summary>
    public void ConfirmAiMatchSuggestion()
    {
        if (SelectedPage is null)
        {
            SetStatus("请先选择一页作业。");
            return;
        }

        if (SelectedPage.Page.MatchSuggestion is not { NeedsConfirmation: true })
        {
            SetStatus("本页没有待确认的 AI 匹配建议。");
            return;
        }

        var pageId = SelectedPage.Id;
        var pageName = SelectedPage.Student?.Name ?? SelectedPage.Label;
        RecordChange("确认 AI 匹配建议", () => Batch.SetMatchSuggestion(pageId, null));
        RequestMatchRegionCropPreview();
        if (Batch.State != HomeworkBatchState.Editing) return;
        SetStatus($"已确认「{pageName}」的 AI 匹配建议。");
    }

    // ----------------------------- 空白页清理与正反顺延匹配（纯本机） -----------------------------

    public bool CanCleanBlankPages =>
        Batch.State == HomeworkBatchState.Editing &&
        Batch.Pages.Any(p => p.StudentId is null);

    public string CleanBlankPagesTip => Batch.State != HomeworkBatchState.Editing
        ? "当前批次已结束编辑，不能清理空白页。"
        : !CanCleanBlankPages
            ? "当前没有待匹配的页可检查。"
            : "在本机检测并移除未匹配的空白背面页，原文件保留在原处，支持 Ctrl+Z 撤销。";

    public bool CanPairSequentialPages =>
        Batch.State == HomeworkBatchState.Editing &&
        Batch.Pages.Any(p => p.StudentId is null) &&
        Batch.Pages.Any(p => p.StudentId is not null);

    public string PairSequentialPagesTip => Batch.State != HomeworkBatchState.Editing
        ? "当前批次已结束编辑，不能顺延匹配。"
        : !HasPages
            ? "先导入作业页，再顺延匹配背面。"
            : !CanPairSequentialPages
                ? "需要既有已匹配正面页、又有紧跟其后的未匹配页才能顺延。"
                : "把紧跟在已匹配正面后的未匹配背面顺延归给上一位学生（适合正反都有作答、仅首页写了姓名）。";

    /// <summary>在后台线程执行纯像素级空白页检测；零网络请求，可随时取消。</summary>
    public Task<IReadOnlyList<BlankPageCandidate>> DetectBlankUnmatchedPagesAsync(
        IProgress<int>? progress,
        CancellationToken token) =>
        Task.Run(() => BlankPageDetector.FindUnmatchedBlankPages(Batch.Pages, progress, token), token);

    /// <summary>将指定页从当前批次一次性移除并压紧序号，整个批记为一步撤销。</summary>
    public int RemovePages(IReadOnlyList<Guid> pageIds, string undoLabel = "清理空白页")
    {
        ArgumentNullException.ThrowIfNull(pageIds);
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能移除页面。");
            return 0;
        }

        var existingIds = pageIds
            .Where(id => Batch.Pages.Any(p => p.Id == id))
            .Distinct()
            .ToList();
        if (existingIds.Count == 0)
        {
            SetStatus("没有可移除的页面。");
            return 0;
        }

        var selectedId = SelectedPage?.Id;
        RecordChange(undoLabel, () =>
        {
            foreach (var id in existingIds)
                Batch.DeletePage(id);
        });
        if (Batch.State != HomeworkBatchState.Editing) return 0;

        if (selectedId is not { } sid || _allPages.All(p => p.Id != sid))
            SetSelectedPage(_allPages.FirstOrDefault());

        SetStatus($"已从本批次移除 {existingIds.Count} 张空白页（可用 Ctrl+Z 撤销）。");
        return existingIds.Count;
    }

    public SequentialPairResult PlanSequentialContinuation(int? expectedOverride = null) =>
        SequentialContinuationPlanner.Plan(Batch, expectedOverride);

    /// <summary>
    /// 把紧跟在已匹配页后的未匹配背面顺延归给同一位学生。
    /// 若此前每人应交页数为 1 且调用方允许扩容，会先把每人应交页数设为 2，再一次性写入撤销栈。
    /// </summary>
    public int ApplySequentialContinuation(bool expandExpectedToTwoIfNeeded = false)
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能顺延匹配。");
            return 0;
        }

        var targetExpected = Batch.ExpectedPagesPerStudent;
        if (targetExpected < 2 && expandExpectedToTwoIfNeeded)
            targetExpected = 2;

        var plan = SequentialContinuationPlanner.Plan(Batch, targetExpected);
        if (plan.Assignments.Count == 0)
        {
            if (Batch.ExpectedPagesPerStudent < 2 && plan.SkippedStudentFull > 0)
                SetStatus("所有已匹配学生都已交齐当前 1 页；如需顺延背面，请将「每人应交页数」调为 2 或允许自动设为 2。");
            else if (plan.SkippedWithoutAnchor > 0)
                SetStatus("未匹配页前面还没有已匹配的正面页，请先匹配至少一页正面再顺延。");
            else
                SetStatus("没有可顺延归属的未匹配页。");
            return 0;
        }

        RecordChange("顺延匹配", () =>
        {
            if (targetExpected != Batch.ExpectedPagesPerStudent)
                Batch.SetExpectedPages(targetExpected);
            foreach (var item in plan.Assignments)
                Batch.Match(item.PageId, item.StudentId);
        });
        if (Batch.State != HomeworkBatchState.Editing) return 0;

        SetStatus($"已顺延归属 {plan.Assignments.Count} 页给上一位学生（可用 Ctrl+Z 撤销）。");
        return plan.Assignments.Count;
    }

    // ----------------------------- 人工批改（不依赖 AI） -----------------------------

    private bool _isManualGrading;
    private string? _pendingManualQuestionId;
    private GradingVerdict _pendingManualVerdict = GradingVerdict.Correct;
    private double? _pendingManualScore;
    private IReadOnlyList<ManualVerdictChoiceViewModel> _manualVerdictChoices =
        BuildVerdictChoices(GradingVerdict.Correct);

    /// <summary>同一页连续人工判定合并成一步撤销：记录最近一次人工步所属的页；null 表示没有未闭合的人工步。
    /// 任何其它改动入口（RecordChange / Undo / Redo / 换名单 / 放弃）都会把它清空。</summary>
    private Guid? _manualCoalescePageId;

    public ObservableCollection<ManualQuestionRegionViewModel> ManualQuestionRegions { get; } = [];
    public ObservableCollection<ManualReviewQueueItemViewModel> ManualReviewQueue { get; } = [];

    /// <summary>人工批改只需要模板（出题目区域与判分方式），不依赖 AI 开关，全程不构造引擎。</summary>
    public bool CanEnterManualGrading => _selectedGradingTemplate is not null;

    public string ManualGradingTip =>
        _selectedGradingTemplate is null
            ? "还没有布置作业，请先在「布置作业…」里新建。人工批改不需要打开 AI 开关。"
            : $"按作业「{_selectedGradingTemplate.Name}」在预览上点选题目区域逐题判定，全程不联网。";

    /// <summary>人工批改模式：开启后在预览上叠加模板题目区域，点选即弹出判定。</summary>
    public bool IsManualGrading
    {
        get => _isManualGrading;
        set
        {
            if (!SetProperty(ref _isManualGrading, value)) return;
            OnPropertyChanged(nameof(ShowCanvasInspectionOverlay));
            OnPropertyChanged(nameof(ShowMatchRegionOverlay));
            if (value && _isQuestionMajor)
            {
                // 两个批改界面互斥：进人工批改就退出按题批，避免两套叠加层同时生效。
                _isQuestionMajor = false;
                OnPropertyChanged(nameof(IsQuestionMajor));
            }
            if (value && _isProgressView)
            {
                // 班级进度表整幅接管工作区，同样互斥：进人工批改就收起进度表。
                _isProgressView = false;
                OnPropertyChanged(nameof(IsProgressView));
            }
            _manualCoalescePageId = null;
            CancelManualVerdict();
            RebuildManualQuestionRegions();
            SetStatus(value
                ? "人工批改已开启：在预览上点选题目区域，选判定后确认，全程不联网。"
                : "已退出人工批改。");
        }
    }

    public int ManualGradedCount
    {
        get
        {
            var template = _selectedGradingTemplate;
            if (template is null) return 0;
            if (!template.HasMultiPageQuestions)
            {
                return Batch.Pages
                    .Where(p => p.Kind != HomeworkPageKind.EssayEvaluation)
                    .Sum(p => template.Questions.Count(q => p.Grading?.ContainsKey(q.Id) == true));
            }
            var pageNos = GradingTemplate.BuildStudentPageNumbers(Batch.Pages);
            return Batch.Pages
                .Where(p => p.Kind != HomeworkPageKind.EssayEvaluation)
                .Sum(p =>
                {
                    var pNo = pageNos.TryGetValue(p.Id, out var mapped) ? mapped : 1;
                    return template.QuestionsForPage(pNo).Count(q => p.Grading?.ContainsKey(q.Id) == true);
                });
        }
    }

    public int ManualTotalCount
    {
        get
        {
            var template = _selectedGradingTemplate;
            if (template is null) return 0;
            if (!template.HasMultiPageQuestions)
                return Batch.Pages.Count(p => p.Kind != HomeworkPageKind.EssayEvaluation) * template.Questions.Count;
            var pageNos = GradingTemplate.BuildStudentPageNumbers(Batch.Pages);
            return Batch.Pages
                .Where(p => p.Kind != HomeworkPageKind.EssayEvaluation)
                .Sum(p => template.QuestionsForPage(pageNos.TryGetValue(p.Id, out var mapped) ? mapped : 1).Count);
        }
    }

    /// <summary>进度文案「已批 N / 共 M」：整批按当前模板逐题数，AI 与人工写进的是同一份状态。</summary>
    public string ManualGradingProgress => $"已批 {ManualGradedCount} / 共 {ManualTotalCount}";

    public bool HasManualReviewQueue => ManualReviewQueue.Count > 0;

    /// <summary>人工批改弹窗当前选中的题目区域；null 表示还没有点选任何题。</summary>
    public string? PendingManualQuestionId
    {
        get => _pendingManualQuestionId;
        private set
        {
            if (!SetProperty(ref _pendingManualQuestionId, value)) return;
            OnPropertyChanged(nameof(HasPendingManualQuestion));
            OnPropertyChanged(nameof(PendingManualQuestionLabel));
            OnPropertyChanged(nameof(PendingManualQuestionHint));
        }
    }

    public bool HasPendingManualQuestion => _pendingManualQuestionId is not null;

    public string PendingManualQuestionLabel =>
        _pendingManualQuestionId is null ? string.Empty : $"第 {_pendingManualQuestionId} 题";

    public string PendingManualQuestionHint
    {
        get
        {
            if (_pendingManualQuestionId is null) return string.Empty;
            return SelectedPage?.Page.Grading is { } grading && grading.ContainsKey(_pendingManualQuestionId)
                ? "本题已有批改结果，确认后覆盖为人工判定。"
                : "本题还没有批改结果，确认后按人工判定写入。";
        }
    }

    /// <summary>弹窗当前判定；由 PickManualVerdict 修改，确认时写进批改结果。</summary>
    public GradingVerdict PendingManualVerdict
    {
        get => _pendingManualVerdict;
        private set
        {
            if (!SetProperty(ref _pendingManualVerdict, value)) return;
            _manualVerdictChoices = BuildVerdictChoices(value);
            OnPropertyChanged(nameof(ManualVerdictChoices));
        }
    }

    /// <summary>弹窗分值（可选）：null 表示用模板分值（未批过的题）或保留原分值（已批过的题）。</summary>
    public double? PendingManualScore
    {
        get => _pendingManualScore;
        set => SetProperty(ref _pendingManualScore, value);
    }

    public IReadOnlyList<ManualVerdictChoiceViewModel> ManualVerdictChoices => _manualVerdictChoices;

    private static IReadOnlyList<ManualVerdictChoiceViewModel> BuildVerdictChoices(GradingVerdict selected) =>
        GradingVerdictOption.All
            .Select(o => new ManualVerdictChoiceViewModel(o.Value, o.Label, o.Value == selected))
            .ToList();

    /// <summary>按归一化坐标找点击命中的题目区域；只在人工批改模式下生效，区域外返回 null。</summary>
    public string? HitTestManualQuestion(double x, double y)
    {
        if (!_isManualGrading || _selectedGradingTemplate is not { } template) return null;
        var questions = ActiveManualQuestions(template);
        foreach (var question in questions)
        {
            var rect = question.Rect;
            if (x >= rect.X && x <= rect.X + rect.Width && y >= rect.Y && y <= rect.Y + rect.Height)
                return question.Id;
        }
        return null;
    }

    private IReadOnlyList<GradingQuestion> ActiveManualQuestions(GradingTemplate template)
    {
        if (!template.HasMultiPageQuestions || _selectedPage is null)
            return template.Questions;
        var pageNos = GradingTemplate.BuildStudentPageNumbers(Batch.Pages);
        var pageNo = pageNos.TryGetValue(_selectedPage.Id, out var mapped) ? mapped : 1;
        return template.QuestionsForPage(pageNo);
    }

    /// <summary>点选题目区域：弹出判定并预填（已有结果带出旧判定与分值，否则带模板分值）。</summary>
    public void BeginManualVerdict(string questionId)
    {
        if (!_isManualGrading) return;
        var question = _selectedGradingTemplate?.Questions.FirstOrDefault(q => q.Id == questionId);
        if (question is null)
        {
            SetStatus($"本次作业里没有第 {questionId} 题，请确认「布置作业…」里的题号后再点选。");
            return;
        }

        PendingManualQuestionId = questionId;
        var existing = SelectedPage?.Page.Grading is { } grading && grading.TryGetValue(questionId, out var found)
            ? found
            : null;
        PendingManualVerdict = existing?.Verdict ?? GradingVerdict.Correct;
        PendingManualScore = existing?.Score ?? question.Score;
        SetStatus($"已选中第 {questionId} 题，选择判定后点「确认」。");
    }

    public void PickManualVerdict(GradingVerdict verdict) => PendingManualVerdict = verdict;

    public void CancelManualVerdict()
    {
        if (_pendingManualQuestionId is null) return;
        PendingManualQuestionId = null;
        PendingManualScore = null;
        SetStatus("已取消本题的判定。");
    }

    /// <summary>确认弹窗判定：没有选中区域就提示先点选，绝不写到别的题上。</summary>
    public void ConfirmManualVerdict()
    {
        if (SelectedPage is null)
        {
            SetStatus("请先选择一页作业。");
            return;
        }
        if (_pendingManualQuestionId is null)
        {
            SetStatus("请先在预览上点选一个题目区域，再确认判定。");
            return;
        }

        var pageId = SelectedPage.Id;
        var questionId = _pendingManualQuestionId;
        if (ApplyManualVerdict(pageId, questionId, _pendingManualVerdict, _pendingManualScore))
        {
            PendingManualQuestionId = null; // 直接收起弹窗，不覆盖写入成功的状态提示。
            PendingManualScore = null;
        }
    }

    /// <summary>
    /// 人工批改写入路径，与 todo 16 的改判同构：复制整份字典 → 只替换该题 → SetGrading → RecordChange，
    /// 绝不原地改 page.Grading。未批过的题用 GradingResult.Manual 构造（ShowScore 按模板 ScoreMode），
    /// 已批过的题在 old 上 with 覆盖判定并清 Unstable / NeedsManualReview / ReviewReason。
    /// <paramref name="note"/> 非空时随判定写进 TeacherNote（作答评价，与模型 Reason 分开），
    /// 为 null 时保留原评价不动。逐项相等则不写、不记撤销步。返回是否视为完成（含「已是这个判定」的无写确认）。
    /// </summary>
    public bool ApplyManualVerdict(
        Guid pageId, string questionId, GradingVerdict verdict, double? score, string? note = null)
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return false;
        }

        var template = _selectedGradingTemplate;
        if (template is null)
        {
            SetStatus("还没有布置作业，请先在「布置作业…」里新建。");
            return false;
        }

        var question = template.Questions.FirstOrDefault(q => q.Id == questionId);
        if (question is null)
        {
            SetStatus($"本次作业里没有第 {questionId} 题，不能批改。");
            return false;
        }

        IReadOnlyDictionary<string, GradingResult>? old;
        try
        {
            old = Batch.GradingsOf(pageId);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "人工批改"));
            return false;
        }

        var next = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
        if (old is not null)
            foreach (var (key, value) in old) next[key] = value;

        if (old is not null && old.TryGetValue(questionId, out var current))
        {
            next[questionId] = current with
            {
                Verdict = verdict,
                Score = score ?? current.Score,
                Unstable = false,
                NeedsManualReview = false,
                ReviewReason = null,
                IsManual = true,
                TeacherNote = note ?? current.TeacherNote,
            };
        }
        else
        {
            next[questionId] = GradingResult.Manual(
                verdict, score ?? question.Score, question.Rect, note,
                showScore: template.ScoreMode == GradingScoreMode.Points) with { MaxScore = question.Score };
        }

        if (old is not null && GradingsEqual(old, next))
        {
            SetStatus($"第 {questionId} 题已是这个判定，未改动。");
            return true;
        }

        RecordManualChange(pageId, () => Batch.SetGrading(pageId, next));
        SetStatus($"第 {questionId} 题已人工批改为「{GradingVerdictOption.LabelFor(verdict)}」。");
        return true;
    }

    /// <summary>
    /// 人工批改的撤销登记：同一页连续的人工判定合并成一步撤销（与 AI 批改「整批一步」同构），
    /// 换页、退出模式或其它改动会结束合并。合并只动撤销栈的公开 API：弹出栈顶那步取它的 before，
    /// 再以（原 before + 新 after）重记，等价于把会话内的多步缩成一步。栈顶必然是本页上一次人工步，
    /// 因为每个会改数据的入口都会清掉合并标记。合并前的 before 与新 after 相等在本流程不可达：
    /// 人工步只新增 / 替换单题结论，另一题的确认不可能把字典还原成会话开始前的样子。
    /// </summary>
    private void RecordManualChange(Guid pageId, Action action)
    {
        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return;
        }

        var before = Batch.Capture();
        try
        {
            action();
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "人工批改"));
            return;
        }

        var after = Batch.Capture();
        if (before.Equals(after)) return; // 内容没变不入栈，也不改变合并状态。

        if (_manualCoalescePageId == pageId)
        {
            var mergedBefore = _undo.Undo(after);
            if (mergedBefore is not null && !mergedBefore.Equals(after))
                _undo.Record("人工批改", mergedBefore, after);
        }
        else
        {
            _undo.Record("人工批改", before, after);
        }

        _manualCoalescePageId = pageId;
        Refresh();
        RaiseUndoRedo();
    }

    /// <summary>「只看待人工审查」队列逐题跳转：选页；人工批改模式下同时点开该题的判定弹窗。</summary>
    public void JumpToManualReview(ManualReviewQueueItemViewModel item)
    {
        var page = _allPages.FirstOrDefault(p => p.Id == item.PageId);
        if (page is null) return;
        SetSelectedPage(page);
        if (_isManualGrading) BeginManualVerdict(item.QuestionId);
        SetStatus($"已跳转到「{(page.Student?.Name ?? page.Label)}」的第 {item.QuestionId} 题。");
    }

    private void RebuildManualQuestionRegions()
    {
        ManualQuestionRegions.Clear();
        if (_isManualGrading && _selectedGradingTemplate is { } template)
            foreach (var question in ActiveManualQuestions(template))
                ManualQuestionRegions.Add(
                    new ManualQuestionRegionViewModel(question.Id, $"第 {question.Id} 题", question.Rect));
    }

    private void RebuildManualReviewQueue()
    {
        ManualReviewQueue.Clear();
        foreach (var page in _allPages)
        {
            if (page.Page.Grading is not { Count: > 0 } grading) continue;
            foreach (var (questionId, result) in grading.OrderBy(p => p.Key, QuestionIdOrder))
            {
                if (!result.NeedsManualReview) continue;
                var owner = page.Student?.Name ?? page.Label;
                ManualReviewQueue.Add(new ManualReviewQueueItemViewModel(
                    page.Id, questionId, owner, $"第 {questionId} 题",
                    $"{owner} · 第 {questionId} 题", result.ReviewReason));
            }
        }
        OnPropertyChanged(nameof(HasManualReviewQueue));
        OnPropertyChanged(nameof(LeftHeader));
        OnPropertyChanged(nameof(LeftHeaderEyebrow));
    }

    // ----------------------------- 按题批（同一题、全班一起批） -----------------------------

    private bool _isQuestionMajor;
    private string? _selectedQuestionMajorQuestionId;
    private QuestionMajorCardViewModel? _selectedQuestionMajorCard;
    private readonly List<QuestionMajorCardViewModel> _questionMajorAllCards = [];
    private int _questionMajorPageSize = 20;
    private int _questionMajorPage = 1;
    private bool _questionMajorAutoJump = true;
    private string _questionMajorNote = string.Empty;

    public ObservableCollection<QuestionMajorQuestionRowViewModel> QuestionMajorQuestions { get; } = [];
    public ObservableCollection<QuestionMajorCardViewModel> QuestionMajorCards { get; } = [];

    public IReadOnlyList<int> QuestionMajorPageSizeOptions { get; } = [20, 40];

    /// <summary>按题批只需要模板（出题号与判分方式），与人工批改一样不依赖 AI 开关。</summary>
    public bool CanEnterQuestionMajor => _selectedGradingTemplate is not null;

    public string QuestionMajorTip =>
        _selectedGradingTemplate is null
            ? "还没有布置作业，请先在「布置作业…」里新建。按题批不需要打开 AI 开关。"
            : $"按作业「{_selectedGradingTemplate.Name}」把同一道题的全班答卷放在一起批。";

    /// <summary>按题批模式；与人工批改互斥——两套界面都吃同一个预览与状态，同时开会互相遮挡。</summary>
    public bool IsQuestionMajor
    {
        get => _isQuestionMajor;
        set
        {
            if (!SetProperty(ref _isQuestionMajor, value)) return;
            if (value && _isManualGrading)
            {
                _isManualGrading = false;
                CancelManualVerdict();
                RebuildManualQuestionRegions();
                OnPropertyChanged(nameof(IsManualGrading));
            }
            if (value && _isProgressView)
            {
                // 班级进度表整幅接管工作区，同样互斥：进按题批就收起进度表。
                _isProgressView = false;
                OnPropertyChanged(nameof(IsProgressView));
            }
            _manualCoalescePageId = null;
            RebuildQuestionMajorQuestions();
            RebuildQuestionMajorCards(_selectedQuestionMajorCard?.PageId, resetSelection: value);
            SetStatus(value
                ? "按题批已开启：左侧选一道题，全班答卷放在一起批。"
                : "已退出按题批。");
        }
    }

    public bool HasQuestionMajorQuestions => QuestionMajorQuestions.Count > 0;

    public bool ShowQuestionMajorQuestionEmptyState =>
        _selectedGradingTemplate is null || QuestionMajorQuestions.Count == 0;

    public string QuestionMajorQuestionEmptyText =>
        _selectedGradingTemplate is null
            ? "还没有布置作业，无法按题批。"
            : "本次作业里还没有题目，请先在「布置作业…」里框选题目区域。";

    public bool ShowQuestionMajorCardEmptyState => QuestionMajorCards.Count == 0;

    public string QuestionMajorCardEmptyText => _selectedQuestionMajorQuestionId is null
        ? "请先选择一道题。"
        : "这道题还没有已匹配的答卷页。";

    private void RebuildQuestionMajorQuestions()
    {
        QuestionMajorQuestions.Clear();
        var template = _selectedGradingTemplate;
        if (template is null)
        {
            _selectedQuestionMajorQuestionId = null;
            OnPropertyChanged(nameof(HasQuestionMajorQuestions));
            OnPropertyChanged(nameof(ShowQuestionMajorQuestionEmptyState));
            OnPropertyChanged(nameof(QuestionMajorQuestionEmptyText));
            return;
        }

        var ordered = template.Questions.OrderBy(q => q.Id, QuestionIdOrder).ToList();
        if (_selectedQuestionMajorQuestionId is not { } keepId || ordered.All(q => q.Id != keepId))
            _selectedQuestionMajorQuestionId = ordered.FirstOrDefault()?.Id;

        foreach (var question in ordered)
        {
            var (graded, total) = QuestionMajorIndex.Progress(Batch, template, question.Id);
            QuestionMajorQuestions.Add(new QuestionMajorQuestionRowViewModel(
                question.Id, graded, total, question.Id == _selectedQuestionMajorQuestionId));
        }

        OnPropertyChanged(nameof(HasQuestionMajorQuestions));
        OnPropertyChanged(nameof(ShowQuestionMajorQuestionEmptyState));
        OnPropertyChanged(nameof(QuestionMajorQuestionEmptyText));
    }

    /// <summary>选中一道题：卡片流重建为该题的全班答卷，分页回到第一页。</summary>
    public void SelectQuestionMajorQuestion(QuestionMajorQuestionRowViewModel row)
    {
        if (row is null || row.QuestionId == _selectedQuestionMajorQuestionId)
        {
            if (row is not null)
                foreach (var item in QuestionMajorQuestions)
                    item.IsSelected = item.QuestionId == row.QuestionId;
            return;
        }

        _selectedQuestionMajorQuestionId = row.QuestionId;
        foreach (var item in QuestionMajorQuestions) item.IsSelected = item.QuestionId == row.QuestionId;
        _questionMajorPage = 1;
        RebuildQuestionMajorCards(null, resetSelection: true);
    }

    private void RebuildQuestionMajorCards(Guid? preferredPageId, bool resetSelection)
    {
        QuestionMajorCards.Clear();
        _questionMajorAllCards.Clear();

        var template = _selectedGradingTemplate;
        if (template is not null && _selectedQuestionMajorQuestionId is { } questionId)
            foreach (var card in QuestionMajorIndex.Build(Batch, template, questionId))
                _questionMajorAllCards.Add(new QuestionMajorCardViewModel(card));

        var pageCount = Math.Max(1,
            (int)Math.Ceiling(_questionMajorAllCards.Count / (double)_questionMajorPageSize));
        if (_questionMajorPage > pageCount) _questionMajorPage = pageCount;
        if (_questionMajorPage < 1) _questionMajorPage = 1;

        var start = (_questionMajorPage - 1) * _questionMajorPageSize;
        foreach (var card in _questionMajorAllCards.Skip(start).Take(_questionMajorPageSize))
            QuestionMajorCards.Add(card);

        QuestionMajorCardViewModel? target = null;
        if (!resetSelection && preferredPageId.HasValue)
            target = QuestionMajorCards.FirstOrDefault(c => c.PageId == preferredPageId.Value);
        target ??= QuestionMajorCards.FirstOrDefault();
        SetSelectedQuestionMajorCard(target);

        RaiseQuestionMajorDerived();
    }

    public int QuestionMajorCardCount => _questionMajorAllCards.Count;

    public int QuestionMajorPageCount => Math.Max(1,
        (int)Math.Ceiling(_questionMajorAllCards.Count / (double)_questionMajorPageSize));

    public int QuestionMajorPage => _questionMajorPage;

    public string QuestionMajorPageText =>
        $"第 {_questionMajorPage} / {QuestionMajorPageCount} 页 · 共 {_questionMajorAllCards.Count} 份";

    public bool CanQuestionMajorPrevPage => _questionMajorPage > 1;

    public bool CanQuestionMajorNextPage => _questionMajorPage < QuestionMajorPageCount;

    /// <summary>每页 20 或 40 份答卷；其余取值忽略。改每页数量回到第一页。</summary>
    public int QuestionMajorPageSize
    {
        get => _questionMajorPageSize;
        set
        {
            if (value != 20 && value != 40) return;
            if (!SetProperty(ref _questionMajorPageSize, value)) return;
            _questionMajorPage = 1;
            RebuildQuestionMajorCards(_selectedQuestionMajorCard?.PageId, resetSelection: false);
        }
    }

    public void QuestionMajorPrevPage()
    {
        if (!CanQuestionMajorPrevPage) return;
        _questionMajorPage--;
        RebuildQuestionMajorCards(_selectedQuestionMajorCard?.PageId, resetSelection: false);
    }

    public void QuestionMajorNextPage()
    {
        if (!CanQuestionMajorNextPage) return;
        _questionMajorPage++;
        RebuildQuestionMajorCards(_selectedQuestionMajorCard?.PageId, resetSelection: false);
    }

    private void RaiseQuestionMajorDerived()
    {
        OnPropertyChanged(nameof(QuestionMajorPage));
        OnPropertyChanged(nameof(QuestionMajorPageCount));
        OnPropertyChanged(nameof(QuestionMajorPageText));
        OnPropertyChanged(nameof(QuestionMajorCardCount));
        OnPropertyChanged(nameof(CanQuestionMajorPrevPage));
        OnPropertyChanged(nameof(CanQuestionMajorNextPage));
        OnPropertyChanged(nameof(ShowQuestionMajorCardEmptyState));
        OnPropertyChanged(nameof(QuestionMajorCardEmptyText));
    }

    // ----------------------------- 按题批：当前学生判定面板 -----------------------------

    public QuestionMajorCardViewModel? SelectedQuestionMajorCard
    {
        get => _selectedQuestionMajorCard;
        set => SelectQuestionMajorCard(value);
    }

    public bool QuestionMajorHasCurrentCard => _selectedQuestionMajorCard is not null;

    public string QuestionMajorCurrentTitle => _selectedQuestionMajorCard is not { } card
        ? string.Empty
        : string.IsNullOrEmpty(card.PageHint) ? card.StudentName : $"{card.StudentName} · {card.PageHint}";

    public string QuestionMajorCurrentVerdictText => _selectedQuestionMajorCard is not { } card
        ? string.Empty
        : !card.HasResult
            ? "这道题还没有批改结果。"
            : card.IsManual
                ? $"当前判定：{card.VerdictText}（老师已确认）"
                : $"当前判定：{card.VerdictText}（AI 结论）";

    /// <summary>作答评价草稿：随选中卡片的 TeacherNote 同步，写回经 QuestionMajorSaveNote / 判定按钮落库。</summary>
    public string QuestionMajorNote
    {
        get => _questionMajorNote;
        set => SetProperty(ref _questionMajorNote, value);
    }

    /// <summary>批改后自动跳转下一位学生（默认开）：判定落库后选中卡片流的下一份答卷。</summary>
    public bool QuestionMajorAutoJump
    {
        get => _questionMajorAutoJump;
        set => SetProperty(ref _questionMajorAutoJump, value);
    }

    public void SelectQuestionMajorCard(QuestionMajorCardViewModel? card)
    {
        var resolved = card is null ? null
            : QuestionMajorCards.FirstOrDefault(c => c.PageId == card.PageId) ?? card;
        SetSelectedQuestionMajorCard(resolved);
    }

    private void SetSelectedQuestionMajorCard(QuestionMajorCardViewModel? card)
    {
        if (!ReferenceEquals(_selectedQuestionMajorCard, card))
        {
            foreach (var item in QuestionMajorCards) item.IsSelected = false;
            _selectedQuestionMajorCard = card;
            if (card is not null) card.IsSelected = true;
        }

        _questionMajorNote = card?.Result?.TeacherNote ?? string.Empty;
        OnPropertyChanged(nameof(SelectedQuestionMajorCard));
        OnPropertyChanged(nameof(QuestionMajorHasCurrentCard));
        OnPropertyChanged(nameof(QuestionMajorCurrentTitle));
        OnPropertyChanged(nameof(QuestionMajorCurrentVerdictText));
        OnPropertyChanged(nameof(QuestionMajorNote));
    }

    /// <summary>批改后自动跳转下一位学生：必要时跨分页翻页再选中下一份答卷。</summary>
    private void JumpToNextQuestionMajorCard()
    {
        if (_selectedQuestionMajorCard is not { } current || _questionMajorAllCards.Count == 0) return;
        var index = _questionMajorAllCards.FindIndex(c => c.PageId == current.PageId);
        if (index < 0 || index + 1 >= _questionMajorAllCards.Count) return;

        var next = _questionMajorAllCards[index + 1];
        _questionMajorPage = (index + 1) / _questionMajorPageSize + 1;
        RebuildQuestionMajorCards(next.PageId, resetSelection: false);
    }

    /// <summary>卡片上的勾 / 叉 / 半对：直接按人工判定写入，不动任何评价草稿。</summary>
    public void QuestionMajorCardVerdict(Guid pageId, GradingVerdict verdict)
    {
        if (_selectedQuestionMajorQuestionId is not { } questionId)
        {
            SetStatus("请先在左侧选择一道题。");
            return;
        }
        if (ApplyManualVerdict(pageId, questionId, verdict, null) && _questionMajorAutoJump)
            JumpToNextQuestionMajorCard();
    }

    /// <summary>
    /// 右侧面板的三键：判定 + 评价草稿一起落库。草稿为空白时保留原有评价，
    /// 不因顺手点判定把老师写过的评价清掉。
    /// </summary>
    public void QuestionMajorCurrentVerdict(GradingVerdict verdict)
    {
        if (_selectedQuestionMajorCard is not { } card)
        {
            SetStatus("请先在中间选择一份答卷。");
            return;
        }
        if (_selectedQuestionMajorQuestionId is not { } questionId)
        {
            SetStatus("请先在左侧选择一道题。");
            return;
        }

        var note = string.IsNullOrWhiteSpace(_questionMajorNote) ? null : _questionMajorNote.Trim();
        if (ApplyManualVerdict(card.PageId, questionId, verdict, null, note) && _questionMajorAutoJump)
            JumpToNextQuestionMajorCard();
    }

    /// <summary>
    /// 只保存作答评价：判定与分值不变，但沿用改判语义（复制整份字典 → 替换该题 → SetGrading →
    /// RecordChange；清 Unstable / NeedsManualReview / ReviewReason；IsManual=true；逐项相等不写）。
    /// 评价依附于一条判定存在：本题还没批改结果时提示先选判定，绝不凭空造一条结论。
    /// </summary>
    public void QuestionMajorSaveNote()
    {
        if (_selectedQuestionMajorCard is not { } card)
        {
            SetStatus("请先在中间选择一份答卷。");
            return;
        }
        if (_selectedQuestionMajorQuestionId is not { } questionId)
        {
            SetStatus("请先在左侧选择一道题。");
            return;
        }

        if (Batch.State != HomeworkBatchState.Editing)
        {
            SetStatus("当前批次已结束编辑，不能修改。");
            return;
        }

        IReadOnlyDictionary<string, GradingResult>? old;
        try
        {
            old = Batch.GradingsOf(card.PageId);
        }
        catch (HomeworkException ex)
        {
            SetStatus(ErrorText.Describe(ex, "保存评价"));
            return;
        }

        if (old is null || !old.TryGetValue(questionId, out var current))
        {
            SetStatus("本题还没有批改结果，请先选择判定，再保存评价。");
            return;
        }

        var note = string.IsNullOrWhiteSpace(_questionMajorNote) ? null : _questionMajorNote.Trim();
        var next = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
        foreach (var (key, value) in old) next[key] = value;
        next[questionId] = current with
        {
            TeacherNote = note,
            Unstable = false,
            NeedsManualReview = false,
            ReviewReason = null,
            IsManual = true,
        };

        if (GradingsEqual(old, next))
        {
            SetStatus("评价没有变化，未改动。");
            return;
        }

        RecordManualChange(card.PageId, () => Batch.SetGrading(card.PageId, next));
        SetStatus($"已保存第 {questionId} 题的作答评价。");
    }

    // ----------------------------- 按题批：批量操作 -----------------------------

    /// <summary>
    /// 「剩余全对 / 剩余全错」：把当前题里所有 IsManual == false 的条目改成该判定。
    /// 老师改判过的（IsManual == true）绝不被覆盖，还没有批改结果的页也不动——
    /// 「剩余」指剩余未确认的条目。批量结论保持 IsManual = false，仍属可被批量触碰的 AI 条目。
    /// 整批一次 RecordChange，一步撤销。
    /// </summary>
    public void QuestionMajorBatchRemaining(GradingVerdict verdict)
    {
        if (_selectedQuestionMajorQuestionId is not { } questionId)
        {
            SetStatus("请先在左侧选择一道题。");
            return;
        }

        var writes = new List<(Guid PageId, IReadOnlyDictionary<string, GradingResult> Next)>();
        foreach (var page in Batch.Pages)
        {
            if (page.StudentId is null) continue;
            if (page.Grading is not { } grading || !grading.TryGetValue(questionId, out var current)) continue;
            if (current.IsManual) continue;
            if (current.Verdict == verdict && !current.Unstable &&
                !current.NeedsManualReview && current.ReviewReason is null) continue;

            var next = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
            foreach (var (key, value) in grading) next[key] = value;
            next[questionId] = current with
            {
                Verdict = verdict,
                Unstable = false,
                NeedsManualReview = false,
                ReviewReason = null,
                IsManual = false,
            };
            writes.Add((page.Id, next));
        }

        if (writes.Count == 0)
        {
            SetStatus("本题没有需要批量改判的 AI 结果。");
            return;
        }

        var label = verdict == GradingVerdict.Correct ? "剩余全对" : "剩余全错";
        RecordChange($"{label}第 {questionId} 题", () =>
        {
            foreach (var (pageId, next) in writes) Batch.SetGrading(pageId, next);
        });
        SetStatus($"已把本题 {writes.Count} 份 AI 结论改为「{GradingVerdictOption.LabelFor(verdict)}」，老师改判的未动。");
    }

    /// <summary>
    /// 「清空 AI 结果」：删掉当前题里 IsManual == false 的条目，保留老师改判的；
    /// 整页删空时置空字典（等同未批改）。整批一次 RecordChange，一步撤销。
    /// </summary>
    public void QuestionMajorBatchClearAi()
    {
        if (_selectedQuestionMajorQuestionId is not { } questionId)
        {
            SetStatus("请先在左侧选择一道题。");
            return;
        }

        var writes = new List<(Guid PageId, IReadOnlyDictionary<string, GradingResult> Next)>();
        foreach (var page in Batch.Pages)
        {
            if (page.StudentId is null) continue;
            if (page.Grading is not { } grading || !grading.ContainsKey(questionId)) continue;
            if (grading[questionId].IsManual) continue;

            var next = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
            foreach (var (key, value) in grading)
                if (key != questionId) next[key] = value;
            writes.Add((page.Id, next));
        }

        if (writes.Count == 0)
        {
            SetStatus("本题没有可清空的 AI 结果。");
            return;
        }

        RecordChange($"清空第 {questionId} 题的 AI 结果", () =>
        {
            foreach (var (pageId, next) in writes) Batch.SetGrading(pageId, next);
        });
        SetStatus($"已清空本题 {writes.Count} 份 AI 结果，老师改判的保留。");
    }

    // ----------------------------- 班级进度表（按学生看全班进度） -----------------------------

    private bool _isProgressView;
    private string _progressSearchText = string.Empty;
    private ClassFilterItemViewModel? _progressClassFilter;
    private readonly List<ClassProgressRowViewModel> _progressAllRows = [];

    public ObservableCollection<ClassProgressRowViewModel> ProgressRows { get; } = [];
    public ObservableCollection<ClassFilterItemViewModel> ProgressClassFilters { get; } = [];

    /// <summary>班级进度表模式：整幅接管工作区，与人工批改 / 按题批互斥。</summary>
    public bool IsProgressView
    {
        get => _isProgressView;
        set
        {
            if (!SetProperty(ref _isProgressView, value)) return;
            if (value && _isQuestionMajor)
            {
                _isQuestionMajor = false;
                OnPropertyChanged(nameof(IsQuestionMajor));
            }
            if (value && _isManualGrading)
            {
                _isManualGrading = false;
                CancelManualVerdict();
                RebuildManualQuestionRegions();
                OnPropertyChanged(nameof(IsManualGrading));
            }
            SetStatus(value
                ? "进度表已打开：按学生查看全班批改进度。"
                : "已关闭进度表。");
        }
    }

    public string ProgressSearchText
    {
        get => _progressSearchText;
        set
        {
            if (SetProperty(ref _progressSearchText, value)) ApplyProgressFilter();
        }
    }

    public ClassFilterItemViewModel? ProgressClassFilter
    {
        get => _progressClassFilter;
        set
        {
            if (SetProperty(ref _progressClassFilter, value)) ApplyProgressFilter();
        }
    }

    public bool ShowProgressEmptyState => Batch.Students.Count == 0;

    /// <summary>名单不为空但整批一条批改结果都没有：给「尚未批改」空态而不是一张全零的表。</summary>
    public bool ShowProgressNotGradedState => Batch.Students.Count > 0 && !BatchHasAnyGrading;

    public bool ShowProgressTable => !ShowProgressEmptyState && !ShowProgressNotGradedState;

    /// <summary>表格已展示但筛选 / 搜索后一行不剩（含筛到不存在的班级）：空表加提示，绝不崩溃。</summary>
    public bool ShowProgressFilterEmptyState => ShowProgressTable && ProgressRows.Count == 0;

    public string ProgressSummary
    {
        get
        {
            var full = _progressAllRows.Count(r => r.IsFullProgress);
            return $"共 {_progressAllRows.Count} 名学生 · 已批满 {full} 人";
        }
    }

    private GradingVerdictBreakdown _batchGradingBreakdown = GradingVerdictBreakdown.Empty;

    public ObservableCollection<BatchHotspotViewModel> BatchHotspots { get; } = [];

    public bool HasBatchHotspots => BatchHotspots.Count > 0;

    public GradingVerdictBreakdown BatchGradingBreakdown => _batchGradingBreakdown;

    public int BatchOtherCount => _batchGradingBreakdown.Blank + _batchGradingBreakdown.Unreadable;

    public string BatchAccuracyText => _batchGradingBreakdown.AccuracyText;

    private bool BatchHasAnyGrading => Batch.Pages.Any(p => p.Grading is { Count: > 0 });

    private void RebuildProgressRows()
    {
        var oldFilterId = _progressClassFilter?.ClassId;
        var exported = Batch.State == HomeworkBatchState.Committed;
        var rows = ClassProgressIndex.Build(Batch, _selectedGradingTemplate);

        _progressAllRows.Clear();
        _progressAllRows.AddRange(rows.Select(r => new ClassProgressRowViewModel(
            r, exported, GradingStatistics.ForStudent(Batch, r.StudentId, _selectedGradingTemplate))));

        _batchGradingBreakdown = GradingStatistics.ForBatch(Batch);
        BatchHotspots.Clear();
        foreach (var h in GradingStatistics.TopHotspots(Batch, _selectedGradingTemplate, 3))
            BatchHotspots.Add(new BatchHotspotViewModel(
                h.QuestionId, h.Label, h.GradedCount, h.IncorrectCount, h.PartialCount, h.ManualReviewCount));

        ProgressClassFilters.Clear();
        ProgressClassFilters.Add(new ClassFilterItemViewModel(null));
        foreach (var cls in Batch.Classes) ProgressClassFilters.Add(new ClassFilterItemViewModel(cls));
        _progressClassFilter = ProgressClassFilters.FirstOrDefault(f => f.ClassId == oldFilterId)
                               ?? ProgressClassFilters[0];
        OnPropertyChanged(nameof(ProgressClassFilter));
        OnPropertyChanged(nameof(BatchGradingBreakdown));
        OnPropertyChanged(nameof(BatchOtherCount));
        OnPropertyChanged(nameof(BatchAccuracyText));
        OnPropertyChanged(nameof(HasBatchHotspots));
        OnPropertyChanged(nameof(ShowProgressEmptyState));
        OnPropertyChanged(nameof(ShowProgressNotGradedState));

        ApplyProgressFilter();
    }

    /// <summary>点击进度表顶部高频错题芯片：直接切进按题批并选中该题。</summary>
    public void OpenHotspotInQuestionMajor(BatchHotspotViewModel? hotspot)
    {
        if (hotspot is null) return;
        if (_selectedGradingTemplate is null)
        {
            SetStatus("还没有布置作业，无法进入按题批。");
            return;
        }
        if (!_isQuestionMajor) IsQuestionMajor = true;
        var row = QuestionMajorQuestions.FirstOrDefault(q => q.QuestionId == hotspot.QuestionId);
        if (row is not null) SelectQuestionMajorQuestion(row);
        SetStatus($"已进入按题批「第 {hotspot.QuestionId} 题」。");
    }

    private void ApplyProgressFilter()
    {
        ProgressRows.Clear();
        IEnumerable<ClassProgressRowViewModel> query = _progressAllRows;

        if (_progressClassFilter?.ClassId is Guid classId)
            query = query.Where(r => r.ClassId == classId);
        if (!string.IsNullOrWhiteSpace(_progressSearchText))
        {
            var q = _progressSearchText.Trim();
            query = query.Where(r =>
                r.StudentName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Number.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var row in query) ProgressRows.Add(row);
        OnPropertyChanged(nameof(ShowProgressFilterEmptyState));
        OnPropertyChanged(nameof(ShowProgressTable));
        OnPropertyChanged(nameof(ProgressSummary));
    }

    /// <summary>
    /// 「去批」：进入按题批视图并落到该生该题——题取该生还没批的第一题，
    /// 全批过则取第一道错题；卡片流翻到该生第一份答卷并选中。
    /// </summary>
    public void GoGradeStudent(ClassProgressRowViewModel? row)
    {
        if (row is null) return;
        var template = _selectedGradingTemplate;
        if (template is null)
        {
            SetStatus("还没有布置作业，无法去批。");
            return;
        }

        if (!_isQuestionMajor) IsQuestionMajor = true;

        var targetId = ClassProgressIndex.SuggestQuestion(Batch, template, row.StudentId);
        if (targetId is not null)
        {
            var questionRow = QuestionMajorQuestions.FirstOrDefault(q => q.QuestionId == targetId);
            if (questionRow is not null) SelectQuestionMajorQuestion(questionRow);
        }

        var card = _questionMajorAllCards.FirstOrDefault(c => c.StudentId == row.StudentId);
        if (card is not null)
        {
            var index = _questionMajorAllCards.IndexOf(card);
            _questionMajorPage = index / _questionMajorPageSize + 1;
            RebuildQuestionMajorCards(card.PageId, resetSelection: false);
        }

        SetStatus(targetId is null
            ? $"模板里没有题目，无法批改「{row.StudentName}」。"
            : $"已跳到「{row.StudentName}」的第 {targetId} 题，可直接批改。");
    }
}
