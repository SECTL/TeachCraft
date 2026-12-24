using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
using SeatGrid.App.Cloud;
using SeatGrid.Core;
using SeatGrid.Core.Cloud;
using SeatGrid.Core.Exam;
using SeatGrid.Core.Export;
using SeatGrid.Core.Models;
using SeatGrid.Core.Rendering;
using SeatGrid.Core.Roster;
using TeachCraft.Roster;
using TeachCraft.Roster.App;
using TeachCraft.Shared;

namespace SeatGrid.App;

/// <summary>
/// 宿主桥接的可选能力：读取上次上传的云端座位表身份。归位侧只依赖这个窄接口，
/// 不引用宿主实现；未接入时窗口保持内存态即可。
/// </summary>
public interface ISeatGridLastDocumentSource
{
    (string? Id, int Revision) GetLastDocument();
}

public partial class SeatGridWindow : Window
{
    private string? _rosterPath;
    private readonly ISeatGridCloudBridge? _cloud;
    private string? _lastDocumentId;
    private int _lastDocumentRevision;
    private SeatProjectionWindow? _projectionWindow;

    // ----------------------------- 座位 / 行列拖拽 -----------------------------
    private enum DragMode { None, Seat, Row, Column }

    private DragMode _dragMode;
    private SeatCellViewModel? _dragSource;   // Seat 模式：被拖的学生卡
    private Button? _dragSourceButton;       // Seat 模式：被拖的源按钮（拖拽期间压暗）
    private int _dragRow;                     // Row 模式：源排（0 基）
    private int _dragGroup;                   // Column 模式：源组（0 基）
    private int _dragColumn;                  // Column 模式：源列（0 基组内列）
    private Border? _dragGhost;
    private SeatCellViewModel? _dropTarget;
    private (int? Row, int? Group, int? Column) _hoverLine;
    private bool _dragStarted;
    private bool _suppressSeatClick;
    private Point _pressPoint;
    private Point _grabOffset;          // 按下点相对源卡左上角的偏移，拖拽时保持"抓哪儿是哪儿"
    private Size _dragSourceSize;       // 源卡实际尺寸，幽灵不再用固定 92×56
    private readonly List<SeatCellViewModel> _lineHighlight = new();
    private readonly VelocitySampler _dragVelocity = new();

    // 松手后的幽灵飞行：120–200ms 临界阻尼飞向落点，到位后同一帧提交数据，不留空档。
    private bool _ghostFlying;
    private Point _flyCurrent;          // 幽灵当前左上角（窗口坐标，与 DragLayer 同系）
    private Point _flyTarget;           // 幽灵目标左上角
    private TimeSpan _flyDuration;
    private double _flyLastTime;
    private DispatcherTimer? _flyTimer;
    private Stopwatch? _flyClock;
    private Action? _flyCommit;

    private static double NowSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public SeatGridWindow() : this(new SeatGridViewModel())
    {
    }

    public SeatGridWindow(ISeatGridCloudBridge? cloudBridge)
        : this(new SeatGridViewModel(), cloudBridge)
    {
    }

    public SeatGridWindow(SeatGridViewModel viewModel, ISeatGridCloudBridge? cloudBridge = null)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        DataContext = viewModel;
        _cloud = cloudBridge;
        viewModel.AttachCloud(cloudBridge);

        // 上次上传的座位表身份落在宿主设置里，重启后据此继续更新同一份，避免静默新建副本。
        if (cloudBridge is ISeatGridLastDocumentSource lastDocument)
        {
            var (id, revision) = lastDocument.GetLastDocument();
            _lastDocumentId = id;
            _lastDocumentRevision = revision;
        }
        viewModel.AutoSyncDocumentSaved += OnAutoSyncDocumentSaved;
        Closed += (_, _) =>
        {
            viewModel.AutoSyncDocumentSaved -= OnAutoSyncDocumentSaved;
            StopGhostFly();
        };

        // 名单库只订阅本进程事件（不轮询、不联网）；关窗时断开，名单与座位都不受影响。
        viewModel.AttachRosterLibrary(RosterLibrary.Current);
        Closed += (_, _) => viewModel.DetachRosterLibrary();

        // 座位是 Button，Avalonia 的 Button 会把 PointerPressed / PointerReleased 标记为已处理，
        // XAML 里默认挂的指针处理器收不到这两个事件，拖拽会永远停在按下状态。
        // 统一在窗口层用 handledEventsToo 接管：按下/释放走隧道，保证在 Button 改状态之前处理。
        AddHandler(PointerPressedEvent, OnSeatPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnSeatPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnSeatPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnSeatPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);

        // 布局滑块按下时先挂起重建，松手后一次性刷新，避免逐 tick 重建整张座位表。
        AddHandler(PointerPressedEvent, OnLayoutSliderPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnLayoutSliderPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnLayoutSliderCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(GotFocusEvent, OnLayoutSliderGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(LostFocusEvent, OnLayoutSliderLostFocus, RoutingStrategies.Bubble, handledEventsToo: true);

        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);

        // 小屏（1366×768 / 125% 缩放）上把窗口钳进工作区，避免底部状态栏被任务栏挡住。
        Opened += (_, _) =>
        {
            WindowFit.Clamp(this);
            viewModel.SetHeaderWidth(Bounds.Width);
        };

        // 顶栏那排按钮在窄窗口下会挤不下：让「课堂应用」小标先让位。
        SizeChanged += (_, e) => viewModel.SetHeaderWidth(e.NewSize.Width);
    }

    private SeatGridViewModel ViewModel => (SeatGridViewModel)DataContext!;

    private bool _closeConfirmed;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // 名单与排座只存在内存里：关窗前拦一次，避免一节备课被误触 X 归零。
        if (!_closeConfirmed && ViewModel.StudentCount > 0)
        {
            e.Cancel = true;
            Dispatcher.UIThread.Post(async () =>
            {
                if (await ConfirmDialog.ShowAsync(
                        this, "关闭归位？",
                         ViewModel.CloseWarning,
                        "放弃并关闭", "继续编辑", danger: true))
                {
                    _closeConfirmed = true;
                    Close();
                }
            });
        }

        base.OnClosing(e);
    }

    /// <summary>设计走查用：装载演示名单并截图。</summary>
    public void LoadDemoData() => LoadDemoData(DemoRoster.Create());

    public void LoadDemoData(RosterImportResult roster)
    {
        ViewModel.LoadRoster(roster);
        ViewModel.ArrangeModeIndex = 1;
        ViewModel.AutoArrange();
        ViewModel.SetStatus("演示名单 · 已按男女交替自动排座");
    }

    /// <summary>设计走查：在演示名单上叠一组约束（锁定 / 互斥 / 结对 / 成绩均衡），用于检查面板与角标。</summary>
    public void LoadDemoConstraints()
    {
        LoadDemoData();

        var students = ViewModel.AllStudents;
        if (students.Count < 6) return;

        // 锁一位、配一对互斥、配一对同桌，再切到成绩均衡。
        var pinnedSeat = ViewModel.Seats.First(s => !s.IsEmpty);
        ViewModel.SelectSeat(pinnedSeat);
        ViewModel.ToggleSelectedSeatPin();

        ViewModel.Constraints.AddPairRule(students[2], students[3], mustBeDeskmates: false);
        ViewModel.Constraints.AddPairRule(students[4], students[5], mustBeDeskmates: true);
        ViewModel.ArrangeModeIndex = 6;
        ViewModel.AutoArrange();
        ViewModel.RefreshSeatVisualsPublic();
        ViewModel.SetStatus("演示：1 个锁定座位 · 1 对互斥 · 1 对结对 · 成绩均衡");
    }

    /// <summary>设计走查：考场模式演示态——单人桌、蛇形座号。</summary>
    public void LoadDemoExam()
    {
        LoadDemoData();
        ViewModel.EnterExamMode(new ExamLayoutOptions());
    }

    /// <summary>设计走查：先点 U 型（中间出现一片虚线过道），再清空画布——用来核对那条出路。</summary>
    public void LoadDemoClearCanvas(string mode)
    {
        ViewModel.LoadRoster(DemoRoster.Create(16));
        ViewModel.ArrangeModeIndex = 1;
        ViewModel.AutoArrange();
        ViewModel.ApplyUShape(openTowardPodium: true);

        if (string.Equals(mode, "cleared", StringComparison.OrdinalIgnoreCase))
        {
            ViewModel.ClearCanvas();
            ViewModel.SetStatus("走查：已清空画布");
            return;
        }

        ViewModel.SetStatus("走查：U 型过道 · 点「清空画布」可整体去掉");
    }

    /// <summary>
    /// 设计走查：把「撤销 / 重做」两个按钮的可点状态摆出来。
    ///
    /// 无参数：先自动排座、再撤销一次 —— 撤销变灰、重做变亮。
    /// 传 "can-undo"：只自动排座 —— 撤销可点、重做变灰。
    /// 截图看不出来就说明绑定没接上。
    /// </summary>
    public void LoadDemoUndoState(string mode)
    {
        ViewModel.LoadRoster(DemoRoster.Create(18));
        ViewModel.ArrangeModeIndex = 1;
        ViewModel.AutoArrange();

        if (string.Equals(mode, "can-undo", StringComparison.OrdinalIgnoreCase))
        {
            ViewModel.SetStatus("走查：撤销可点 · 重做不可点");
            return;
        }

        ViewModel.Undo();
        ViewModel.SetStatus("走查：撤销不可点 · 重做可点");
    }

    /// <summary>
    /// 设计走查：30 人考场（6 列 × 5 排，正好铺满）。
    /// 48 人的演示名单排出来是 7 × 7，看不出「最后一行人还在不在」。
    /// </summary>
    public void LoadDemoExamPacked()
    {
        LoadDemoData(DemoRoster.Create(30));
        ViewModel.EnterExamMode(new ExamLayoutOptions());
    }

    /// <summary>
    /// 设计走查：把「导出时真正用的那一份文档」写出去。
    /// 走 ViewModel.ComposeDocument，与老师点按钮时是同一条路——
    /// 绕开它另拼一份文档，走查就证明不了导出是对的。
    /// </summary>
    public void ExportChartForCapture(string path, bool excel)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var document = ViewModel.ComposeDocument();
        if (excel)
        {
            SeatChartExcelExporter.ExportSeatChart(
                document, ViewModel.GetCoreAssignments(), ViewModel.GetModels(), path, _rosterPath ?? string.Empty);
        }
        else
        {
            SeatChartRenderer.RenderPng(document, path, 2.0);
        }
    }

    /// <summary>设计走查：教室画布演示态——中间两组靠讲台的前两排设为过道，加一条组间走廊与两扇门。</summary>
    public void LoadDemoCanvas()
    {
        LoadDemoData();

        var canvas = SeatChartCanvas.Empty;
        // 中间两组（第 2、3 组）靠讲台的前两排设为过道，拼出一个 U 型。
        for (var group = 1; group <= 2; group++)
            for (var row = 0; row < 2; row++)
                for (var column = 0; column < 2; column++)
                    canvas = canvas.WithDisabled(new SeatPosition(group, row, column), true);

        canvas = canvas.WithGroupCorridor(1, 0.8f)
            .WithDoors(System.Collections.Immutable.ImmutableArray.Create(
                new RoomDoor(RoomEdge.Front, 0.15, "前门"),
                new RoomDoor(RoomEdge.Back, 0.85, "后门")));

        ViewModel.ApplyCanvas(canvas, "演示：U 型画布 · 组间走廊 · 前后门");
        ViewModel.ArrangeModeIndex = 0;
        ViewModel.AutoArrange();
    }

    public void CaptureTo(string path)
    {
        var pixelSize = new PixelSize((int)Bounds.Width, (int)Bounds.Height);
        using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
        bitmap.Render(this);
        using var stream = File.Create(path);
        bitmap.Save(stream, new PngBitmapEncoderOptions());

        // 设置面板比窗口高，窗口截图只能看到上半截：按内容全高另存一张 *-settings.png。
        var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        CaptureSettingsTo(Path.Combine(directory, Path.GetFileNameWithoutExtension(path) + "-settings.png"));
    }

    /// <summary>设计走查：把右侧设置面板的完整内容（含滚动区以下部分）渲染成一张图。</summary>
    public void CaptureSettingsTo(string path)
    {
        var content = SettingsContent;
        var size = content.Bounds.Size;
        if (size.Width < 1 || size.Height < 1) return;

        // 面板白底画在外层 Border 上；单独渲染内容时临时补一层白底，截完还原。
        var previous = content.Background;
        content.Background = Brushes.White;
        try
        {
            // 与窗口截图一样按整像素截断：内容宽常是 349.33 这类小数，向上取整会多出一列半透明像素。
            var pixelSize = new PixelSize((int)size.Width, (int)size.Height);
            using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
            bitmap.Render(content);
            using var stream = File.Create(path);
            bitmap.Save(stream, new PngBitmapEncoderOptions());
        }
        finally
        {
            content.Background = previous;
        }
    }

    // ----------------------------- 名单 -----------------------------

    private async void OnImportRoster(object? sender, RoutedEventArgs e)
    {
        var path = await PickOpenAsync("导入名单", new FilePickerFileType("名单或导出的座位表")
        {
            Patterns = new[] { "*.xlsx", "*.xls", "*.csv" },
        });
        if (path is null) return;

        if (ViewModel.StudentCount > 0 && !await ConfirmDialog.ShowAsync(
                this, "替换当前名单？",
                $"当前已有 {ViewModel.StudentCount} 人名单与排座，导入新名单会整体替换，且无法撤销。",
                "替换名单", "取消", danger: true))
            return;

        ViewModel.BeginBusy("正在读取名单…", "识别姓名 / 性别 / 学号等列；文件只在本机处理。");
        try
        {
            var (restored, roster) = await Task.Run(() => ReadRosterFile(path));
            if (restored is not null) ViewModel.ApplyConfig(restored, Path.GetFileName(path));
            else ViewModel.LoadRoster(roster!);
            ClearLastDocument();
            _rosterPath = path;
        }
        catch (Exception ex)
        {
            Report(ex, "导入名单失败");
        }
        finally
        {
            ViewModel.EndBusy();
        }
    }

    /// <summary>
    /// 本软件导出的座位表或配置：整体还原名单、座位与设置，不重新自动排座；
    /// 其他文件按普通名单识别（导入后自动排座）。
    /// </summary>
    private static (SeatGridConfig? Restored, RosterImportResult? Roster) ReadRosterFile(string path) =>
        SeatGridConfigIO.TryImport(path) is { } restored
            ? (restored, null)
            : (null, RosterImporter.Import(path));

    // ----------------------------- 本机名单库 -----------------------------

    /// <summary>从名单库选一份名单：替换学生名单，并明确是否保留现有座位映射。</summary>
    private async void OnPickRosterFromLibrary(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsIdle) return;

        try
        {
            var snapshot = await RosterWindows.PickAsync(this, RosterLibrary.Current, "从名单库选择名单");
            if (snapshot is null) return;

            var keepSeats = await ConfirmDialog.ShowAsync(
                this,
                "替换学生名单",
                $"将套用名单库「{snapshot.Name}」第 {snapshot.Revision} 版（{snapshot.EntryCount} 人）。\n\n"
                + "保留现有座位映射：按学号优先、唯一姓名辅助把座位与约束搬到同一个人身上；无法确认的人按新增处理。\n"
                + "清空座位与约束：名单整体替换，座位与约束全部清空。",
                "保留现有座位映射",
                "清空座位与约束");

            ViewModel.ApplyLibraryRoster(snapshot, keepSeats);
        }
        catch (Exception ex)
        {
            Report(ex, "从名单库选择名单失败");
        }
    }

    /// <summary>把当前名单存入名单库（新建一份，或给已有名单追加一个新版本）。</summary>
    private async void OnSaveRosterToLibrary(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsIdle) return;
        if (ViewModel.StudentCount == 0)
        {
            ViewModel.SetStatus("当前没有名单，没有可存入名单库的内容。", true);
            return;
        }

        try
        {
            var snapshot = await RosterWindows.SaveAsync(
                this,
                ViewModel.CurrentRosterEntries(),
                SeatGridRosterLibrary.AppLabel,
                ViewModel.Title,
                ViewModel.Title,
                RosterLibrary.Current);

            if (snapshot is null) return;
            ViewModel.LinkRosterLibrary(snapshot);
        }
        catch (Exception ex)
        {
            Report(ex, "存入名单库失败");
        }
    }

    /// <summary>升级到名单库里的新版本：必须先过差异确认，取消则座位表一个字都不改。</summary>
    private async void OnUpgradeRosterLibrary(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsIdle) return;
        if (ViewModel.RosterLibraryLink is not { } link) return;

        try
        {
            var store = RosterLibrary.Current;
            if (store.IsMissing(link))
            {
                ViewModel.RefreshRosterLibraryState();
                ViewModel.SetStatus("名单库里已经没有这份名单，当前名单保持不变。", true);
                return;
            }

            var latest = store.GetLatest(link.RosterId);
            if (!latest.Ok || latest.Snapshot is null)
            {
                ViewModel.SetStatus(latest.Error ?? "读取名单库失败。", true);
                return;
            }

            var current = ViewModel.CurrentRosterSnapshot();
            if (current is null) return;

            var decision = await RosterWindows.ConfirmUpgradeAsync(this, current, latest.Snapshot);
            if (decision is null) return;

            ViewModel.ApplyLibraryRosterUpgrade(decision.Target, decision.Plan);
        }
        catch (Exception ex)
        {
            Report(ex, "升级名单失败");
        }
    }

    // ----------------------------- 排座 / 座位操作 -----------------------------

    /// <summary>ArrangeModes 中「男女交替」的下标（= ArrangeMode.GenderAlternate）。</summary>
    private const int GenderAlternateIndex = 1;
    /// <summary>ArrangeModes 中「同性同桌」的下标（= ArrangeMode.GenderPair）。</summary>
    private const int GenderPairIndex = 2;

    private enum ArrangeGenderChoice { Opposite, Same, KeepCurrent, Cancel }

    private static readonly IBrush DialogPaper = new SolidColorBrush(Color.Parse("#FAF9F5"));
    private static readonly IBrush DialogCard = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush DialogLine = new SolidColorBrush(Color.Parse("#E7E3D8"));
    private static readonly IBrush DialogInk = new SolidColorBrush(Color.Parse("#141413"));
    private static readonly IBrush DialogInkSoft = new SolidColorBrush(Color.Parse("#3D3B36"));
    private static readonly IBrush DialogMuted = new SolidColorBrush(Color.Parse("#6F6A5E"));
    private static readonly IBrush DialogTerracotta = new SolidColorBrush(Color.Parse("#A34A36"));

    private async void OnAutoArrange(object? sender, RoutedEventArgs e)
    {
        var choice = await ShowArrangeGenderDialogAsync();
        switch (choice)
        {
            case ArrangeGenderChoice.Opposite:
                ViewModel.ArrangeModeIndex = GenderAlternateIndex;
                ViewModel.AutoArrange();
                break;
            case ArrangeGenderChoice.Same:
                ViewModel.ArrangeModeIndex = GenderPairIndex;
                ViewModel.AutoArrange();
                break;
            case ArrangeGenderChoice.KeepCurrent:
                ViewModel.AutoArrange();
                break;
        }
    }

    /// <summary>
    /// 自动排座先问同桌按异性还是同性安排；名单顺序 / 随机 / 按身高 / 按视力
    /// 仍保留下拉框入口，此时弹窗里补一条「按当前方式」直达，避免被弹窗堵死。
    /// </summary>
    private async Task<ArrangeGenderChoice> ShowArrangeGenderDialogAsync()
    {
        var dialog = new Window
        {
            Title = "自动排座",
            Width = 404,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = DialogPaper,
        };

        var result = ArrangeGenderChoice.Cancel;

        Button MakeButton(string text, ArrangeGenderChoice value, string styleClass,
            bool isDefault = false, bool isCancel = false)
        {
            var button = new Button
            {
                Content = text,
                Padding = new Thickness(14, 8),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                IsDefault = isDefault,
                IsCancel = isCancel,
            };
            button.Classes.Add(styleClass);
            button.Click += (_, _) =>
            {
                result = value;
                dialog.Close();
            };
            return button;
        }

        var heading = new TextBlock { Text = "自动排座", FontSize = 18 };
        heading.Classes.Add("section-title");

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20), Spacing = 10 };
        panel.Children.Add(heading);
        panel.Children.Add(new TextBlock
        {
            Text = "同桌之间按哪种性别方式安排？重新排座会覆盖现有座位安排。",
            FontSize = 12,
            Foreground = DialogInkSoft,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
        });

        var options = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        options.Children.Add(MakeButton(
            "异性同桌 · 男女交替", ArrangeGenderChoice.Opposite, "primary", isDefault: true));
        options.Children.Add(MakeButton(
            "同性同桌 · 男男 / 女女成对", ArrangeGenderChoice.Same, "accent-outline"));

        if (ViewModel.ArrangeModeIndex is not (GenderAlternateIndex or GenderPairIndex))
        {
            options.Children.Add(MakeButton(
                $"按当前方式「{ViewModel.ArrangeModes[ViewModel.ArrangeModeIndex]}」排座",
                ArrangeGenderChoice.KeepCurrent, "ghost"));
        }

        options.Children.Add(MakeButton(
            "取消", ArrangeGenderChoice.Cancel, "ghost", isCancel: true));
        panel.Children.Add(options);
        dialog.Content = panel;

        await dialog.ShowDialog(this);
        return result;
    }

    private void OnTeacherView(object? sender, RoutedEventArgs e) => ViewModel.IsStudentView = false;

    private void OnStudentView(object? sender, RoutedEventArgs e) => ViewModel.IsStudentView = true;

    private void OnSeatClick(object? sender, RoutedEventArgs e)
    {
        if (_suppressSeatClick)
        {
            _suppressSeatClick = false;
            return;
        }
        if ((sender as Button)?.Tag is SeatCellViewModel seat)
            ViewModel.SelectSeat(seat);
    }

    private void OnSeatPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_ghostFlying) FinalizeGhostFly(); // 飞行中被再次按下：先立刻到位提交，手感不留断点

        _suppressSeatClick = false;
        if (ViewModel.IsBusy) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        // 双击座位：打开快速换人（输入姓名或拼音首字母）。
        if (e.ClickCount == 2)
        {
            var seat = FindSeatFromSource(e.Source);
            if (seat is not null)
            {
                _suppressSeatClick = true;
                _dragMode = DragMode.None;
                _ = ShowQuickSwapAsync(seat);
                return;
            }
        }

        // 座位卡片与行列把手都是 Button；在窗口层按 Tag 分流拖拽模式。
        var button = (e.Source as Visual)?.FindAncestorOfType<Button>(true);
        switch (button?.Tag)
        {
            case SeatCellViewModel seat when !seat.IsEmpty:
                _dragMode = DragMode.Seat;
                _dragSource = seat;
                _dragSourceButton = button;
                break;
            case RowViewModel row when button.Classes.Contains("line-handle"):
                _dragMode = DragMode.Row;
                _dragRow = row.Number - 1;
                break;
            case ColumnHandleViewModel column:
                _dragMode = DragMode.Column;
                _dragGroup = column.Group;
                _dragColumn = column.Column;
                break;
            default:
                return;
        }

        _dragStarted = false;
        _pressPoint = e.GetPosition(this);
        _dragVelocity.Begin();

        // 记录抓取偏移与源卡尺寸：幽灵跟着手感走，而不是永远居中吸附到指针。
        if (button is not null)
        {
            _grabOffset = e.GetPosition(button);
            _dragSourceSize = button.Bounds.Size;
        }
    }

    private void OnSeatPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragMode == DragMode.None || ViewModel.IsBusy) return;

        var position = e.GetPosition(this);
        _dragVelocity.Add(position, NowSeconds());
        if (!_dragStarted)
        {
            var dx = position.X - _pressPoint.X;
            var dy = position.Y - _pressPoint.Y;
            if (dx * dx + dy * dy < 100) return; // 10px 迟滞内仍视为点击（原 6px 易把点击误判为拖拽）
            BeginDrag();
        }

        UpdateDrag(position);
    }

    private void OnSeatPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragStarted)
        {
            _dragMode = DragMode.None;
            _dragSource = null;
            return; // 普通点击，交给 Click 处理
        }

        var mode = _dragMode;
        var sourceSeat = _dragSource;
        var sourceRow = _dragRow;
        var sourceGroup = _dragGroup;
        var sourceColumn = _dragColumn;
        var releasePoint = e.GetPosition(this);
        var velocity = _dragVelocity.Velocity(NowSeconds());
        var bounds = ChartBounds();

        // 保留幽灵与拖拽态快照，先结束跟踪（清高亮、复位拖拽字段）。
        EndDragTracking();
        _suppressSeatClick = true;

        switch (mode)
        {
            case DragMode.Row when ProjectedRowTarget(bounds, releasePoint, velocity) is int targetRow:
                ViewModel.MoveRow(sourceRow, targetRow);
                break;
            case DragMode.Column when ProjectedColumnTarget(bounds, releasePoint, velocity) is (int group, int column):
                ViewModel.MoveColumn(sourceGroup, sourceColumn, group, column);
                break;
            case DragMode.Seat:
                BeginSeatDropFlight(sourceSeat, releasePoint, velocity, bounds);
                break;
            default:
                ViewModel.SetStatus(mode switch
                {
                    DragMode.Row => "已取消整排调整。",
                    DragMode.Column => "已取消整列调整。",
                    _ => "已取消移动。",
                });
                break;
        }
    }

    private void OnSeatPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => CancelDrag();

    private void OnLineHandleClick(object? sender, RoutedEventArgs e)
    {
        if (_suppressSeatClick)
        {
            _suppressSeatClick = false;
            return;
        }

        switch ((sender as Button)?.Tag)
        {
            case RowViewModel:
                ViewModel.AppendRow();
                break;
            case ColumnHandleViewModel:
                ViewModel.AppendColumn();
                break;
        }
    }

    private void OnLayoutSliderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsSliderSource(e.Source)) ViewModel.BeginInteractiveLayoutChange();
    }

    private void OnLayoutSliderPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (IsSliderSource(e.Source)) ViewModel.EndInteractiveLayoutChange();
    }

    private void OnLayoutSliderCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        ViewModel.EndInteractiveLayoutChange();

    // 键盘路径：Tab 聚焦滑块后按方向键改值不经过指针事件，此前直接 BuildGrid、
    // 全程不入撤销栈（Ctrl+Z 毫无反应）。用焦点进出把这段会话包起来：
    // GotFocus 拍快照、LostFocus 收尾登记一步，与拖动路径同一套语义（会话收尾一次登记）。
    private void OnLayoutSliderGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (IsSliderSource(e.Source)) ViewModel.BeginInteractiveLayoutChange();
    }

    private void OnLayoutSliderLostFocus(object? sender, FocusChangedEventArgs e)
    {
        if (IsSliderSource(e.Source)) ViewModel.EndInteractiveLayoutChange();
    }

    private static bool IsSliderSource(object? source)
    {
        var visual = source as Visual;
        while (visual is not null)
        {
            if (visual is Slider) return true;
            visual = visual.GetVisualParent();
        }

        return false;
    }

    private void BeginDrag()
    {
        _dragStarted = true;
        if (_dragMode != DragMode.Seat) return; // 行列拖拽不显示浮层，靠高亮目标线反馈

        var source = _dragSource!;
        if (_dragSourceButton is not null)
            _dragSourceButton.Opacity = 0.42;
        var ghostWidth = _dragSourceSize.Width > 1 ? _dragSourceSize.Width : 92;
        var ghostHeight = _dragSourceSize.Height > 1 ? _dragSourceSize.Height : 56;
        _dragGhost = new Border
        {
            Width = ghostWidth,
            Height = ghostHeight,
            Background = source.Fill,
            BorderBrush = new SolidColorBrush(Color.Parse("#141413")),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(8),
            Opacity = 0.94,
            IsHitTestVisible = false,
            RenderTransform = new ScaleTransform(1.04, 1.04),
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            Child = new TextBlock
            {
                Text = source.DisplayName,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                Foreground = source.NameBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(4, 0),
            },
        };
        DragLayer.Children.Add(_dragGhost);
    }

    private void UpdateDrag(Point position)
    {
        if (_dragMode == DragMode.Seat)
        {
            if (_dragGhost is { } ghost)
            {
                // 界内「抓哪儿是哪儿」；拖出网格后幽灵中心受橡皮筋阻力，暗示落不出去。
                _flyCurrent = RubberbandedGhostTopLeft(position, ChartBounds());
                Canvas.SetLeft(ghost, _flyCurrent.X);
                Canvas.SetTop(ghost, _flyCurrent.Y);
            }

            var seat = FindSeatUnder(this.InputHitTest(position) as Visual);
            // 过道格不是可落座的位置：画橙色落点高亮等于骗人（松手会被 MoveSeatStudent
            // 拒绝并报「这个位置是过道」）。悬停时直接不高亮。
            if (seat is not null && !ViewModel.CurrentLayoutPublic.IsUsable(seat.Position)) seat = null;
            if (!ReferenceEquals(seat, _dropTarget))
            {
                _dropTarget?.SetDropTarget(false);
                _dropTarget = seat;
                _dropTarget?.SetDropTarget(true);
            }
            return;
        }

        // 行列拖拽：高亮指针下的整排 / 整列
        var button = (this.InputHitTest(position) as Visual)?.FindAncestorOfType<Button>(true);
        int? hoverRow = null;
        int? hoverGroup = null;
        int? hoverColumn = null;

        if (_dragMode == DragMode.Row)
        {
            if (button?.Tag is SeatCellViewModel seat) hoverRow = seat.Position.Row;
            else if (button?.Tag is RowViewModel row) hoverRow = row.Number - 1;
        }
        else if (_dragMode == DragMode.Column)
        {
            if (button?.Tag is SeatCellViewModel seatColumn)
            {
                hoverGroup = seatColumn.Position.Group;
                hoverColumn = seatColumn.Position.Column;
            }
            else if (button?.Tag is ColumnHandleViewModel handle)
            {
                hoverGroup = handle.Group;
                hoverColumn = handle.Column;
            }
        }

        var hover = (hoverRow, hoverGroup, hoverColumn);
        if (hover == _hoverLine) return;

        ClearLineHighlight();
        if (hoverRow is int targetRow)
            HighlightSeats(seat => seat.Position.Row == targetRow);
        else if (hoverGroup is int group && hoverColumn is int column)
            HighlightSeats(seat => seat.Position.Group == group && seat.Position.Column == column);
        _hoverLine = hover;
    }

    private SeatCellViewModel? FindSeatUnder(Visual? visual)
    {
        var seat = FindSeatFromSource(visual);
        return ReferenceEquals(seat, _dragSource) ? null : seat;
    }

    /// <summary>指针事件源可能落在座位卡片内的 TextBlock 上，向上找到座位 Button 再取 Tag。</summary>
    private static SeatCellViewModel? FindSeatFromSource(object? source) =>
        (source as Visual)?.FindAncestorOfType<Button>(true)?.Tag as SeatCellViewModel;

    // ----------------------------- 落点投影与幽灵飞行（P1-A） -----------------------------

    /// <summary>座位表网格在窗口坐标系里的范围，投影与橡皮筋都以它为界。</summary>
    private Rect ChartBounds()
    {
        if (SeatChartHost is not { } host) return default;
        if (host.TranslatePoint(new Point(0, 0), this) is not Point origin) return default;
        return new Rect(origin, host.Bounds.Size);
    }

    /// <summary>投影后的有效落点：界内释放沿速度滑行，滑出边界则被橡皮筋压回。</summary>
    private static Point EffectiveDropPoint(Rect bounds, Point releasePoint, Vector velocity)
    {
        var projected = DragPhysics.ProjectedPoint(releasePoint, velocity);
        return bounds.Contains(projected) ? projected : DragPhysics.RubberbandPoint(projected, bounds);
    }

    /// <summary>拖出网格才有的阻力：幽灵中心被橡皮筋压回边界，左上角随之收拢。</summary>
    private Point RubberbandedGhostTopLeft(Point position, Rect bounds)
    {
        var raw = new Point(position.X - _grabOffset.X, position.Y - _grabOffset.Y);
        if (bounds.Width <= 0 || bounds.Height <= 0) return raw;

        var half = new Vector(_dragSourceSize.Width / 2, _dragSourceSize.Height / 2);
        var center = raw + half;
        var clamped = DragPhysics.RubberbandPoint(center, bounds);
        return clamped == center ? raw : clamped - half;
    }

    /// <summary>距离给定点最近的可见座位及其中心（窗口坐标），找不到返回 null。</summary>
    private (SeatCellViewModel Seat, Point Center)? NearestSeatTo(Point windowPoint)
    {
        SeatCellViewModel? nearest = null;
        var nearestCenter = default(Point);
        var best = double.MaxValue;

        foreach (var button in this.GetVisualDescendants().OfType<Button>())
        {
            if (button.Tag is not SeatCellViewModel seat) continue;
            // 过道格不参与「最近座位」计算：投影落点若落在过道附近，
            // 应当吸到真正的座位上，而不是吸到一个松手就报错的位置。
            if (!ViewModel.CurrentLayoutPublic.IsUsable(seat.Position)) continue;
            if (!button.IsVisible || button.Bounds.Width < 1 || button.Bounds.Height < 1) continue;
            if (button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), this) is not Point center) continue;

            var dx = center.X - windowPoint.X;
            var dy = center.Y - windowPoint.Y;
            var distance = dx * dx + dy * dy;
            if (distance >= best) continue;

            best = distance;
            nearest = seat;
            nearestCenter = center;
        }

        return nearest is null ? null : (nearest, nearestCenter);
    }

    /// <summary>找指定座位卡片的中心（窗口坐标），用于取消时让幽灵飞回原位。</summary>
    private Point? SeatCenter(SeatCellViewModel seat)
    {
        foreach (var button in this.GetVisualDescendants().OfType<Button>())
        {
            if (!ReferenceEquals(button.Tag, seat)) continue;
            if (button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), this) is Point center)
                return center;
        }

        return null;
    }

    /// <summary>整排拖拽的投影落点：指针出界即取消，界内取投影点最近座位所在排。</summary>
    private int? ProjectedRowTarget(Rect bounds, Point releasePoint, Vector velocity)
    {
        if (!bounds.Contains(releasePoint)) return null;
        return NearestSeatTo(EffectiveDropPoint(bounds, releasePoint, velocity))?.Seat.Position.Row;
    }

    /// <summary>整列拖拽的投影落点：同上，取投影点最近座位所在的组与列。</summary>
    private (int Group, int Column)? ProjectedColumnTarget(Rect bounds, Point releasePoint, Vector velocity)
    {
        if (!bounds.Contains(releasePoint)) return null;
        var seat = NearestSeatTo(EffectiveDropPoint(bounds, releasePoint, velocity))?.Seat;
        return seat is null ? null : (seat.Position.Group, seat.Position.Column);
    }

    /// <summary>
    /// 座位卡松手：按投影落点决定去处，幽灵以 120–200ms 临界阻尼飞向目标格中心，
    /// 到位后与数据提交同帧完成，卡片不再凭空消失。拖出网格或落回原座位则取消。
    /// </summary>
    private void BeginSeatDropFlight(SeatCellViewModel? source, Point releasePoint, Vector velocity, Rect bounds)
    {
        if (source is null)
        {
            EndDragVisuals();
            return;
        }

        var target = bounds.Contains(releasePoint)
            ? NearestSeatTo(EffectiveDropPoint(bounds, releasePoint, velocity))
            : null;

        if (target is null || ReferenceEquals(target.Value.Seat, source))
        {
            // 拖出网格（拖出即取消的既有约定）或落回原座位：幽灵飞回原位后取消。
            var sourceCenter = SeatCenter(source);
            if (sourceCenter is Point center)
            {
                BeginGhostFly(center, velocity.Length, () => ViewModel.SetStatus("已取消移动。"));
                return;
            }

            EndDragVisuals();
            ViewModel.SetStatus("已取消移动。");
            return;
        }

        BeginGhostFly(
            target.Value.Center,
            velocity.Length,
            () => ViewModel.MoveSeatStudent(source, target.Value.Seat));
    }

    /// <summary>启动幽灵飞行：速度越快时长越短（快甩 120ms，慢放 200ms）；减弱动效下 0ms 直接落位。</summary>
    private void BeginGhostFly(Point targetCenter, double speed, Action commit)
    {
        if (MotionPreference.ReduceMotion || _dragGhost is null)
        {
            EndDragVisuals();
            commit();
            return;
        }

        _flyCommit = commit;
        _flyTarget = targetCenter - new Vector(_dragSourceSize.Width / 2, _dragSourceSize.Height / 2);
        _flyDuration = TimeSpan.FromMilliseconds(200 - 80 * Math.Clamp(speed / 1500.0, 0, 1));
        _ghostFlying = true;

        if (_flyTimer is null)
        {
            _flyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _flyTimer.Tick += OnGhostFlyTick;
            _flyClock = Stopwatch.StartNew();
        }

        _flyClock!.Restart();
        _flyLastTime = 0;
        _flyTimer.Start();
    }

    private void OnGhostFlyTick(object? sender, EventArgs e)
    {
        if (_dragGhost is null)
        {
            StopGhostFly();
            return;
        }

        if (MotionPreference.ReduceMotion)
        {
            FinalizeGhostFly();
            return;
        }

        var elapsed = _flyClock!.Elapsed;
        var dt = Math.Clamp(elapsed.TotalSeconds - _flyLastTime, 0.001, 0.05);
        _flyLastTime = elapsed.TotalSeconds;

        // 指数趋近 ≈ 临界阻尼（不过冲）：tau 取时长的 1/4.5，到位即收。
        var tau = _flyDuration.TotalSeconds / 4.5;
        var remaining = new Vector(_flyTarget.X - _flyCurrent.X, _flyTarget.Y - _flyCurrent.Y);
        var step = remaining * (1 - Math.Exp(-dt / tau));
        _flyCurrent = new Point(_flyCurrent.X + step.X, _flyCurrent.Y + step.Y);
        Canvas.SetLeft(_dragGhost, _flyCurrent.X);
        Canvas.SetTop(_dragGhost, _flyCurrent.Y);

        if (_dragGhost.RenderTransform is ScaleTransform ghostScale)
        {
            var ratio = Math.Clamp(elapsed.TotalSeconds / Math.Max(0.05, _flyDuration.TotalSeconds), 0, 1);
            var settle = 1.04 - 0.04 * (1 - Math.Pow(1 - ratio, 3));
            ghostScale.ScaleX = settle;
            ghostScale.ScaleY = settle;
        }

        if (Math.Sqrt(remaining.X * remaining.X + remaining.Y * remaining.Y) > 0.7 &&
            elapsed < _flyDuration) return;
        FinalizeGhostFly();
    }

    /// <summary>飞行收尾：移除幽灵与数据提交在同一 UI pass 内，不留一帧空白。</summary>
    private void FinalizeGhostFly()
    {
        StopGhostFly();
        var commit = _flyCommit;
        _flyCommit = null;
        EndDragVisuals();
        commit?.Invoke();
    }

    private void StopGhostFly()
    {
        _flyTimer?.Stop();
        _ghostFlying = false;
    }

    /// <summary>结束拖拽跟踪（高亮与拖拽字段），幽灵与飞行动画保留给落点提交。</summary>
    private void EndDragTracking()
    {
        if (_dragSourceButton is not null)
        {
            _dragSourceButton.Opacity = 1.0;
            _dragSourceButton = null;
        }
        _dropTarget?.SetDropTarget(false);
        _dropTarget = null;
        ClearLineHighlight();
        _hoverLine = (null, null, null);
        _dragMode = DragMode.None;
        _dragSource = null;
        _dragStarted = false;
    }

    private void EndDragVisuals()
    {
        EndDragTracking();
        DragLayer.Children.Clear();
        _dragGhost = null;
        _flyCommit = null;
        StopGhostFly();
    }

    private void ClearLineHighlight()
    {
        foreach (var seat in _lineHighlight)
            seat.SetDropTarget(false);
        _lineHighlight.Clear();
    }

    private void HighlightSeats(Func<SeatCellViewModel, bool> predicate)
    {
        foreach (var seat in ViewModel.Seats)
        {
            if (!predicate(seat)) continue;
            seat.SetDropTarget(true);
            _lineHighlight.Add(seat);
        }
    }

    private void CancelDrag()
    {
        if (!_dragStarted) return;
        EndDragVisuals();
        _dragMode = DragMode.None;
        _dragSource = null;
        _dragStarted = false;
    }

    private void OnAssign(object? sender, RoutedEventArgs e) => ViewModel.AssignSelectedStudent();

    private async void OnClearSeat(object? sender, RoutedEventArgs e)
    {
        // 按「座位上坐着谁」弹确认，而不是按名单侧选中的学生——
        // 两者可以不同，写错人名比不弹窗更伤信任（审计 P2-23）。
        var occupantName = ViewModel.SelectedSeatOccupantName;
        if (string.IsNullOrWhiteSpace(occupantName))
        {
            ViewModel.SetStatus("这是空座位，没有需要清空的人。", true);
            return;
        }

        if (!await ConfirmDialog.ShowAsync(
                this, "清空这个座位？",
                $"将清空「{occupantName}」的座位，学生仍保留在名单中。",
                "清空座位", "取消", danger: true))
            return;
        ViewModel.ClearSelectedSeat();
    }

    private void OnApplyStudent(object? sender, RoutedEventArgs e) => ViewModel.ApplyStudentEdit();

    private void OnAddStudent(object? sender, RoutedEventArgs e) => ViewModel.AddStudent();

    private async void OnDeleteStudent(object? sender, RoutedEventArgs e)
    {
        await DeleteSelectedStudentAsync();
    }

    private async Task DeleteSelectedStudentAsync()
    {
        var name = ViewModel.SelectedStudent?.Name;
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!await ConfirmDialog.ShowAsync(
                this, "从名单中删除？",
                $"将移除「{name}」并清空其座位，此操作无法撤销。",
                "删除学生", "取消", danger: true))
            return;
        ViewModel.DeleteSelectedStudent();
    }

    private void OnUndo(object? sender, RoutedEventArgs e) => ViewModel.Undo();

    private void OnRedo(object? sender, RoutedEventArgs e) => ViewModel.Redo();

    /// <summary>窗口级键盘：Esc 取消拖拽，Delete 删除选中学生（走统一确认）。</summary>
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        // 撤销 / 重做优先于其它快捷键：Ctrl+Z 在文本框里该走文本框自己的撤销，
        // 所以先看焦点是不是输入控件。
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && !IsTextInputFocused())
        {
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (e.Key == Key.Z && !shift)
            {
                ViewModel.Undo();
                e.Handled = true;
                return;
            }

            // Ctrl+Y（Windows）与 Ctrl+Shift+Z（macOS / Linux 习惯）都算重做。
            if (e.Key == Key.Y || (e.Key == Key.Z && shift))
            {
                ViewModel.Redo();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Escape)
        {
            if (_dragStarted)
            {
                CancelDrag();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Delete && ViewModel.SelectedStudent is not null && !IsTextInputFocused())
        {
            _ = DeleteSelectedStudentAsync();
            e.Handled = true;
            return;
        }

        // L 锁定 / 解锁当前选中座位，与织序「选中课程格按 L 锁定」保持同一肌肉记忆。
        // 输入框里按 L 只是在打字，不能抢。
        if (e.Key == Key.L && ViewModel.SelectedSeat is not null && !IsTextInputFocused())
        {
            ViewModel.ToggleSelectedSeatPin();
            e.Handled = true;
        }
    }

    /// <summary>
    /// 焦点是否落在能输入文字的控件上。Ctrl+Z 在姓名 / 学号输入框里
    /// 应该是文本框自己的撤销，抢过来会让人没法改字。
    /// </summary>
    private bool IsTextInputFocused() =>
        FocusManager?.GetFocusedElement() is TextBox;

    private async void OnEditCanvas(object? sender, RoutedEventArgs e)
    {
        // 按钮已置灰，这里再挡一道：快捷键 / 走查脚本也可能直接调进来。
        if (!ViewModel.CanEditCanvas)
        {
            ViewModel.SetStatus("考场模式下不能编辑教室画布。", true);
            return;
        }

        var editor = new SeatCanvasEditorWindow(ViewModel.CurrentLayoutPublic, ViewModel.CurrentCanvas);
        await editor.ShowDialog(this);

        if (editor.Result is not { } canvas) return;
        if (canvas.Equals(ViewModel.CurrentCanvas))
        {
            ViewModel.SetStatus("画布没有变化。");
            return;
        }

        ViewModel.RecordWindowChange("教室画布", () => ViewModel.ApplyCanvas(canvas, "已更新教室画布。"));
    }

    private void OnClearCanvas(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEditCanvas)
        {
            ViewModel.SetStatus("考场模式下不能编辑教室画布。", true);
            return;
        }

        ViewModel.ClearCanvas();
    }

    private void OnClearSeatSearch(object? sender, RoutedEventArgs e)
    {
        ViewModel.SearchText = string.Empty;
        ViewModel.SetStatus("已清除搜索");
    }

    /// <summary>
    /// 清空全部未锁定座位（锁定座位保留，走 ClearSeats 因而是可撤销的一步）。
    /// 能力在 ViewModel 里早就有，只是从来没有任何按钮调用它——想清场只能逐座点几十次。
    /// </summary>
    private async void OnClearAllSeats(object? sender, RoutedEventArgs e)
    {
        var assigned = ViewModel.AssignedCount;
        if (assigned == 0) return;

        if (!await ConfirmDialog.ShowAsync(
                this, "清空全部座位？",
                $"将清空 {assigned} 个座位，锁定座位保留不动。可以撤销。",
                "清空座位", "取消", danger: true))
            return;

        ViewModel.ClearSeats();
    }

    private void OnUnpinAll(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Constraints.PinnedCount == 0) return;
        ViewModel.RecordWindowChange("解除全部锁定", () =>
        {
            ViewModel.Constraints.UnpinAll();
            ViewModel.RefreshSeatVisualsPublic();
            ViewModel.SetStatus("已解除全部座位锁定。");
        });
    }

    private void OnRemoveConstraint(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not ConstraintRowViewModel row) return;
        ViewModel.RecordWindowChange("删除规则", () =>
        {
            ViewModel.Constraints.RemoveRule(row);
            ViewModel.RefreshSeatVisualsPublic();
            ViewModel.SetStatus($"已删除规则「{row.Label}」。");
        });
    }

    private void OnAddConstraint(object? sender, RoutedEventArgs e) =>
        _ = ShowPairRuleDialogAsync();

    private void OnFilterConstraints(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string filter && !string.IsNullOrEmpty(filter))
            ViewModel.Constraints.ActiveFilter = filter;
    }

    private async void OnClearAllConstraints(object? sender, RoutedEventArgs e)
    {
        var count = ViewModel.Constraints.TotalRuleCount;
        if (count == 0) return;

        if (!await ConfirmDialog.ShowAsync(
                this, "清空全部排座规则？",
                $"将移除 {count} 条锁定、互斥、同桌、避开与区域规则，可以撤销。",
                "清空规则", "取消", danger: true))
            return;

        ViewModel.ClearAllConstraints();
    }

    private async void OnClearConstraintsMemory(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDialog.ShowAsync(
                this, "清除本机约束记忆？",
                "只删除本机保存的该班级约束记忆，不影响当前屏幕上的规则。下次修改约束会重新自动记忆。",
                "清除记忆", "取消", danger: false))
            return;

        ViewModel.ClearConstraintsMemory();
    }

    private void OnToggleIssues(object? sender, RoutedEventArgs e) =>
        ViewModel.Constraints.IssuesExpanded = !ViewModel.Constraints.IssuesExpanded;

    private async Task ShowQuickSwapAsync(SeatCellViewModel seat)
    {
        if (seat.IsEmpty)
        {
            ViewModel.SetStatus("这个座位是空的，双击有人的座位可以快速换人。", true);
            return;
        }

        var dialog = new QuickSwapWindow(ViewModel, seat);
        await dialog.ShowDialog(this);
        if (dialog.Applied) RefreshAll();
    }

    private void RefreshAll()
    {
        ViewModel.RefreshSeatVisualsPublic();
        ViewModel.RefreshStudentsPublic();
    }

    private async void OnExportPptx(object? sender, RoutedEventArgs e)
    {
        var path = await PickSaveAsync("导出 PPTX 幻灯片", SafeFileName(".pptx"), ".pptx",
            new FilePickerFileType("PowerPoint 幻灯片") { Patterns = new[] { "*.pptx" } });
        if (path is null) return;
        if (IsSamePath(path, _rosterPath))
        {
            ViewModel.SetStatus("导出路径不能覆盖已导入的名单文件。", true);
            return;
        }

        ViewModel.BeginBusy("正在导出 PPTX…", "生成 16:9 单页幻灯片，文件只写在本机。");
        try
        {
            var document = ViewModel.ComposeDocument();
            await Task.Run(() => SeatChartPptxExporter.Export(document, path));
            ViewModel.SetStatus($"已导出 PPTX：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            Report(ex, "导出 PPTX 失败");
        }
        finally
        {
            ViewModel.EndBusy();
        }
    }

    private void OnProjection(object? sender, RoutedEventArgs e)
    {
        SetRemoteProjection(true);
    }

    public bool IsProjecting => _projectionWindow is { IsVisible: true };

    public string SetRemoteView(bool studentView)
    {
        ViewModel.IsStudentView = studentView;
        _projectionWindow?.RefreshChart();
        return ViewModel.IsStudentView ? "student" : "teacher";
    }

    public bool SetRemoteProjection(bool on)
    {
        if (on)
        {
            if (_projectionWindow is { IsVisible: true } existing)
            {
                existing.RefreshChart();
                existing.Activate();
                return true;
            }

            var window = new SeatProjectionWindow(ViewModel);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_projectionWindow, window))
                    _projectionWindow = null;
            };
            _projectionWindow = window;
            window.Show(this);
            return true;
        }

        if (_projectionWindow is { } current)
        {
            _projectionWindow = null;
            current.Close();
        }

        return false;
    }

    public void SetRemoteExam(bool on, int columns = 8)
    {
        if (on)
        {
            if (!ViewModel.HasStudents)
                throw new InvalidOperationException("当前归位未导入学生名单，无法进入考场模式。");
            var maxColumns = Math.Clamp(columns, 4, 8);
            ViewModel.EnterExamMode(new ExamLayoutOptions(maxColumns, true));
        }
        else if (ViewModel.IsExamMode)
        {
            ViewModel.LeaveExamMode();
        }

        _projectionWindow?.RefreshChart();
    }

    /// <summary>集控只读摘要：仅返回数量与几何信息，绝不含学生姓名。</summary>
    public (
        bool IsExam,
        string View,
        int StudentCount,
        int AssignedCount,
        int SeatCount,
        int Groups,
        int Rows,
        int Columns,
        bool Projecting,
        string Title) ReadRemoteSummary()
    {
        var layout = ViewModel.CurrentLayoutPublic;
        return (
            ViewModel.IsExamMode,
            ViewModel.IsStudentView ? "student" : "teacher",
            ViewModel.StudentCount,
            ViewModel.AssignedCount,
            ViewModel.SeatCount,
            layout.Groups,
            layout.Rows,
            layout.Columns,
            IsProjecting,
            ViewModel.Title ?? string.Empty);
    }

    private void OnTogglePin(object? sender, RoutedEventArgs e) => ViewModel.ToggleSelectedSeatPin();

    private sealed class StudentPickerOption
    {
        public required StudentViewModel Student { get; init; }
        public required string Display { get; init; }
        public override string ToString() => Display;
    }

    /// <summary>
    /// 一个「搜索框 + 过滤下拉」的学生选择位。
    /// 直接持有 StudentViewModel，避免同名学生按姓名反查时串人。
    /// </summary>
    private (ComboBox Picker, TextBox Search) BuildStudentPicker()
    {
        static StudentPickerOption Wrap(StudentViewModel student) => new()
        {
            Student = student,
            Display = string.IsNullOrWhiteSpace(student.Model.Number)
                ? student.Name
                : $"{student.Name}（{student.Model.Number}）",
        };

        var picker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = ViewModel.AllStudents.Select(Wrap).ToList(),
        };
        picker.Classes.Add("field");

        var search = new TextBox
        {
            PlaceholderText = "姓名或拼音首字母筛选，如 ZS",
            Margin = new Thickness(0, 0, 0, 4),
        };
        search.Classes.Add("field");

        search.TextChanged += (_, _) =>
        {
            var keyword = search.Text?.Trim() ?? string.Empty;
            var currentId = (picker.SelectedItem as StudentPickerOption)?.Student.Id;
            var items = (keyword.Length == 0
                    ? ViewModel.AllStudents
                    : ViewModel.FindStudents(keyword, limit: 24))
                .Select(Wrap)
                .ToList();

            picker.ItemsSource = items;
            if (items.Count == 0) return;
            var matchIdx = currentId is Guid id ? items.FindIndex(o => o.Student.Id == id) : -1;
            picker.SelectedIndex = matchIdx >= 0 ? matchIdx : 0;
        };

        return (picker, search);
    }

    /// <summary>添加互斥 / 同桌 / 上期同桌避开规则：双栏学生卡 + 三模式卡片 + 实时预览 + 连续添加。</summary>
    private async Task ShowPairRuleDialogAsync()
    {
        if (ViewModel.StudentCount < 2)
        {
            ViewModel.SetStatus("名单里至少要有两位学生才能添加配对规则。", true);
            return;
        }

        var dialog = new Window
        {
            Title = "添加排座规则",
            Width = 540,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = DialogPaper,
        };

        var (first, firstSearch) = BuildStudentPicker();
        var (second, secondSearch) = BuildStudentPicker();
        if (ViewModel.SelectedStudent is { } selected && first.ItemsSource is System.Collections.Generic.List<StudentPickerOption> initItems)
        {
            var idx = initItems.FindIndex(o => o.Student.Id == selected.Id);
            if (idx >= 0) first.SelectedIndex = idx;
        }
        else if (first.ItemCount > 0)
        {
            first.SelectedIndex = 0;
        }
        if (second.ItemCount > 1)
            second.SelectedIndex = first.SelectedIndex == 0 ? 1 : 0;

        var selectedKind = PairRuleKind.Mutex;
        var addedCount = 0;

        var opBadgeText = new TextBlock
        {
            Text = "↔",
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            Foreground = DialogTerracotta,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var opBadge = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(999),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 18, 0, 0),
            Child = opBadgeText,
        };

        var previewBorder = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8),
        };
        var previewText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var previewSub = new TextBlock
        {
            FontSize = 10,
            Foreground = DialogMuted,
            TextWrapping = TextWrapping.Wrap,
        };
        previewBorder.Child = new StackPanel { Spacing = 2, Children = { previewText, previewSub } };

        var feedback = new TextBlock
        {
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };

        static (IBrush Bg, IBrush Border, IBrush Fg, string Symbol, string Title, string Hint, string PreviewDesc) KindTheme(PairRuleKind kind) => kind switch
        {
            PairRuleKind.Deskmate => (
                new SolidColorBrush(Color.Parse("#EFF4EC")),
                new SolidColorBrush(Color.Parse("#B9CFAF")),
                new SolidColorBrush(Color.Parse("#446038")),
                "=", "必须同桌", "坐同一张双人桌", "硬约束 · 两人坐同一张双人桌"),
            PairRuleKind.AvoidDeskmate => (
                new SolidColorBrush(Color.Parse("#FBF3E6")),
                new SolidColorBrush(Color.Parse("#E2C594")),
                new SolidColorBrush(Color.Parse("#8A5A17")),
                "≠", "上期同桌", "尽量不重复安排", "软约束 · 尽量避免再次同桌"),
            _ => (
                new SolidColorBrush(Color.Parse("#F7E8E5")),
                new SolidColorBrush(Color.Parse("#E1B2A8")),
                new SolidColorBrush(Color.Parse("#8F3F2E")),
                "↔", "绝不相邻", "前后左右不挨着", "硬约束 · 前后左右都不相邻"),
        };

        Border BuildModeCard(PairRuleKind kind, Action onSelect)
        {
            var theme = KindTheme(kind);
            var titleBlock = new TextBlock
            {
                Text = $"{theme.Symbol} {theme.Title}",
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = DialogInk,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var hintBlock = new TextBlock
            {
                Text = theme.Hint,
                FontSize = 9.5,
                Foreground = DialogMuted,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            var card = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1.2),
                Padding = new Thickness(8, 9),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new StackPanel { Spacing = 3, Children = { titleBlock, hintBlock } },
                Tag = kind,
            };
            card.PointerPressed += (_, _) => onSelect();
            return card;
        }

        Border[] modeCards = Array.Empty<Border>();

        void RefreshPreview()
        {
            var theme = KindTheme(selectedKind);
            opBadge.Background = theme.Bg;
            opBadge.BorderBrush = theme.Border;
            opBadgeText.Text = theme.Symbol;
            opBadgeText.Foreground = theme.Fg;

            previewBorder.Background = theme.Bg;
            previewBorder.BorderBrush = theme.Border;
            previewText.Foreground = theme.Fg;

            foreach (var card in modeCards)
            {
                var isActive = card.Tag is PairRuleKind k && k == selectedKind;
                card.Background = isActive ? theme.Bg : DialogCard;
                card.BorderBrush = isActive ? theme.Border : DialogLine;
                if (card.Child is StackPanel sp && sp.Children[0] is TextBlock tb)
                    tb.Foreground = isActive ? theme.Fg : DialogInkSoft;
            }

            var a = (first.SelectedItem as StudentPickerOption)?.Student;
            var b = (second.SelectedItem as StudentPickerOption)?.Student;
            if (a is null || b is null)
            {
                previewText.Text = "请选择两位学生";
                previewSub.Text = theme.PreviewDesc;
            }
            else if (a.Id == b.Id)
            {
                previewText.Text = $"{a.Name} 不能与自己配对";
                previewSub.Text = "请在右侧改选另一位学生。";
            }
            else
            {
                var pair = SeatGrid.Core.Seating.StudentPair.Create(a.Id, b.Id);
                var existing = ViewModel.Constraints.Mutex.Contains(pair) ? "绝不相邻"
                    : ViewModel.Constraints.Deskmates.Contains(pair) ? "必须同桌"
                    : ViewModel.Constraints.AvoidDeskmates.Contains(pair) ? "上期同桌"
                    : null;
                previewText.Text = $"{a.Name}  {theme.Symbol}  {b.Name}";
                previewSub.Text = existing is null
                    ? theme.PreviewDesc
                    : $"{theme.PreviewDesc}（将覆盖原「{existing}」规则）";
            }
        }

        modeCards = new[]
        {
            BuildModeCard(PairRuleKind.Mutex, () => { selectedKind = PairRuleKind.Mutex; RefreshPreview(); }),
            BuildModeCard(PairRuleKind.Deskmate, () => { selectedKind = PairRuleKind.Deskmate; RefreshPreview(); }),
            BuildModeCard(PairRuleKind.AvoidDeskmate, () => { selectedKind = PairRuleKind.AvoidDeskmate; RefreshPreview(); }),
        };

        first.SelectionChanged += (_, _) => { feedback.IsVisible = false; RefreshPreview(); };
        second.SelectionChanged += (_, _) => { feedback.IsVisible = false; RefreshPreview(); };

        bool TryAddCurrentRule()
        {
            var a = (first.SelectedItem as StudentPickerOption)?.Student;
            var b = (second.SelectedItem as StudentPickerOption)?.Student;
            if (a is null || b is null)
            {
                feedback.Foreground = DialogTerracotta;
                feedback.Text = "请选择两名学生。";
                feedback.IsVisible = true;
                return false;
            }

            if (a.Id == b.Id)
            {
                feedback.Foreground = DialogTerracotta;
                feedback.Text = "不能和自己配对。";
                feedback.IsVisible = true;
                return false;
            }

            var theme = KindTheme(selectedKind);
            ViewModel.RecordWindowChange("添加规则", () =>
            {
                ViewModel.Constraints.AddPairRule(a, b, selectedKind);
                ViewModel.RefreshSeatVisualsPublic();
            });
            addedCount++;
            feedback.Foreground = new SolidColorBrush(Color.Parse("#446038"));
            feedback.Text = $"已添加：{a.Name} {theme.Symbol} {b.Name}（{theme.Title}）";
            feedback.IsVisible = true;
            RefreshPreview();
            return true;
        }

        var confirm = new Button
        {
            Content = "添加规则",
            IsDefault = true,
            Padding = new Thickness(16, 7),
            FontSize = 11.5,
        };
        confirm.Classes.Add("primary");

        var addMore = new Button
        {
            Content = "添加并继续",
            Padding = new Thickness(14, 7),
            FontSize = 11.5,
        };
        addMore.Classes.Add("ghost");

        var cancel = new Button
        {
            Content = "取消",
            IsCancel = true,
            Padding = new Thickness(14, 7),
            FontSize = 11.5,
        };
        cancel.Classes.Add("ghost");

        confirm.Click += (_, _) =>
        {
            if (TryAddCurrentRule()) dialog.Close();
        };
        addMore.Click += (_, _) =>
        {
            if (!TryAddCurrentRule()) return;
            secondSearch.Text = string.Empty;
            if (second.ItemCount > 1)
                second.SelectedIndex = (second.SelectedIndex + 1) % second.ItemCount;
            if ((second.SelectedItem as StudentPickerOption)?.Student.Id ==
                (first.SelectedItem as StudentPickerOption)?.Student.Id && second.ItemCount > 1)
                second.SelectedIndex = (second.SelectedIndex + 1) % second.ItemCount;
        };
        cancel.Click += (_, _) => dialog.Close();

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20), Spacing = 12 };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var heading = new TextBlock { Text = "添加排座规则", FontSize = 18 };
        heading.Classes.Add("section-title");
        var eyebrow = new TextBlock { Text = "PAIR RULE", FontSize = 9.5, Foreground = DialogMuted, VerticalAlignment = VerticalAlignment.Center };
        eyebrow.Classes.Add("eyebrow");
        Grid.SetColumn(eyebrow, 1);
        header.Children.Add(heading);
        header.Children.Add(eyebrow);
        root.Children.Add(header);

        var sub = new TextBlock { Text = "支持姓名与拼音首字母筛选；与锁定冲突时以锁定为准，规则会自动记忆并参与云同步。" };
        sub.Classes.Add("helper");
        root.Children.Add(sub);

        var pickersGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,*"),
            ColumnSpacing = 10,
        };
        Border BuildStudentCard(string caption, TextBox searchBox, ComboBox combo)
        {
            var lbl = new TextBlock { Text = caption };
            lbl.Classes.Add("field-label");
            return new Border
            {
                Background = DialogCard,
                BorderBrush = DialogLine,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 9),
                Child = new StackPanel { Spacing = 4, Children = { lbl, searchBox, combo } },
            };
        }

        var leftCard = BuildStudentCard("学生 A", firstSearch, first);
        var rightCard = BuildStudentCard("学生 B", secondSearch, second);
        Grid.SetColumn(opBadge, 1);
        Grid.SetColumn(rightCard, 2);
        pickersGrid.Children.Add(leftCard);
        pickersGrid.Children.Add(opBadge);
        pickersGrid.Children.Add(rightCard);
        root.Children.Add(pickersGrid);

        var modeLabel = new TextBlock { Text = "规则类型" };
        modeLabel.Classes.Add("field-label");
        root.Children.Add(modeLabel);

        var modeGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            ColumnSpacing = 8,
        };
        for (var i = 0; i < modeCards.Length; i++)
        {
            Grid.SetColumn(modeCards[i], i);
            modeGrid.Children.Add(modeCards[i]);
        }
        root.Children.Add(modeGrid);

        root.Children.Add(previewBorder);
        root.Children.Add(feedback);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 2, 0, 0),
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(addMore);
        buttons.Children.Add(confirm);
        root.Children.Add(buttons);

        RefreshPreview();
        dialog.Content = root;
        await dialog.ShowDialog(this);

        if (addedCount > 0)
            ViewModel.SetStatus(addedCount == 1 ? "已添加 1 条排座规则。" : $"已添加 {addedCount} 条排座规则。");
    }

    /// <summary>自定义排 / 组区域限制对话框。</summary>
    private async Task ShowZoneRuleDialogAsync()
    {
        var student = ViewModel.SelectedStudent;
        if (student is null)
        {
            ViewModel.SetStatus("先在左侧名单里选一名学生。", true);
            return;
        }

        var layout = ViewModel.CurrentLayoutPublic;
        var dialog = new Window
        {
            Title = $"区域限制 · {student.Name}",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = DialogPaper,
        };

        var allowRadio = new RadioButton { Content = "只允许坐在以下范围", IsChecked = true, FontSize = 11.5 };
        var denyRadio = new RadioButton { Content = "避开以下范围", FontSize = 11.5 };

        var scopeRow = new RadioButton { Content = "按排数范围", IsChecked = true, FontSize = 11.5 };
        var scopeGroup = new RadioButton { Content = "按小组", FontSize = 11.5 };

        var rowFromBox = new ComboBox { ItemsSource = Enumerable.Range(1, Math.Max(1, layout.Rows)).Select(i => $"第 {i} 排").ToList(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var rowToBox = new ComboBox { ItemsSource = Enumerable.Range(1, Math.Max(1, layout.Rows)).Select(i => $"第 {i} 排").ToList(), SelectedIndex = Math.Min(1, Math.Max(0, layout.Rows - 1)), HorizontalAlignment = HorizontalAlignment.Stretch };
        var groupBox = new ComboBox { ItemsSource = Enumerable.Range(1, Math.Max(1, layout.Groups)).Select(i => $"第 {i} 组").ToList(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        rowFromBox.Classes.Add("field");
        rowToBox.Classes.Add("field");
        groupBox.Classes.Add("field");

        var rowPanel = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*"), ColumnSpacing = 8 };
        rowPanel.Children.Add(rowFromBox);
        var dash = new TextBlock { Text = "至", FontSize = 11, Foreground = DialogMuted, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(dash, 1);
        Grid.SetColumn(rowToBox, 2);
        rowPanel.Children.Add(dash);
        rowPanel.Children.Add(rowToBox);

        var groupPanel = new StackPanel { Spacing = 4, IsVisible = false };
        groupPanel.Children.Add(groupBox);

        scopeRow.IsCheckedChanged += (_, _) =>
        {
            var isRow = scopeRow.IsChecked == true;
            rowPanel.IsVisible = isRow;
            groupPanel.IsVisible = !isRow;
        };

        var confirm = new Button { Content = "应用限制", IsDefault = true, Padding = new Thickness(16, 7), FontSize = 11.5 };
        confirm.Classes.Add("primary");
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(14, 7), FontSize = 11.5 };
        cancel.Classes.Add("ghost");

        confirm.Click += (_, _) =>
        {
            var isAllow = allowRadio.IsChecked == true;
            SeatGrid.Core.Seating.SeatRect rect;
            string desc;
            if (scopeRow.IsChecked == true)
            {
                var r0 = Math.Min(Math.Max(0, rowFromBox.SelectedIndex), Math.Max(0, rowToBox.SelectedIndex));
                var r1 = Math.Max(Math.Max(0, rowFromBox.SelectedIndex), Math.Max(0, rowToBox.SelectedIndex));
                rect = SeatGrid.Core.Seating.SeatRect.RowBand(layout, r0, r1);
                desc = (isAllow ? "限 " : "避开 ") + (r0 == r1 ? $"第{r0 + 1}排" : $"第{r0 + 1}–{r1 + 1}排");
            }
            else
            {
                var g = Math.Max(0, groupBox.SelectedIndex);
                rect = SeatGrid.Core.Seating.SeatRect.GroupBand(layout, g);
                desc = (isAllow ? "限 " : "避开 ") + $"第{g + 1}组";
            }

            ViewModel.SetSelectedStudentZoneRect(isAllow ? rect : null, isAllow ? null : rect, desc);
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20), Spacing = 10 };
        var heading = new TextBlock { Text = $"区域限制 · {student.Name}", FontSize = 17 };
        heading.Classes.Add("section-title");
        root.Children.Add(heading);
        var helper = new TextBlock { Text = "区域只裁剪可选座位，不改变身高/视力/成绩排序。" };
        helper.Classes.Add("helper");
        root.Children.Add(helper);

        var modeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        modeRow.Children.Add(allowRadio);
        modeRow.Children.Add(denyRadio);
        root.Children.Add(modeRow);

        var scopeLbl = new TextBlock { Text = "限制维度" };
        scopeLbl.Classes.Add("field-label");
        root.Children.Add(scopeLbl);

        var scopeRowPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        scopeRowPanel.Children.Add(scopeRow);
        scopeRowPanel.Children.Add(scopeGroup);
        root.Children.Add(scopeRowPanel);

        root.Children.Add(rowPanel);
        root.Children.Add(groupPanel);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        btns.Children.Add(cancel);
        btns.Children.Add(confirm);
        root.Children.Add(btns);

        dialog.Content = root;
        await dialog.ShowDialog(this);
    }

    private void OnRotateLeft(object? sender, RoutedEventArgs e) => ViewModel.RotateGroups(-1);

    private void OnRotateRight(object? sender, RoutedEventArgs e) => ViewModel.RotateGroups(1);

    private void OnLeaveExam(object? sender, RoutedEventArgs e) => ViewModel.LeaveExamMode();

    private async void OnExamMode(object? sender, RoutedEventArgs e)
    {
        var options = await ShowExamDialogAsync();
        if (options is null) return;
        ViewModel.EnterExamMode(options);
    }

    /// <summary>考场模式设置：列数上限、座号顺序、落座顺序。</summary>
    private async Task<ExamLayoutOptions?> ShowExamDialogAsync()
    {
        var dialog = new Window
        {
            Title = "进入考场模式",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = DialogPaper,
        };

        ExamLayoutOptions? result = null;

        var serpentine = new RadioButton
        {
            Content = "座号蛇形（逐排往返）", IsChecked = true, FontSize = 11.5,
        };
        var byColumn = new RadioButton { Content = "座号按列（从上到下）", FontSize = 11.5 };
        var maxColumns = new NumericUpDown
        {
            Minimum = 4, Maximum = 12, Value = 8, Increment = 1,
        };
        maxColumns.Classes.Add("field");

        var confirm = new Button
        {
            Content = "进入考场",
            IsDefault = true,
            Padding = new Thickness(16, 7),
            FontSize = 11.5,
        };
        confirm.Classes.Add("primary");
        var cancel = new Button
        {
            Content = "取消",
            IsCancel = true,
            Padding = new Thickness(14, 7),
            FontSize = 11.5,
        };
        cancel.Classes.Add("ghost");

        confirm.Click += (_, _) =>
        {
            result = new ExamLayoutOptions(
                (int)(maxColumns.Value ?? 8),
                serpentine.IsChecked == true);
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20), Spacing = 10 };
        var examHeading = new TextBlock { Text = "进入考场模式", FontSize = 18 };
        examHeading.Classes.Add("section-title");
        panel.Children.Add(examHeading);
        panel.Children.Add(new TextBlock
        {
            Text = "会把当前座位换成单人桌标准考场：按人数自动算列数，座号依次编排。"
                   + "日常座位完整保留，点「返回日常座位」可一键还原。",
            FontSize = 12, Foreground = DialogInkSoft, TextWrapping = TextWrapping.Wrap, LineHeight = 19,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "考场模式下锁定、互斥、结对与区域限制不生效。",
            FontSize = 10.5, Foreground = DialogTerracotta, TextWrapping = TextWrapping.Wrap,
        });

        var orderLbl = new TextBlock { Text = "座号顺序" };
        orderLbl.Classes.Add("field-label");
        panel.Children.Add(orderLbl);
        panel.Children.Add(serpentine);
        panel.Children.Add(byColumn);

        var colLbl = new TextBlock { Text = "最多列数" };
        colLbl.Classes.Add("field-label");
        panel.Children.Add(colLbl);
        panel.Children.Add(maxColumns);

        // 桌椅搬运量：只给静态指引，不做路径动画。
        var movingHint = new TextBlock
        {
            FontSize = 10.5, Foreground = DialogMuted, TextWrapping = TextWrapping.Wrap, LineHeight = 17,
        };
        panel.Children.Add(movingHint);

        void UpdateMovingHint()
        {
            if (ViewModel.StudentCount == 0) return;
            var options = new ExamLayoutOptions((int)(maxColumns.Value ?? 8), serpentine.IsChecked == true);
            var plan = ViewModel.BuildMovingPlan(options);
            var head = $"预计：保留 {plan.KeepDesks} 张 · 搬出 {plan.MoveOutDesks} 张 · 补进 {plan.MoveInDesks} 张";
            movingHint.Text = head + "\n" + string.Join("\n", plan.Steps);
        }

        maxColumns.ValueChanged += (_, _) => UpdateMovingHint();
        serpentine.IsCheckedChanged += (_, _) => UpdateMovingHint();
        UpdateMovingHint();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8,
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        panel.Children.Add(buttons);

        dialog.Content = panel;
        await dialog.ShowDialog(this);
        return result;
    }

    private async void OnExportStickers(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsExamMode)
        {
            ViewModel.SetStatus("先进入考场模式，再导出桌贴。", true);
            return;
        }

        var dialog = new DeskStickerOptionsWindow(ViewModel.Title);
        var request = await dialog.ShowDialog<DeskStickerRequest?>(this);
        if (request is null) return;

        var path = await PickSaveAsync("导出考场桌贴", $"{SafeFileName("考场桌贴")}.pdf", ".pdf",
            new FilePickerFileType("PDF 文档") { Patterns = new[] { "*.pdf" } });
        if (path is null) return;

        if (IsSamePath(path, _rosterPath))
        {
            ViewModel.SetStatus("导出路径不能覆盖已导入的名单文件。", true);
            return;
        }

        ViewModel.BeginBusy("正在生成桌贴…", "按考场座号排 A4，通常几秒。");
        try
        {
            var document = ViewModel.BuildDeskStickers(request.ClassName, request.ExamRoom);
            var options = request.Options;
            await Task.Run(() => DeskStickerPdfExporter.Export(document, options, path));
            ViewModel.SetStatus($"已导出桌贴：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            Report(ex, "导出桌贴失败");
        }
        finally
        {
            ViewModel.EndBusy();
        }
    }

    // ----------------------------- 末尾增删与镜像 -----------------------------

    private void OnAppendRow(object? sender, RoutedEventArgs e) => ViewModel.AppendRow();
    private void OnAppendColumn(object? sender, RoutedEventArgs e) => ViewModel.AppendColumn();
    private void OnAppendGroup(object? sender, RoutedEventArgs e) => ViewModel.AppendGroup();

    private async void OnRemoveRow(object? sender, RoutedEventArgs e) => await RemoveTailAsync("row", "末排");
    private async void OnRemoveColumn(object? sender, RoutedEventArgs e) => await RemoveTailAsync("column", "末列");
    private async void OnRemoveGroup(object? sender, RoutedEventArgs e) => await RemoveTailAsync("group", "末组");

    private async Task RemoveTailAsync(string kind, string label)
    {
        var count = ViewModel.CountSeatsInTail(kind);
        var message = count > 0
            ? $"最后{label}有 {count} 名学生，删除后他们将退回未排（学生仍保留在名单里）。"
            : $"将删除最后{label}。";

        if (!await ConfirmDialog.ShowAsync(this, $"删除最后{label}？", message, $"删除{label}", "取消", danger: true))
            return;

        switch (kind)
        {
            case "row": ViewModel.RemoveLastRow(); break;
            case "column": ViewModel.RemoveLastColumn(); break;
            case "group": ViewModel.RemoveLastGroup(); break;
        }
    }

    private void OnMirrorColumns(object? sender, RoutedEventArgs e) => ViewModel.MirrorColumns();
    private void OnMirrorGroups(object? sender, RoutedEventArgs e) => ViewModel.MirrorGroups();

    // ----------------------------- 异形教室预设 -----------------------------

    private async void OnPresetUShape(object? sender, RoutedEventArgs e)
    {
        var canvas = SeatCanvasPresets.UShape(ViewModel.CurrentLayoutPublic);
        if (canvas is null)
        {
            ViewModel.SetStatus("U 型至少需要 3 组。", true);
            return;
        }

        if (!await ConfirmPresetAsync("应用 U 型布局", canvas)) return;
        ViewModel.ApplyCanvas(canvas, "已应用 U 型布局。");
    }

    private async void OnPresetIslands(object? sender, RoutedEventArgs e)
    {
        var canvas = SeatCanvasPresets.Islands(ViewModel.CurrentLayoutPublic);
        if (canvas is null)
        {
            ViewModel.SetStatus("多岛布局至少需要 4 组。", true);
            return;
        }

        if (!await ConfirmPresetAsync("应用多岛布局", canvas)) return;
        ViewModel.ApplyCanvas(canvas, "已应用多岛布局。");
    }

    private async void OnPresetStaggered(object? sender, RoutedEventArgs e)
    {
        var canvas = SeatCanvasPresets.StaggeredRows(ViewModel.CurrentLayoutPublic);
        if (canvas is null)
        {
            ViewModel.SetStatus("长短排至少需要 2 列。", true);
            return;
        }

        if (!await ConfirmPresetAsync("应用长短排布局", canvas)) return;
        ViewModel.ApplyCanvas(canvas, "已应用长短排布局。");
    }

    private async void OnPresetFrontFilled(object? sender, RoutedEventArgs e)
    {
        var canvas = SeatCanvasPresets.FrontFilled(ViewModel.CurrentLayoutPublic);
        if (canvas is null)
        {
            ViewModel.SetStatus("报告厅布局至少需要 3 排。", true);
            return;
        }

        if (!await ConfirmPresetAsync("应用报告厅布局", canvas)) return;
        ViewModel.ApplyCanvas(canvas, "已应用报告厅布局（后两排不坐人）。");
    }

    /// <summary>
    /// 预设会覆盖手工调的过道标记，所以要先说清楚。计数必须把**三类走廊与门窗**也算上：
    /// 只数 <c>DisabledSeats</c> 时，一张只有走廊 / 门窗的画布会被判成「空的」而静默覆盖。
    /// </summary>
    private async Task<bool> ConfirmPresetAsync(string title, SeatChartCanvas canvas)
    {
        var current = ViewModel.CurrentCanvas;
        var aisles = current.DisabledSeats.Count;
        var corridors = current.RowCorridors.Count(c => c > 0) +
                        current.ColumnCorridors.Count(c => c > 0) +
                        current.GroupCorridors.Count(c => c > 0);
        var doors = current.Doors.Length;
        var existing = aisles + corridors + doors;
        if (existing == 0) return true;

        var parts = new List<string>();
        if (aisles > 0) parts.Add($"{aisles} 处过道标记");
        if (corridors > 0) parts.Add($"{corridors} 条走廊");
        if (doors > 0) parts.Add($"{doors} 处门窗");

        return await ConfirmDialog.ShowAsync(
            this, title,
            $"这会替换当前画布上的 {string.Join("、", parts)}。",
            title, "取消", danger: true);
    }

    // ----------------------------- 区域限制 -----------------------------

    private void OnZoneFrontTwo(object? sender, RoutedEventArgs e) =>
        ViewModel.SetSelectedStudentZone(frontRows: 2, avoidBackRows: null);

    private void OnZoneFrontThree(object? sender, RoutedEventArgs e) =>
        ViewModel.SetSelectedStudentZone(frontRows: 3, avoidBackRows: null);

    private void OnZoneAvoidBackTwo(object? sender, RoutedEventArgs e) =>
        ViewModel.SetSelectedStudentZone(frontRows: null, avoidBackRows: 2);

    private void OnZoneClear(object? sender, RoutedEventArgs e) =>
        ViewModel.SetSelectedStudentZone(frontRows: null, avoidBackRows: null);

    private void OnZoneCustom(object? sender, RoutedEventArgs e) =>
        _ = ShowZoneRuleDialogAsync();

    private void OnResetStyle(object? sender, RoutedEventArgs e) => ViewModel.ResetStyle();

    private void OnShiftLeft(object? sender, RoutedEventArgs e) => ViewModel.ShiftAllSeats(-1, 0);

    private void OnShiftRight(object? sender, RoutedEventArgs e) => ViewModel.ShiftAllSeats(1, 0);

    private void OnShiftUp(object? sender, RoutedEventArgs e) => ViewModel.ShiftAllSeats(0, -1);

    private void OnShiftDown(object? sender, RoutedEventArgs e) => ViewModel.ShiftAllSeats(0, 1);

    // ----------------------------- 预览 / 打印 / 导出 -----------------------------

    private async void OnPreview(object? sender, RoutedEventArgs e)
    {
        ViewModel.BeginBusy("正在生成预览…", "按当前排座与配色渲染座位表，稍等片刻。");
        try
        {
            var document = ViewModel.ComposeDocument();
            var path = await Task.Run(() => SeatChartRenderer.RenderPngToTemp(document, 2.0));
            var preview = new SeatPreviewWindow(path, ViewModel.Title, ViewModel.SeatStats);
            await preview.ShowDialog(this);
            ViewModel.SetStatus("预览已生成，导出图片会得到同一张图。");
        }
        catch (Exception ex)
        {
            Report(ex, "生成预览失败");
        }
        finally
        {
            ViewModel.EndBusy();
        }
    }

    private async void OnPrint(object? sender, RoutedEventArgs e)
    {
        ViewModel.BeginBusy("正在生成 PDF…", "把座位表渲染成高分辨率图并排进 A4，通常几秒。");
        try
        {
            var document = ViewModel.ComposeDocument();
            var directory = Path.Combine(Path.GetTempPath(), "TeachCraft", "SeatGrid");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, SafeFileName("-打印.pdf"));
            await Task.Run(() => SeatChartRenderer.RenderPdf(document, path));

            // 渲染成功与「唤起阅读器失败」必须分开报：
            // 没装 PDF 阅读器的新系统上，PDF 其实已经生成在临时目录里，
            // 旧实现说「生成打印文件失败」，老师重试永远失败，也永远拿不到那个文件（P3-16）。
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                ViewModel.SetStatus("已生成打印 PDF，请在打开的阅读器里打印。");
            }
            catch (Exception)
            {
                ViewModel.SetStatus(
                    "PDF 已生成，但没有找到能打开它的程序，请手动打开该文件。", true);
            }
        }
        catch (Exception ex)
        {
            Report(ex, "生成打印文件失败");
        }
        finally
        {
            ViewModel.EndBusy();
        }
    }

    private async void OnExportImage(object? sender, RoutedEventArgs e)
    {
        var path = await PickSaveAsync("导出座位表图片", SafeFileName(".png"), ".png",
            new FilePickerFileType("PNG 图片") { Patterns = new[] { "*.png" } });
        if (path is null) return;
        if (IsSamePath(path, _rosterPath))
        {
            ViewModel.SetStatus("导出路径不能覆盖已导入的名单文件。", true);
            return;
        }

        ViewModel.BeginBusy("正在导出图片…", "按当前排座渲染 PNG，文件只写在本机。");
        try
        {
            var document = ViewModel.ComposeDocument();
            await Task.Run(() => SeatChartRenderer.RenderPng(document, path, 2.0));
            ViewModel.SetStatus($"已导出图片：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            Report(ex, "导出图片失败");
        }
        finally
        {
            ViewModel.EndBusy();
        }
    }

    private async void OnExportExcel(object? sender, RoutedEventArgs e)
    {
        var path = await PickSaveAsync("导出座位表 Excel", SafeFileName(".xlsx"), ".xlsx",
            new FilePickerFileType("Excel 工作簿") { Patterns = new[] { "*.xlsx" } });
        if (path is null) return;
        if (IsSamePath(path, _rosterPath))
        {
            ViewModel.SetStatus("导出路径不能覆盖已导入的名单文件。", true);
            return;
        }

        ViewModel.BeginBusy("正在导出 Excel…", "写入座位表与名单两页，文件只写在本机。");
        try
        {
            var document = ViewModel.ComposeDocument();
            var assignments = ViewModel.GetCoreAssignments();
            var students = ViewModel.GetModels();
            var constraints = ViewModel.GetCoreConstraints();
            var rosterPath = _rosterPath ?? string.Empty;
            await Task.Run(() => SeatChartExcelExporter.ExportSeatChart(
                document, assignments, students, path, rosterPath, constraints));
            ViewModel.SetStatus($"已导出 Excel：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            Report(ex, "导出 Excel 失败");
        }
        finally
        {
            ViewModel.EndBusy();
        }
    }

    private async void OnExportConfig(object? sender, RoutedEventArgs e)
    {
        // 考场是独立快照（AGENTS 第六节）：它的单组单人桌布局不是日常布局，写进 SeatGrid Config v1
        // 只会在导回时被夹成日常布局、后排学生整片「超出布局」。与其产出一份骗人的配置，
        // 不如直接说清楚——老师要的是一条能导回来的路，而考场快照只需要座位表本身。
        if (ViewModel.IsExamMode)
        {
            ViewModel.SetStatus("考场模式下不导出配置：考场是独立快照，不能导回日常座位。"
                                + "要保存日常座位请先点「返回日常座位」；考场用「导出 Excel / 导出图片」。", true);
            return;
        }

        var path = await PickSaveAsync("导出座位配置", SafeFileName("-配置.xlsx"), ".xlsx",
            new FilePickerFileType("Excel 工作簿") { Patterns = new[] { "*.xlsx" } });
        if (path is null) return;
        if (IsSamePath(path, _rosterPath))
        {
            ViewModel.SetStatus("配置路径不能覆盖已导入的名单文件。", true);
            return;
        }

        ViewModel.BeginBusy("正在导出配置…", "保存当前名单、座位设置与排座约束，便于以后导回。");
        try
        {
            var snapshot = ViewModel.BuildConfigSnapshot();
            await Task.Run(() => SeatGridConfigIO.Export(
                path, snapshot.Settings, snapshot.Students, snapshot.Assignments, snapshot.Constraints));
            var ruleCount = ViewModel.Constraints.TotalRuleCount;
            var mentorNote = snapshot.Settings.MentorEnabled ? "、含导师制" : string.Empty;
            var detail = ruleCount > 0
                ? $"（含 {ruleCount} 条排座约束{mentorNote}）"
                : snapshot.Settings.MentorEnabled ? "（含导师制）" : string.Empty;
            ViewModel.SetStatus($"已导出配置{detail}：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            Report(ex, "导出配置失败");
        }
        finally
        {
            ViewModel.EndBusy();
        }
    }

    private async void OnImportConfig(object? sender, RoutedEventArgs e)
    {
        var path = await PickOpenAsync("导入座位配置", new FilePickerFileType("座位配置或导出的座位表")
        {
            Patterns = new[] { "*.xlsx" },
        });
        if (path is null) return;

        if (ViewModel.StudentCount > 0 && !await ConfirmDialog.ShowAsync(
                this, "导入配置会替换当前排座",
                $"当前名单（{ViewModel.StudentCount} 人）与排座将被配置里的内容整体覆盖，且无法撤销。",
                "导入并覆盖", "取消", danger: true))
            return;

        ViewModel.BeginBusy("正在导入配置…", "读取配置里的名单、座位与版式并整体还原。");
        try
        {
            var config = await Task.Run(() => SeatGridConfigIO.Import(path));
            ViewModel.ApplyConfig(config);
            ClearLastDocument();

            // 导入的配置文件也是「已导入的来源」：导出不得覆盖它（与「导入名单」入口对齐，
            // 四条 IsSamePath 守卫都读这个字段）。
            _rosterPath = path;
        }
        catch (Exception ex)
        {
            Report(ex, "导入配置失败");
        }
        finally
        {
            ViewModel.EndBusy();
        }
    }

    // ----------------------------- 云端存档 -----------------------------

    private void OnCloudRoster(object? sender, RoutedEventArgs e)
    {
        if (_cloud is null || !ViewModel.CanUseCloud) return;
        var fields = ViewModel.LinkedFields;
        var suggested = SeatGridRosterName.Suggest(ViewModel.ImportSource, ViewModel.Title);
        // 这里不能按已关联字段预投影：勾选框在 RosterFieldSelectionWindow 里才最终决定，
        // 提前置空会让后来勾选的字段再也恢复不回来。传全字段，由 SaveAsync 唯一投影。
        var allFields = new SeatGridRosterFields(true, true, true, true, true);
        var initialDocument = ViewModel.HasLinkedRoster && !ViewModel.IsExamMode
            ? TryBuildCloudDocumentOrNull()
            : null;
        SeatGridCloudWindow.OpenRosters(
            _cloud, this,
            SeatGridRosterProjection.FromStudents(ViewModel.GetModels(), allFields),
            fields, suggested,
            OnRosterUploaded,
            pick => _ = ApplyPickedRosterAsync(pick),
            initialDocument,
            TryBuildCloudDocumentOrNull,
            _lastDocumentId,
            _lastDocumentRevision,
            OnDocumentSaved,
            pull => _ = ApplyPickedDocumentAsync(pull),
            OnCloudDocumentDeleted,
            ViewModel.LinkedRosterId,
            OnCloudRosterDeleted);
    }

    private async void OnCloudDocument(object? sender, RoutedEventArgs e)
    {
        if (_cloud is null || !ViewModel.CanUseCloud) return;
        if (ViewModel.IsExamMode)
        {
            await ConfirmDialog.ShowAsync(
                this, "考场快照不能上传云端", SeatGridCloudWindow.ExamSnapshotBlockedMessage,
                "知道了", "关闭", danger: false);
            return;
        }
        try
        {
            // 未关联名单时允许打开「座位表」页签拉取云端座位表；考场态已在上面提前拦下。
            var documentName = SeatGridViewModel.ResolveCloudDocumentName(ViewModel.Title, ViewModel.LinkedRosterName);
            var document = ViewModel.HasLinkedRoster
                ? ViewModel.BuildCloudDocument(documentName)
                : null;
            var allFields = new SeatGridRosterFields(true, true, true, true, true);
            var students = ViewModel.StudentCount > 0
                ? SeatGridRosterProjection.FromStudents(ViewModel.GetModels(), allFields)
                : null;
            var suggested = SeatGridRosterName.Suggest(ViewModel.ImportSource, ViewModel.Title);
            SeatGridCloudWindow.OpenDocuments(
                _cloud, this, document, _lastDocumentId, _lastDocumentRevision,
                OnDocumentSaved,
                pull => _ = ApplyPickedDocumentAsync(pull),
                students,
                ViewModel.LinkedFields,
                suggested,
                OnRosterUploaded,
                pick => _ = ApplyPickedRosterAsync(pick),
                TryBuildCloudDocumentOrNull,
                OnCloudDocumentDeleted,
                ViewModel.LinkedRosterId,
                OnCloudRosterDeleted);
        }
        catch (Exception ex)
        {
            Report(ex, "准备云端座位表失败");
            // 状态栏那一行太不起眼，前置条件不满足时用户会以为按钮没反应；补一个模态弹窗说明原因。
            await ConfirmDialog.ShowAsync(this, "准备云端座位表失败", ErrorText.Describe(ex, "准备云端座位表"), "知道了", "关闭", danger: false);
        }
    }

    private SeatGridCloudDocument? TryBuildCloudDocumentOrNull()
    {
        if (ViewModel.IsExamMode || !ViewModel.HasLinkedRoster) return null;
        try
        {
            var documentName = SeatGridViewModel.ResolveCloudDocumentName(ViewModel.Title, ViewModel.LinkedRosterName);
            return ViewModel.BuildCloudDocument(documentName);
        }
        catch (SeatGridException)
        {
            return null;
        }
    }

    private void OnAutoSyncDocumentSaved(string documentId, int revision)
    {
        _lastDocumentId = documentId;
        _lastDocumentRevision = revision;
    }

    private void OnRosterUploaded(SeatGridRosterEntry entry)
    {
        // 初次建立名单关联或切换到另一份共享名单时，清掉旧座位表文档身份，
        // 避免拿上一份班级的文档 ID 去覆写别的班或撞 NotFound 死锁。
        if (string.IsNullOrEmpty(ViewModel.LinkedRosterId)
            || !string.Equals(ViewModel.LinkedRosterId, entry.RosterId, StringComparison.Ordinal))
        {
            ClearLastDocument();
        }

        ViewModel.LinkSharedRoster(entry.RosterId, entry.Name, entry.Version, entry.Fields);
        ViewModel.SetStatus($"已上传并关联共享名单「{entry.Name}」v{entry.Version}。");
    }

    private void OnDocumentSaved(SeatGridCloudSaveResult result)
    {
        _lastDocumentId = result.Entry.Id;
        _lastDocumentRevision = result.Entry.Revision;
        ViewModel.SetStatus($"已上传座位表「{result.Entry.Name}」v{result.Entry.Revision}。");
    }

    private void OnCloudDocumentDeleted(string deletedId)
    {
        if (string.Equals(_lastDocumentId, deletedId, StringComparison.Ordinal))
            ClearLastDocument();
    }

    private void OnCloudRosterDeleted(string deletedId)
    {
        if (!SeatGridCloudWindow.ShouldClearRosterLink(deletedId, ViewModel.LinkedRosterId)) return;
        ViewModel.ClearRosterLink();
        ViewModel.SetStatus(SeatGridCloudWindow.RosterDeletedLinkClearedMessage);
    }

    private void ClearLastDocument()
    {
        _lastDocumentId = null;
        _lastDocumentRevision = 0;
        _cloud?.RememberDocument(null, 0);
    }

    private void OnOpenCloudAccount(object? sender, RoutedEventArgs e) => _cloud?.OpenAccountSettings(this);

    private async Task ApplyPickedRosterAsync(SeatGridRosterPick pick)
    {
        try
        {
            if (ViewModel.StudentCount > 0 && !await ConfirmDialog.ShowAsync(
                    this, "拉取共享名单会替换当前名单",
                    $"当前 {ViewModel.StudentCount} 人名单与排座将被「{pick.Name}」整体覆盖，且无法撤销。",
                    "拉取并替换", "取消", danger: true))
                return;

            ClearLastDocument();
            ViewModel.ApplySharedRoster(pick);
        }
        catch (Exception ex)
        {
            Report(ex, "应用共享名单失败");
            await ConfirmDialog.ShowAsync(this, "应用共享名单失败", ErrorText.Describe(ex, "应用共享名单"), "知道了", "关闭", danger: false);
        }
    }

    private async Task ApplyPickedDocumentAsync(SeatGridCloudPull pull)
    {
        try
        {
            if (ViewModel.StudentCount > 0 && !await ConfirmDialog.ShowAsync(
                    this, "拉取云端座位表会替换当前排座",
                    $"当前 {ViewModel.StudentCount} 人名单与排座将被「{pull.Document.Name}」整体覆盖，且无法撤销。",
                    "拉取并替换", "取消", danger: true))
                return;

            ViewModel.ApplyCloudDocument(
                pull.Document, pull.LatestRoster ?? pull.SnapshotRoster, pull.LatestRoster is null, pull.Warnings);
            _lastDocumentId = pull.DocumentId;
            _lastDocumentRevision = pull.Revision;
            _cloud?.RememberDocument(pull.DocumentId, pull.Revision);
        }
        catch (Exception ex)
        {
            Report(ex, "还原云端座位表失败");
            await ConfirmDialog.ShowAsync(this, "还原云端座位表失败", ErrorText.Describe(ex, "还原云端座位表"), "知道了", "关闭", danger: false);
        }
    }

    // ----------------------------- 文件选择 -----------------------------

    private async Task<string?> PickOpenAsync(string title, FilePickerFileType fileType)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = new[] { fileType },
        });

        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    private async Task<string?> PickSaveAsync(
        string title,
        string suggestedName,
        string extension,
        FilePickerFileType fileType)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = extension.TrimStart('.'),
            FileTypeChoices = new[] { fileType },
            ShowOverwritePrompt = true,
        });

        return file?.TryGetLocalPath();
    }

    private string SafeFileName(string suffix)
    {
        var title = string.IsNullOrWhiteSpace(ViewModel.Title) ? "座位表" : ViewModel.Title.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars())
            title = title.Replace(invalid, '-');

        return title + suffix;
    }

    private static bool IsSamePath(string path, string? other)
    {
        if (string.IsNullOrWhiteSpace(other)) return false;

        try
        {
            return string.Equals(
                Path.GetFullPath(path),
                Path.GetFullPath(other),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void Report(Exception ex, string prefix)
    {
        // 业务异常由抛出方给出人话，原样透传；其余交给 ErrorText 网关，
        // 不把 CLR / IO 原文（含路径与堆栈措辞）抛到界面上。
        // 调用方的 prefix 已经带「失败」（如「导入名单失败」），而 ErrorText.Describe
        // 自己会补「失败：」，先摘掉尾部再交过去，否则会出现「导入名单失败失败：…」。
        var action = prefix.EndsWith("失败", StringComparison.Ordinal)
            ? prefix[..^2]
            : prefix;
        ViewModel.SetStatus(ErrorText.Describe(ex, action), true);
    }
}
