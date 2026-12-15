using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.Controls;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 全局唤起悬浮框的界面层。它只做四件事：把按键翻译成意图、让焦点进得来、
/// 按当前活动显示器落位、点外面或失焦时关掉自己。
///
/// 状态机全在 <see cref="GlobalSummonViewModel"/> 里，热键与守卫全在
/// <see cref="GlobalSummonController"/> 里；这里不保存任何业务状态，也不复用主窗口的视觉树。
/// </summary>
public partial class GlobalSummonWindow : Window
{
    private readonly GlobalSummonViewModel _viewModel;

    private CommandPaletteOverlay.ComposingTextInputClient? _inputClient;

    /// <summary>
    /// 设计器与走查用的隔离实例：假协调器 + 内存记录，不打开任何窗口、不联网、不写本机目录。
    /// </summary>
    public GlobalSummonWindow() : this(CreateIsolatedViewModel())
    {
    }

    public GlobalSummonWindow(GlobalSummonViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

        InitializeComponent();
        DataContext = _viewModel;

        // 隧道阶段先于输入框拿到按键：Enter / ↑↓ / Esc 不能先被文本框吃掉。
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        // 输入法客户端在冒泡阶段才能看到最终值（文本框自己的处理在源元素上先跑）。
        AddHandler(
            InputElement.TextInputMethodClientRequestedEvent,
            OnTextInputMethodClientRequested,
            RoutingStrategies.Bubble,
            handledEventsToo: true);

        Deactivated += OnDeactivated;
        _viewModel.Closed += OnViewModelClosed;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    public GlobalSummonViewModel ViewModel => _viewModel;

    /// <summary>隔离状态机：与真实入口同一份命令索引，但执行走假协调器。</summary>
    public static GlobalSummonViewModel CreateIsolatedViewModel()
    {
        var coordinator = new FakeAppWindowCoordinator();
        return new GlobalSummonViewModel(
            new CommandPaletteIndex(CommandPaletteProviders.CreateDefault(), coordinator),
            coordinator,
            coordinator.UsageStore);
    }

    /// <summary>输入法是否正在组字（组字期间的 Enter / Esc 归输入法）。</summary>
    public bool IsComposing => _inputClient?.IsComposing == true;

    /// <summary>把悬浮框摆到当前活动显示器上并打开；被守卫拦下时只显示原因。</summary>
    public void ShowForSummon(GlobalSummonRequestedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (_viewModel.IsOpen)
        {
            // 已经在场：不重置查询（老师可能正打到一半），只把它重新置前。
            Activate();
            Dispatcher.UIThread.Post(() => QueryBox.Focus(), DispatcherPriority.Input);
            return;
        }

        _viewModel.Open(args.BlockedReason);
        ApplyPlacement(args, estimated: true);

        if (!IsVisible) Show();
        Activate();

        // 不能在 Show 之前 Focus()：那一刻输入框还没进可视树，焦点请求会被静默丢弃。
        Dispatcher.UIThread.Post(() => QueryBox.Focus(), DispatcherPriority.Input);

        // 布局落定后按真实高度再钳一次：估高偏小时窗口会探出屏幕底边。
        Dispatcher.UIThread.Post(() => ApplyPlacement(args, estimated: false), DispatcherPriority.Loaded);
    }

    /// <summary>走查取证用的一行状态（含窗口尺寸）。</summary>
    public string DescribeState() =>
        $"open={_viewModel.IsOpen}; blocked={_viewModel.IsBlocked}; query={_viewModel.Query}; " +
        $"rows={_viewModel.Rows.Count}; local={_viewModel.Rows.Count(row => !row.IsAskAgent)}; " +
        $"ask_agent_row={_viewModel.HasAskAgentRow}; selected={_viewModel.SelectedIndex}; " +
        $"hint={(string.IsNullOrEmpty(_viewModel.HintText) ? "(空)" : _viewModel.HintText)}; " +
        $"window={Bounds.Width:0},{Bounds.Height:0}; position={Position.X},{Position.Y}; " +
        $"focused={(QueryBox.IsFocused ? "yes" : "no")}";

    /// <summary>把窗口渲染成 PNG，供设计走查使用。</summary>
    public void CaptureTo(string path, double scale = 1)
    {
        var pixelSize = new PixelSize(
            (int)Math.Max(1, Bounds.Width * scale),
            (int)Math.Max(1, Bounds.Height * scale));
        using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scale, 96 * scale));
        bitmap.Render(this);
        using var stream = File.Create(path);
        bitmap.Save(stream, new PngBitmapEncoderOptions());
    }

    private void ApplyPlacement(GlobalSummonRequestedEventArgs args, bool estimated)
    {
        var screen = ResolveScreen(args);
        if (screen is null) return;

        var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var area = screen.WorkingArea;
        var areaWidthDip = area.Width / scale;
        var areaHeightDip = area.Height / scale;

        Width = GlobalSummonPlacement.ResolveWidth(areaWidthDip);
        ResultsScroll.MaxHeight = GlobalSummonPlacement.ResolveMaxHeight(areaHeightDip);

        var height = estimated || Bounds.Height <= 1
            ? ResultsScroll.MaxHeight + 120
            : Bounds.Height;

        Position = GlobalSummonPlacement.Compute(area, scale, Width, height);
    }

    private Screen? ResolveScreen(GlobalSummonRequestedEventArgs args)
    {
        if (args.HasCursorPosition && Screens.ScreenFromPoint(new PixelPoint(args.CursorX, args.CursorY)) is { } byCursor)
            return byCursor;

        return Screens.Primary ?? Screens.ScreenFromWindow(this);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(GlobalSummonViewModel.SelectedIndex)) return;
        if (_viewModel.SelectedRow is not { } row) return;

        Dispatcher.UIThread.Post(() =>
        {
            var border = this.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("summon-row") && ReferenceEquals(b.Tag, row));
            border?.BringIntoView();
        }, DispatcherPriority.Render);
    }

    private void OnViewModelClosed(object? sender, GlobalSummonClosedEventArgs e)
    {
        if (IsVisible) Hide();
    }

    /// <summary>点外面 / 失焦即关：焦点还给召唤前的系统窗口（由控制器负责）。</summary>
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (!_viewModel.IsOpen) return;
        _viewModel.Close(commandTookFocus: false);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_viewModel.IsOpen) return;

        var intent = GlobalSummonKeyPolicy.Decide(e.Key, e.KeyModifiers, IsComposing);
        switch (intent)
        {
            case GlobalSummonKeyIntent.MoveUp:
                _viewModel.MoveSelection(-1);
                e.Handled = true;
                break;
            case GlobalSummonKeyIntent.MoveDown:
                _viewModel.MoveSelection(1);
                e.Handled = true;
                break;
            case GlobalSummonKeyIntent.PageUp:
                _viewModel.MovePage(-1);
                e.Handled = true;
                break;
            case GlobalSummonKeyIntent.PageDown:
                _viewModel.MovePage(1);
                e.Handled = true;
                break;
            case GlobalSummonKeyIntent.Activate:
                _ = _viewModel.ActivateAsync();
                e.Handled = true;
                break;
            case GlobalSummonKeyIntent.Close:
                _viewModel.Close(commandTookFocus: false);
                e.Handled = true;
                break;
        }
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if ((sender as Border)?.Tag is not GlobalSummonRowViewModel row) return;

        _ = _viewModel.ActivateAsync(row);
        e.Handled = true;
    }

    private void OnTextInputMethodClientRequested(object? sender, TextInputMethodClientRequestedEventArgs e)
    {
        if (e.Client is null || e.Client is CommandPaletteOverlay.ComposingTextInputClient) return;

        _inputClient = new CommandPaletteOverlay.ComposingTextInputClient(e.Client);
        e.Client = _inputClient;
    }
}
