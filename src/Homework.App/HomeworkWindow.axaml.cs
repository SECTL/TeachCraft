using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Homework.App.Agent;
using Homework.App.Cloud;
using Homework.App.Grading;
using Homework.App.Scanning;
using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using Homework.Core.Roster;
using Homework.Core.Scanning;
using TeachCraft.Core.Integrations;
using TeachCraft.Roster;
using TeachCraft.Roster.App;
using TeachCraft.Shared;

namespace Homework.App;

public partial class HomeworkWindow : Window, IScanImportSink
{
    public void CaptureTo(string path, double scale = 1)
    {
        var pixelSize = new PixelSize((int)(Bounds.Width * scale), (int)(Bounds.Height * scale));
        using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scale, 96 * scale));
        bitmap.Render(this);
        using var stream = File.Create(path);
        bitmap.Save(stream, new PngBitmapEncoderOptions());
    }

    private static readonly FilePickerFileType ImageFilter = new("作业页图片")
    {
        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp"],
    };

    private static readonly FilePickerFileType PdfFilter = new("PDF 文件")
    {
        Patterns = ["*.pdf"],
    };

    private static readonly FilePickerFileType AnswerSheetFilter = new("答案卷（图片或 PDF）")
    {
        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.pdf"],
    };

    private const int PdfPreviewDpi = 150;

    // Avalonia 12.1.4 没有 Grab/Grabbing 光标；按下与拖动用四向移动光标表达「可搬动」。
    private static readonly Cursor PanCursor = new(StandardCursorType.SizeAll);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    private readonly FileProbe _probe = new();
    private readonly HomeworkViewModel _viewModel;
    private readonly IHomeworkRosterBridge _rosterBridge;
    private readonly IRosterLibraryStore? _library;
    private readonly bool _isWalkthrough;
    private readonly IHomeworkGradingSettingsStore _gradingSettingsStore;
    private readonly IGradingTemplateStore _gradingTemplateStore;
    private readonly IHomeworkBatchStore _batchStore;
    private readonly IGradingEngine? _gradingEngine;
    private readonly WorkBuddyIntegrator? _workBuddyIntegrator;
    private readonly GradingSettingsViewModel _gradingSettingsViewModel;
    private ScanTaskWindow? _scanWindow;
    private CancellationTokenSource? _importCts;
    private bool _gradingGateOpen;
    private bool _rematchConfirmOpen;
    private string _busyBaseText = string.Empty;
    private string? _lastOutputDirectory;
    private bool _closeConfirmed;
    private bool _closingHandled;
    private bool _isPanning;
    private bool _panMoved;
    private bool _canvasPanClickEligible;
    private string? _pendingCanvasClickQuestionId;
    private Point _panStart;
    private Vector _panStartOffset;
    private bool _isDraggingAiMatchNote;
    private Point _aiMatchNoteDragStart;
    private Point _aiMatchNoteStartOffset;
    private bool _isDraggingSummaryBadge;
    private bool _isResizingSummaryBadge;
    private string _summaryBadgeResizeCorner = string.Empty;
    private Point _summaryBadgeDragStart;
    private Point _summaryBadgeStartOffset;
    private Size _summaryBadgeStartSize;
    private double _summaryBadgeStartScale = 1d;
    private double _pendingSummaryBadgeScale = 1d;
    private Bitmap? _summaryDragPreviewBitmap;
    private GradingMarkRenderer.SummaryBadgeLayout? _lastSummaryBadgeLayout;
    private bool _isDraggingStudentInfo;
    private bool _isResizingStudentInfo;
    private string _studentInfoResizeCorner = string.Empty;
    private Point _studentInfoDragStart;
    private Point _studentInfoStartOffset;
    private Size _studentInfoStartSize;
    private double _studentInfoStartScale = 1d;
    private double _pendingStudentInfoScale = 1d;
    private double _studentInfoBaseFontPx = 12d;
    private double _studentInfoBaseDateFontPx = 10d;
    private GradingMarkRenderer.StudentInfoBadgeLayout? _lastStudentInfoLayout;
    private (int Width, int Height) _lastSummaryRenderSize;

    private static readonly IBrush SummaryHandleIdleBorder = new SolidColorBrush(Colors.Transparent);
    private static readonly IBrush SummaryHandleHoverBorder = new SolidColorBrush(Color.Parse("#CCD97757"));
    private static readonly IBrush SummaryHandleHoverFill = new SolidColorBrush(Color.Parse("#14D97757"));
    private static readonly IBrush SummaryHandleDragFill = new SolidColorBrush(Color.Parse("#ECFFFBF7"));
    private static readonly IBrush StudentHandleHoverBorder = new SolidColorBrush(Color.Parse("#CC5A7A4B"));
    private static readonly IBrush StudentHandleHoverFill = new SolidColorBrush(Color.Parse("#145A7A4B"));

    // 批改实时可视化：当前页标记层位图与已订阅实时状态的工作区。
    private Bitmap? _gradingOverlayBitmap;
    private BatchWorkspaceViewModel? _subscribedWorkspace;

    // 滚轮缩放弹簧：从当前呈现值出发，可被新滚轮事件随时改目标并继承速度。
    private bool _zoomSpringRunning;
    private double _zoomSpringVelocity;
    private double _zoomSpringTarget;
    private Point _zoomAnchorCursor;
    private double _zoomAnchorRelativeX;
    private double _zoomAnchorRelativeY;
    private Size _zoomAnchorViewport;
    private bool _hasPendingZoomAnchor;
    private Stopwatch? _zoomSpringClock;
    private DispatcherTimer? _zoomSpringTimer;

    public HomeworkWindow() : this(new HomeworkViewModel())
    {
    }

    public HomeworkWindow(
        HomeworkViewModel viewModel,
        IHomeworkRosterBridge? bridge = null,
        bool isWalkthrough = false,
        IHomeworkGradingSettingsStore? gradingSettingsStore = null,
        IGradingTemplateStore? gradingTemplateStore = null,
        IGradingEngine? gradingEngine = null,
        IHomeworkBatchStore? batchStore = null,
        WorkBuddyIntegrator? workBuddyIntegrator = null,
        IRosterLibraryStore? library = null)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = viewModel;
        DataContext = viewModel;
        // 走查注入 Noop，绝不读也不写真实归档；正常启动读写本机 batches 目录。
        _batchStore = batchStore ?? (isWalkthrough ? new NoopHomeworkBatchStore() : new FileHomeworkBatchStore());
        viewModel.AttachStore(_batchStore);
        _rosterBridge = bridge ?? NullHomeworkRosterBridge.Instance;
        _isWalkthrough = isWalkthrough;
        // 走查注入 null：绝不读也不写真实名单库；正常启动用本机名单库（只有老师点按钮才会读写）。
        _library = library ?? (isWalkthrough ? null : RosterLibrary.Current);
        viewModel.AttachLibrary(_library);
        if (_library is not null) _library.Changed += OnLibraryChanged;
        Closed += (_, _) =>
        {
            StopZoomSpring();
            if (_library is not null) _library.Changed -= OnLibraryChanged;
        };
        _gradingSettingsStore = gradingSettingsStore
            ?? (isWalkthrough ? new NoopHomeworkGradingSettingsStore() : new FileHomeworkGradingSettingsStore());
        _gradingTemplateStore = gradingTemplateStore
            ?? (isWalkthrough ? new NoopGradingTemplateStore() : new FileGradingTemplateStore());
        _gradingEngine = gradingEngine;
        _workBuddyIntegrator = workBuddyIntegrator;
        _gradingSettingsViewModel = new GradingSettingsViewModel(_gradingSettingsStore, ReloadGradingOptions);
        ReloadGradingOptions();
        Opened += (_, _) => WindowFit.Clamp(this);
        KeyDown += OnWindowKeyDown;
        Closing += OnWindowClosing;
        ViewModel.PropertyChanged += OnShellPropertyChanged;
        viewModel.ExternalConflictDetected += OnExternalConflictDetected;
        HookLiveWorkspace();
        if (!isWalkthrough && _batchStore is FileHomeworkBatchStore)
            viewModel.StartExternalSyncWatcher();

        // 滚轮走隧道阶段：先于 ScrollViewer 自身的滚轮滚动，Handled 后只缩放不滚动。
        PreviewScroll.LayoutUpdated += OnPreviewScrollLayoutUpdated;
        PreviewScroll.AddHandler(PointerWheelChangedEvent, OnPreviewPointerWheel, RoutingStrategies.Tunnel);
        PreviewScroll.AddHandler(PointerPressedEvent, OnPreviewPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        PreviewScroll.AddHandler(PointerMovedEvent, OnPreviewPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        PreviewScroll.AddHandler(PointerReleasedEvent, OnPreviewPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        PreviewScroll.AddHandler(PointerCaptureLostEvent, OnPreviewPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private HomeworkViewModel ViewModel => (HomeworkViewModel)DataContext!;

    private BatchWorkspaceViewModel? Workspace => ViewModel.Workspace;

    /// <summary>知微 Agent 只读摘要：只返回当前批次的数量，不含学生姓名与文件路径。</summary>
    public IReadOnlyDictionary<string, object?> ReadAgentCounts()
    {
        var ws = Workspace;
        if (ws is null)
        {
            return new Dictionary<string, object?>
            {
                ["hasBatch"] = false,
                ["studentCount"] = 0,
                ["pendingPages"] = 0,
                ["unmatchedStudents"] = 0,
                ["incompleteStudents"] = 0,
                ["missingPages"] = 0,
            };
        }

        return new Dictionary<string, object?>
        {
            ["hasBatch"] = true,
            ["studentCount"] = ws.Batch.Students.Count,
            ["pendingPages"] = ws.PendingCount,
            ["unmatchedStudents"] = ws.StudentsWithoutPagesCount,
            ["incompleteStudents"] = ws.IncompleteStudentsCount,
            ["missingPages"] = ws.MissingPageCount,
        };
    }

    /// <summary>
    /// 名单库对话框要用的存储：窗口接了名单库就用它接的那一个（走查 / 测试传内存库），
    /// 没接才用本机名单库。辑册自己从不主动读写名单库文件，只有老师点了按钮才会。
    /// </summary>
    private IRosterLibraryStore LibraryStore => _library ?? RosterLibrary.Current;

    /// <summary>名单库在本进程里变了（新建 / 更新 / 删除）：回到界面线程重新看一眼有没有新版。</summary>
    private void OnLibraryChanged(object? sender, RosterLibraryChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() => Workspace?.RefreshRosterLinkState());

    private bool _conflictDialogOpen;

    /// <summary>
    /// 本窗口有未保存的修改、磁盘上却出现了别的程序写入的新版本（审计 P1-1）。
    /// 旧实现在这里静默整份替换，老师刚改的那一页无提示消失；现在必须由老师选一边。
    /// </summary>
    private async void OnExternalConflictDetected(object? sender, ExternalBatchConflictEventArgs e)
    {
        if (_isWalkthrough || _closingHandled || _conflictDialogOpen) return;
        _conflictDialogOpen = true;
        try
        {
            var loadExternal = await ConfirmDialog.ShowAsync(
                this,
                "这个批次刚被其他程序修改",
                $"「{e.BatchTitle}」在本机归档里有了新版本（WorkBuddy / AI 批改写入），"
                + "而这个窗口里还有没保存的修改，所以没有自动载入。\n"
                + "载入外部版本会放弃本窗口未保存的修改；保留本窗口的修改会覆盖外部写入。",
                "载入外部版本",
                "保留我的修改",
                danger: true);
            ViewModel.ResolveExternalConflict(
                e.BatchId,
                loadExternal ? ExternalConflictResolution.LoadExternal : ExternalConflictResolution.KeepLocal);
        }
        finally
        {
            _conflictDialogOpen = false;
        }
    }

    /// <summary>重读本机批改设置与模板列表并推给当前批次；走查与正常启动共用同一入口。</summary>
    public void ReloadGradingOptions()
    {
        IReadOnlyList<GradingTemplate> templates;
        try
        {
            templates = _gradingTemplateStore.List();
        }
        catch (Exception)
        {
            // 模板目录不可读时按「没有模板」处理，窗口仍能打开；具体原因由模板编辑器展示。
            templates = Array.Empty<GradingTemplate>();
        }

        ViewModel.ConfigureGrading(_gradingSettingsStore.Load(), templates);
        UpdateGradingPreviewOverlay();
    }

    // ----------------------------- 忙碌状态 -----------------------------

    private void BeginBusy(string text)
    {
        _busyBaseText = text;
        ViewModel.BeginBusy(text);
        if (Workspace is { } ws) ws.IsGradingWindowBusy = true;
        BusyMessageText.Text = text;
    }

    private void EndBusy()
    {
        ViewModel.EndBusy();
        if (Workspace is { } ws) ws.IsGradingWindowBusy = false;
        BusyMessageText.Text = string.Empty;
        _busyBaseText = string.Empty;
    }

    private void ReportProgress(int percent) =>
        BusyMessageText.Text = $"{_busyBaseText} {percent}%";

    private void OnCancelBusy(object? sender, RoutedEventArgs e)
    {
        // 真正的中断走 CTS；VM 的 RequestCancel 只负责把「正在取消…」写进状态文案。
        _importCts?.Cancel();
        ViewModel.RequestCancel();
        BusyMessageText.Text = ViewModel.BusyText;
    }

    // ----------------------------- 批改实时可视化 -----------------------------

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(HomeworkViewModel.Workspace)) return;
        _masterAgentWindow?.Close();
        _masterAgentWindow = null;
        UnsubscribeLiveWorkspace();
        HookLiveWorkspace();
    }

    private void HookLiveWorkspace()
    {
        if (ViewModel.Workspace is not { } ws) return;
        _subscribedWorkspace = ws;
        ws.PropertyChanged += OnWorkspacePropertyChanged;
        ws.LiveGradingEntries.CollectionChanged += OnLiveGradingEntriesChanged;
        UpdateGradingPreviewOverlay();
        ApplyReviewPanelExpansionLayout();
    }

    private void UnsubscribeLiveWorkspace()
    {
        StopZoomSpring();
        _hasPendingZoomAnchor = false;
        if (_subscribedWorkspace is not { } old) return;
        old.PropertyChanged -= OnWorkspacePropertyChanged;
        old.LiveGradingEntries.CollectionChanged -= OnLiveGradingEntriesChanged;
        _subscribedWorkspace = null;
    }

    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 换页停掉上一个页面的缩放弹簧；标记集合或像素底图变化时才重画透明标记层，
        // 缩放只改容器尺寸由 Stretch="Fill" 拉齐，绝不随缩放每帧重编 PNG 位图。
        if (e.PropertyName == nameof(BatchWorkspaceViewModel.SelectedPage))
            StopZoomSpring();

        if (e.PropertyName is nameof(BatchWorkspaceViewModel.PreviewGradingMarks)
            or nameof(BatchWorkspaceViewModel.PreviewPixelWidth)
            or nameof(BatchWorkspaceViewModel.PreviewPixelHeight)
            or nameof(BatchWorkspaceViewModel.EffectiveMarkStyle)
            or nameof(BatchWorkspaceViewModel.ShowPreviewSummaryBadge))
        {
            UpdateGradingPreviewOverlay();
            return;
        }

        if (e.PropertyName is nameof(BatchWorkspaceViewModel.PreviewDisplayWidth)
            or nameof(BatchWorkspaceViewModel.PreviewDisplayHeight))
        {
            LayoutSummaryBadgeHandle();
        }

        if (e.PropertyName == nameof(BatchWorkspaceViewModel.SelectedGradingQuestionId))
        {
            OnSelectedGradingQuestionChanged();
            return;
        }

        if (e.PropertyName is nameof(BatchWorkspaceViewModel.IsReviewPanelExpanded)
            or nameof(BatchWorkspaceViewModel.HasSelectedPage)
            or nameof(BatchWorkspaceViewModel.HasSelectedPageGrading)
            or nameof(BatchWorkspaceViewModel.HasSelectedPageAiMatchSuggestion)
            or nameof(BatchWorkspaceViewModel.HasSelectedPageAiMatchNote))
        {
            ApplyReviewPanelExpansionLayout();
            return;
        }

        if (e.PropertyName == nameof(BatchWorkspaceViewModel.ActiveLiveCanvasQuestion) &&
            Workspace?.ActiveLiveCanvasQuestion is { } active)
        {
            EnsureNormRectVisibleInPreview(active.Rect);
            return;
        }

        if (!IsLoaded || Workspace is not { } wsLive) return;

        if (e.PropertyName == nameof(BatchWorkspaceViewModel.IsSelectedPageExternalAgentActive)
            && wsLive.IsSelectedPageExternalAgentActive)
        {
            PaperEntrance.RunPopIn(ExternalAgentPill, fromScale: 0.96, fromX: 0, fromY: -4, responseSeconds: 0.14);
        }
        else if (e.PropertyName == nameof(BatchWorkspaceViewModel.IsSelectingFillInRegion)
            && wsLive.IsSelectingFillInRegion)
        {
            PaperEntrance.RunPopIn(FillInRegionBar, fromScale: 0.96, fromX: 0, fromY: 4, responseSeconds: 0.14);
        }
        else if (e.PropertyName == nameof(BatchWorkspaceViewModel.IsSelectingMatchRegion)
            && wsLive.IsSelectingMatchRegion)
        {
            PaperEntrance.RunPopIn(MatchRegionBar, fromScale: 0.96, fromX: 0, fromY: 4, responseSeconds: 0.14);
        }
        else if (e.PropertyName == nameof(BatchWorkspaceViewModel.HasPendingManualQuestion)
            && wsLive.HasPendingManualQuestion)
        {
            PaperEntrance.RunPopIn(ManualVerdictBar, fromScale: 0.96, fromX: 0, fromY: 4, responseSeconds: 0.14);
        }
    }

    private void ApplyReviewPanelExpansionLayout()
    {
        var expanded = Workspace?.IsReviewPanelExpanded == true;
        var hasReviewContent = Workspace is { HasSelectedPage: true } ws &&
            (ws.HasSelectedPageGrading || ws.HasSelectedPageAiMatchNote);
        if (RightColumnGrid is { RowDefinitions.Count: >= 2 })
        {
            RightColumnGrid.RowDefinitions[0].Height = expanded
                ? new GridLength(0, GridUnitType.Pixel)
                : hasReviewContent
                    ? new GridLength(47, GridUnitType.Star)
                    : new GridLength(1, GridUnitType.Star);
            RightColumnGrid.RowDefinitions[1].Height = expanded
                ? new GridLength(1, GridUnitType.Star)
                : hasReviewContent
                    ? new GridLength(53, GridUnitType.Star)
                    : GridLength.Auto;
            RightColumnGrid.InvalidateMeasure();
        }
        if (ReviewSectionBorder is not null)
        {
            ReviewSectionBorder.MaxHeight = expanded || hasReviewContent
                ? double.PositiveInfinity
                : 280d;
            ReviewSectionBorder.BorderThickness = expanded ? new Thickness(0) : new Thickness(0, 1, 0, 0);
        }
    }

    private void OnSelectedGradingQuestionChanged()
    {
        var ws = Workspace;
        if (ws?.SelectedGradingQuestionId is not { } qid) return;

        var item = ws.CanvasGradingItems.FirstOrDefault(i => string.Equals(i.QuestionId, qid, StringComparison.Ordinal));
        if (item is not null) EnsureNormRectVisibleInPreview(item.Result.Rect);
        BringQuestionCardIntoView(qid);
    }

    private void EnsureNormRectVisibleInPreview(NormalizedRect rect)
    {
        if (Workspace is not { } ws || PreviewScroll is not { } scroll) return;
        var extent = scroll.Extent;
        var viewport = scroll.Viewport;
        if (viewport.Width <= 0 || viewport.Height <= 0) return;
        if (extent.Width <= viewport.Width && extent.Height <= viewport.Height) return;

        var w = ws.PreviewDisplayWidth;
        var h = ws.PreviewDisplayHeight;
        if (w <= 0 || h <= 0) return;

        var ox = Math.Max(0d, (extent.Width - w) * 0.5);
        var oy = Math.Max(0d, (extent.Height - h) * 0.5);
        var left = ox + rect.X * w;
        var top = oy + rect.Y * h;
        var right = ox + (rect.X + rect.Width) * w;
        var bottom = oy + (rect.Y + rect.Height) * h;

        const double pad = 28d;
        var cur = scroll.Offset;
        if (left >= cur.X + pad && right <= cur.X + viewport.Width - pad &&
            top >= cur.Y + pad && bottom <= cur.Y + viewport.Height - pad)
            return;

        var cx = (left + right) * 0.5;
        var cy = (top + bottom) * 0.5;
        var maxX = Math.Max(0d, extent.Width - viewport.Width);
        var maxY = Math.Max(0d, extent.Height - viewport.Height);
        var targetX = Math.Clamp(cx - viewport.Width * 0.5, 0d, maxX);
        var targetY = Math.Clamp(cy - viewport.Height * 0.5, 0d, maxY);
        PaperEntrance.SmoothScrollTo(scroll, new Vector(targetX, targetY), responseSeconds: 0.16);
    }

    private void BringQuestionCardIntoView(string questionId)
    {
        if (ReviewQuestionsScroll is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            var card = ReviewQuestionsScroll.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.DataContext is GradingQuestionRowViewModel row &&
                                     string.Equals(row.QuestionId, questionId, StringComparison.Ordinal));
            card?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void HandleCanvasQuestionClick(string questionId)
    {
        if (Workspace is not { } ws) return;
        var next = string.Equals(ws.SelectedGradingQuestionId, questionId, StringComparison.Ordinal)
            ? null
            : questionId;
        ws.SelectGradingQuestion(next);
    }

    private void OnCanvasQuestionClicked(object? sender, string questionId) =>
        HandleCanvasQuestionClick(questionId);

    private void OnSelectReviewQuestion(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v &&
            (v.FindAncestorOfType<Button>() is not null || v.FindAncestorOfType<ComboBox>() is not null))
            return;
        if (sender is Control { DataContext: GradingQuestionRowViewModel row } && Workspace is { } ws)
        {
            if (string.Equals(ws.SelectedGradingQuestionId, row.QuestionId, StringComparison.Ordinal))
                OnSelectedGradingQuestionChanged();
            else
                ws.SelectGradingQuestion(row.QuestionId);
        }
    }

    private void OnQuickVerdict(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GradingQuestionRowViewModel row, Tag: string tag } &&
            Enum.TryParse<GradingVerdict>(tag, out var verdict))
        {
            Workspace?.SelectGradingQuestion(row.QuestionId);
            row.ApplyQuickVerdict(verdict);
        }
    }

    private void OnToggleGradingFrames(object? sender, RoutedEventArgs e) =>
        Workspace?.ToggleShowGradingRegionFrames();

    private void OnToggleLiveLogExpanded(object? sender, RoutedEventArgs e) =>
        Workspace?.ToggleLiveLogExpanded();

    private void OnJumpToLiveActivePage(object? sender, RoutedEventArgs e) =>
        Workspace?.JumpToLiveActivePage();

    private void OnDismissGradingSummary(object? sender, RoutedEventArgs e) =>
        Workspace?.DismissGradingSummary();

    private void OnReviewNeedsManualFromSummary(object? sender, RoutedEventArgs e) =>
        Workspace?.ReviewNeedsManualFromSummary();

    private void OnToggleReviewExpanded(object? sender, RoutedEventArgs e) =>
        Workspace?.ToggleReviewPanelExpanded();

    private void OnOpenBatchHotspot(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: BatchHotspotViewModel hotspot })
            Workspace?.OpenHotspotInQuestionMajor(hotspot);
    }

    private void OnLiveGradingEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add) return;
        // 新行长出来后再推到底部；CollectionChanged 时 Extent 还是旧值。
        Dispatcher.UIThread.Post(
            () => GradingLiveLog.Offset = new Vector(GradingLiveLog.Offset.X, GradingLiveLog.Extent.Height),
            DispatcherPriority.Loaded);
    }

    /// <summary>按当前页的标记重画透明层；没有标记就清空源，绝不画页面内容。背面页自动隐藏学生基础信息与汇总角标。</summary>
    private void UpdateGradingPreviewOverlay(bool? showSummaryOverride = null)
    {
        var ws = Workspace;
        Bitmap? image = null;
        _lastSummaryBadgeLayout = null;
        _lastStudentInfoLayout = null;
        _lastSummaryRenderSize = (0, 0);

        if (ws is not null && ws.HasPreviewGradingMarks &&
            ws.PreviewPixelWidth > 0 && ws.PreviewPixelHeight > 0)
        {
            var effectiveStyle = ws.EffectiveMarkStyle;
            var allowSummary = ws.ShowPreviewSummaryBadge && effectiveStyle is not null;
            var drawSummary = showSummaryOverride ?? allowSummary;
            var studentInfo = ws.PreviewStudentStampInfo;
            var summaryResults = ws.PreviewSummaryResults;

            using var marks = GradingMarkPreviewRenderer.Render(
                ws.PreviewPixelWidth, ws.PreviewPixelHeight, ws.PreviewGradingMarks, effectiveStyle,
                showSummaryBadge: drawSummary, studentInfo: studentInfo, summaryResults: summaryResults,
                answerCardMode: ws.IsAnswerCardMode);
            image = GradingPreviewBitmap.ToBitmap(marks);

            if (allowSummary && effectiveStyle is not null)
            {
                _lastSummaryRenderSize = GradingMarkPreviewRenderer.GetRenderSize(
                    ws.PreviewPixelWidth, ws.PreviewPixelHeight);
                _lastSummaryBadgeLayout = GradingMarkPreviewRenderer.MeasureSummaryBadgeForRender(
                    ws.PreviewPixelWidth, ws.PreviewPixelHeight, summaryResults.Count > 0 ? summaryResults : ws.PreviewGradingMarks, effectiveStyle,
                    showSummaryBadge: true);
                _lastStudentInfoLayout = GradingMarkPreviewRenderer.MeasureStudentInfoBadgeForRender(
                    ws.PreviewPixelWidth, ws.PreviewPixelHeight, studentInfo, effectiveStyle,
                    showSummaryBadge: true);
            }
        }

        var old = _gradingOverlayBitmap;
        _gradingOverlayBitmap = image;
        GradingPreviewOverlay.Source = image;
        if (!ReferenceEquals(old, image)) old?.Dispose();

        LayoutSummaryBadgeHandle();
        LayoutStudentInfoHandle();
    }

    private TranslateTransform? SummaryBadgeTransform => SummaryBadgeDragHandle?.RenderTransform as TranslateTransform;
    private TranslateTransform? StudentInfoTransform => StudentInfoDragHandle?.RenderTransform as TranslateTransform;

    private void LayoutSummaryBadgeHandle()
    {
        LayoutStudentInfoHandle();
        if (SummaryBadgeDragHandle is null || SummaryBadgeTransform is not { } tr ||
            _isDraggingSummaryBadge || _isResizingSummaryBadge)
            return;

        var ws = Workspace;
        if (ws is null || !ws.ShowPreviewSummaryBadge || _lastSummaryBadgeLayout is not { } layout ||
            _lastSummaryRenderSize.Width <= 0 || _lastSummaryRenderSize.Height <= 0 ||
            ws.PreviewDisplayWidth <= 1 || ws.PreviewDisplayHeight <= 1 ||
            ws.IsSelectingFillInRegion || ws.IsSelectingMatchRegion || ws.IsManualGrading)
        {
            SummaryBadgeDragHandle.IsVisible = false;
            return;
        }

        var sx = ws.PreviewDisplayWidth / _lastSummaryRenderSize.Width;
        var sy = ws.PreviewDisplayHeight / _lastSummaryRenderSize.Height;
        var left = layout.Bounds.Left * sx;
        var top = layout.Bounds.Top * sy;
        var w = Math.Max(32d, layout.Bounds.Width * sx);
        var h = Math.Max(24d, layout.Bounds.Height * sy);

        SummaryBadgeDragHandle.Width = w;
        SummaryBadgeDragHandle.Height = h;
        tr.X = Math.Clamp(left, 0d, Math.Max(0d, ws.PreviewDisplayWidth - w));
        tr.Y = Math.Clamp(top, 0d, Math.Max(0d, ws.PreviewDisplayHeight - h));
        SummaryBadgeDragHandle.BorderBrush = SummaryHandleIdleBorder;
        SummaryBadgeDragHandle.Background = Brushes.Transparent;
        if (SummaryBadgeDragPreview is not null) SummaryBadgeDragPreview.IsVisible = false;
        if (SummaryBadgePreviewImage is not null) SummaryBadgePreviewImage.IsVisible = false;
        if (SummaryBadgeScalePill is not null) SummaryBadgeScalePill.IsVisible = false;
        if (SummaryBadgeResizeGrips is not null) SummaryBadgeResizeGrips.IsVisible = false;
        SummaryBadgeDragHandle.IsVisible = true;
    }

    // ----------------------------- 导航 -----------------------------

    private async void OnConnectWorkBuddy(object? sender, RoutedEventArgs e)
    {
        var integrator = _workBuddyIntegrator ?? new WorkBuddyIntegrator(
            launcher: _isWalkthrough ? new NoopWorkBuddyLauncher() : new ShellWorkBuddyLauncher());
        var before = integrator.InspectStatus();

        var confirmTitle = before.IsWorkBuddyDetected
            ? "一键接入并打开 WorkBuddy？"
            : "写入本机 WorkBuddy 配置？";

        var clientLine = before.IsWorkBuddyDetected
            ? "已检测到本机 WorkBuddy；写入后将直接帮你打开 WorkBuddy。"
            : "当前未检测到已安装的 WorkBuddy，但仍可先把配置写入本机，装好后打开即用。";

        var message =
            $"将向本机目录写入两项内容（保留其他既有配置）：\n" +
            $"• {before.McpJsonPath}（合并 \"teachcraft\" MCP 连接）\n" +
            $"• {before.SkillPath}（教学助手技能包）\n\n" +
            clientLine;

        var confirmButton = before.IsWorkBuddyDetected ? "接入并打开 WorkBuddy" : "写入配置";
        if (!await ConfirmDialog.ShowAsync(this, confirmTitle, message, confirmButton, "取消"))
            return;

        var outcome = integrator.InstallAndLaunch();
        ViewModel.SetStatus(outcome.Message);

        if (!outcome.Success || !outcome.Launched)
        {
            var resultTitle = outcome.Success ? "已完成本机 WorkBuddy 配置" : "接入 WorkBuddy 未完成";
            await ConfirmDialog.ShowAsync(this, resultTitle, outcome.Message, "知道了", "关闭");
        }
    }

    private void OnNewBatch(object? sender, RoutedEventArgs e) => ViewModel.BeginNewBatch();

    private void OnBackToAssignments(object? sender, RoutedEventArgs e) => ViewModel.BackToAssignments();

    private async void OnCreateAssignment(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        await OpenTemplateEditorAsync(templateId: null, startNew: true, enterBatchesAfterSave: true);
    }

    private async void OnEditSelectedAssignment(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy || ViewModel.SelectedAssignment is not { } tpl) return;
        await OpenTemplateEditorAsync(templateId: tpl.Id, startNew: false, enterBatchesAfterSave: false);
    }

    private void OnOpenAssignmentCard(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<Button>() is not null) return;
        if (sender is Control { DataContext: AssignmentSummaryViewModel item })
            ViewModel.OpenAssignmentBatches(item.Template);
    }

    private void OnOpenAssignmentBatches(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: AssignmentSummaryViewModel item })
            ViewModel.OpenAssignmentBatches(item.Template);
    }

    private async void OnOpenAssignmentReport(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel.IsBusy || sender is not Button { Tag: AssignmentSummaryViewModel item }) return;
        await OpenAssignmentReportDialogAsync(item.Template);
    }

    private async void OnOpenSelectedAssignmentReport(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy || ViewModel.SelectedAssignment is not { } template) return;
        await OpenAssignmentReportDialogAsync(template);
    }

    private async void OnOpenCardReport(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel.IsBusy || sender is not Button { Tag: BatchSummaryViewModel summary }) return;
        var template = summary.Batch.TemplateId is { } tid
            ? _gradingTemplateStore.Load(tid) ?? ViewModel.AvailableAssignments.FirstOrDefault(t => t.Id == tid)
            : null;
        await OpenBatchReportDialogAsync(summary.Batch, template);
    }

    private async void OnOpenBatchReport(object? sender, RoutedEventArgs e)
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;
        await OpenBatchReportDialogAsync(ws.Batch, ws.SelectedGradingTemplate);
    }

    private IReadOnlyList<string> ResolveTemplateReferencePaths(GradingTemplate? template)
    {
        if (template is null) return [];
        var refs = _gradingTemplateStore.ResolveReferencePagePaths(template);
        if (refs.Count > 0) return refs;
        return _gradingTemplateStore.ResolveBlankCardPagePaths(template);
    }

    private async Task OpenBatchReportDialogAsync(HomeworkBatch batch, GradingTemplate? template)
    {
        var refPaths = ResolveTemplateReferencePaths(template);
        var vm = new Reporting.BatchReportViewModel(batch, template, refPaths);
        var window = new Reporting.BatchReportWindow(vm);
        await window.ShowDialog(this);
    }

    private async Task OpenAssignmentReportDialogAsync(GradingTemplate template)
    {
        var batches = ViewModel.Batches
            .Select(b => b.Batch)
            .Where(b => b.TemplateId == template.Id && (b.State == HomeworkBatchState.Committed || b.Pages.Any(p => p.Grading is { Count: > 0 })))
            .ToList();
        if (batches.Count == 0)
        {
            ViewModel.SetStatus($"「{template.Name}」下暂时没有已提交或已批改的批次，无法生成作业报告。");
            return;
        }
        var refPaths = ResolveTemplateReferencePaths(template);
        var vm = new Reporting.BatchReportViewModel(template, batches, refPaths);
        var window = new Reporting.BatchReportWindow(vm);
        await window.ShowDialog(this);
    }

    private async void OnEditAssignment(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel.IsBusy || sender is not Button { Tag: AssignmentSummaryViewModel item }) return;
        await OpenTemplateEditorAsync(templateId: item.Id, startNew: false, enterBatchesAfterSave: false);
    }

    private async void OnImportAssignmentPackage(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "导入布置作业共享包",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("布置作业共享包 (.tcwork.zip)") { Patterns = ["*.tcwork.zip", "*.json"] }],
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var importedResult = GradingTemplatePackage.ImportToStore(path, _gradingTemplateStore);
            var imported = importedResult.Template;
            ReloadGradingOptions();
            ViewModel.OpenAssignmentBatches(imported);
            ViewModel.SetStatus($"已导入作业「{imported.Name}」，现在可以新建批次并导入学生答卷。");
        }
        catch (Exception ex)
        {
            var msg = ErrorText.Describe(ex, "导入布置作业共享包");
            ViewModel.SetStatus(msg);
            await ConfirmDialog.ShowAsync(this, "导入失败", msg, "知道了", "关闭", danger: false);
        }
    }

    private async void OnExportAssignmentPackage(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel.IsBusy || sender is not Button { Tag: AssignmentSummaryViewModel item }) return;
        var suggested = GradingTemplatePackage.SuggestExportFileName(item.Title);
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出布置作业共享包",
            SuggestedFileName = suggested,
            DefaultExtension = "tcwork.zip",
            FileTypeChoices = [new FilePickerFileType("布置作业共享包 (.tcwork.zip)") { Patterns = ["*.tcwork.zip"] }],
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            GradingTemplatePackage.ExportToFile(item.Template, _gradingTemplateStore, path);
            ViewModel.SetStatus($"已导出作业共享包：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            var msg = ErrorText.Describe(ex, "导出布置作业共享包");
            ViewModel.SetStatus(msg);
            await ConfirmDialog.ShowAsync(this, "导出失败", msg, "知道了", "关闭", danger: false);
        }
    }

    private async void OnDeleteAssignment(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: AssignmentSummaryViewModel item }) return;

        var extra = item.BatchCount > 0
            ? $"其下 {item.BatchCount} 个批次不会被删除，会保留在「未归类历史批次」中。"
            : "删除后无法恢复。";
        var confirmed = await ConfirmDialog.ShowAsync(
            this, "删除作业配置？",
            $"确定删除「{item.Title}」？{extra}",
            "删除", "取消", danger: true);
        if (!confirmed) return;

        _gradingTemplateStore.Delete(item.Id);
        ReloadGradingOptions();
        ViewModel.SetStatus($"已删除作业配置「{item.Title}」。");
    }

    private void OnOpenUnassignedBatches(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ViewModel.OpenUnassignedBatches();
    }

    private void OnOpenUnassignedBatchesCard(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<Button>() is not null) return;
        ViewModel.OpenUnassignedBatches();
    }

    private void OnOpenScanTask(object? sender, RoutedEventArgs e)
    {
        if (_scanWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var preferences = new ScanTaskPreferencesStore().Load();
        var viewModel = new ScanTaskViewModel(ScannerServiceFactory.Create(), this, preferences);
        var window = new ScanTaskWindow(viewModel);
        _scanWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_scanWindow, window)) _scanWindow = null;
        };
        window.Show(this);
    }

    private void OnBack(object? sender, RoutedEventArgs e) => ViewModel.BackToHome();

    private void OnOpenBatch(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual v &&
            (v.FindAncestorOfType<Button>() is not null || v.FindAncestorOfType<ComboBox>() is not null))
            return;
        if (sender is Control { DataContext: BatchSummaryViewModel summary })
            ViewModel.OpenBatch(summary);
    }

    private void OnLinkBatchToAssignment(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: BatchSummaryViewModel summary } anchor) return;

        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        if (ViewModel.AvailableAssignments.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "暂无已布置的作业", IsEnabled = false });
        }
        else
        {
            foreach (var tpl in ViewModel.AvailableAssignments)
            {
                var isCurrent = summary.Batch.TemplateId == tpl.Id;
                var prefix = isCurrent ? "✓ " : string.Empty;
                var item = new MenuItem
                {
                    Header = $"{prefix}{tpl.Name}（{FormatAssignmentTag(tpl)}）",
                };
                item.Click += (_, _) => ViewModel.AssignBatchToAssignment(summary, tpl);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator());
        if (summary.IsLinkedToAssignment)
        {
            var unlink = new MenuItem { Header = "取消关联（移入未归类历史批次）" };
            unlink.Click += (_, _) => ViewModel.AssignBatchToAssignment(summary, null);
            menu.Items.Add(unlink);
        }

        var createAndLink = new MenuItem { Header = "＋ 布置新作业并关联…" };
        createAndLink.Click += async (_, _) =>
        {
            if (ViewModel.IsBusy) return;
            var created = await OpenTemplateEditorAsync(templateId: null, startNew: true, enterBatchesAfterSave: false);
            if (created is not null)
                ViewModel.AssignBatchToAssignment(summary, created);
        };
        menu.Items.Add(createAndLink);
        menu.ShowAt(anchor);
    }

    private void OnBulkAssignUnassigned(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button anchor) return;
        var targets = ViewModel.FilteredBatches.ToArray();
        if (targets.Length == 0) return;

        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        if (ViewModel.AvailableAssignments.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "暂无已布置的作业", IsEnabled = false });
        }
        else
        {
            foreach (var tpl in ViewModel.AvailableAssignments)
            {
                var item = new MenuItem
                {
                    Header = $"全部关联到：{tpl.Name}（{FormatAssignmentTag(tpl)}）",
                };
                item.Click += (_, _) => ViewModel.AssignBatchesToAssignment(targets, tpl);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator());
        var createAndLink = new MenuItem { Header = "＋ 布置新作业并全部关联…" };
        createAndLink.Click += async (_, _) =>
        {
            if (ViewModel.IsBusy) return;
            var created = await OpenTemplateEditorAsync(templateId: null, startNew: true, enterBatchesAfterSave: false);
            if (created is not null)
                ViewModel.AssignBatchesToAssignment(targets, created);
        };
        menu.Items.Add(createAndLink);
        menu.ShowAt(anchor);
    }

    private static string FormatAssignmentTag(GradingTemplate tpl)
    {
        var mode = tpl.WorkMode switch
        {
            GradingWorkMode.AnswerCard => "答题卡",
            GradingWorkMode.Essay => "作文",
            GradingWorkMode.Dictation => "默写",
            _ => "原卷",
        };
        return tpl.Questions.Count > 0 ? $"{mode} · {tpl.Questions.Count}题" : mode;
    }

    private async void OnRenameBatch(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: BatchSummaryViewModel summary }) return;
        await PromptAndRenameBatchAsync(summary);
    }

    private async void OnRenameCurrentBatch(object? sender, RoutedEventArgs e)
    {
        if (Workspace is not { } ws) return;
        var summary = ViewModel.Batches.FirstOrDefault(b => ReferenceEquals(b.Batch, ws.Batch));
        if (summary is null) return;
        await PromptAndRenameBatchAsync(summary);
    }

    private async Task PromptAndRenameBatchAsync(BatchSummaryViewModel summary)
    {
        var input = await PromptBatchNameAsync(summary.Title);
        if (input is null) return;
        ViewModel.RenameBatch(summary, input);
    }

    private async Task<string?> PromptBatchNameAsync(string currentName)
    {
        var dialog = new Window
        {
            Title = "重命名批次",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#FAF9F5")),
        };
        WindowMotion.Attach(dialog);

        var heading = new TextBlock
        {
            Text = "重命名批次",
            FontSize = 18,
            TextWrapping = TextWrapping.Wrap,
        };
        heading.Classes.Add("section-title");

        var hint = new TextBlock
        {
            Text = "仅修改批次名称，不会改动任何作业页、名单或批改结果。",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#6F6A5E")),
            TextWrapping = TextWrapping.Wrap,
        };

        var box = new TextBox
        {
            Text = currentName,
            MaxLength = 80,
            PlaceholderText = "例如：九年级16周物理周练 · 1班",
        };
        box.Classes.Add("field");

        var error = new TextBlock
        {
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.Parse("#A34A36")),
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };

        var cancel = new Button
        {
            Content = "取消",
            IsCancel = true,
            Padding = new Thickness(14, 7),
            FontSize = 11.5,
        };
        cancel.Classes.Add("ghost");

        var confirm = new Button
        {
            Content = "保存名称",
            IsDefault = true,
            Padding = new Thickness(16, 7),
            FontSize = 11.5,
        };
        confirm.Classes.Add("primary");

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20), Spacing = 10 };
        panel.Children.Add(heading);
        panel.Children.Add(hint);
        panel.Children.Add(box);
        panel.Children.Add(error);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        cancel.Click += (_, _) => dialog.Close(null);
        confirm.Click += (_, _) =>
        {
            var trimmed = (box.Text ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                error.Text = "请输入批次名称。";
                error.IsVisible = true;
                box.Focus();
                return;
            }
            if (trimmed.Length > 80)
            {
                error.Text = "批次名称过长（最多 80 个字）。";
                error.IsVisible = true;
                box.Focus();
                return;
            }
            dialog.Close(trimmed);
        };
        dialog.Opened += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };

        return await dialog.ShowDialog<string?>(this);
    }

    private async void OnDeleteBatch(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: BatchSummaryViewModel summary }) return;

        var confirmed = await ConfirmDialog.ShowAsync(
            this, "删除作业归档？",
            $"「{summary.Title}」的本机归档将被删除，源文件不会被删除。",
            "删除", "取消", danger: true);
        if (!confirmed) return;

        ViewModel.DeleteBatch(summary);
    }

    // ----------------------------- 工作区筛选与选择 -----------------------------

    private void OnShowPending(object? sender, RoutedEventArgs e)
    {
        if (Workspace is not { } ws) return;
        var changed = ws.ShowAllPages || ws.ShowOnlyNeedsManualReview || ws.ShowOnlyAiMatchNotes;
        if (!changed) return;
        ws.ShowOnlyNeedsManualReview = false;
        ws.ShowOnlyAiMatchNotes = false;
        ws.ShowAllPages = false;
        if (IsLoaded)
            PaperEntrance.RunStaggeredCascade(VisiblePagesItems, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
    }

    private void OnShowAllPages(object? sender, RoutedEventArgs e)
    {
        if (Workspace is not { } ws) return;
        var changed = !ws.ShowAllPages || ws.ShowOnlyNeedsManualReview || ws.ShowOnlyAiMatchNotes;
        if (!changed) return;
        ws.ShowOnlyNeedsManualReview = false;
        ws.ShowOnlyAiMatchNotes = false;
        ws.ShowAllPages = true;
        if (IsLoaded)
            PaperEntrance.RunStaggeredCascade(VisiblePagesItems, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
    }

    private double? _customToolsMaxHeight;
    private bool _isDraggingLeftSplitter;
    private double _leftSplitterStartScreenY;
    private double _leftSplitterStartHeight;

    private void OnLeftColumnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplyLeftToolsMaxHeight(e.NewSize.Height);
    }

    private void ApplyLeftToolsMaxHeight(double columnHeight)
    {
        if (RecognitionToolsScroll is null || columnHeight <= 0) return;
        // 为底部「待处理 / 全部」列表至少留出约 160–180px 可滚高度，避免矮屏把列表挤没。
        var maxAllowed = Math.Max(132d, columnHeight - (52d + 150d + 160d));
        if (_customToolsMaxHeight is { } custom)
        {
            RecognitionToolsScroll.MaxHeight = Math.Clamp(custom, 110d, maxAllowed);
            return;
        }
        var reservedForLowerSections = 52d + 150d + 180d;
        RecognitionToolsScroll.MaxHeight = Math.Clamp(columnHeight - reservedForLowerSections, 132d, 440d);
    }

    private void OnLeftSectionSplitterPointerEntered(object? sender, PointerEventArgs e)
    {
        if (LeftSectionSplitterGrip is null) return;
        LeftSectionSplitterGrip.Background = ResolveBrush("AccentBrush", Color.Parse("#D97757"));
        LeftSectionSplitterGrip.Opacity = 0.95;
    }

    private void OnLeftSectionSplitterPointerExited(object? sender, PointerEventArgs e)
    {
        if (_isDraggingLeftSplitter || LeftSectionSplitterGrip is null) return;
        LeftSectionSplitterGrip.Background = ResolveBrush("LineStrongBrush", Color.Parse("#CFC8B6"));
        LeftSectionSplitterGrip.Opacity = 0.6;
    }

    private void OnLeftSectionSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (LeftSectionSplitter is null || RecognitionToolsScroll is null) return;
        if (!e.GetCurrentPoint(LeftSectionSplitter).Properties.IsLeftButtonPressed) return;
        _isDraggingLeftSplitter = true;
        _leftSplitterStartScreenY = e.GetPosition(LeftColumnGrid).Y;
        _leftSplitterStartHeight = RecognitionToolsScroll.Bounds.Height > 0
            ? RecognitionToolsScroll.Bounds.Height
            : RecognitionToolsScroll.MaxHeight;
        e.Pointer.Capture(LeftSectionSplitter);
        e.Handled = true;
    }

    private void OnLeftSectionSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingLeftSplitter || LeftColumnGrid is null || RecognitionToolsScroll is null) return;
        var deltaY = e.GetPosition(LeftColumnGrid).Y - _leftSplitterStartScreenY;
        var maxAllowed = Math.Max(132d, LeftColumnGrid.Bounds.Height - (52d + 150d + 160d));
        var next = Math.Clamp(_leftSplitterStartHeight + deltaY, 110d, maxAllowed);
        _customToolsMaxHeight = next;
        RecognitionToolsScroll.MaxHeight = next;
        e.Handled = true;
    }

    private void OnLeftSectionSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        EndLeftSectionSplitterDrag(e.Pointer);
        e.Handled = true;
    }

    private void OnLeftSectionSplitterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        EndLeftSectionSplitterDrag(pointer: null);
    }

    private void EndLeftSectionSplitterDrag(IPointer? pointer)
    {
        _isDraggingLeftSplitter = false;
        pointer?.Capture(null);
        if (LeftSectionSplitterGrip is not null && LeftSectionSplitter?.IsPointerOver != true)
        {
            LeftSectionSplitterGrip.Background = ResolveBrush("LineStrongBrush", Color.Parse("#CFC8B6"));
            LeftSectionSplitterGrip.Opacity = 0.6;
        }
    }

    private void OnLeftSectionSplitterDoubleTapped(object? sender, TappedEventArgs e)
    {
        _customToolsMaxHeight = null;
        if (LeftColumnGrid is not null)
            ApplyLeftToolsMaxHeight(LeftColumnGrid.Bounds.Height);
        e.Handled = true;
    }

    private IBrush ResolveBrush(string key, Color fallback) =>
        Application.Current?.TryGetResource(key, ActualThemeVariant, out var value) == true && value is IBrush brush
            ? brush
            : new SolidColorBrush(fallback);

    private void OnShowUnmatched(object? sender, RoutedEventArgs e)
    {
        if (Workspace is not { } ws || ws.ShowOnlyUnmatchedStudents) return;
        ws.ShowOnlyUnmatchedStudents = true;
        if (IsLoaded)
            PaperEntrance.RunStaggeredCascade(StudentsItems, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
    }

    private void OnShowMatched(object? sender, RoutedEventArgs e)
    {
        if (Workspace is not { } ws || ws.ShowOnlyMatchedStudents) return;
        ws.ShowOnlyMatchedStudents = true;
        if (IsLoaded)
            PaperEntrance.RunStaggeredCascade(StudentsItems, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
    }

    private void OnShowAllStudents(object? sender, RoutedEventArgs e)
    {
        if (Workspace is not { } ws || ws.ShowAllStudents) return;
        ws.ShowAllStudents = true;
        if (IsLoaded)
            PaperEntrance.RunStaggeredCascade(StudentsItems, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
    }

    private void OnSelectPage(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PageItemViewModel page })
            Workspace?.SelectPage(page);
    }

    internal static async Task<bool> TryMatchStudentWithConfirmAsync(
        BatchWorkspaceViewModel ws,
        StudentRowViewModel student,
        Func<int, string, Task<bool>> confirmAsync,
        Func<bool>? isStillValid = null)
    {
        if (!ws.ShouldConfirmRematch(student))
        {
            ws.MatchStudent(student);
            return true;
        }

        var targetPage = ws.SelectedPage;
        if (targetPage is null) return false;
        var pageId = targetPage.Id;
        var gradedCount = targetPage.Page.Grading?.Count ?? 0;

        var confirmed = await confirmAsync(gradedCount, student.Name);
        if (!confirmed) return false;

        if (isStillValid is not null && !isStillValid()) return false;
        if (ws.SelectedPage?.Id != pageId) return false;

        var batchStudent = ws.Batch.Students.FirstOrDefault(s => s.Id == student.Id);
        if (batchStudent is null) return false;

        var currentCount = ws.Batch.OriginalPagesOf(student.Id).Count;
        var expected = ws.Batch.ExpectedPagesPerStudent;
        var latestStudent = ws.Students.FirstOrDefault(s => s.Id == student.Id);
        if (latestStudent is null || latestStudent.PageCount != currentCount || latestStudent.ExpectedPages != expected)
        {
            latestStudent = new StudentRowViewModel(
                batchStudent,
                latestStudent?.ClassName ?? student.ClassName,
                currentCount,
                expected,
                latestStudent?.IsDuplicateName ?? student.IsDuplicateName);
        }

        if (!ws.ShouldConfirmRematch(latestStudent)) return false;

        ws.MatchStudent(latestStudent);
        return true;
    }

    private async void OnMatchStudent(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: StudentRowViewModel student }) return;
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy || _rematchConfirmOpen) return;

        _rematchConfirmOpen = true;
        try
        {
            await TryMatchStudentWithConfirmAsync(
                ws,
                student,
                (gradedCount, name) => ConfirmDialog.ShowAsync(
                    this,
                    "该页已有批改结果",
                    $"当前页已有 {gradedCount} 题批改结果。这些批改会算作『{name}』的成绩，导出也会写进该生的文件。仍要改匹配吗？",
                    "仍要改匹配",
                    "返回",
                    danger: false),
                isStillValid: () => ReferenceEquals(Workspace, ws) && !ViewModel.IsBusy);
        }
        catch (Exception ex)
        {
            Workspace?.SetStatus(ErrorText.Describe(ex, "改匹配"));
        }
        finally
        {
            _rematchConfirmOpen = false;
        }
    }

    private void OnDeletePage(object? sender, RoutedEventArgs e) => Workspace?.DeleteSelectedPage();

    private void OnClearPageGrading(object? sender, RoutedEventArgs e) =>
        Workspace?.ClearSelectedPageGrading();

    private void OnUnmatchPage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PageItemViewModel page }) Workspace?.UnmatchPage(page);
    }

    private void OnUnmatchStudent(object? sender, RoutedEventArgs e)
    {
        if (Workspace is { SelectedStudent: { } student } ws) ws.UnmatchStudent(student);
    }

    private void OnUndo(object? sender, RoutedEventArgs e) => Workspace?.Undo();

    private void OnRedo(object? sender, RoutedEventArgs e) => Workspace?.Redo();

    private void OnZoomIn(object? sender, RoutedEventArgs e)
    {
        if (Workspace is not { } ws) return;
        var basePercent = _zoomSpringRunning ? _zoomSpringTarget : ws.ZoomPercent;
        ZoomKeepingCenter(ZoomMath.Step(basePercent, 1));
    }

    private void OnZoomOut(object? sender, RoutedEventArgs e)
    {
        if (Workspace is not { } ws) return;
        var basePercent = _zoomSpringRunning ? _zoomSpringTarget : ws.ZoomPercent;
        ZoomKeepingCenter(ZoomMath.Step(basePercent, -1));
    }

    private void OnZoomFit(object? sender, RoutedEventArgs e)
    {
        if (Workspace is not { } ws) return;
        var target = ZoomMath.Fit(ws.PreviewPixelWidth, ws.PreviewPixelHeight,
            ws.PreviewViewportWidth, ws.PreviewViewportHeight);
        ZoomKeepingCenter(target);
    }

    private void ZoomKeepingCenter(double targetPercent)
    {
        if (Workspace is not { } ws) return;
        targetPercent = ZoomMath.Clamp(targetPercent);
        if (MotionPreference.ReduceMotion
            || PreviewScroll is not { } scroll
            || scroll.Extent.Width <= 0 || scroll.Extent.Height <= 0
            || scroll.Viewport.Width <= 0 || scroll.Viewport.Height <= 0)
        {
            ZoomKeepingCenter(() => ws.SetZoomPercent(targetPercent));
            return;
        }

        var extent = scroll.Extent;
        var viewport = scroll.Viewport;
        var relativeX = (scroll.Offset.X + viewport.Width / 2) / extent.Width;
        var relativeY = (scroll.Offset.Y + viewport.Height / 2) / extent.Height;
        StartZoomSpring(ws, scroll, targetPercent,
            new Point(viewport.Width / 2, viewport.Height / 2),
            relativeX, relativeY, viewport);
    }

    /// <summary>
    /// 缩放前后保持视口中心对应的图像位置不变，避免放大时图像从左上角往右下膨胀。
    /// 布局更新后再写 Offset；内容比视口小时钳到 0。
    /// </summary>
    private void ZoomKeepingCenter(Action zoom)
    {
        StopZoomSpring();
        if (PreviewScroll is not { } scroll || Workspace is not { } ws)
        {
            zoom();
            return;
        }

        var extent = scroll.Extent;
        var viewport = scroll.Viewport;
        var relativeX = extent.Width > 0
            ? (scroll.Offset.X + viewport.Width / 2) / extent.Width
            : 0.5;
        var relativeY = extent.Height > 0
            ? (scroll.Offset.Y + viewport.Height / 2) / extent.Height
            : 0.5;

        var beforeW = ws.PreviewDisplayWidth;
        var beforeH = ws.PreviewDisplayHeight;
        zoom();
        ArmZoomAnchor(ws, scroll, new Point(viewport.Width / 2, viewport.Height / 2),
            relativeX, relativeY, viewport, beforeW, beforeH);
    }

    private void OnPreviewSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (Workspace is not { } ws) return;
        ws.PreviewViewportWidth = e.NewSize.Width;
        ws.PreviewViewportHeight = e.NewSize.Height;
    }

    // ----------------------------- 预览平移与滚轮缩放 -----------------------------

    private void OnPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_isDraggingSummaryBadge || _isDraggingStudentInfo || IsPointerOverSummaryBadgeHandle(e) || IsPointerOverStudentInfoHandle(e))
            return;

        // 人工批改模式优先：点中题目区域就选中并弹判定，没点中再走平移。
        // 任一框选激活（填涂或匹配区域）都让路给选区控件，否则隧道处理会抢走指针。
        if (Workspace is { IsManualGrading: true } manual &&
            PreviewInteractionPolicy.CanSelectManualQuestion(
                manual.IsSelectingFillInRegion, manual.IsSelectingMatchRegion) &&
            TrySelectManualQuestion(manual, e))
        {
            e.Handled = true;
            return;
        }

        if (Workspace is not { } ws ||
            !PreviewInteractionPolicy.CanPanPreview(ws.IsSelectingFillInRegion, ws.IsSelectingMatchRegion)) return;
        if (!e.GetCurrentPoint(PreviewScroll).Properties.IsLeftButtonPressed) return;

        // 开始拖动即停掉缩放弹簧，避免逐帧的偏移校正与 1:1 平移互相打架。
        StopZoomSpring();
        _isPanning = true;
        _panMoved = false;
        _canvasPanClickEligible = ws.ShowCanvasInspectionOverlay && GradingCanvasOverlay is not null;
        _pendingCanvasClickQuestionId = _canvasPanClickEligible
            ? GradingCanvasOverlay!.HitTestQuestion(e.GetPosition(GradingCanvasOverlay))
            : null;
        _panStart = e.GetPosition(PreviewScroll);
        _panStartOffset = PreviewScroll.Offset;
        e.Pointer.Capture(PreviewScroll);
        e.Handled = true;
    }

    private void OnPreviewPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanning) return;
        var delta = e.GetPosition(PreviewScroll) - _panStart;
        if (!_panMoved && (Math.Abs(delta.X) > 4d || Math.Abs(delta.Y) > 4d))
        {
            _panMoved = true;
            PreviewScroll.Cursor = PanCursor;
        }
        // 同步写 Offset：拖动方向与内容移动一致，不排队到 Dispatcher，避免每帧卡顿。
        PreviewScroll.Offset = new Vector(_panStartOffset.X - delta.X, _panStartOffset.Y - delta.Y);
        e.Handled = true;
    }

    private void OnPreviewPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPanning) return;
        var clickedQuestion = _canvasPanClickEligible && !_panMoved ? _pendingCanvasClickQuestionId : null;
        var shouldClear = _canvasPanClickEligible && !_panMoved && clickedQuestion is null
                          && Workspace?.SelectedGradingQuestionId is not null;
        _canvasPanClickEligible = false;
        _pendingCanvasClickQuestionId = null;
        EndPreviewPan();
        e.Pointer.Capture(null);
        e.Handled = true;

        if (clickedQuestion is not null)
            HandleCanvasQuestionClick(clickedQuestion);
        else if (shouldClear)
            Workspace?.SelectGradingQuestion(null);
    }

    private void OnPreviewPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _canvasPanClickEligible = false;
        _pendingCanvasClickQuestionId = null;
        EndPreviewPan();
    }

    private static bool IsVisualWithin(Visual? source, Visual target)
    {
        for (var cur = source; cur is not null; cur = cur.GetVisualParent())
        {
            if (ReferenceEquals(cur, target)) return true;
        }
        return false;
    }

    private bool IsPointerOverSummaryBadgeHandle(PointerPressedEventArgs e)
    {
        if (SummaryBadgeDragHandle is not { IsVisible: true }) return false;
        if (e.Source is Visual v && IsVisualWithin(v, SummaryBadgeDragHandle))
            return true;
        var pos = e.GetPosition(PreviewSurface);
        if (SummaryBadgeTransform is not { } tr) return false;
        var rect = new Rect(tr.X - 6, tr.Y - 6, SummaryBadgeDragHandle.Width + 12, SummaryBadgeDragHandle.Height + 12);
        return rect.Contains(pos);
    }

    private void OnSummaryBadgePointerEntered(object? sender, PointerEventArgs e)
    {
        if (SummaryBadgeDragHandle is null || _isDraggingSummaryBadge || _isResizingSummaryBadge) return;
        SummaryBadgeDragHandle.BorderBrush = SummaryHandleHoverBorder;
        SummaryBadgeDragHandle.Background = SummaryHandleHoverFill;
        if (SummaryBadgeResizeGrips is not null) SummaryBadgeResizeGrips.IsVisible = true;
    }

    private void OnSummaryBadgePointerExited(object? sender, PointerEventArgs e)
    {
        if (SummaryBadgeDragHandle is null || _isDraggingSummaryBadge || _isResizingSummaryBadge) return;
        SummaryBadgeDragHandle.BorderBrush = SummaryHandleIdleBorder;
        SummaryBadgeDragHandle.Background = Brushes.Transparent;
        if (SummaryBadgeResizeGrips is not null) SummaryBadgeResizeGrips.IsVisible = false;
    }

    private void ClearSummaryDragPreviewBitmap()
    {
        var old = _summaryDragPreviewBitmap;
        _summaryDragPreviewBitmap = null;
        if (SummaryBadgePreviewImage is not null)
        {
            SummaryBadgePreviewImage.Source = null;
            SummaryBadgePreviewImage.IsVisible = false;
        }
        old?.Dispose();
    }

    private void ShowSummaryLivePreview(BatchWorkspaceViewModel ws, GradingMarkRenderer.SummaryBadgeLayout layout)
    {
        ClearSummaryDragPreviewBitmap();
        if (ws.EffectiveMarkStyle is { } style && _lastSummaryRenderSize.Width > 0 && _lastSummaryRenderSize.Height > 0 &&
            SummaryBadgePreviewImage is not null)
        {
            var sourceResults = ws.PreviewSummaryResults.Count > 0 ? ws.PreviewSummaryResults : ws.PreviewGradingMarks;
            using var sk = GradingMarkRenderer.RenderSummaryBadgeOnly(
                sourceResults, _lastSummaryRenderSize.Width, _lastSummaryRenderSize.Height, style);
            if (sk is not null)
            {
                _summaryDragPreviewBitmap = GradingPreviewBitmap.ToBitmap(sk);
                SummaryBadgePreviewImage.Source = _summaryDragPreviewBitmap;
                SummaryBadgePreviewImage.IsVisible = true;
                if (SummaryBadgeDragPreview is not null) SummaryBadgeDragPreview.IsVisible = false;
                return;
            }
        }
        PopulateSummaryBadgeDragPreview(layout, ws.PreviewDisplayWidth);
        if (SummaryBadgeDragPreview is not null) SummaryBadgeDragPreview.IsVisible = true;
    }

    private void OnSummaryBadgePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Workspace is not { } ws || SummaryBadgeDragHandle is null || SummaryBadgeTransform is not { } tr ||
            _lastSummaryBadgeLayout is not { } layout)
            return;
        if (!e.GetCurrentPoint(PreviewSurface).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount >= 2)
        {
            SaveSummaryBadgePlacement(null, null, null);
            ws.SetStatus("已将手写分数 / 得分率 / 等级制位置与大小复位到右上角（所有试卷正面统一生效，背面隐藏）。");
            e.Handled = true;
            return;
        }

        _isDraggingSummaryBadge = true;
        _summaryBadgeDragStart = e.GetPosition(PreviewSurface);
        _summaryBadgeStartOffset = new Point(tr.X, tr.Y);

        // 拖动期间暂时隐藏底图上的 Skia 印章，由紧凑位图浮层实时跟随光标呈现。
        UpdateGradingPreviewOverlay(showSummaryOverride: false);
        ShowSummaryLivePreview(ws, layout);
        SummaryBadgeDragHandle.BorderBrush = SummaryHandleHoverBorder;
        SummaryBadgeDragHandle.Background = SummaryHandleDragFill;
        if (SummaryBadgeResizeGrips is not null) SummaryBadgeResizeGrips.IsVisible = true;
        SummaryBadgeDragHandle.IsVisible = true;

        e.Pointer.Capture(SummaryBadgeDragHandle);
        e.Handled = true;
    }

    private void PopulateSummaryBadgeDragPreview(GradingMarkRenderer.SummaryBadgeLayout layout, double surfaceWidth)
    {
        if (SummaryBadgePreviewText is null || SummaryBadgePreviewDate is null ||
            SummaryBadgePreviewLine1 is null || SummaryBadgePreviewLine2 is null ||
            _lastSummaryRenderSize.Width <= 0)
            return;

        var scale = surfaceWidth / _lastSummaryRenderSize.Width;
        var color = Color.FromArgb(layout.BadgeColor.Alpha, layout.BadgeColor.Red, layout.BadgeColor.Green, layout.BadgeColor.Blue);
        var brush = new SolidColorBrush(color);

        var hasSummary = !string.IsNullOrEmpty(layout.SummaryText);
        SummaryBadgePreviewText.IsVisible = hasSummary;
        SummaryBadgePreviewLine1.IsVisible = hasSummary;
        SummaryBadgePreviewLine2.IsVisible = hasSummary;
        if (hasSummary)
        {
            SummaryBadgePreviewText.Text = layout.SummaryText;
            SummaryBadgePreviewText.FontSize = Math.Max(13d, layout.SummaryFontSize * scale);
            SummaryBadgePreviewText.Foreground = brush;
            SummaryBadgePreviewLine1.Background = brush;
            SummaryBadgePreviewLine2.Background = brush;
        }

        var hasDate = !string.IsNullOrEmpty(layout.DateText);
        SummaryBadgePreviewDate.IsVisible = hasDate;
        if (hasDate)
        {
            SummaryBadgePreviewDate.Text = layout.DateText;
            SummaryBadgePreviewDate.FontSize = Math.Max(9d, layout.DateFontSize * scale);
            SummaryBadgePreviewDate.Foreground = new SolidColorBrush(color, 0.86);
        }
    }

    private void OnSummaryBadgePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingSummaryBadge || Workspace is not { } ws || SummaryBadgeDragHandle is null || SummaryBadgeTransform is not { } tr)
            return;

        var cur = e.GetPosition(PreviewSurface);
        var maxX = Math.Max(0d, ws.PreviewDisplayWidth - SummaryBadgeDragHandle.Width);
        var maxY = Math.Max(0d, ws.PreviewDisplayHeight - SummaryBadgeDragHandle.Height);
        tr.X = Math.Clamp(_summaryBadgeStartOffset.X + (cur.X - _summaryBadgeDragStart.X), 0d, maxX);
        tr.Y = Math.Clamp(_summaryBadgeStartOffset.Y + (cur.Y - _summaryBadgeDragStart.Y), 0d, maxY);
        e.Handled = true;
    }

    private void OnSummaryBadgePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingSummaryBadge || Workspace is not { } ws || SummaryBadgeDragHandle is null || SummaryBadgeTransform is not { } tr)
            return;

        _isDraggingSummaryBadge = false;
        e.Pointer.Capture(null);
        ClearSummaryDragPreviewBitmap();

        double? anchorX = null;
        double? anchorY = null;
        if (ws.PreviewDisplayWidth > 1 && ws.PreviewDisplayHeight > 1)
        {
            anchorX = (tr.X + SummaryBadgeDragHandle.Width / 2d) / ws.PreviewDisplayWidth;
            anchorY = (tr.Y + SummaryBadgeDragHandle.Height / 2d) / ws.PreviewDisplayHeight;
        }

        if (anchorX.HasValue && anchorY.HasValue)
        {
            SaveSummaryBadgeAnchor(anchorX, anchorY);
            ws.SetStatus("已更新分数 / 得分率 / 等级制位置，所有试卷正面统一生效（背面自动隐藏）。");
        }
        else
        {
            UpdateGradingPreviewOverlay();
        }
        e.Handled = true;
    }

    private void OnSummaryBadgePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isDraggingSummaryBadge) return;
        _isDraggingSummaryBadge = false;
        ClearSummaryDragPreviewBitmap();
        UpdateGradingPreviewOverlay();
    }

    private void OnSummaryBadgeGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border grip || grip.Tag is not string corner ||
            Workspace is not { } ws || SummaryBadgeDragHandle is null || SummaryBadgeTransform is not { } tr ||
            _lastSummaryBadgeLayout is not { } layout)
            return;
        if (!e.GetCurrentPoint(PreviewSurface).Properties.IsLeftButtonPressed)
            return;

        _isResizingSummaryBadge = true;
        _summaryBadgeResizeCorner = corner;
        _summaryBadgeDragStart = e.GetPosition(PreviewSurface);
        _summaryBadgeStartOffset = new Point(tr.X, tr.Y);
        _summaryBadgeStartSize = new Size(SummaryBadgeDragHandle.Width, SummaryBadgeDragHandle.Height);
        _summaryBadgeStartScale = ws.EffectiveMarkStyle?.EffectiveSummaryScale ?? 1d;
        _pendingSummaryBadgeScale = _summaryBadgeStartScale;

        UpdateGradingPreviewOverlay(showSummaryOverride: false);
        ShowSummaryLivePreview(ws, layout);
        SummaryBadgeDragHandle.BorderBrush = SummaryHandleHoverBorder;
        SummaryBadgeDragHandle.Background = SummaryHandleDragFill;
        if (SummaryBadgeResizeGrips is not null) SummaryBadgeResizeGrips.IsVisible = true;
        if (SummaryBadgeScalePill is not null && SummaryBadgeScaleText is not null)
        {
            SummaryBadgeScaleText.Text = $"{Math.Round(_pendingSummaryBadgeScale * 100d)}%";
            SummaryBadgeScalePill.IsVisible = true;
        }
        SummaryBadgeDragHandle.IsVisible = true;

        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void OnSummaryBadgeGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingSummaryBadge || Workspace is not { } ws || SummaryBadgeDragHandle is null || SummaryBadgeTransform is not { } tr)
            return;

        var cur = e.GetPosition(PreviewSurface);
        var (nx, ny, nw, nh, nextScale) = GradingMarkSettingsWindow.ComputeCornerResize(
            _summaryBadgeResizeCorner, _summaryBadgeStartOffset, _summaryBadgeStartSize, _summaryBadgeDragStart, cur,
            _summaryBadgeStartScale, ws.PreviewDisplayWidth, ws.PreviewDisplayHeight);
        tr.X = nx;
        tr.Y = ny;
        SummaryBadgeDragHandle.Width = nw;
        SummaryBadgeDragHandle.Height = nh;
        _pendingSummaryBadgeScale = nextScale;
        if (SummaryBadgeScaleText is not null)
            SummaryBadgeScaleText.Text = $"{Math.Round(nextScale * 100d)}%";
        e.Handled = true;
    }

    private void OnSummaryBadgeGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizingSummaryBadge || Workspace is not { } ws || SummaryBadgeDragHandle is null || SummaryBadgeTransform is not { } tr)
            return;

        _isResizingSummaryBadge = false;
        e.Pointer.Capture(null);
        if (SummaryBadgeScalePill is not null) SummaryBadgeScalePill.IsVisible = false;
        ClearSummaryDragPreviewBitmap();

        if (ws.PreviewDisplayWidth > 1 && ws.PreviewDisplayHeight > 1)
        {
            var anchorX = (tr.X + SummaryBadgeDragHandle.Width / 2d) / ws.PreviewDisplayWidth;
            var anchorY = (tr.Y + SummaryBadgeDragHandle.Height / 2d) / ws.PreviewDisplayHeight;
            SaveSummaryBadgePlacement(anchorX, anchorY, _pendingSummaryBadgeScale);
            ws.SetStatus($"已更新汇总角标大小（{Math.Round(_pendingSummaryBadgeScale * 100d)}%）与位置，所有试卷正面统一生效（背面隐藏）。");
        }
        else
        {
            UpdateGradingPreviewOverlay();
        }
        e.Handled = true;
    }

    private void OnSummaryBadgeGripCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isResizingSummaryBadge) return;
        _isResizingSummaryBadge = false;
        if (SummaryBadgeScalePill is not null) SummaryBadgeScalePill.IsVisible = false;
        ClearSummaryDragPreviewBitmap();
        UpdateGradingPreviewOverlay();
    }

    /// <summary>
    /// 统一保存分数制 / 得分率 / 等级制角标位置：同时写入本机默认留痕样式与当前作业模板，
    /// 确保所有学生试卷正面均落在同一归一化位置（背面永远不画汇总角标）。
    /// </summary>
    private void SaveSummaryBadgeAnchor(double? anchorX, double? anchorY)
    {
        var currentSettings = _gradingSettingsStore.Load();
        var nextDefaultStyle = (currentSettings.DefaultMarkStyle ?? GradingMarkStyle.Default)
            .WithSummaryAnchor(anchorX, anchorY);
        _gradingSettingsStore.TrySave(currentSettings with { DefaultMarkStyle = nextDefaultStyle });

        GradingTemplate? updatedTemplate = null;
        var activeTemplate = Workspace?.SelectedGradingTemplate;
        if (activeTemplate is not null)
        {
            var nextTemplateStyle = (activeTemplate.MarkStyle ?? nextDefaultStyle)
                .WithSummaryAnchor(anchorX, anchorY);
            updatedTemplate = activeTemplate with { MarkStyle = nextTemplateStyle };
            _gradingTemplateStore.Save(updatedTemplate);
        }

        var styleForWorkspace = updatedTemplate?.MarkStyle ?? nextDefaultStyle;
        if (Workspace is { } ws)
            ws.ApplyMarkStyleInPlace(styleForWorkspace, updatedTemplate);
        else
            UpdateGradingPreviewOverlay();
    }

    private void SaveSummaryBadgePlacement(double? anchorX, double? anchorY, double? scale)
    {
        var currentSettings = _gradingSettingsStore.Load();
        var nextDefaultStyle = (currentSettings.DefaultMarkStyle ?? GradingMarkStyle.Default)
            .WithSummaryPlacement(anchorX, anchorY, scale);
        _gradingSettingsStore.TrySave(currentSettings with { DefaultMarkStyle = nextDefaultStyle });

        GradingTemplate? updatedTemplate = null;
        var activeTemplate = Workspace?.SelectedGradingTemplate;
        if (activeTemplate is not null)
        {
            var nextTemplateStyle = (activeTemplate.MarkStyle ?? nextDefaultStyle)
                .WithSummaryPlacement(anchorX, anchorY, scale);
            updatedTemplate = activeTemplate with { MarkStyle = nextTemplateStyle };
            _gradingTemplateStore.Save(updatedTemplate);
        }

        var styleForWorkspace = updatedTemplate?.MarkStyle ?? nextDefaultStyle;
        if (Workspace is { } ws)
            ws.ApplyMarkStyleInPlace(styleForWorkspace, updatedTemplate);
        else
            UpdateGradingPreviewOverlay();
    }

    // ----------------------------- 学生基础信息角标拖动与缩放（仅正面，所有试卷统一位置） -----------------------------

    private void LayoutStudentInfoHandle()
    {
        if (StudentInfoDragHandle is null || StudentInfoTransform is not { } tr ||
            _isDraggingStudentInfo || _isResizingStudentInfo)
            return;

        var ws = Workspace;
        if (ws is null || !ws.ShowPreviewSummaryBadge || _lastStudentInfoLayout is not { } layout ||
            _lastSummaryRenderSize.Width <= 0 || _lastSummaryRenderSize.Height <= 0 ||
            ws.PreviewDisplayWidth <= 1 || ws.PreviewDisplayHeight <= 1 ||
            ws.IsSelectingFillInRegion || ws.IsSelectingMatchRegion || ws.IsManualGrading)
        {
            StudentInfoDragHandle.IsVisible = false;
            return;
        }

        var sx = ws.PreviewDisplayWidth / _lastSummaryRenderSize.Width;
        var sy = ws.PreviewDisplayHeight / _lastSummaryRenderSize.Height;
        var left = layout.Bounds.Left * sx;
        var top = layout.Bounds.Top * sy;
        var w = Math.Max(40d, layout.Bounds.Width * sx);
        var h = Math.Max(22d, layout.Bounds.Height * sy);

        StudentInfoDragHandle.Width = w;
        StudentInfoDragHandle.Height = h;
        tr.X = Math.Clamp(left, 0d, Math.Max(0d, ws.PreviewDisplayWidth - w));
        tr.Y = Math.Clamp(top, 0d, Math.Max(0d, ws.PreviewDisplayHeight - h));
        StudentInfoDragHandle.BorderBrush = SummaryHandleIdleBorder;
        StudentInfoDragHandle.Background = Brushes.Transparent;
        if (StudentInfoDragPreview is not null) StudentInfoDragPreview.IsVisible = false;
        if (StudentInfoScalePill is not null) StudentInfoScalePill.IsVisible = false;
        if (StudentInfoResizeGrips is not null) StudentInfoResizeGrips.IsVisible = false;
        StudentInfoDragHandle.IsVisible = true;
    }

    private bool IsPointerOverStudentInfoHandle(PointerPressedEventArgs e)
    {
        if (StudentInfoDragHandle is not { IsVisible: true }) return false;
        if (e.Source is Visual v && IsVisualWithin(v, StudentInfoDragHandle))
            return true;
        if (StudentInfoTransform is not { } tr) return false;
        var pos = e.GetPosition(PreviewSurface);
        return new Rect(tr.X - 6, tr.Y - 6, StudentInfoDragHandle.Width + 12, StudentInfoDragHandle.Height + 12).Contains(pos);
    }

    private void OnStudentInfoPointerEntered(object? sender, PointerEventArgs e)
    {
        if (StudentInfoDragHandle is null || _isDraggingStudentInfo || _isResizingStudentInfo) return;
        StudentInfoDragHandle.BorderBrush = StudentHandleHoverBorder;
        StudentInfoDragHandle.Background = StudentHandleHoverFill;
        if (StudentInfoResizeGrips is not null) StudentInfoResizeGrips.IsVisible = true;
    }

    private void OnStudentInfoPointerExited(object? sender, PointerEventArgs e)
    {
        if (StudentInfoDragHandle is null || _isDraggingStudentInfo || _isResizingStudentInfo) return;
        StudentInfoDragHandle.BorderBrush = SummaryHandleIdleBorder;
        StudentInfoDragHandle.Background = Brushes.Transparent;
        if (StudentInfoResizeGrips is not null) StudentInfoResizeGrips.IsVisible = false;
    }

    private void OnStudentInfoPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Workspace is not { } ws || StudentInfoDragHandle is null || StudentInfoTransform is not { } tr ||
            _lastStudentInfoLayout is not { } layout)
            return;
        if (!e.GetCurrentPoint(PreviewSurface).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount >= 2)
        {
            SaveStudentInfoPlacement(null, null, null);
            ws.SetStatus("已将【学生基础信息】位置与大小复位到左上角（所有试卷正面统一生效，背面隐藏）。");
            e.Handled = true;
            return;
        }

        _isDraggingStudentInfo = true;
        _studentInfoDragStart = e.GetPosition(PreviewSurface);
        _studentInfoStartOffset = new Point(tr.X, tr.Y);

        UpdateGradingPreviewOverlay(showSummaryOverride: false);
        PopulateStudentInfoDragPreview(layout, ws.PreviewDisplayWidth);
        StudentInfoDragHandle.BorderBrush = StudentHandleHoverBorder;
        StudentInfoDragHandle.Background = SummaryHandleDragFill;
        if (StudentInfoResizeGrips is not null) StudentInfoResizeGrips.IsVisible = true;
        StudentInfoDragHandle.IsVisible = true;
        if (StudentInfoDragPreview is not null) StudentInfoDragPreview.IsVisible = true;

        e.Pointer.Capture(StudentInfoDragHandle);
        e.Handled = true;
    }

    private void PopulateStudentInfoDragPreview(GradingMarkRenderer.StudentInfoBadgeLayout layout, double surfaceWidth)
    {
        if (StudentInfoPreviewPrimary is null || StudentInfoPreviewDate is null || _lastSummaryRenderSize.Width <= 0)
            return;
        var scale = surfaceWidth / _lastSummaryRenderSize.Width;
        var borderColor = Color.FromArgb(layout.BorderColor.Alpha, layout.BorderColor.Red, layout.BorderColor.Green, layout.BorderColor.Blue);
        var textColor = Color.FromArgb(layout.TextColor.Alpha, layout.TextColor.Red, layout.TextColor.Green, layout.TextColor.Blue);

        _studentInfoBaseFontPx = Math.Max(8d, layout.FontSize * scale / Math.Max(0.1d, layout.Scale));
        _studentInfoBaseDateFontPx = Math.Max(7d, layout.DateFontSize * scale / Math.Max(0.1d, layout.Scale));

        StudentInfoPreviewPrimary.IsVisible = !string.IsNullOrEmpty(layout.PrimaryLine);
        StudentInfoPreviewPrimary.Text = layout.PrimaryLine;
        StudentInfoPreviewPrimary.FontSize = Math.Max(8d, layout.FontSize * scale);
        StudentInfoPreviewPrimary.Foreground = new SolidColorBrush(textColor);

        StudentInfoPreviewDate.IsVisible = !string.IsNullOrEmpty(layout.DateLine);
        StudentInfoPreviewDate.Text = layout.DateLine;
        StudentInfoPreviewDate.FontSize = Math.Max(7d, layout.DateFontSize * scale);
        StudentInfoPreviewDate.Foreground = new SolidColorBrush(borderColor);
    }

    private void OnStudentInfoPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingStudentInfo || Workspace is not { } ws || StudentInfoDragHandle is null || StudentInfoTransform is not { } tr)
            return;
        var cur = e.GetPosition(PreviewSurface);
        var maxX = Math.Max(0d, ws.PreviewDisplayWidth - StudentInfoDragHandle.Width);
        var maxY = Math.Max(0d, ws.PreviewDisplayHeight - StudentInfoDragHandle.Height);
        tr.X = Math.Clamp(_studentInfoStartOffset.X + (cur.X - _studentInfoDragStart.X), 0d, maxX);
        tr.Y = Math.Clamp(_studentInfoStartOffset.Y + (cur.Y - _studentInfoDragStart.Y), 0d, maxY);
        e.Handled = true;
    }

    private void OnStudentInfoPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingStudentInfo || Workspace is not { } ws || StudentInfoDragHandle is null || StudentInfoTransform is not { } tr)
            return;

        _isDraggingStudentInfo = false;
        e.Pointer.Capture(null);

        if (ws.PreviewDisplayWidth > 1 && ws.PreviewDisplayHeight > 1)
        {
            var anchorX = (tr.X + StudentInfoDragHandle.Width / 2d) / ws.PreviewDisplayWidth;
            var anchorY = (tr.Y + StudentInfoDragHandle.Height / 2d) / ws.PreviewDisplayHeight;
            SaveStudentInfoAnchor(anchorX, anchorY);
            ws.SetStatus("已更新【学生基础信息】位置，所有试卷正面统一生效（背面自动隐藏）。");
        }
        else
        {
            UpdateGradingPreviewOverlay();
        }
        e.Handled = true;
    }

    private void OnStudentInfoPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isDraggingStudentInfo) return;
        _isDraggingStudentInfo = false;
        UpdateGradingPreviewOverlay();
    }

    private void OnStudentInfoGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border grip || grip.Tag is not string corner ||
            Workspace is not { } ws || StudentInfoDragHandle is null || StudentInfoTransform is not { } tr ||
            _lastStudentInfoLayout is not { } layout)
            return;
        if (!e.GetCurrentPoint(PreviewSurface).Properties.IsLeftButtonPressed)
            return;

        _isResizingStudentInfo = true;
        _studentInfoResizeCorner = corner;
        _studentInfoDragStart = e.GetPosition(PreviewSurface);
        _studentInfoStartOffset = new Point(tr.X, tr.Y);
        _studentInfoStartSize = new Size(StudentInfoDragHandle.Width, StudentInfoDragHandle.Height);
        _studentInfoStartScale = ws.EffectiveMarkStyle?.EffectiveStudentInfoScale ?? 1d;
        _pendingStudentInfoScale = _studentInfoStartScale;

        UpdateGradingPreviewOverlay(showSummaryOverride: false);
        PopulateStudentInfoDragPreview(layout, ws.PreviewDisplayWidth);
        StudentInfoDragHandle.BorderBrush = StudentHandleHoverBorder;
        StudentInfoDragHandle.Background = SummaryHandleDragFill;
        if (StudentInfoDragPreview is not null) StudentInfoDragPreview.IsVisible = true;
        if (StudentInfoResizeGrips is not null) StudentInfoResizeGrips.IsVisible = true;
        if (StudentInfoScalePill is not null && StudentInfoScaleText is not null)
        {
            StudentInfoScaleText.Text = $"{Math.Round(_pendingStudentInfoScale * 100d)}%";
            StudentInfoScalePill.IsVisible = true;
        }
        StudentInfoDragHandle.IsVisible = true;

        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void OnStudentInfoGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingStudentInfo || Workspace is not { } ws || StudentInfoDragHandle is null || StudentInfoTransform is not { } tr)
            return;
        var cur = e.GetPosition(PreviewSurface);
        var (nx, ny, nw, nh, nextScale) = GradingMarkSettingsWindow.ComputeCornerResize(
            _studentInfoResizeCorner, _studentInfoStartOffset, _studentInfoStartSize, _studentInfoDragStart, cur,
            _studentInfoStartScale, ws.PreviewDisplayWidth, ws.PreviewDisplayHeight);
        tr.X = nx;
        tr.Y = ny;
        StudentInfoDragHandle.Width = nw;
        StudentInfoDragHandle.Height = nh;
        _pendingStudentInfoScale = nextScale;
        if (StudentInfoPreviewPrimary is not null)
            StudentInfoPreviewPrimary.FontSize = Math.Max(7d, _studentInfoBaseFontPx * nextScale);
        if (StudentInfoPreviewDate is not null)
            StudentInfoPreviewDate.FontSize = Math.Max(6d, _studentInfoBaseDateFontPx * nextScale);
        if (StudentInfoScaleText is not null)
            StudentInfoScaleText.Text = $"{Math.Round(nextScale * 100d)}%";
        e.Handled = true;
    }

    private void OnStudentInfoGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizingStudentInfo || Workspace is not { } ws || StudentInfoDragHandle is null || StudentInfoTransform is not { } tr)
            return;

        _isResizingStudentInfo = false;
        e.Pointer.Capture(null);
        if (StudentInfoScalePill is not null) StudentInfoScalePill.IsVisible = false;

        if (ws.PreviewDisplayWidth > 1 && ws.PreviewDisplayHeight > 1)
        {
            var anchorX = (tr.X + StudentInfoDragHandle.Width / 2d) / ws.PreviewDisplayWidth;
            var anchorY = (tr.Y + StudentInfoDragHandle.Height / 2d) / ws.PreviewDisplayHeight;
            SaveStudentInfoPlacement(anchorX, anchorY, _pendingStudentInfoScale);
            ws.SetStatus($"已更新【学生基础信息】大小（{Math.Round(_pendingStudentInfoScale * 100d)}%）与位置，所有试卷正面统一生效（背面隐藏）。");
        }
        else
        {
            UpdateGradingPreviewOverlay();
        }
        e.Handled = true;
    }

    private void OnStudentInfoGripCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isResizingStudentInfo) return;
        _isResizingStudentInfo = false;
        if (StudentInfoScalePill is not null) StudentInfoScalePill.IsVisible = false;
        UpdateGradingPreviewOverlay();
    }

    private void SaveStudentInfoAnchor(double? anchorX, double? anchorY)
    {
        var currentSettings = _gradingSettingsStore.Load();
        var nextDefaultStyle = (currentSettings.DefaultMarkStyle ?? GradingMarkStyle.Default)
            .WithStudentInfoAnchor(anchorX, anchorY);
        _gradingSettingsStore.TrySave(currentSettings with { DefaultMarkStyle = nextDefaultStyle });

        GradingTemplate? updatedTemplate = null;
        var activeTemplate = Workspace?.SelectedGradingTemplate;
        if (activeTemplate is not null)
        {
            var nextTemplateStyle = (activeTemplate.MarkStyle ?? nextDefaultStyle)
                .WithStudentInfoAnchor(anchorX, anchorY);
            updatedTemplate = activeTemplate with { MarkStyle = nextTemplateStyle };
            _gradingTemplateStore.Save(updatedTemplate);
        }

        var styleForWorkspace = updatedTemplate?.MarkStyle ?? nextDefaultStyle;
        if (Workspace is { } ws)
            ws.ApplyMarkStyleInPlace(styleForWorkspace, updatedTemplate);
        else
            UpdateGradingPreviewOverlay();
    }

    private void SaveStudentInfoPlacement(double? anchorX, double? anchorY, double? scale)
    {
        var currentSettings = _gradingSettingsStore.Load();
        var nextDefaultStyle = (currentSettings.DefaultMarkStyle ?? GradingMarkStyle.Default)
            .WithStudentInfoPlacement(anchorX, anchorY, scale);
        _gradingSettingsStore.TrySave(currentSettings with { DefaultMarkStyle = nextDefaultStyle });

        GradingTemplate? updatedTemplate = null;
        var activeTemplate = Workspace?.SelectedGradingTemplate;
        if (activeTemplate is not null)
        {
            var nextTemplateStyle = (activeTemplate.MarkStyle ?? nextDefaultStyle)
                .WithStudentInfoPlacement(anchorX, anchorY, scale);
            updatedTemplate = activeTemplate with { MarkStyle = nextTemplateStyle };
            _gradingTemplateStore.Save(updatedTemplate);
        }

        var styleForWorkspace = updatedTemplate?.MarkStyle ?? nextDefaultStyle;
        if (Workspace is { } ws)
            ws.ApplyMarkStyleInPlace(styleForWorkspace, updatedTemplate);
        else
            UpdateGradingPreviewOverlay();
    }

    // ----------------------------- AI 建议浮层拖动（仅限预览区） -----------------------------

    private const double AiMatchNoteMargin = 12d;

    private TranslateTransform? AiMatchNoteTransform => AiMatchNotePill?.RenderTransform as TranslateTransform;

    private void OnAiMatchNotePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual visual && visual.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        if (!e.GetCurrentPoint(PreviewViewport).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount >= 2)
        {
            ApplyAiMatchNoteOffset(0d, 0d);
            e.Handled = true;
            return;
        }

        if (AiMatchNoteTransform is not { } transform) return;

        _isDraggingAiMatchNote = true;
        _aiMatchNoteDragStart = e.GetPosition(PreviewViewport);
        _aiMatchNoteStartOffset = new Point(transform.X, transform.Y);
        e.Pointer.Capture(AiMatchNotePill);
        e.Handled = true;
    }

    private void OnAiMatchNotePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingAiMatchNote) return;
        var current = e.GetPosition(PreviewViewport);
        var nextX = _aiMatchNoteStartOffset.X + (current.X - _aiMatchNoteDragStart.X);
        var nextY = _aiMatchNoteStartOffset.Y + (current.Y - _aiMatchNoteDragStart.Y);
        ApplyAiMatchNoteOffset(nextX, nextY);
        e.Handled = true;
    }

    private void OnAiMatchNotePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingAiMatchNote) return;
        _isDraggingAiMatchNote = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnAiMatchNotePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        _isDraggingAiMatchNote = false;

    private void OnPreviewViewportSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ClampAiMatchNoteOffset();

    private void OnAiMatchNoteSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ClampAiMatchNoteOffset();

    private void ClampAiMatchNoteOffset()
    {
        if (AiMatchNoteTransform is not { } transform) return;
        ApplyAiMatchNoteOffset(transform.X, transform.Y);
    }

    private void ApplyAiMatchNoteOffset(double x, double y)
    {
        if (PreviewViewport is null || AiMatchNotePill is null || AiMatchNoteTransform is not { } transform)
            return;

        var (clampedX, clampedY) = PreviewInteractionPolicy.ClampFloatingOverlayOffset(
            x, y,
            PreviewViewport.Bounds.Width, PreviewViewport.Bounds.Height,
            AiMatchNotePill.Bounds.Width, AiMatchNotePill.Bounds.Height,
            AiMatchNoteMargin);
        transform.X = clampedX;
        transform.Y = clampedY;
    }

    private void EndPreviewPan()
    {
        if (!_isPanning) return;
        _isPanning = false;
        _panMoved = false;
        PreviewScroll.Cursor = ArrowCursor;
    }

    private void OnPreviewPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        // 与平移同一个放行策略：框选填涂区或匹配区域时不缩放，选区控件优先收指针。
        if (Workspace is not { } ws ||
            !PreviewInteractionPolicy.CanPanPreview(ws.IsSelectingFillInRegion, ws.IsSelectingMatchRegion)) return;
        if (e.Delta.Y == 0) return;

        var scroll = PreviewScroll;
        var extent = scroll.Extent;
        var viewport = scroll.Viewport;
        if (extent.Width <= 0 || extent.Height <= 0) return;

        var cursor = e.GetPosition(scroll);
        // 记录光标下的内容相对位置，缩放后按同一比例还原，使该点仍停在光标下。
        var relativeX = (scroll.Offset.X + cursor.X) / extent.Width;
        var relativeY = (scroll.Offset.Y + cursor.Y) / extent.Height;

        const double stepFactor = 1.15;
        var basePercent = _zoomSpringRunning ? _zoomSpringTarget : ws.ZoomPercent;
        var steps = Math.Clamp(e.Delta.Y, -3.0, 3.0);
        var target = ZoomMath.Clamp(basePercent * Math.Pow(stepFactor, steps));

        if (MotionPreference.ReduceMotion)
        {
            var beforeW = ws.PreviewDisplayWidth;
            var beforeH = ws.PreviewDisplayHeight;
            ws.SetZoomPercent(target);
            ArmZoomAnchor(ws, scroll, cursor, relativeX, relativeY, viewport, beforeW, beforeH);
        }
        else
        {
            StartZoomSpring(ws, scroll, target, cursor, relativeX, relativeY, viewport);
        }

        e.Handled = true;
    }

    private void StartZoomSpring(
        BatchWorkspaceViewModel ws, ScrollViewer scroll, double target,
        Point cursor, double relativeX, double relativeY, Size viewport)
    {
        // 新滚轮事件只换目标与锚点（基准从 _zoomSpringTarget 连续累计），速度继承不卡顿。
        _zoomSpringTarget = target;
        _zoomAnchorCursor = cursor;
        _zoomAnchorRelativeX = relativeX;
        _zoomAnchorRelativeY = relativeY;
        _zoomAnchorViewport = viewport;
        if (_zoomSpringRunning) return;

        _zoomSpringRunning = true;
        _zoomSpringVelocity = 0;
        SetFastZoomInterpolation(true);
        _zoomSpringClock ??= new Stopwatch();
        _zoomSpringClock.Restart();
        if (_zoomSpringTimer is null)
        {
            _zoomSpringTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _zoomSpringTimer.Tick += OnZoomSpringTick;
        }
        if (!_zoomSpringTimer.IsEnabled)
            _zoomSpringTimer.Start();
    }

    private void OnZoomSpringTick(object? sender, EventArgs e)
    {
        if (!_zoomSpringRunning || _zoomSpringClock is null || Workspace is not { } ws || PreviewScroll is not { } scroll)
        {
            StopZoomSpring();
            return;
        }

        var dt = Math.Clamp(_zoomSpringClock.Elapsed.TotalSeconds, 1.0 / 120, 1.0 / 30);
        _zoomSpringClock.Restart();

        // 紧致临界阻尼弹簧：omega=2/response（~180ms 落定），手感跟手且不拖尾。
        const double response = 0.12;
        var omega = 2 / response;
        var x = omega * dt;
        var exp = 1 / (1 + x + 0.48 * x * x + 0.235 * x * x * x);
        var change = ws.ZoomPercent - _zoomSpringTarget;
        var temp = (_zoomSpringVelocity + omega * change) * dt;
        _zoomSpringVelocity = (_zoomSpringVelocity - omega * temp) * exp;
        var next = ZoomMath.Clamp(_zoomSpringTarget + (change + temp) * exp);

        var settled = Math.Abs(next - _zoomSpringTarget) < 0.08
                      && Math.Abs(_zoomSpringVelocity) < 0.1;
        if (settled)
            next = _zoomSpringTarget;

        var beforeW = ws.PreviewDisplayWidth;
        var beforeH = ws.PreviewDisplayHeight;
        ws.SetZoomPercent(next);
        ArmZoomAnchor(ws, scroll, _zoomAnchorCursor, _zoomAnchorRelativeX, _zoomAnchorRelativeY, _zoomAnchorViewport, beforeW, beforeH);

        if (settled)
            StopZoomSpring();
    }

    private void StopZoomSpring()
    {
        _zoomSpringTimer?.Stop();
        _zoomSpringClock?.Stop();
        _zoomSpringRunning = false;
        _zoomSpringVelocity = 0;
        SetFastZoomInterpolation(false);
    }

    private void SetFastZoomInterpolation(bool fast)
    {
        var mode = fast ? BitmapInterpolationMode.LowQuality : BitmapInterpolationMode.HighQuality;
        RenderOptions.SetBitmapInterpolationMode(PreviewImage, mode);
        RenderOptions.SetBitmapInterpolationMode(GradingPreviewOverlay, mode);
    }

    private void ArmZoomAnchor(
        BatchWorkspaceViewModel ws,
        ScrollViewer scroll,
        Point cursor,
        double relativeX,
        double relativeY,
        Size viewport,
        double beforeW,
        double beforeH)
    {
        _zoomAnchorCursor = cursor;
        _zoomAnchorRelativeX = relativeX;
        _zoomAnchorRelativeY = relativeY;
        _zoomAnchorViewport = viewport;

        if (Math.Abs(ws.PreviewDisplayWidth - beforeW) > 0.1
            || Math.Abs(ws.PreviewDisplayHeight - beforeH) > 0.1)
        {
            // 等当前排版周期更新 PreviewScroll.Extent，在 LayoutUpdated（绘制前一刻）同步写入 Offset，消除两帧错位与重绘。
            _hasPendingZoomAnchor = true;
        }
        else
        {
            _hasPendingZoomAnchor = false;
            CorrectZoomOffset(scroll, cursor, relativeX, relativeY, viewport);
        }
    }

    private void OnPreviewScrollLayoutUpdated(object? sender, EventArgs e)
    {
        if (!_hasPendingZoomAnchor) return;
        _hasPendingZoomAnchor = false;
        CorrectZoomOffset(PreviewScroll, _zoomAnchorCursor, _zoomAnchorRelativeX, _zoomAnchorRelativeY, _zoomAnchorViewport);
    }

    private static void CorrectZoomOffset(
        ScrollViewer scroll, Point cursor, double relativeX, double relativeY, Size viewport)
    {
        var newExtent = scroll.Extent;
        var x = relativeX * newExtent.Width - cursor.X;
        var y = relativeY * newExtent.Height - cursor.Y;
        scroll.Offset = new Vector(
            Math.Clamp(x, 0, Math.Max(0, newExtent.Width - viewport.Width)),
            Math.Clamp(y, 0, Math.Max(0, newExtent.Height - viewport.Height)));
    }

    // ----------------------------- 填涂识别与框选 -----------------------------

    private async void OnRunFillIn(object? sender, RoutedEventArgs e) => await RunFillInAsync();

    private async Task RunFillInAsync()
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;

        using var cts = new CancellationTokenSource();
        _importCts = cts;
        BeginBusy("正在识别填涂…");
        try
        {
            var progress = new Progress<int>(ReportProgress);
            await ws.RunFillInRecognitionAsync(progress, cts.Token);
        }
        catch (Exception ex)
        {
            ws.SetStatus(ErrorText.Describe(ex, "识别填涂"));
        }
        finally
        {
            _importCts = null;
            EndBusy();
        }
    }

    private void OnStartRegionSelection(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        Workspace?.StartFillInRegionSelection();
    }

    private void OnApplyRegion(object? sender, RoutedEventArgs e)
    {
        if (Workspace is not { } ws) return;
        ws.ApplyFillInRegion(ws.ApplyRegionPerPage);
    }

    private void OnCancelRegion(object? sender, RoutedEventArgs e) => Workspace?.CancelFillInRegion();

    private void OnClearRegion(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        Workspace?.ClearFillInRegion();
    }

    // ----------------------------- AI 批改 -----------------------------

    private async void OnRunGrading(object? sender, RoutedEventArgs e) =>
        await RunGradingCoreAsync(skipConfirmDialog: false);

    private Task RunGradingAsync() => RunGradingCoreAsync(skipConfirmDialog: false);

    private async Task<(bool Executed, string Code, string Message)> RunGradingCoreAsync(
        bool skipConfirmDialog, Guid? templateIdOverride = null)
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy)
            return (false, "busy", "当前没有打开的批次或正在执行其他任务。");
        if (_gradingGateOpen)
            return (false, "busy", "AI 批改正在执行中。");

        if (templateIdOverride is { } tid)
        {
            var matchedTemplate = ws.GradingTemplates.FirstOrDefault(t => t.Id == tid);
            if (matchedTemplate is not null)
                ws.SelectedGradingTemplate = matchedTemplate;
        }

        var template = ws.SelectedGradingTemplate;
        var settings = _gradingSettingsStore.Load().Normalized();
        if (template is null)
        {
            ws.SetStatus("还没有布置作业，请先在「布置作业…」里新建。");
            return (false, "missing_template", "还没有布置作业。");
        }
        if (!settings.Enabled)
        {
            ws.SetStatus("未启用批改，请先在「批改设置」里打开开关。");
            return (false, "ai_grading_not_configured", "未启用软件内置 AI 批改开关。");
        }

        var hasCustomEngine = _gradingEngine is not null;
        if (!hasCustomEngine && (string.IsNullOrWhiteSpace(settings.BaseUrl)
            || string.IsNullOrWhiteSpace(settings.Model)
            || string.IsNullOrWhiteSpace(settings.ApiKey)))
        {
            return (false, "ai_grading_not_configured", "软件「批改设置」中的模型接口或 API key 尚未配置完整。");
        }

        _gradingGateOpen = true;
        var detectedEssay = false;
        (bool Executed, string Code, string Message) outcome;
        using var cts = new CancellationTokenSource();
        try
        {
            if (!skipConfirmDialog && settings.ConfirmBeforeRun && !await ConfirmGradingAsync(ws, template, settings))
                return (false, "cancelled", "已取消批改。");

            _importCts = cts;
            BeginBusy("正在批改…");
            var engine = _gradingEngine ?? HomeworkGradingWiring.Create(_isWalkthrough, settings);
            var refImages = template.WorkMode == GradingWorkMode.AnswerCard || template.ReferencePaperPages is { Count: > 0 }
                ? _gradingTemplateStore.LoadReferencePageImages(template)
                : [];
            var progress = new Progress<int>(ReportProgress);
            await ws.RunGradingAsync(template, engine, settings, progress, cts.Token, refImages);
            ViewModel.FlushAutosave();
            detectedEssay = ws.LastGradingDetectedEssay;
            outcome = (true, "builtin_completed", ws.StatusText);
        }
        catch (Exception ex)
        {
            var message = ErrorText.Describe(ex, "AI 批改");
            ws.SetStatus(message);
            return (false, "error", message);
        }
        finally
        {
            _importCts = null;
            _gradingGateOpen = false;
            EndBusy();
        }

        // 仅当本次 AI 实际识别并精批到作文题时自动弹出作文评价留痕设置；普通无作文试卷完全不打扰。
        if (detectedEssay && !skipConfirmDialog && !_isWalkthrough && ReferenceEquals(Workspace, ws))
        {
            await OpenEssayEvaluationDialogAsync(ws);
        }

        return outcome;
    }

    private async Task OpenEssayEvaluationDialogAsync(BatchWorkspaceViewModel ws)
    {
        if (ViewModel.IsBusy || !ws.HasEssayGrading) return;

        var activeTemplate = ws.SelectedGradingTemplate;
        var vm = new EssayEvaluationEditorViewModel(
            ws.Batch,
            activeTemplate,
            ws.EffectiveEssayTraceSettings,
            saveAsDefault: false);
        var dialog = new EssayEvaluationWindow(vm);
        var result = await dialog.ShowDialog<EssayEvaluationDialogResult?>(this);
        if (result is null) return;

        SaveEssayTraceSettings(activeTemplate, result.Settings, result.SaveAsDefault);
        ws.SetEssayTraceSettings(result.Settings);

        if (result.InsertPagesNow)
            await RunApplyEssayEvaluationPagesAsync(ws, result.Settings);
        else
            ViewModel.FlushAutosave();
    }

    private async Task RunApplyEssayEvaluationPagesAsync(
        BatchWorkspaceViewModel ws, EssayEvaluationTraceSettings settings)
    {
        if (ViewModel.IsBusy) return;

        using var cts = new CancellationTokenSource();
        _importCts = cts;
        BeginBusy("正在生成并插入作文评价页…");
        try
        {
            var progress = new Progress<int>(ReportProgress);
            await ws.ApplyEssayEvaluationPagesAsync(settings, progress, cts.Token);
            ViewModel.FlushAutosave();
        }
        catch (OperationCanceledException)
        {
            ws.SetStatus("已取消生成作文评价页。");
        }
        catch (Exception ex)
        {
            ws.SetStatus(ErrorText.Describe(ex, "生成作文评价页"));
        }
        finally
        {
            _importCts = null;
            EndBusy();
        }
    }

    private void SaveEssayTraceSettings(
        GradingTemplate? activeTemplate, EssayEvaluationTraceSettings settings, bool saveAsDefault)
    {
        if (activeTemplate is not null)
        {
            _gradingTemplateStore.Save(activeTemplate with { EssayTraceSettings = settings });
        }
        if (saveAsDefault || activeTemplate is null)
        {
            var current = _gradingSettingsStore.Load();
            _gradingSettingsStore.TrySave(current with { DefaultEssayTraceSettings = settings });
        }
        ReloadGradingOptions();
    }

    private async void OnOpenEssayEvaluationEditor(object? sender, RoutedEventArgs e)
    {
        if (Workspace is { HasEssayGrading: true } ws && !ViewModel.IsBusy)
            await OpenEssayEvaluationDialogAsync(ws);
    }

    private void OnDismissEssayOverflowBanner(object? sender, RoutedEventArgs e) =>
        Workspace?.DismissEssayOverflowBanner();

    /// <summary>
    /// 批改前花费拦截：页数、题数、未填答案数、按实际分组算出的调用 / token 区间
    /// 与「每页 1 个 AI · 最高 8 并行」式的计划说明一次说清。
    /// 估算与执行共用 <see cref="GradingBatchPlanner"/> 一份口径：Page / Paper 分组时
    /// 调用次数不是页数 × 题数。
    /// </summary>
    private async Task<bool> ConfirmGradingAsync(
        BatchWorkspaceViewModel ws, GradingTemplate template, HomeworkGradingSettings settings)
    {
        var targets = ws.Batch.Pages
            .Where(p => p.StudentId is not null && p.Kind != HomeworkPageKind.EssayEvaluation)
            .ToList();
        var pageCount = targets.Count;
        var questionCount = template.Questions.Count;
        var unanswered = template.Questions.Count(q => q.Answer is null && q.IsEssay != true);
        IReadOnlyList<int> itemsPerUnit;
        if (template.HasMultiPageQuestions)
        {
            var pageNos = GradingTemplate.BuildStudentPageNumbers(targets);
            itemsPerUnit = settings.BatchUnit switch
            {
                GradingBatchUnit.Page => targets
                    .Select(p => template.QuestionsForPage(pageNos.TryGetValue(p.Id, out var no) ? no : 1).Count)
                    .Where(c => c > 0)
                    .ToList(),
                GradingBatchUnit.Paper => targets
                    .GroupBy(p => p.StudentId!.Value)
                    .Select(g => g.Sum(p => template.QuestionsForPage(pageNos.TryGetValue(p.Id, out var no) ? no : 1).Count))
                    .Where(c => c > 0)
                    .ToList(),
                _ => Enumerable.Repeat(1, targets.Sum(p =>
                    template.QuestionsForPage(pageNos.TryGetValue(p.Id, out var no) ? no : 1).Count)).ToList(),
            };
        }
        else
        {
            var pagesPerPaper = targets
                .GroupBy(p => p.StudentId!.Value)
                .Select(group => group.Count())
                .ToList();
            itemsPerUnit = GradingBatchPlanner.ItemsPerUnit(
                pageCount, questionCount, pagesPerPaper, settings.BatchUnit);
        }
        var batchSizes = GradingBatchPlanner.PlanBatchSizes(itemsPerUnit, settings.BatchSize);
        var estimate = GradingTokenEstimator.Estimate(batchSizes, settings.DoublePass);
        var plan = GradingBatchPlanner.DescribePlan(settings.BatchUnit, settings.BatchSize, settings.MaxParallelism);
        var message = GradingConfirmPlanner.Describe(
            pageCount, questionCount, unanswered, settings.DoublePass, estimate, plan);
        if (message is null) return false;

        return await ConfirmDialog.ShowAsync(
            this, "开始 AI 批改？", message, "开始批改", "取消", danger: false);
    }

    // ----------------------------- 自动检测并行上限 -----------------------------

    private async void OnProbeGradingParallelism(object? sender, EventArgs e) =>
        await RunParallelismProbeAsync();

    /// <summary>
    /// 自动检测并行上限（todo 39）：门禁拒绝（走查 / 未启用 / 连接信息不全）零请求；
    /// 点按钮先确认「将向模型发送最多 200 个最小请求，可能产生费用」；运行期间忙碌可取消；
    /// 检测结果写回「最高并行数」并保存；401 如实报错。走查路径不装配联网引擎。
    /// </summary>
    private async Task RunParallelismProbeAsync()
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;
        if (_gradingGateOpen) return;

        var preflight = GradingProbeGate.Refusal(_isWalkthrough, _gradingSettingsStore.Load());
        if (preflight is not null)
        {
            _gradingSettingsViewModel.ShowStatus(preflight);
            ws.SetStatus(preflight);
            return;
        }

        _gradingGateOpen = true;
        using var cts = new CancellationTokenSource();
        try
        {
            var proceed = await ConfirmDialog.ShowAsync(
                this, "自动检测并行上限？",
                "将向模型发送最多 200 个最小请求（每张 32×32 的占位图，不含任何真实页面），"
                + "逐级找出模型能承受的最高并行数，可能产生费用，是否继续？",
                "开始检测", "取消", danger: false);
            if (!proceed) return;

            _importCts = cts;
            BeginBusy("正在检测并行上限…");
            var probeSettings = _gradingSettingsStore.Load();
            var outcome = probeSettings.Enabled
                ? await _gradingSettingsViewModel.RunProbeAsync(
                    () => _gradingEngine ?? HomeworkGradingWiring.Create(_isWalkthrough, probeSettings),
                    _isWalkthrough, cts.Token)
                : await _gradingSettingsViewModel.RunProbeAsync(
                    () => _gradingEngine as IRosterMatchReader
                          ?? HomeworkGradingWiring.CreateRosterReader(_isWalkthrough, probeSettings),
                    _isWalkthrough, cts.Token);
            _gradingSettingsViewModel.ShowStatus(outcome.StatusText);
            ws.SetStatus(outcome.StatusText);
        }
        catch (Exception ex)
        {
            var message = ErrorText.Describe(ex, "并行检测");
            _gradingSettingsViewModel.ShowStatus(message);
            ws.SetStatus(message);
        }
        finally
        {
            _importCts = null;
            _gradingGateOpen = false;
            EndBusy();
        }
    }

    // ----------------------------- AI 匹配 -----------------------------

    private bool _aiMatchingGateOpen;

    private async void OnRunAiMatching(object? sender, RoutedEventArgs e) =>
        await RunAiMatchingAsync();

    private async Task RunAiMatchingAsync() =>
        await RunAiMatchingCoreAsync(skipConfirmDialog: false);

    private async Task<(bool Executed, string Code, string Message)> RunAiMatchingCoreAsync(
        bool skipConfirmDialog, bool? autoPairOverride = null)
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy)
            return (false, "busy", "当前没有打开的批次或正在执行其他任务。");
        if (_aiMatchingGateOpen)
            return (false, "busy", "AI 匹配正在执行中。");

        var settings = _gradingSettingsStore.Load().Normalized();
        if (!settings.AiMatchingEnabled)
        {
            ws.SetStatus("未启用 AI 匹配，请先在「批改设置」里打开「启用 AI 匹配」开关。");
            return (false, "ai_matching_not_configured", "软件未开启「启用 AI 匹配」开关。");
        }

        var hasCustomReader = _gradingEngine is IRosterMatchReader;
        if (!hasCustomReader && (string.IsNullOrWhiteSpace(settings.BaseUrl)
            || string.IsNullOrWhiteSpace(settings.Model)
            || string.IsNullOrWhiteSpace(settings.ApiKey)))
        {
            return (false, "ai_matching_not_configured", "软件「批改设置」尚未填好接口地址、模型或 API key。");
        }

        if (ws.Batch.MatchRegion is not { IsUsable: true })
        {
            ws.SetStatus("请先点「框选匹配区域」框出姓名 / 学号的位置。");
            return (false, "missing_match_region", "尚未框选姓名/学号匹配区域（MatchRegion）。");
        }

        var pageCount = ws.Batch.Pages.Count(p => p.StudentId is null);
        if (pageCount == 0)
        {
            ws.SetStatus("没有待匹配的页。");
            return (false, "already_matched", "当前所有页均已匹配完成。");
        }

        _aiMatchingGateOpen = true;
        using var cts = new CancellationTokenSource();
        try
        {
            if (!skipConfirmDialog)
            {
                // 花费拦截：发送边界、页数、并行计划与预计调用次数一次说清；取消就不跑。
                var plan = GradingBatchPlanner.DescribePlan(
                    GradingBatchUnit.Page, 1, settings.MaxParallelism);
                var proceed = await ConfirmDialog.ShowAsync(
                    this, "开始 AI 匹配？",
                    $"AI 匹配将只发送老师框选的姓名/学号区域，不含题目与整页；本批 {pageCount} 页（{plan}），约 {pageCount} 次调用，将产生费用，继续？",
                    "开始匹配", "取消", danger: false);
                if (!proceed) return (false, "cancelled", "已取消 AI 匹配。");
            }

            if (autoPairOverride == true && !ws.AutoPairContinuationAfterAiMatch)
                ws.AutoPairContinuationAfterAiMatch = true;

            _importCts = cts;
            BeginBusy("AI 匹配…");
            var reader = _gradingEngine as IRosterMatchReader
                         ?? HomeworkGradingWiring.CreateRosterReader(_isWalkthrough, settings);
            var progress = new Progress<int>(ReportProgress);
            await ws.RunAiMatchingAsync(reader, settings, progress, cts.Token);
            if (ws.PendingAiMatchSuggestionCount > 0)
                ws.JumpToNextAiSuggestion();
            ViewModel.FlushAutosave();
            return (true, "builtin_completed", ws.StatusText);
        }
        catch (Exception ex)
        {
            var message = ErrorText.Describe(ex, "AI 匹配");
            ws.SetStatus(message);
            return (false, "error", message);
        }
        finally
        {
            _importCts = null;
            _aiMatchingGateOpen = false;
            EndBusy();
        }
    }

    private void OnStartMatchRegionSelection(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        Workspace?.StartMatchRegionSelection();
    }

    private void OnApplyMatchRegion(object? sender, RoutedEventArgs e) => Workspace?.ApplyMatchRegion();

    private void OnCancelMatchRegion(object? sender, RoutedEventArgs e) =>
        Workspace?.CancelMatchRegionSelection();

    private void OnConfirmAiMatchSuggestion(object? sender, RoutedEventArgs e) =>
        Workspace?.ConfirmAiMatchSuggestion();

    private void OnJumpNextAiMatchNote(object? sender, RoutedEventArgs e) =>
        Workspace?.JumpToNextAiSuggestion();

    private void OnDismissExternalSyncBanner(object? sender, RoutedEventArgs e) =>
        Workspace?.DismissExternalSyncBanner();

    private void OnToggleExternalSyncLog(object? sender, RoutedEventArgs e) =>
        Workspace?.ToggleExternalSyncLogExpanded();

    private void OnJumpExternalEntryPage(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: ExternalAgentLogItem entry } && entry.PageId is { } pageId)
            Workspace?.SelectExternalLogPage(pageId);
    }

    private void OnJumpExternalWorkerPage(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: ExternalAgentWorkerBadge worker } && worker.PageId is { } pageId)
            Workspace?.SelectExternalWorkerPage(pageId);
    }

    private async void OnCleanBlankPages(object? sender, RoutedEventArgs e)
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;

        IReadOnlyList<BlankPageCandidate> candidates = Array.Empty<BlankPageCandidate>();
        var cancelled = false;
        using var cts = new CancellationTokenSource();
        try
        {
            _importCts = cts;
            BeginBusy("正在扫描空白页…");
            var progress = new Progress<int>(ReportProgress);
            candidates = await ws.DetectBlankUnmatchedPagesAsync(progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            ws.SetStatus("已取消扫描空白页。");
        }
        catch (Exception ex)
        {
            ws.SetStatus(ErrorText.Describe(ex, "扫描空白页"));
            return;
        }
        finally
        {
            _importCts = null;
            EndBusy();
        }

        if (cancelled) return;
        if (candidates.Count == 0)
        {
            ws.SetStatus("未检测到空白未匹配页。");
            return;
        }

        var sample = string.Join("、", candidates.Take(6).Select(c => c.Label));
        if (candidates.Count > 6) sample += " 等";
        var proceed = await ConfirmDialog.ShowAsync(
            this,
            "清理空白未匹配页？",
            $"检测到 {candidates.Count} 张空白未匹配页（{sample}），是否从当前批次移除？\n（原始文件保留在原处，移除后可用 Ctrl+Z 一步撤销。）",
            $"移除 {candidates.Count} 张",
            "取消",
            danger: false);
        if (!proceed)
        {
            ws.SetStatus("已取消清理，未删除任何页。");
            return;
        }

        ws.RemovePages(candidates.Select(c => c.PageId).ToList());
    }

    private async void OnPairSequentialPages(object? sender, RoutedEventArgs e)
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;

        if (ws.ExpectedPagesPerStudent < 2)
        {
            var preview = ws.PlanSequentialContinuation(2);
            if (preview.Assignments.Count == 0)
            {
                ws.ApplySequentialContinuation(expandExpectedToTwoIfNeeded: false);
                return;
            }

            var proceed = await ConfirmDialog.ShowAsync(
                this,
                "顺延匹配背面？",
                $"当前「每人应交页数」为 1 页。顺延背面将把「每人应交页数」调整为 2，并把紧跟在已匹配页后的 {preview.Assignments.Count} 张未匹配页归给上一位学生。\n\n（如果这些背面是单面扫描留下的空白废页，建议改点「清理空白页」。）",
                "设为 2 页并顺延",
                "取消",
                danger: false);
            if (!proceed) return;

            ws.ApplySequentialContinuation(expandExpectedToTwoIfNeeded: true);
            return;
        }

        ws.ApplySequentialContinuation(expandExpectedToTwoIfNeeded: false);
    }

    private async void OnOpenTemplateDialog(object? sender, RoutedEventArgs e)
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;
        var dialog = new FillInTemplateWindow(new FillInTemplateViewModel(ws.Batch));
        await dialog.ShowDialog<bool>(this);
    }

    // ----------------------------- 批改入口（模板 / 设置 / 云存档） -----------------------------

    /// <summary>
    /// 走查与测试注入的答案卷选文件回调；生产为 null，走宿主窗口的真实文件选择器。
    /// 每次导入都走这里取一个路径，返回 null 表示老师取消。
    /// </summary>
    public Func<Task<string?>>? AnswerSheetPickerOverride { get; set; }
    public Func<Task<IReadOnlyList<string>>>? ReferencePaperPickerOverride { get; set; }
    private Grading.GradingTemplateWindow? _activeTemplateDialog;

    /// <summary>
    /// 布置作业编辑器入口：每次打开都注入真实的答案卷与原试卷识读回调，
    /// 并把当前选中的页（或首个有预览的页）作为样例带进编辑器，框选才有的放矢；
    /// 回来后重读本机已布置作业列表刷新下拉与各批改门槛。既有「模板…」（填涂模板）入口不动。
    /// </summary>
    private async void OnOpenGradingTemplate(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        await OpenTemplateEditorAsync(
            templateId: Workspace?.SelectedGradingTemplate?.Id,
            startNew: false,
            enterBatchesAfterSave: false);
    }

    private async Task<GradingTemplate?> OpenTemplateEditorAsync(Guid? templateId, bool startNew, bool enterBatchesAfterSave)
    {
        var beforeIds = _gradingTemplateStore.List().Select(t => t.Id).ToHashSet();
        var expectedPages = Workspace?.Batch.ExpectedPagesPerStudent ?? 1;
        var samplePages = BuildSamplePages(expectedPages);
        var editor = new GradingTemplateViewModel(
            _gradingTemplateStore,
            samplePage: samplePages.FirstOrDefault(),
            samplePages: samplePages,
            expectedPagesPerStudent: expectedPages);
        if (startNew)
            editor.NewTemplate();
        else if (templateId is { } tid)
            editor.OpenTemplate(tid);
        var flow = new GradingAnswerSheetImportFlow(
            _gradingSettingsStore, _isWalkthrough, PickAnswerSheetAsync, _gradingEngine,
            _gradingEngine as IQuestionRegionDetector);
        editor.ImportAnswerSheetAsync = () => flow.RunAsync(editor);

        var refFlow = new GradingReferencePaperImportFlow(
            _gradingSettingsStore, _isWalkthrough, PickReferencePaperFilesAsync,
            _gradingEngine as IReferencePaperReader,
            _gradingEngine as IQuestionRegionDetector);
        editor.ImportReferencePaperAsync = () => refFlow.RunAsync(editor);

        editor.ImportBlankCardAsync = async () =>
        {
            var paths = await PickBlankCardFilesAsync();
            if (paths.Count == 0)
            {
                editor.StatusText = "已取消选择空白答题卡。";
                return;
            }

            GradingReferencePaperImporter.ValidateReferenceFiles(paths);
            var decodedCards = new List<BlankCardPageData>();
            foreach (var path in paths)
            {
                var isPdf = string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase);
                var pageCount = 1;
                if (isPdf)
                {
                    using var doc = PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
                    if (doc.SecuritySettings.IsEncrypted)
                        throw new HomeworkException("这份空白答题卡 PDF 已加密，请先解除密码保护后再导入。");
                    pageCount = doc.PageCount;
                }

                for (var p = 1; p <= pageCount && decodedCards.Count < GradingReferencePaperImporter.MaxPagesPerImport; p++)
                {
                    var hwPage = GradingAnswerSheetImporter.ToHomeworkPage(path, p);
                    using var decoded = await Task.Run(
                        () => PageImageDecoder.DecodePage(hwPage, GradingReferencePaperImporter.PageMaxEdge, GradingOptions.PdfDpi));
                    using var encoded = decoded.Bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 88);
                    if (encoded is null || encoded.Size <= 0) continue;
                    decodedCards.Add(new BlankCardPageData(
                        decodedCards.Count + 1,
                        encoded.ToArray(),
                        decoded.Width,
                        decoded.Height));
                }
            }

            if (decodedCards.Count == 0)
            {
                editor.StatusText = "未能从所选空白答题卡读取到有效页面。";
                return;
            }

            var displayName = paths.Count == 1
                ? Path.GetFileName(paths[0])
                : $"{Path.GetFileName(paths[0])} 等 {paths.Count} 个文件";
            editor.ApplyBlankCardPages(decodedCards, displayName);
        };

        editor.AutoDetectRegionsAsync = async () =>
        {
            var detector = (_gradingEngine as IQuestionRegionDetector)
                ?? HomeworkGradingWiring.CreateRegionDetector(_isWalkthrough, _gradingSettingsStore.Load());
            if (detector is NoopGradingEngine)
            {
                editor.StatusText = "尚未在「批改设置」启用 AI 接口（或配置不完整），暂不能 AI 自动框选；可点「开始框选」手动框选。";
                return;
            }
            if (editor.SamplePages.Count == 0)
            {
                editor.StatusText = "请先导入空白答题卡或在工作区选中一页样例，再点「AI 自动框选」。";
                return;
            }

            var rawHints = editor.UnboxedReferenceQuestions
                .Select(q => new GradingQuestionHint(q.Id, q.Label, q.Score, q.Answer))
                .Concat(editor.Questions.Select(q => new GradingQuestionHint(q.Id, q.Label, q.Score > 0 ? q.Score : null, string.IsNullOrWhiteSpace(q.Answer) ? null : q.Answer)))
                .GroupBy(h => h.Id, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToArray();
            var hints = GradingQuestionHintHelper.NormalizeForGranularity(rawHints, editor.RegionGranularity);

            var totalApplied = 0;
            var isMulti = editor.TotalSamplePageCount > 1;
            for (var i = 0; i < editor.SamplePages.Count; i++)
            {
                var pageNo = i + 1;
                editor.StatusText = editor.SamplePages.Count > 1
                    ? $"AI 正在分析并框选第 {pageNo}/{editor.SamplePages.Count} 页…"
                    : "AI 正在分析样例页并自动框选题目区域…";
                using var bitmap = await Task.Run(
                    () => SamplePageBitmapLoader.Decode(editor.SamplePages[i], GradingReferencePaperImporter.PageMaxEdge, CancellationToken.None));
                if (bitmap is null) continue;
                var detected = await detector.DetectRegionsAsync(bitmap, hints, editor.WorkMode, editor.RegionGranularity, CancellationToken.None);
                if (detected.Count > 0)
                    totalApplied += editor.ApplyAutoDetectedRegions(detected, isMulti ? pageNo : null);
            }

            if (totalApplied == 0)
            {
                editor.StatusText = "AI 未在当前样例页识别到可用题框；请确认样例页清晰，或点「开始框选」手动框选。";
                return;
            }
            editor.StatusText = $"AI 已自动框选 {totalApplied} 道题目区域；可在左侧切换页码拖动微调后再保存。";
        };

        editor.GenerateDictationAsync = async () =>
        {
            var generator = HomeworkGradingWiring.CreateDictationGenerator(
                _isWalkthrough, _gradingSettingsStore.Load());
            if (generator is NoopGradingEngine)
            {
                editor.StatusText = "尚未在「批改设置」启用 AI 接口，暂不能自动生成默写清单；可点「解析写入」直接把文本按行填入。";
                return;
            }
            var topic = string.IsNullOrWhiteSpace(editor.DictationInputText)
                ? editor.DictationTopic
                : editor.DictationInputText;
            var items = await generator.GenerateAsync(topic, editor.DictationSubject, 10, CancellationToken.None);
            if (items.Count == 0)
            {
                editor.StatusText = "AI 未返回可用条目；请补充更具体的课文题目或词汇范围，或按行手动录入。";
                return;
            }
            if (string.IsNullOrWhiteSpace(editor.DictationTopic))
                editor.DictationTopic = topic.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
            editor.DictationCreationMethod = DictationCreationMethod.AiGenerated;
            editor.ApplyDictationItems(items);
            editor.StatusText = $"AI 已生成 {items.Count} 条标准默写 / 听写清单，右侧可直接增删或调整分值。";
        };

        var window = new GradingTemplateWindow(editor);
        var currentDefaults = _gradingSettingsStore.Load();
        window.DefaultPolicy = currentDefaults.DefaultPolicy;
        window.DefaultMarkStyle = currentDefaults.DefaultMarkStyle;
        window.DefaultAnnotationSettingsSaved += (policy, style) =>
        {
            var latest = _gradingSettingsStore.Load() with { DefaultPolicy = policy, DefaultMarkStyle = style };
            _gradingSettingsStore.TrySave(latest);
        };
        _activeTemplateDialog = window;
        var finished = false;
        try
        {
            finished = await window.ShowDialog<bool>(this);
        }
        finally
        {
            _activeTemplateDialog = null;
        }
        ReloadGradingOptions();

        var latestTemplates = _gradingTemplateStore.List();
        var savedTarget = latestTemplates.FirstOrDefault(t => !beforeIds.Contains(t.Id))
                          ?? (finished ? latestTemplates.FirstOrDefault(t => t.Id == editor.Id) : null);

        if (enterBatchesAfterSave && finished && savedTarget is not null)
            ViewModel.OpenAssignmentBatches(savedTarget);

        return savedTarget;
    }

    private IReadOnlyList<GradingSamplePage> BuildSamplePages(int expectedPagesPerStudent)
    {
        if (Workspace is not { } ws) return [];
        return GradingSamplePage.FromBatch(
            ws.SelectedPage, ws.VisiblePages, ws.PreviewImagePath, ws.PreviewPixelWidth, ws.PreviewPixelHeight, expectedPagesPerStudent);
    }

    private async Task<IReadOnlyList<string>> PickBlankCardFilesAsync()
    {
        var pickerHost = _activeTemplateDialog ?? (Window)this;
        var files = await pickerHost.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择空白答题卡图片或 PDF",
            AllowMultiple = true,
            FileTypeFilter = [AnswerSheetFilter],
        });
        return files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToArray();
    }

    private async Task<string?> PickAnswerSheetAsync()
    {
        if (AnswerSheetPickerOverride is { } pick) return await pick();

        var pickerHost = _activeTemplateDialog ?? (Window)this;
        var files = await pickerHost.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择答案卷",
            AllowMultiple = false,
            FileTypeFilter = [AnswerSheetFilter],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private async Task<IReadOnlyList<string>> PickReferencePaperFilesAsync()
    {
        if (ReferencePaperPickerOverride is { } pick) return await pick();

        var pickerHost = _activeTemplateDialog ?? (Window)this;
        var files = await pickerHost.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择原试卷图片或 PDF",
            AllowMultiple = true,
            FileTypeFilter = [AnswerSheetFilter],
        });
        return files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToArray();
    }

    private GradingSettingsWindow? _gradingSettingsWindow;

    private void OnToggleGradingSettings(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        if (Workspace is null) return;

        if (_gradingSettingsWindow is { } existing)
        {
            existing.Close();
            return;
        }

        OpenGradingSettingsWindow();
    }

    private void OpenGradingSettingsWindow()
    {
        if (Workspace is not { } ws) return;
        if (_gradingSettingsWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        _gradingSettingsViewModel.Load();
        var window = new GradingSettingsWindow(_gradingSettingsViewModel);
        window.ProbeRequested += OnProbeGradingParallelism;
        window.MarkSettingsRequested += OnOpenMarkSettings;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_gradingSettingsWindow, window))
                _gradingSettingsWindow = null;
            if (Workspace is { } cur)
                cur.IsGradingSettingsOpen = false;
        };
        _gradingSettingsWindow = window;
        ws.IsGradingSettingsOpen = true;
        window.Show(this);
    }

    private void OnOpenMarkSettingsClick(object? sender, RoutedEventArgs e) => OnOpenMarkSettings(sender, e);

    private async void OnOpenMarkSettings(object? sender, EventArgs e)
    {
        var current = _gradingSettingsStore.Load();
        var ws = Workspace;
        var activeTemplate = ws?.SelectedGradingTemplate;
        var essayEditor = ws is { HasEssayGrading: true }
            ? new EssayEvaluationEditorViewModel(
                ws.Batch,
                activeTemplate,
                ws.EffectiveEssayTraceSettings,
                saveAsDefault: true)
            : null;
        var vm = new GradingMarkSettingsViewModel(
            activeTemplate?.Policy ?? current.DefaultPolicy,
            activeTemplate?.MarkStyle ?? current.DefaultMarkStyle,
            saveAsDefault: true,
            essayEditor: essayEditor);
        var dialog = new GradingMarkSettingsWindow(vm);
        var result = await dialog.ShowDialog<GradingMarkSettingsResult?>(this);
        if (result is null) return;

        if (activeTemplate is not null)
        {
            _gradingTemplateStore.Save(activeTemplate with
            {
                Policy = result.Policy,
                MarkStyle = result.MarkStyle,
                EssayTraceSettings = result.EssayTraceSettings ?? activeTemplate.EssayTraceSettings,
            });
        }

        if (result.SaveAsDefault || activeTemplate is null)
        {
            var updated = current with
            {
                DefaultPolicy = result.Policy,
                DefaultMarkStyle = result.MarkStyle,
                DefaultEssayTraceSettings = result.EssayTraceSettings ?? current.DefaultEssayTraceSettings,
            };
            _gradingSettingsStore.TrySave(updated);
        }

        ReloadGradingOptions();

        if (result.EssayTraceSettings is { } nextEssay && ws is { HasEssayGrading: true } && ReferenceEquals(Workspace, ws))
        {
            ws.SetEssayTraceSettings(nextEssay);
            await RunApplyEssayEvaluationPagesAsync(ws, nextEssay);
        }
        else
        {
            Workspace?.SetStatus($"已应用留痕设置：{result.MarkStyle.Summary()}。");
        }
    }

    private MasterAgentWindow? _masterAgentWindow;

    private void OnOpenMasterAgent(object? sender, RoutedEventArgs e)
    {
        OpenMasterAgentWindow();
    }

    private void OnReopenEditing(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        Workspace?.ReopenForEditing();
    }

    private async Task<bool> EnsureBatchEditableForAgentAsync()
    {
        if (Workspace is not { } ws) return false;
        if (ws.Batch.State == HomeworkBatchState.Editing) return true;
        if (ws.Batch.State != HomeworkBatchState.Committed) return false;

        var reopen = await ConfirmDialog.ShowAsync(
            this,
            "重新打开编辑以便写回？",
            "当前批次已提交/导出过，处于只读锁定状态；如果不解锁，总 Agent 补批后的结果将无法写回。是否重新打开编辑？",
            "解锁并继续",
            "取消",
            danger: false);
        if (!reopen) return false;
        ws.ReopenForEditing();
        return ws.Batch.State == HomeworkBatchState.Editing;
    }

    private async void OnResolveTimeoutInMasterAgent(object? sender, RoutedEventArgs e)
    {
        if (!await EnsureBatchEditableForAgentAsync()) return;
        if (OpenMasterAgentWindow() is not { } agentVm) return;
        var summary = Workspace?.LastGradingSummary;
        var timeoutCount = summary?.TimeoutCount ?? 0;
        var otherErr = summary?.OtherServiceErrorCount ?? 0;

        var prompt = timeoutCount > 0
            ? $"本次批改有 {timeoutCount} 道题因请求超时失败" +
              (otherErr > 0 ? $"（另有 {otherErr} 道题出现接口服务异常）" : string.Empty) +
              "。请先调用 diagnose_grading_errors 查看详细报错和当前超时/并发/分批参数，告诉我具体原因，帮我优化设置后只补批这些超时或报错的题目。"
            : $"本次批改有 {summary?.TotalServiceErrorCount ?? 0} 道题出现接口服务异常。请先调用 diagnose_grading_errors 查明详细报错原因，按需调整参数后只补批这些失败题。";

        _ = agentVm.SubmitOrPrefillAsync(prompt);
    }

    private async void OnResolveQuestionErrorInMasterAgent(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: GradingQuestionRowViewModel row }) return;
        if (!await EnsureBatchEditableForAgentAsync()) return;
        if (OpenMasterAgentWindow() is not { } agentVm) return;

        var page = Workspace?.SelectedPage;
        var pageTag = page is null
            ? "当前页"
            : $"{page.Label}（{page.StatusText}，pageId={page.Id}）";
        var errDetail = !string.IsNullOrWhiteSpace(row.Reason) ? row.Reason : row.ReviewReason;
        var prompt =
            $"{pageTag} 的第 {row.QuestionId} 题批改失败（{row.VerdictLabel}" +
            (string.IsNullOrWhiteSpace(errDetail) ? string.Empty : $"：{errDetail}") +
            "）。请先调用 diagnose_grading_errors 排查这道题及本批次全部超时/接口报错题的原因，帮我优化超时上限和并发/分批参数，再只补批这些失败题。";

        _ = agentVm.SubmitOrPrefillAsync(prompt);
    }

    private MasterAgentViewModel? OpenMasterAgentWindow()
    {
        if (Workspace is not { } ws) return null;

        if (_masterAgentWindow is { } existing)
        {
            existing.Activate();
            return existing.DataContext as MasterAgentViewModel;
        }

        var agentVm = new MasterAgentViewModel(
            workspace: ws,
            settingsStore: _gradingSettingsStore,
            templateStore: _gradingTemplateStore,
            createAgentClient: s => HomeworkGradingWiring.CreateMasterAgent(_isWalkthrough, s),
            createGradingEngine: s => _gradingEngine ?? HomeworkGradingWiring.Create(_isWalkthrough, s),
            createRosterReader: s => _gradingEngine as IRosterMatchReader ?? HomeworkGradingWiring.CreateRosterReader(_isWalkthrough, s),
            reloadGradingOptions: ReloadGradingOptions,
            onOpenAiSettings: () => OpenGradingSettingsWindow());

        var window = new MasterAgentWindow(agentVm);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_masterAgentWindow, window))
                _masterAgentWindow = null;
        };
        _masterAgentWindow = window;
        window.Show(this);
        return agentVm;
    }

    private async void OnOpenCloudArchive(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        if (Workspace is not { } ws || !ws.CanOpenCloudArchive) return;

        var window = CloudArchiveWindow.Create(
            _gradingSettingsStore, new FileCloudArchiveExporter(), () => CloudArchivePapers(ws));
        await window.ShowDialog(this);
    }

    /// <summary>当前批次的试卷页快照（路径 + 显示名 + 每页批改结果 JSON）；只读，不改页状态。</summary>
    private static IReadOnlyList<CloudArchivePaper> CloudArchivePapers(BatchWorkspaceViewModel ws)
    {
        var papers = new List<CloudArchivePaper>();
        foreach (var page in ws.Batch.Pages)
        {
            var student = page.StudentId is { } id
                ? ws.Batch.Students.FirstOrDefault(s => s.Id == id)
                : null;
            var displayName = student is null
                ? page.UnknownLabel
                : $"{student.Number}_{student.Name}";
            papers.Add(new CloudArchivePaper(
                page.SourcePath, displayName, GradingResult.ToJson(page.Grading)));
        }

        return papers;
    }

    // ----------------------------- 人工批改（不依赖 AI） -----------------------------

    private void OnToggleManualGrading(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        if (Workspace is not { } ws) return;
        ws.IsManualGrading = !ws.IsManualGrading;
    }

    private void OnPickManualVerdict(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ManualVerdictChoiceViewModel choice })
            Workspace?.PickManualVerdict(choice.Value);
    }

    private void OnConfirmManualVerdict(object? sender, RoutedEventArgs e) =>
        Workspace?.ConfirmManualVerdict();

    private void OnCancelManualVerdict(object? sender, RoutedEventArgs e) =>
        Workspace?.CancelManualVerdict();

    private void OnJumpManualReview(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ManualReviewQueueItemViewModel item })
            Workspace?.JumpToManualReview(item);
    }

    // ----------------------------- 按题批（同一题、全班一起批） -----------------------------

    private void OnToggleQuestionMajor(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        if (Workspace is not { } ws) return;
        ws.IsQuestionMajor = !ws.IsQuestionMajor;
    }

    private void OnSelectQuestionMajorQuestion(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: QuestionMajorQuestionRowViewModel row })
            Workspace?.SelectQuestionMajorQuestion(row);
    }

    private void OnQuestionMajorCardVerdict(object? sender, RoutedEventArgs e)
    {
        if (sender is Button
            {
                DataContext: QuestionMajorCardViewModel card,
                CommandParameter: GradingVerdict verdict,
            })
            Workspace?.QuestionMajorCardVerdict(card.PageId, verdict);
    }

    private void OnQuestionMajorCurrentCorrect(object? sender, RoutedEventArgs e) =>
        Workspace?.QuestionMajorCurrentVerdict(GradingVerdict.Correct);

    private void OnQuestionMajorCurrentPartial(object? sender, RoutedEventArgs e) =>
        Workspace?.QuestionMajorCurrentVerdict(GradingVerdict.Partial);

    private void OnQuestionMajorCurrentIncorrect(object? sender, RoutedEventArgs e) =>
        Workspace?.QuestionMajorCurrentVerdict(GradingVerdict.Incorrect);

    private void OnQuestionMajorSaveNote(object? sender, RoutedEventArgs e) =>
        Workspace?.QuestionMajorSaveNote();

    private void OnQuestionMajorAllCorrect(object? sender, RoutedEventArgs e) =>
        Workspace?.QuestionMajorBatchRemaining(GradingVerdict.Correct);

    private void OnQuestionMajorAllIncorrect(object? sender, RoutedEventArgs e) =>
        Workspace?.QuestionMajorBatchRemaining(GradingVerdict.Incorrect);

    private void OnQuestionMajorClearAi(object? sender, RoutedEventArgs e) =>
        Workspace?.QuestionMajorBatchClearAi();

    private void OnQuestionMajorPrevPage(object? sender, RoutedEventArgs e) =>
        Workspace?.QuestionMajorPrevPage();

    private void OnQuestionMajorNextPage(object? sender, RoutedEventArgs e) =>
        Workspace?.QuestionMajorNextPage();

    // ----------------------------- 班级进度表（按学生看全班进度） -----------------------------

    private void OnToggleProgressView(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        if (Workspace is not { } ws) return;
        ws.IsProgressView = !ws.IsProgressView;
    }

    private void OnProgressGoGrade(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ClassProgressRowViewModel row })
            Workspace?.GoGradeStudent(row);
    }

    /// <summary>
    /// 人工批改模式下点击预览：命中模板题目区域就选中该题并弹出判定，没有命中就照常平移。
    /// 坐标按预览面板尺寸归一化，与模板区域的归一化矩形同一坐标系。
    /// </summary>
    private bool TrySelectManualQuestion(BatchWorkspaceViewModel ws, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(PreviewScroll).Properties.IsLeftButtonPressed) return false;
        var surface = PreviewSurface;
        if (surface.Bounds.Width <= 0 || surface.Bounds.Height <= 0) return false;

        var point = e.GetPosition(surface);
        var questionId = ws.HitTestManualQuestion(
            point.X / surface.Bounds.Width, point.Y / surface.Bounds.Height);
        if (questionId is null) return false;

        ws.BeginManualVerdict(questionId);
        return true;
    }

    // ----------------------------- 导入 -----------------------------

    private async void OnImportImages(object? sender, RoutedEventArgs e) => await ImportImagesAsync();

    private async Task ImportImagesAsync()
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择作业页图片（可多选）",
            AllowMultiple = true,
            FileTypeFilter = [ImageFilter],
        });
        var paths = files
            .Select(file => file.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .ToList();
        if (paths.Count == 0) return;

        var cache = ViewModel.GetOrCreateCache(ws.Batch.Id);
        var cts = new CancellationTokenSource();
        _importCts = cts;
        BeginBusy("正在导入作业页…");
        try
        {
            var progress = new Progress<int>(ReportProgress);
            await Task.Run(() => ws.ImportImages(paths, cache, progress, cts.Token));
        }
        catch (OperationCanceledException)
        {
            ws.SetStatus("已取消导入作业页。");
        }
        catch (Exception ex)
        {
            ws.SetStatus(ErrorText.Describe(ex, "导入作业页"));
        }
        finally
        {
            cts.Dispose();
            _importCts = null;
            EndBusy();
        }
    }

    private async void OnImportPdf(object? sender, RoutedEventArgs e) => await ImportPdfAsync();

    private async Task ImportPdfAsync()
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 PDF 作业（单份）",
            AllowMultiple = false,
            FileTypeFilter = [PdfFilter],
        });
        if (files.Count == 0) return;
        var path = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        var cache = ViewModel.GetOrCreateCache(ws.Batch.Id);
        var cts = new CancellationTokenSource();
        _importCts = cts;
        BeginBusy("正在导入 PDF…");
        try
        {
            var progress = new Progress<int>(ReportProgress);
            await Task.Run(() => ws.ImportPdf(path, cache, PdfPreviewDpi, progress, cts.Token));
        }
        catch (OperationCanceledException)
        {
            ws.SetStatus("已取消导入 PDF。");
        }
        catch (Exception ex)
        {
            ws.SetStatus(ErrorText.Describe(ex, "导入 PDF"));
        }
        finally
        {
            cts.Dispose();
            _importCts = null;
            EndBusy();
        }
    }

    // ----------------------------- 扫描任务导入 -----------------------------

    public bool HasCurrentBatch => _viewModel.Workspace is not null;

    public Guid? CurrentBatchId => _viewModel.Workspace?.Batch.Id;

    internal static ScanImportOutcome? GuardExpectedBatch(Guid? expectedBatchId, Guid? currentBatchId)
    {
        if (expectedBatchId is Guid expected && currentBatchId != expected)
        {
            return ScanImportOutcome.Failed(
                "扫描开始时打开的批次已经切换，为避免把作业混进别的班，本次导入已取消。请回到目标批次后再补导或继续。");
        }

        return null;
    }

    public async Task<ScanImportOutcome> ImportAsync(
        IReadOnlyList<string> paths,
        bool createNewBatch,
        Guid? expectedBatchId,
        CancellationToken token)
    {
        if (GuardExpectedBatch(expectedBatchId, CurrentBatchId) is { } blocked)
            return blocked;

        if (paths.Count == 0)
            return ScanImportOutcome.Failed("没有可导入的扫描件。");

        if (createNewBatch || Workspace is null)
            ViewModel.BeginNewBatch();

        var workspace = Workspace;
        if (workspace is null)
            return ScanImportOutcome.Failed("无法创建作业批次。");

        var cache = ViewModel.GetOrCreateCache(workspace.Batch.Id);
        var before = workspace.Batch.Pages.Count;

        try
        {
            await Task.Run(() =>
            {
                // 连续图片合批导入，避免 eSCL / 扫描仪一次送来多页时逐张触发全量 RefreshCore。
                var imageBatch = new List<string>();

                void FlushImages()
                {
                    if (imageBatch.Count == 0) return;
                    if (!workspace.ImportImages(imageBatch, cache, null, token))
                        throw new HomeworkException(workspace.StatusText);
                    imageBatch.Clear();
                }

                foreach (var path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    var kind = ScanFileClassifier.KindOf(path);
                    if (kind == ScanFileKind.Pdf)
                    {
                        FlushImages();
                        if (!workspace.ImportPdf(path, cache, PdfPreviewDpi, null, token))
                            throw new HomeworkException(workspace.StatusText);
                    }
                    else if (kind == ScanFileKind.Image)
                    {
                        imageBatch.Add(path);
                    }
                }

                FlushImages();
            }, token);

            // 让排在 Background 优先级的 RefreshCore 与用户输入/重绘先完成，再放开下一批导入锁，
            // 既防止界面线程被连发收件挤占成未响应，也避免后台线程与 RefreshCore 并发读写 Batch.Pages。
            if (Application.Current is not null && !token.IsCancellationRequested)
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {
            return ScanImportOutcome.Failed("已取消导入扫描件。");
        }
        catch (Exception ex)
        {
            return ScanImportOutcome.Failed(ErrorText.Describe(ex, "导入扫描件"));
        }

        var added = workspace.Batch.Pages.Count - before;
        if (added == 0)
            return ScanImportOutcome.Failed(workspace.StatusText);

        return ScanImportOutcome.Ok(added, workspace.Batch.Name);
    }

    internal static string? BuildRosterReplaceConfirmMessage(
        int studentCount, int matchedPages, int gradedPages, int manualOverrides)
    {
        if (studentCount <= 0 && matchedPages <= 0 && gradedPages <= 0)
            return null;

        var details = new List<string>(3);
        if (studentCount > 0)
            details.Add($"当前名单 {studentCount} 名学生");
        if (matchedPages > 0)
            details.Add($"已匹配 {matchedPages} 页");
        if (gradedPages > 0)
        {
            var manualPart = manualOverrides > 0 ? $"（含老师人工改判 {manualOverrides} 处）" : string.Empty;
            details.Add($"已有批改结果 {gradedPages} 页{manualPart}");
        }

        var impactText = string.Join("、", details);
        return $"本批次目前包含：{impactText}。\n\n重导名单会清空全部学生匹配、填涂识别与批改结果，且会清空撤销历史，此操作不可撤销。仍要替换当前名单吗？";
    }

    private async Task<bool> ConfirmRosterReplaceAsync(BatchWorkspaceViewModel ws, string actionTitle)
    {
        var (matchedPages, gradedPages, manualOverrides) = ws.InspectRosterReplaceImpact();
        var message = BuildRosterReplaceConfirmMessage(
            ws.Batch.Students.Count, matchedPages, gradedPages, manualOverrides);
        if (message is null) return true;

        return await ConfirmDialog.ShowAsync(
            this, actionTitle, message,
            "仍要替换", "取消", danger: true);
    }

    private async void OnImportRoster(object? sender, RoutedEventArgs e) => await ImportRosterAsync();

    private async Task ImportRosterAsync()
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;

        var dialog = new RosterImportWindow();
        if (!await dialog.ShowDialog<bool>(this)) return;

        if (dialog.ImportedResult is null && dialog.PasteResult is null) return;
        if (!ReferenceEquals(Workspace, ws) || ws.Batch.State != HomeworkBatchState.Editing) return;

        if (!await ConfirmRosterReplaceAsync(ws, "替换当前名单？")) return;
        if (!ReferenceEquals(Workspace, ws) || ws.Batch.State != HomeworkBatchState.Editing) return;

        if (dialog.ImportedResult is { } imported)
            ws.ApplyRoster(imported);
        else if (dialog.PasteResult is { } pasted)
            ws.ApplyPaste(pasted);
    }

    private async void OnPullSharedRoster(object? sender, RoutedEventArgs e) => await PullSharedRosterAsync();

    /// <summary>
    /// 从共享库拉取班级名单。辑册只有读的能力：拉到的结果经既有 ApplyRoster
    /// 落进当前批次，不臆造性别等可选字段，也不改动共享库里的原件。
    /// </summary>
    private async Task PullSharedRosterAsync()
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;

        // 始终打开选择器：未登录 / 未开同步时由它自己的引导与登录入口接管，
        // 取消则原样返回，批次不会被改动。
        var pickerViewModel = new HomeworkRosterPickerViewModel(_rosterBridge);
        var picker = new SharedRosterPickerWindow(pickerViewModel, refreshOnOpen: true)
        {
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        if (!await picker.ShowDialog<bool>(this)) return;
        var result = picker.PulledResult;
        if (result is null) return;

        if (!ReferenceEquals(Workspace, ws) || ws.Batch.State != HomeworkBatchState.Editing) return;

        if (!await ConfirmRosterReplaceAsync(ws, "替换当前名单？")) return;
        if (!ReferenceEquals(Workspace, ws) || ws.Batch.State != HomeworkBatchState.Editing) return;

        ws.ApplyRoster(result);
    }

    // ----------------------------- 本机名单库 -----------------------------

    private async void OnPickLibraryRoster(object? sender, RoutedEventArgs e) => await PickLibraryRosterAsync();

    /// <summary>
    /// 从本机名单库选一个版本整份替换当前名单：走与导入名单同一条路（先确认会丢什么，再清空匹配）。
    /// 只读名单库；取消则批次原样不动。
    /// </summary>
    private async Task PickLibraryRosterAsync()
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy || _isWalkthrough) return;

        try
        {
            var snapshot = await RosterWindows.PickAsync(this, LibraryStore, "从名单库选择名单");
            if (snapshot is null) return;
            if (!ReferenceEquals(Workspace, ws) || ws.Batch.State != HomeworkBatchState.Editing) return;

            if (!await ConfirmRosterReplaceAsync(ws, "用名单库里的名单替换当前名单？")) return;
            if (!ReferenceEquals(Workspace, ws) || ws.Batch.State != HomeworkBatchState.Editing) return;

            ws.ApplyLibraryRoster(snapshot);
        }
        catch (Exception ex)
        {
            ws.SetStatus(ErrorText.Describe(ex, "从名单库选择名单"));
        }
    }

    private async void OnSaveRosterToLibrary(object? sender, RoutedEventArgs e) => await SaveRosterToLibraryAsync();

    /// <summary>
    /// 把当前名单存入本机名单库（新建或追加新版本），并把引用改到刚存下的那一版。
    /// 名单库里的旧版本与引用它的工程都不会变。
    /// </summary>
    private async Task SaveRosterToLibraryAsync()
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy || _isWalkthrough) return;

        if (ws.Batch.Students.Count == 0)
        {
            ws.SetStatus("当前没有名单，没有可存入名单库的内容。");
            return;
        }

        try
        {
            var entries = HomeworkRosterLibrary.ToEntries(ws.Batch.Classes, ws.Batch.Students);
            var snapshot = await RosterWindows.SaveAsync(
                this,
                entries,
                HomeworkRosterLibrary.AppLabel,
                ws.Batch.Name,
                HomeworkRosterLibrary.DefaultClassName(ws.Batch.Classes),
                LibraryStore);
            if (snapshot is null) return;
            if (!ReferenceEquals(Workspace, ws) || ws.Batch.State != HomeworkBatchState.Editing) return;

            ws.LinkLibraryRoster(snapshot);
        }
        catch (Exception ex)
        {
            ws.SetStatus(ErrorText.Describe(ex, "存入名单库"));
        }
    }

    private async void OnUpgradeRoster(object? sender, RoutedEventArgs e) => await UpgradeRosterAsync();

    /// <summary>
    /// 名单库里有比当前引用更新的版本时，打开升级确认页；老师确认后才改动当前批次。
    /// 延续的学生保留页匹配，没确认的疑似匹配按「移除 + 新增」处理。
    /// </summary>
    private async Task UpgradeRosterAsync()
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy || _isWalkthrough) return;

        if (ws.Batch.RosterLink is not { } link)
        {
            ws.SetStatus("当前名单不是从名单库来的，没有可升级的版本。");
            return;
        }

        try
        {
            var store = LibraryStore;
            if (store.IsMissing(link))
            {
                ws.RefreshRosterLinkState();
                ws.SetStatus("名单库里已经没有这份名单，当前名单保持不变。");
                return;
            }

            if (!store.HasNewerRevision(link))
            {
                ws.RefreshRosterLinkState();
                ws.SetStatus("名单库里没有比当前更新的版本。");
                return;
            }

            var latest = store.GetLatest(link.RosterId);
            if (!latest.Ok || latest.Snapshot is null)
            {
                ws.SetStatus(latest.Error ?? "读取名单库失败。");
                return;
            }

            // 「当前版本」用批次里的实际名单拼出来：差异是按索引套用的，顺序必须一致。
            var current = HomeworkRosterLibrary.ToCurrentSnapshot(link, ws.Batch.Classes, ws.Batch.Students);
            var decision = await RosterWindows.ConfirmUpgradeAsync(this, current, latest.Snapshot);
            if (decision is null)
            {
                ws.SetStatus("已取消升级，当前名单保持不变。");
                return;
            }

            if (!ReferenceEquals(Workspace, ws) || ws.Batch.State != HomeworkBatchState.Editing) return;
            ws.ApplyRosterUpgrade(decision.Target, decision.Plan);
        }
        catch (Exception ex)
        {
            ws.SetStatus(ErrorText.Describe(ex, "升级名单"));
        }
    }

    // ----------------------------- 提交 / 放弃 -----------------------------

    private async void OnOpenScanOrderPrint(object? sender, RoutedEventArgs e)
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;
        if (!ws.HasPages)
        {
            ws.SetStatus("还没有导入或扫描任何作业页，暂时无法打印留痕。");
            return;
        }

        var vm = new ScanOrderPrintViewModel(
            ws.Batch,
            ws.EffectiveMarkStyle ?? GradingMarkStyle.Default);
        var dialog = new ScanOrderPrintWindow(vm);
        await dialog.ShowDialog(this);
    }

    private async void OnCommit(object? sender, RoutedEventArgs e) => await CommitAsync();

    private async Task CommitAsync()
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;

        if (!ws.CanCommit)
        {
            ws.SetStatus(ws.CommitBlockedReason);
            return;
        }

        if (ws.IncompleteStudentsCount > 0)
        {
            var proceed = await ConfirmDialog.ShowAsync(
                this, "有学生未交齐",
                $"名单里有 {ws.IncompleteStudentsCount} 位学生没有交齐（共缺 {ws.MissingPageCount} 页），导出时只按现有页生成。仍要提交吗？",
                "仍要提交", "返回检查", danger: false);
            if (!proceed) return;
        }

        if (ws.PendingAiMatchSuggestionCount > 0)
        {
            var proceed = await ConfirmDialog.ShowAsync(
                this, "AI 匹配建议待确认",
                $"有 {ws.PendingAiMatchSuggestionCount} 页 AI 建议匹配未确认，仍要提交吗？未确认的页将按 AI 建议归档，建议先逐页确认。",
                "继续", "取消", danger: false);
            if (!proceed) return;
        }

        var optionsVm = new ExportOptionsViewModel
        {
            OutputDirectory = _lastOutputDirectory ?? DefaultOutputDirectory(),
        };
        optionsVm.ConfigureAnnotation(ws.AnnotationSummaryText, ws.HasAnyGrading);
        optionsVm.ConfigureReport(ws.SelectedGradingTemplate, ResolveTemplateReferencePaths(ws.SelectedGradingTemplate));
        optionsVm.UpdatePreview(ws.Batch, _probe);

        var dialog = new ExportOptionsWindow(optionsVm);
        var options = await dialog.ShowDialog<HomeworkExportOptions?>(this);
        if (options is null) return;

        _lastOutputDirectory = options.OutputDirectory;

        using var exportCts = new CancellationTokenSource();
        _importCts = exportCts;
        var committed = false;
        try
        {
            // 弹窗里已经预览过一次；这里按最终选项重建计划，导出器只认这份计划。
            options = options with
            {
                MarkStyle = ws.EffectiveMarkStyle ?? GradingMarkStyle.Default,
                ReportTemplate = ws.SelectedGradingTemplate,
                ReferencePaperPaths = ResolveTemplateReferencePaths(ws.SelectedGradingTemplate),
            };
            var plan = ws.BuildExportPlan(options, _probe);
            BeginBusy("正在导出…");
            var progress = new Progress<int>(ReportProgress);
            var result = await Task.Run(() =>
                HomeworkExporter.Execute(ws.Batch, options, plan, progress, exportCts.Token));

            ws.MarkCommitted();
            committed = true;
            var warning = result.Warnings.Count > 0
                ? " 提示：" + string.Join(" ", result.Warnings)
                : string.Empty;
            ws.SetStatus($"导出完成：写出 {result.FilesWritten} 个文件，涉及 {result.StudentsWritten} 位学生。{warning}");
        }
        catch (HomeworkException ex)
        {
            var message = ErrorText.Describe(ex, "导出");
            ws.SetStatus(message);
            await ConfirmDialog.ShowAsync(this, "导出失败", message, "知道了", "关闭", danger: false);
        }
        catch (OperationCanceledException)
        {
            ws.SetStatus("已取消导出。");
        }
        catch (Exception ex)
        {
            var message = ErrorText.Describe(ex, "导出");
            ws.SetStatus(message);
            await ConfirmDialog.ShowAsync(this, "导出失败", message, "知道了", "关闭", danger: false);
        }
        finally
        {
            _importCts = null;
            EndBusy();
        }

        // 提交并导出成功后主动提示打开批次报告（讲义报告 + 独立小分表）。
        if (committed && ws.CanOpenReport && !_isWalkthrough)
        {
            var openNow = await ConfirmDialog.ShowAsync(
                this,
                "批次已提交并完成导出",
                "是否立即打开本批次报告？（含讲义报告（试卷/作文）与独立小分表，可预览、打印或导出 PDF / Excel）",
                "打开批次报告…",
                "稍后查看",
                danger: false);
            if (openNow)
                await OpenBatchReportDialogAsync(ws.Batch, ws.SelectedGradingTemplate);
        }
    }

    private async void OnAbandon(object? sender, RoutedEventArgs e)
    {
        var ws = Workspace;
        if (ws is null || ViewModel.IsBusy) return;

        if (!await ConfirmDialog.ShowAsync(
                this, "放弃批次？",
                "已匹配与导入的页都会丢弃，原始文件不会被删除。",
                "放弃", "取消", danger: true))
            return;

        ws.Abandon();
    }

    private static string DefaultOutputDirectory()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var root = !string.IsNullOrWhiteSpace(documents) ? documents : desktop;
        return string.IsNullOrWhiteSpace(root)
            ? Path.Combine(Path.GetTempPath(), "TeachCraft", "Homework", "导出")
            : Path.Combine(root, "TeachCraft", "辑册导出");
    }

    // ----------------------------- 键盘 -----------------------------

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        // 文本框里的 Ctrl+Z / Delete 交给文本框自己处理。
        if (e.Source is TextBox) return;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Key == Key.Z)
            {
                e.Handled = true;
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) Workspace?.Redo();
                else Workspace?.Undo();
                return;
            }
            if (e.Key == Key.Y)
            {
                e.Handled = true;
                Workspace?.Redo();
                return;
            }
        }

        if (ViewModel.IsBusy) return;

        if (e.Key == Key.Delete)
        {
            e.Handled = true;
            Workspace?.DeleteSelectedPage();
        }
        else if (e.Key == Key.PageUp)
        {
            e.Handled = true;
            MoveSelection(-1);
        }
        else if (e.Key == Key.PageDown)
        {
            e.Handled = true;
            MoveSelection(1);
        }
    }

    private void MoveSelection(int delta)
    {
        var ws = Workspace;
        if (ws is null) return;
        var pages = ws.VisiblePages;
        if (pages.Count == 0) return;

        var current = ws.SelectedPage;
        var index = current is null ? -1 : pages.IndexOf(current);
        var next = Math.Clamp(index + delta, 0, pages.Count - 1);
        ws.SelectPage(pages[next]);
    }

    // ----------------------------- 关窗守卫 -----------------------------

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        // 先落盘再走关窗确认：防抖没到点的改动在关窗前必须写进本机归档。
        ViewModel.FlushAutosave();
        if (_closeConfirmed) return;
        if (!ViewModel.ShouldConfirmClose()) return;

        e.Cancel = true;
        if (_closingHandled) return;
        _closingHandled = true;

        Dispatcher.UIThread.Post(async () =>
        {
            var confirmed = await ConfirmDialog.ShowAsync(
                this, "关闭辑册？",
                "关闭前会自动保存本机归档，下次打开可从首页继续处理；原始文件不会被删除。",
                "保存并关闭", "继续编辑", danger: true);
            if (confirmed)
            {
                _closeConfirmed = true;
                Close();
            }
            else
            {
                _closingHandled = false;
            }
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        StopZoomSpring();
        _hasPendingZoomAnchor = false;
        ClearSummaryDragPreviewBitmap();
        PreviewScroll.LayoutUpdated -= OnPreviewScrollLayoutUpdated;
        _masterAgentWindow?.Close();
        _masterAgentWindow = null;
        _scanWindow?.Close();
        _scanWindow = null;

        // 缩略图临时夹只在窗口关闭时回收：预览与缩略图在整个会话里都可能被引用。
        ViewModel.DisposeCaches();
        base.OnClosed(e);
    }

    // ----------------------------- WorkBuddy / MCP Live UI 通道 -----------------------------

    public HomeworkLiveResponse DescribeLiveState()
    {
        var settings = _gradingSettingsStore.Load().Normalized();
        var hasCreds = !string.IsNullOrWhiteSpace(settings.BaseUrl)
            && !string.IsNullOrWhiteSpace(settings.Model)
            && !string.IsNullOrWhiteSpace(settings.ApiKey);
        var hasAiMatchConfigured = settings.AiMatchingEnabled && (_gradingEngine is IRosterMatchReader || hasCreds);
        var hasAiGradeConfigured = settings.Enabled && (_gradingEngine is not null || hasCreds);
        var ws = Workspace;

        var data = new JsonObject
        {
            ["isHomeworkOpen"] = true,
            ["isWorkspaceOpen"] = ViewModel.IsWorkspaceOpen,
            ["isBusy"] = ViewModel.IsBusy,
            ["openBatchId"] = ws?.Batch.Id.ToString(),
            ["openBatchName"] = ws?.Batch.Name,
            ["selectedPageId"] = ws?.SelectedPage?.Id.ToString(),
            ["selectedPageIndex"] = ws?.SelectedPage is { } sel ? sel.Page.Index + 1 : null,
            ["pageCount"] = ws?.Batch.Pages.Count ?? 0,
            ["unmatchedCount"] = ws?.Batch.UnmatchedCount ?? 0,
            ["pendingSuggestionCount"] = ws?.PendingAiMatchSuggestionCount ?? 0,
            ["matchRegionSet"] = ws?.Batch.MatchRegion is { IsUsable: true },
            ["hasAiMatchConfigured"] = hasAiMatchConfigured,
            ["hasAiGradeConfigured"] = hasAiGradeConfigured,
            ["configuredMaxParallelism"] = settings.MaxParallelism,
            ["configuredModel"] = string.IsNullOrWhiteSpace(settings.Model) ? null : settings.Model,
        };
        return new HomeworkLiveResponse(true, "ok", "已连接运行中的辑册窗口。", data);
    }

    public async Task<HomeworkLiveResponse> HandleLiveCommandAsync(HomeworkLiveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.BringToFront && !string.Equals(request.Action, HomeworkLiveActions.Ping, StringComparison.Ordinal))
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
        }

        if (string.Equals(request.Action, HomeworkLiveActions.Ping, StringComparison.Ordinal))
            return DescribeLiveState();

        var ws = ViewModel.OpenBatchByIdOrName(request.BatchId, request.BatchName);
        if (ws is null)
            return new HomeworkLiveResponse(false, "batch_not_found", "在辑册中找不到指定的作业批次。");

        if (request.PageId is { } pageId)
            ws.FocusPageAndQuestion(pageId, request.QuestionId);

        switch (request.Action)
        {
            case HomeworkLiveActions.OpenBatch:
            {
                return DescribeLiveState();
            }

            case HomeworkLiveActions.FocusPage:
            {
                var sig = TryDeserializeSignal(request.Payload?["signal"] as JsonObject);
                if (sig is not null)
                    ws.ApplyExternalProgressSignal(sig with { BatchId = ws.Batch.Id });
                return DescribeLiveState();
            }

            case HomeworkLiveActions.ReportLiveProgress:
            {
                var sig = TryDeserializeSignal(request.Payload?["signal"] as JsonObject);
                if (sig is not null)
                    ws.ApplyExternalProgressSignal(sig with { BatchId = ws.Batch.Id });
                return DescribeLiveState();
            }

            case HomeworkLiveActions.TriggerBuiltinMatching:
            {
                var (executed, code, msg) = await RunAiMatchingCoreAsync(
                    skipConfirmDialog: true,
                    autoPairOverride: request.AutoPairContinuation).ConfigureAwait(true);

                var resp = DescribeLiveState();
                var data = resp.Data?.DeepClone() as JsonObject ?? new JsonObject();
                data["executedInApp"] = executed;
                data["matchedCount"] = ws.Batch.Pages.Count(p => p.StudentId is not null && p.MatchSuggestion is not { NeedsConfirmation: true });
                data["suggestedCount"] = ws.PendingAiMatchSuggestionCount;
                data["unmatchedCount"] = ws.Batch.UnmatchedCount;
                return new HomeworkLiveResponse(executed || code == "already_matched", code, msg, data);
            }

            case HomeworkLiveActions.TriggerBuiltinGrading:
            {
                var (executed, code, msg) = await RunGradingCoreAsync(
                    skipConfirmDialog: true,
                    templateIdOverride: request.TemplateId).ConfigureAwait(true);

                var resp = DescribeLiveState();
                var data = resp.Data?.DeepClone() as JsonObject ?? new JsonObject();
                data["executedInApp"] = executed;
                return new HomeworkLiveResponse(executed, code, msg, data);
            }

            case HomeworkLiveActions.ApplyLiveMatches:
            {
                if (ws.Batch.State != HomeworkBatchState.Editing)
                    return new HomeworkLiveResponse(false, "batch_read_only", "当前批次已结束编辑，不能写入匹配结果。");

                var payload = request.Payload ?? new JsonObject();
                var before = ws.Batch.Capture();
                HomeworkExternalMatchApplyResult? applyResult = null;
                var mutated = ws.ApplyExternalMutation("WorkBuddy AI 匹配", batch =>
                {
                    applyResult = HomeworkExternalSyncApplicator.ApplyAiMatches(
                        batch, payload, request.AutoPairContinuation);
                });
                if (!mutated || applyResult is null)
                    return new HomeworkLiveResponse(false, "apply_failed", "未能写入当前批次回放队列。");

                var recordedInUndo = (applyResult.AppliedCount > 0 || applyResult.AutoPairedCount > 0)
                    && !before.Equals(ws.Batch.Capture());

                if (applyResult.HighlightPageId is { } focusId)
                    ws.FocusPageAndQuestion(focusId);

                var customSummary = payload["summaryText"]?.GetValue<string>();
                var pairSuffix = applyResult.AutoPairedCount > 0 ? $" · 顺延 {applyResult.AutoPairedCount} 页" : string.Empty;
                var summaryText = !string.IsNullOrWhiteSpace(customSummary)
                    ? customSummary.Trim()
                    : $"WorkBuddy 实时可视化匹配：已匹配 {applyResult.MatchedCount} 页 · 待确认 {applyResult.SuggestedCount} 页{pairSuffix} · 未匹配/说明 {applyResult.UnmatchedNoteCount} 页。";

                var keepRunning = payload["keepRunning"]?.GetValue<bool>() ?? false;
                var signal = TryDeserializeSignal(payload["signal"] as JsonObject)
                    ?? new ExternalBatchSyncSignal(
                        BatchId: ws.Batch.Id,
                        Source: "workbuddy-mcp",
                        Action: keepRunning ? "match-progress" : "match",
                        UpdatedAtUtc: DateTimeOffset.UtcNow,
                        SummaryText: summaryText,
                        CompletedCount: applyResult.AppliedCount,
                        TotalCount: ws.Batch.Pages.Count,
                        MatchedCount: ws.Batch.Pages.Count(p => p.StudentId is not null && p.MatchSuggestion is not { NeedsConfirmation: true }),
                        SuggestedCount: ws.PendingAiMatchSuggestionCount,
                        UnmatchedCount: ws.Batch.UnmatchedCount,
                        HighlightPageId: applyResult.HighlightPageId,
                        Phase: keepRunning ? "matching" : "done",
                        CurrentStepTitle: keepRunning ? "WorkBuddy 正在软件内逐页实时匹配" : "WorkBuddy AI 匹配已实时入栈同步",
                        CurrentFocusLabel: ws.Batch.Name,
                        ToolName: "homework_apply_ai_matches",
                        IsRunning: keepRunning,
                        RecentEntries: applyResult.LogEntries);

                signal = signal with { BatchId = ws.Batch.Id };
                ws.ApplyExternalProgressSignal(signal);
                ws.SetStatus(summaryText);
                // 落盘结果要如实回给 MCP：磁盘上被别的进程写过时这里会失败（审计 P1-1），
                // 合并本身已经进撤销栈、不会丢，但「saved」不能照旧写 true。
                var saved = ViewModel.SaveBatchSnapshotImmediate(ws.Batch, signal);
                WriteSignalBestEffort(signal);

                var data = new JsonObject
                {
                    ["saved"] = saved,
                    ["appliedInLiveWindow"] = true,
                    ["recordedInUndoStack"] = recordedInUndo,
                    ["batchId"] = ws.Batch.Id.ToString(),
                    ["batchName"] = ws.Batch.Name,
                    ["appliedCount"] = applyResult.AppliedCount,
                    ["matchedCount"] = applyResult.MatchedCount,
                    ["suggestedCount"] = applyResult.SuggestedCount,
                    ["autoPairedCount"] = applyResult.AutoPairedCount,
                    ["unmatchedNoteCount"] = applyResult.UnmatchedNoteCount,
                    ["remainingUnmatchedPages"] = ws.Batch.UnmatchedCount,
                    ["pendingAiSuggestionCount"] = ws.PendingAiMatchSuggestionCount,
                    ["summaryText"] = summaryText,
                };
                return new HomeworkLiveResponse(true, "applied_live", summaryText, data);
            }

            case HomeworkLiveActions.ApplyLiveGradings:
            {
                if (ws.Batch.State != HomeworkBatchState.Editing)
                    return new HomeworkLiveResponse(false, "batch_read_only", "当前批次已结束编辑，不能写入批改结果。");

                var payload = request.Payload ?? new JsonObject();
                var tidText = payload["templateId"]?.GetValue<string>();
                Guid? tid = request.TemplateId ?? (Guid.TryParse(tidText, out var parsedTid) ? parsedTid : null);
                var template = (tid.HasValue ? _gradingTemplateStore.Load(tid.Value) : null)
                    ?? ws.SelectedGradingTemplate
                    ?? _gradingTemplateStore.List().FirstOrDefault();

                var before = ws.Batch.Capture();
                HomeworkExternalGradingApplyResult? applyResult = null;
                var mutated = ws.ApplyExternalMutation("WorkBuddy AI 批改", batch =>
                {
                    applyResult = HomeworkExternalSyncApplicator.ApplyAiGradings(batch, payload, template);
                });
                if (!mutated || applyResult is null)
                    return new HomeworkLiveResponse(false, "apply_failed", "未能写入批改结果。");

                var recordedInUndo = applyResult.GradedPagesCount > 0
                    && !before.Equals(ws.Batch.Capture());

                if (applyResult.FirstPageId is { } focusId)
                    ws.FocusPageAndQuestion(focusId);

                var customSummary = payload["summaryText"]?.GetValue<string>();
                var summaryText = !string.IsNullOrWhiteSpace(customSummary)
                    ? customSummary.Trim()
                    : $"WorkBuddy 实时可视化批改：已写入 {applyResult.GradedPagesCount} 页（{applyResult.GradedQuestionCount} 题），待人工复核 {applyResult.ManualReviewQuestionsCount} 题。";

                var keepRunning = payload["keepRunning"]?.GetValue<bool>() ?? false;
                var signal = TryDeserializeSignal(payload["signal"] as JsonObject)
                    ?? new ExternalBatchSyncSignal(
                        BatchId: ws.Batch.Id,
                        Source: "workbuddy-mcp",
                        Action: keepRunning ? "grade-progress" : "grade",
                        UpdatedAtUtc: DateTimeOffset.UtcNow,
                        SummaryText: summaryText,
                        CompletedCount: applyResult.GradedPagesCount,
                        TotalCount: ws.Batch.Pages.Count,
                        GradedCount: applyResult.GradedPagesCount,
                        HighlightPageId: applyResult.FirstPageId,
                        Phase: keepRunning ? "grading" : "done",
                        CurrentStepTitle: keepRunning ? "WorkBuddy 正在软件内逐页实时批改" : "WorkBuddy AI 批改已实时入栈同步",
                        CurrentFocusLabel: ws.Batch.Name,
                        ToolName: "homework_apply_ai_gradings",
                        IsRunning: keepRunning,
                        RecentEntries: applyResult.LogEntries);

                signal = signal with { BatchId = ws.Batch.Id };
                ws.ApplyExternalProgressSignal(signal);
                ws.SetStatus(summaryText);
                var saved = ViewModel.SaveBatchSnapshotImmediate(ws.Batch, signal);
                WriteSignalBestEffort(signal);

                var data = new JsonObject
                {
                    ["saved"] = saved,
                    ["appliedInLiveWindow"] = true,
                    ["recordedInUndoStack"] = recordedInUndo,
                    ["batchId"] = ws.Batch.Id.ToString(),
                    ["batchName"] = ws.Batch.Name,
                    ["gradedPagesCount"] = applyResult.GradedPagesCount,
                    ["gradedQuestionCount"] = applyResult.GradedQuestionCount,
                    ["manualReviewQuestionsCount"] = applyResult.ManualReviewQuestionsCount,
                    ["summaryText"] = summaryText,
                };
                return new HomeworkLiveResponse(true, "applied_live", summaryText, data);
            }

            default:
                return new HomeworkLiveResponse(false, "unknown_action", $"不支持的 Live 控制指令：{request.Action}");
        }
    }

    private void WriteSignalBestEffort(ExternalBatchSyncSignal signal)
    {
        if (_batchStore is FileHomeworkBatchStore fileStore)
            new ExternalBatchSyncSignalStore(fileStore.RootDirectory).TryWrite(signal);
    }

    private static ExternalBatchSyncSignal? TryDeserializeSignal(JsonObject? obj)
    {
        if (obj is null) return null;
        try { return obj.Deserialize<ExternalBatchSyncSignal>(); }
        catch (JsonException) { return null; }
    }
}
