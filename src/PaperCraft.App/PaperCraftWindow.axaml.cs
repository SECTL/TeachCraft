using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Homework.Core.Grading;
using Homework.Core.Persistence;
using PaperCraft.App.Agent;
using PaperCraft.Core;
using TeachCraft.Shared;

namespace PaperCraft.App;

public sealed class PngBytesToBitmapConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not byte[] bytes || bytes.Length == 0) return null;
        using var ms = new MemoryStream(bytes);
        return new Bitmap(ms);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>「成卷 · PaperCraft」独立窗口，由知微主窗口同进程单实例复用。</summary>
public sealed partial class PaperCraftWindow : Window
{
    private static readonly FilePickerFileType PaperFilter = new("试卷文件（Word / PDF）")
    {
        Patterns = ["*.docx", "*.pdf"],
    };

    private static readonly Cursor PanCursor = new(StandardCursorType.SizeAll);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    private readonly Action<Guid>? _openHomeworkRequested;
    private readonly Action? _openWorkBuddyRequested;
    private readonly IHomeworkGradingSettingsStore? _gradingSettingsStore;
    private readonly bool _isWalkthrough;
    private readonly PaperCraftAgentToolExecutor _toolExecutor;
    private PaperCraftAgentWindow? _agentWindow;
    private bool _isPanning;
    private bool _panMoved;
    private Point _panStart;
    private Vector _panStartOffset;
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

    public PaperCraftWindow()
        : this(new PaperCraftViewModel())
    {
    }

    public PaperCraftWindow(
        PaperCraftViewModel viewModel,
        Action<Guid>? openHomeworkRequested = null,
        Action? openWorkBuddyRequested = null,
        IHomeworkGradingSettingsStore? gradingSettingsStore = null,
        bool isWalkthrough = false)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _openHomeworkRequested = openHomeworkRequested;
        _openWorkBuddyRequested = openWorkBuddyRequested;
        _gradingSettingsStore = gradingSettingsStore;
        _isWalkthrough = isWalkthrough;
        _toolExecutor = new PaperCraftAgentToolExecutor(
            ViewModel,
            action => Dispatcher.UIThread.CheckAccess()
                ? RunSyncAsync(action)
                : Dispatcher.UIThread.InvokeAsync(action).GetTask());
        InitializeComponent();
        WindowMotion.Attach(this);
        DataContext = ViewModel;

        KeyDown += OnWindowKeyDown;
        PreviewScroll.LayoutUpdated += OnPreviewScrollLayoutUpdated;
        PreviewScroll.AddHandler(PointerWheelChangedEvent, OnPreviewPointerWheel, RoutingStrategies.Tunnel);
        PreviewScroll.AddHandler(PointerPressedEvent, OnPreviewPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        PreviewScroll.AddHandler(PointerMovedEvent, OnPreviewPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        PreviewScroll.AddHandler(PointerReleasedEvent, OnPreviewPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        PreviewScroll.AddHandler(PointerCaptureLostEvent, OnPreviewPointerCaptureLost, RoutingStrategies.Bubble);

        ViewModel.DownloadedPaperArrived += OnDownloadedPaperArrived;
        Opened += (_, _) => WindowFit.Clamp(this);
        Closed += (_, _) =>
        {
            if (_agentWindow is { IsVisible: true } aw)
                aw.Close();
            _agentWindow = null;
            StopZoomSpring();
            _hasPendingZoomAnchor = false;
            KeyDown -= OnWindowKeyDown;
            ViewModel.DownloadedPaperArrived -= OnDownloadedPaperArrived;
            ViewModel.Dispose();
        };
    }

    private static Task RunSyncAsync(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    public PaperCraftViewModel ViewModel { get; }

    /// <summary>知微 Agent 只读摘要：只返回题目数与预览页数，不含试卷文字。</summary>
    public IReadOnlyDictionary<string, object?> ReadAgentCounts() => new Dictionary<string, object?>
    {
        ["questionCount"] = ViewModel.Questions.Count,
        ["previewPageCount"] = ViewModel.PreviewPageCount,
    };

    private void OnDownloadedPaperArrived(string path)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                ViewModel.ImportPaperFile(path);
                Activate();
            }
            catch (Exception ex)
            {
                ViewModel.StatusText = ErrorText.Describe(ex, "自动导入刚下载的试卷");
            }
        });
    }

    private void OnOpenZxxkZujuan(object? sender, RoutedEventArgs e) => ViewModel.OpenZxxkInBrowser(zujuan: true);
    private void OnOpenZxxkHome(object? sender, RoutedEventArgs e) => ViewModel.OpenZxxkInBrowser(zujuan: false);
    private void OnLoadDemo(object? sender, RoutedEventArgs e) => ViewModel.LoadDemoPaper();
    private void OnAddQuestion(object? sender, RoutedEventArgs e) => ViewModel.AddBlankQuestion();
    private void OnRefreshPreview(object? sender, RoutedEventArgs e) => ViewModel.RefreshPreview();

    private void OnRemoveQuestion(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is PaperQuestionRow row)
            ViewModel.RemoveQuestion(row);
    }

    private void OnPreviewStudent(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.PreviewKind != PaperPreviewKind.StudentPaper)
        {
            ViewModel.PreviewKind = PaperPreviewKind.StudentPaper;
            SoftFadePreviewIfInteractive();
        }
    }

    private void OnPreviewTeacher(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.PreviewKind != PaperPreviewKind.TeacherAnswers)
        {
            ViewModel.PreviewKind = PaperPreviewKind.TeacherAnswers;
            SoftFadePreviewIfInteractive();
        }
    }

    private void OnPreviewAnswerCard(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.PreviewKind != PaperPreviewKind.AnswerCard)
        {
            ViewModel.PreviewKind = PaperPreviewKind.AnswerCard;
            SoftFadePreviewIfInteractive();
        }
    }

    private void OnAnswerCardByOrder(object? sender, RoutedEventArgs e) => ViewModel.AnswerCardStyle = PaperCraft.Core.ExamAnswerCardStyle.ByPaperOrder;
    private void OnAnswerCardByType(object? sender, RoutedEventArgs e) => ViewModel.AnswerCardStyle = PaperCraft.Core.ExamAnswerCardStyle.ByQuestionType;
    private void OnAnswerCardZhixue(object? sender, RoutedEventArgs e) => ViewModel.AnswerCardStyle = PaperCraft.Core.ExamAnswerCardStyle.Zhixuewang;

    private void OnPrevPage(object? sender, RoutedEventArgs e)
    {
        var before = ViewModel.CurrentPreviewPageNumber;
        ViewModel.PrevPreviewPage();
        if (ViewModel.CurrentPreviewPageNumber != before)
            SoftFadePreviewIfInteractive();
    }

    private void OnNextPage(object? sender, RoutedEventArgs e)
    {
        var before = ViewModel.CurrentPreviewPageNumber;
        ViewModel.NextPreviewPage();
        if (ViewModel.CurrentPreviewPageNumber != before)
            SoftFadePreviewIfInteractive();
    }

    private void OnZoomIn(object? sender, RoutedEventArgs e)
    {
        var basePercent = _zoomSpringRunning ? _zoomSpringTarget : ViewModel.ZoomPercent;
        ZoomKeepingCenter(PreviewZoomMath.Step(basePercent, 1, 5d));
    }

    private void OnZoomOut(object? sender, RoutedEventArgs e)
    {
        var basePercent = _zoomSpringRunning ? _zoomSpringTarget : ViewModel.ZoomPercent;
        ZoomKeepingCenter(PreviewZoomMath.Step(basePercent, -1, 5d));
    }

    private void OnZoomFit(object? sender, RoutedEventArgs e)
    {
        var target = PreviewZoomMath.Fit(
            ViewModel.PreviewPixelWidth, ViewModel.PreviewPixelHeight,
            ViewModel.PreviewViewportWidth, ViewModel.PreviewViewportHeight, 5d);
        ZoomKeepingCenter(target);
    }

    private void SoftFadePreviewIfInteractive()
    {
        if (!_isWalkthrough && IsLoaded && ViewModel.HasPreview)
            PaperEntrance.RunSoftFade(PreviewImage, fromOpacity: 0.88, responseSeconds: 0.13);
    }

    private void ZoomKeepingCenter(double targetPercent)
    {
        targetPercent = PreviewZoomMath.Clamp(targetPercent, 5d);
        if (MotionPreference.ReduceMotion
            || PreviewScroll is not { } scroll
            || scroll.Extent.Width <= 0 || scroll.Extent.Height <= 0
            || scroll.Viewport.Width <= 0 || scroll.Viewport.Height <= 0)
        {
            ZoomKeepingCenter(() => ViewModel.SetZoomPercent(targetPercent));
            return;
        }

        var extent = scroll.Extent;
        var viewport = scroll.Viewport;
        var relativeX = (scroll.Offset.X + viewport.Width / 2) / extent.Width;
        var relativeY = (scroll.Offset.Y + viewport.Height / 2) / extent.Height;
        StartZoomSpring(targetPercent,
            new Point(viewport.Width / 2, viewport.Height / 2),
            relativeX, relativeY, viewport);
    }

    private void OnPreviewSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ViewModel.PreviewViewportWidth = Math.Max(120, e.NewSize.Width - 28);
        ViewModel.PreviewViewportHeight = Math.Max(120, e.NewSize.Height - 28);
    }

    private void ZoomKeepingCenter(Action zoom)
    {
        StopZoomSpring();
        if (PreviewScroll is not { } scroll)
        {
            zoom();
            return;
        }

        var extent = scroll.Extent;
        var viewport = scroll.Viewport;
        var relativeX = extent.Width > 0 ? (scroll.Offset.X + viewport.Width / 2) / extent.Width : 0.5;
        var relativeY = extent.Height > 0 ? (scroll.Offset.Y + viewport.Height / 2) / extent.Height : 0.5;

        var beforeW = ViewModel.PreviewDisplayWidth;
        var beforeH = ViewModel.PreviewDisplayHeight;
        zoom();
        ArmZoomAnchor(scroll, new Point(viewport.Width / 2, viewport.Height / 2),
            relativeX, relativeY, viewport, beforeW, beforeH);
    }

    private void OnPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ViewModel.HasPreview || !e.GetCurrentPoint(PreviewScroll).Properties.IsLeftButtonPressed)
            return;

        StopZoomSpring();
        _isPanning = true;
        _panMoved = false;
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
        PreviewScroll.Offset = new Vector(_panStartOffset.X - delta.X, _panStartOffset.Y - delta.Y);
        e.Handled = true;
    }

    private void OnPreviewPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPanning) return;
        EndPreviewPan();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnPreviewPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndPreviewPan();

    private void EndPreviewPan()
    {
        if (!_isPanning) return;
        _isPanning = false;
        _panMoved = false;
        PreviewScroll.Cursor = ArrowCursor;
    }

    private void OnPreviewPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!ViewModel.HasPreview || e.Delta.Y == 0) return;

        var scroll = PreviewScroll;
        var extent = scroll.Extent;
        var viewport = scroll.Viewport;
        if (extent.Width <= 0 || extent.Height <= 0) return;

        var cursor = e.GetPosition(scroll);
        var relativeX = (scroll.Offset.X + cursor.X) / extent.Width;
        var relativeY = (scroll.Offset.Y + cursor.Y) / extent.Height;

        const double stepFactor = 1.15;
        var basePercent = _zoomSpringRunning ? _zoomSpringTarget : ViewModel.ZoomPercent;
        var steps = Math.Clamp(e.Delta.Y, -3.0, 3.0);
        var target = PreviewZoomMath.Clamp(basePercent * Math.Pow(stepFactor, steps), 5d);

        if (MotionPreference.ReduceMotion)
        {
            var beforeW = ViewModel.PreviewDisplayWidth;
            var beforeH = ViewModel.PreviewDisplayHeight;
            ViewModel.SetZoomPercent(target);
            ArmZoomAnchor(scroll, cursor, relativeX, relativeY, viewport, beforeW, beforeH);
        }
        else
        {
            StartZoomSpring(target, cursor, relativeX, relativeY, viewport);
        }

        e.Handled = true;
    }

    private void StartZoomSpring(
        double target, Point cursor, double relativeX, double relativeY, Size viewport)
    {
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
        if (!_zoomSpringRunning || _zoomSpringClock is null || PreviewScroll is not { } scroll)
        {
            StopZoomSpring();
            return;
        }

        var dt = Math.Clamp(_zoomSpringClock.Elapsed.TotalSeconds, 1.0 / 120, 1.0 / 30);
        _zoomSpringClock.Restart();

        const double response = 0.12;
        var omega = 2 / response;
        var x = omega * dt;
        var exp = 1 / (1 + x + 0.48 * x * x + 0.235 * x * x * x);
        var change = ViewModel.ZoomPercent - _zoomSpringTarget;
        var temp = (_zoomSpringVelocity + omega * change) * dt;
        _zoomSpringVelocity = (_zoomSpringVelocity - omega * temp) * exp;
        var next = PreviewZoomMath.Clamp(_zoomSpringTarget + (change + temp) * exp, 5d);

        var settled = Math.Abs(next - _zoomSpringTarget) < 0.08
                      && Math.Abs(_zoomSpringVelocity) < 0.1;
        if (settled)
            next = _zoomSpringTarget;

        var beforeW = ViewModel.PreviewDisplayWidth;
        var beforeH = ViewModel.PreviewDisplayHeight;
        ViewModel.SetZoomPercent(next);
        ArmZoomAnchor(scroll, _zoomAnchorCursor, _zoomAnchorRelativeX, _zoomAnchorRelativeY, _zoomAnchorViewport, beforeW, beforeH);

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
    }

    private void ArmZoomAnchor(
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

        if (Math.Abs(ViewModel.PreviewDisplayWidth - beforeW) > 0.1
            || Math.Abs(ViewModel.PreviewDisplayHeight - beforeH) > 0.1)
        {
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

    private async void OnImportFile(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入学科网下载的 Word / PDF 试卷",
                AllowMultiple = false,
                FileTypeFilter = [PaperFilter],
            });
            var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(path)) return;
            ViewModel.ImportPaperFile(path);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = ErrorText.Describe(ex, "导入试卷");
        }
    }

    private async void OnExportAll(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择排版成品输出文件夹",
                AllowMultiple = false,
            });
            var dir = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(dir)) return;
            ViewModel.ExportAll(dir);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = ErrorText.Describe(ex, "导出试卷成品");
        }
    }

    private void OnSyncToHomework(object? sender, RoutedEventArgs e)
    {
        try
        {
            ViewModel.SyncToHomework();
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = ErrorText.Describe(ex, "同步到辑册");
        }
    }

    private void OnSyncAndLaunchHomework(object? sender, RoutedEventArgs e)
    {
        try
        {
            var tpl = ViewModel.SyncToHomework();
            _openHomeworkRequested?.Invoke(tpl.Id);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = ErrorText.Describe(ex, "同步并打开辑册");
        }
    }

    private void OnUndoPaper(object? sender, RoutedEventArgs e) => ViewModel.TryUndo(out _);

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control && e.Source is not TextBox)
        {
            if (ViewModel.TryUndo(out _))
                e.Handled = true;
        }
    }

    private void OnOpenPaperCraftAgent(object? sender, RoutedEventArgs e) => OpenAgentWindow();

    /// <summary>打开或激活成卷 AI Agent 对话台（非模态，便于边说边看右侧实时排版预览）。</summary>
    public PaperCraftAgentWindow OpenAgentWindow()
    {
        if (_agentWindow is { IsVisible: true } existing)
        {
            existing.ViewModel.RefreshSettingsStatus();
            existing.Activate();
            return existing;
        }

        var agentVm = new PaperCraftAgentViewModel(
            ViewModel,
            settingsStore: _gradingSettingsStore,
            isWalkthrough: _isWalkthrough);
        _agentWindow = new PaperCraftAgentWindow(agentVm, _openWorkBuddyRequested);
        _agentWindow.Closed += (_, _) => _agentWindow = null;
        _agentWindow.Show(this);
        return _agentWindow;
    }

    /// <summary>
    /// 供 WorkBuddy / TeachCraft.Mcp 通过本机 NamedPipe Live IPC 实时操控当前成卷窗口：
    /// 所有写操作走同一套 <see cref="PaperCraftAgentToolExecutor"/> 并进入可撤销栈；
    /// 预览看图纯内存编码 PNG 返回，绝不写临时文件。
    /// </summary>
    public async Task<HomeworkLiveResponse> HandleLiveCommandAsync(HomeworkLiveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.BringToFront)
            Activate();

        if (string.Equals(request.Action, HomeworkLiveActions.PaperCraftGetState, StringComparison.Ordinal))
        {
            var overview = _toolExecutor.BuildOverviewJson();
            var includeQuestions = request.Payload?["includeQuestions"]?.GetValue<bool>() ?? false;
            if (includeQuestions)
            {
                var includeFull = request.Payload?["includeFullStem"]?.GetValue<bool>() ?? false;
                var listArgs = new JsonObject { ["includeFullStem"] = includeFull };
                if (request.Payload?["sectionFilter"] is JsonValue sv && sv.TryGetValue<string>(out var sf))
                    listArgs["sectionFilter"] = sf;
                if (request.Payload?["kindFilter"] is JsonValue kv && kv.TryGetValue<string>(out var kf))
                    listArgs["kindFilter"] = kf;
                if (request.Payload?["missingAnswerOnly"] is JsonValue mv && mv.TryGetValue<bool>(out var mo))
                    listArgs["missingAnswerOnly"] = mo;
                if (request.Payload?["questionIds"] is JsonArray qArr)
                    listArgs["questionIds"] = qArr.DeepClone();
                var listRes = await _toolExecutor.ExecuteAsync("list_questions", listArgs, CancellationToken.None).ConfigureAwait(true);
                if (JsonNode.Parse(listRes.JsonPayload) is JsonObject lo && lo["questions"] is JsonArray qs)
                    overview["questions"] = qs.DeepClone();
            }
            return new HomeworkLiveResponse(true, "ok", $"{ViewModel.MainTitle}（{ViewModel.Questions.Count} 题）", overview);
        }

        if (string.Equals(request.Action, HomeworkLiveActions.PaperCraftExecuteTool, StringComparison.Ordinal))
        {
            var toolName = request.Payload?["toolName"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(toolName))
                return new HomeworkLiveResponse(false, "invalid_args", "缺少 toolName 参数。");

            var args = request.Payload?["arguments"] as JsonObject ?? new JsonObject();
            var verb = PaperCraftAgentToolExecutor.DescribeToolVerb(toolName);
            ViewModel.SetAgentActivity(true, $"WorkBuddy · {verb}");
            try
            {
                var res = await _toolExecutor.ExecuteAsync(toolName, args, CancellationToken.None).ConfigureAwait(true);
                var data = JsonNode.Parse(res.JsonPayload) as JsonObject ?? new JsonObject { ["raw"] = res.JsonPayload };
                return new HomeworkLiveResponse(res.Success, res.Success ? "ok" : "tool_error", res.BadgeDetail, data);
            }
            finally
            {
                ViewModel.SetAgentActivity(false);
            }
        }

        if (string.Equals(request.Action, HomeworkLiveActions.PaperCraftInspectPreview, StringComparison.Ordinal))
        {
            PaperPreviewKind? kind = null;
            var kindStr = request.Payload?["previewKind"]?.GetValue<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(kindStr) && Enum.TryParse<PaperPreviewKind>(kindStr, ignoreCase: true, out var pk))
                kind = pk;

            ExamAnswerCardStyle? cardStyle = null;
            var styleStr = request.Payload?["answerCardStyle"]?.GetValue<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(styleStr) && Enum.TryParse<ExamAnswerCardStyle>(styleStr, ignoreCase: true, out var cs))
                cardStyle = cs;

            int? pageNo = request.Payload?["pageNumber"]?.GetValue<int>();
            var maxEdge = request.Payload?["maxEdge"]?.GetValue<int>() ?? 1600;

            ViewModel.SetAgentActivity(true, "WorkBuddy · 正在查看排版预览");
            try
            {
                var (png, curPage, totalPages, w, h) = ViewModel.CapturePreviewPagePng(kind, pageNo, cardStyle, maxEdge);
                if (png is null || png.Length == 0)
                    return new HomeworkLiveResponse(false, "empty_paper", "成卷窗口当前尚未载入试题，请先导入 .docx/.pdf 或载入演示卷。");

                var data = new JsonObject
                {
                    ["previewKind"] = ViewModel.PreviewKind.ToString(),
                    ["answerCardStyle"] = ViewModel.AnswerCardStyle.ToString(),
                    ["pageNumber"] = curPage,
                    ["totalPages"] = totalPages,
                    ["width"] = w,
                    ["height"] = h,
                    ["mainTitle"] = ViewModel.MainTitle,
                    ["questionCount"] = ViewModel.Questions.Count,
                    ["imageBase64"] = Convert.ToBase64String(png),
                };
                return new HomeworkLiveResponse(true, "ok", $"已截取 {ViewModel.PreviewKind} 第 {curPage}/{totalPages} 页", data);
            }
            finally
            {
                ViewModel.SetAgentActivity(false);
            }
        }

        return new HomeworkLiveResponse(false, "unsupported_action", $"成卷窗口不支持 Live 动作：{request.Action}");
    }
}
