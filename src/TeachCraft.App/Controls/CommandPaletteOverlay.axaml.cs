using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Reactive;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.Shared;

namespace TeachCraft.App.Controls;

/// <summary>
/// 全局命令面板的界面层。只做三件事：把按键翻译成意图、让焦点进得来出得去、播一次极短的淡入。
///
/// 键位表由 <see cref="CommandPaletteKeyPolicy"/> 判定，状态机全在
/// <see cref="CommandPaletteViewModel"/> 里；这里不保存任何业务状态。
/// </summary>
public partial class CommandPaletteOverlay : UserControl
{
    private ComposingTextInputClient? _inputClient;
    private CommandPaletteViewModel? _hooked;

    public CommandPaletteOverlay()
    {
        InitializeComponent();

        // 可见性由代码驱动，绝不交给绑定：没有状态机时必须隐藏（见 CommandPaletteVisibilityPolicy）。
        IsVisible = false;

        // 隧道阶段先于查询框拿到按键：Enter / ↑↓ / Esc 不能先被文本框吃掉。
        AddHandler(KeyDownEvent, OnOverlayKeyDown, RoutingStrategies.Tunnel);

        // 输入法客户端在冒泡阶段才能看到最终值（文本框自己的处理在源元素上先跑）。
        AddHandler(
            InputElement.TextInputMethodClientRequestedEvent,
            OnTextInputMethodClientRequested,
            RoutingStrategies.Bubble,
            handledEventsToo: true);

        DataContextChanged += (_, _) => HookViewModel();

        // 不能在 AttachedToVisualTree 里 Focus()：那一刻 IsVisible 还是 false，焦点请求会被静默丢弃。
        this.GetObservable(IsVisibleProperty).Subscribe(new AnonymousObserver<bool>(visible =>
        {
            if (!visible) return;
            Dispatcher.UIThread.Post(() => QueryBox.Focus(), DispatcherPriority.Input);
            PlayEnter();
        }));
    }

    private CommandPaletteViewModel? ViewModel => DataContext as CommandPaletteViewModel;

    /// <summary>输入法是否正在组字（组字期间的 Enter / Esc 归输入法，不归面板）。</summary>
    public bool IsComposing => _inputClient?.IsComposing == true;

    private void HookViewModel()
    {
        if (_hooked is not null) _hooked.PropertyChanged -= OnViewModelPropertyChanged;
        _hooked = ViewModel;
        if (_hooked is not null) _hooked.PropertyChanged += OnViewModelPropertyChanged;
        UpdateVisibility();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CommandPaletteViewModel.IsOpen))
        {
            UpdateVisibility();
            return;
        }

        if (e.PropertyName == nameof(CommandPaletteViewModel.SelectedIndex))
            ScrollSelectedRowIntoView();
    }

    /// <summary>只有「接上了状态机」且「状态机说开着」才显示；其余一律隐藏。</summary>
    private void UpdateVisibility() =>
        IsVisible = CommandPaletteVisibilityPolicy.ShouldShow(_hooked is not null, _hooked?.IsOpen == true);

    private void ScrollSelectedRowIntoView()
    {
        if (ViewModel?.SelectedRow is not { } row) return;

        Dispatcher.UIThread.Post(() =>
        {
            var border = this.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("palette-row") && ReferenceEquals(b.Tag, row));
            border?.BringIntoView();
        }, DispatcherPriority.Render);
    }

    /// <summary>进场只做一次 140ms 淡入：面板是高频工具，不该有位移与缩放的排场。</summary>
    private void PlayEnter()
    {
        var card = PaletteCard;
        if (card is null) return;

        if (MotionPreference.ReduceMotion)
        {
            card.Opacity = 1;
            return;
        }

        card.Opacity = 0;
        Dispatcher.UIThread.Post(() => card.Opacity = 1, DispatcherPriority.Render);
    }

    private void OnOverlayKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm) return;

        var intent = CommandPaletteKeyPolicy.Decide(e.Key, e.KeyModifiers, IsComposing, vm.IsOpen);
        switch (intent)
        {
            case CommandPaletteKeyIntent.MoveUp:
                vm.MoveSelection(-1);
                e.Handled = true;
                break;
            case CommandPaletteKeyIntent.MoveDown:
                vm.MoveSelection(1);
                e.Handled = true;
                break;
            case CommandPaletteKeyIntent.Activate:
                _ = vm.ActivateAsync();
                e.Handled = true;
                break;
            case CommandPaletteKeyIntent.Close:
            case CommandPaletteKeyIntent.Toggle:
                vm.Close();
                e.Handled = true;
                break;
        }
    }

    private void OnBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        ViewModel?.Close();
        e.Handled = true;
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if ((sender as Border)?.Tag is not CommandPaletteRowViewModel row) return;

        _ = ViewModel?.ActivateAsync(row);
        e.Handled = true;
    }

    private void OnClearQueryClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ClearQuery();
        QueryBox.Focus();
        e.Handled = true;
    }

    private void OnShowAllAppsClick(object? sender, RoutedEventArgs e)
    {
        _ = ViewModel?.ShowAllAppsAsync();
        e.Handled = true;
    }

    private void OnTextInputMethodClientRequested(object? sender, TextInputMethodClientRequestedEventArgs e)
    {
        if (e.Client is null || e.Client is ComposingTextInputClient) return;

        _inputClient = new ComposingTextInputClient(e.Client);
        e.Client = _inputClient;
    }

    /// <summary>
    /// 输入法客户端的薄代理：原样转发全部成员，只额外记住「当前有没有组字串」。
    /// 面板靠它区分「组字时按 Enter = 上屏」与「没组字时按 Enter = 执行命令」。
    /// </summary>
    internal sealed class ComposingTextInputClient : TextInputMethodClient
    {
        private readonly TextInputMethodClient _inner;

        public ComposingTextInputClient(TextInputMethodClient inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));

            _inner.TextViewVisualChanged += (_, _) => RaiseTextViewVisualChanged();
            _inner.CursorRectangleChanged += (_, _) => RaiseCursorRectangleChanged();
            _inner.SurroundingTextChanged += (_, _) => RaiseSurroundingTextChanged();
            _inner.SelectionChanged += (_, _) => RaiseSelectionChanged();
            _inner.ResetRequested += (_, _) => RequestReset();
            _inner.InputPaneActivationRequested += (_, _) => RaiseInputPaneActivationRequested();
        }

        public bool IsComposing { get; private set; }

        public override Visual TextViewVisual => _inner.TextViewVisual;

        public override bool SupportsPreedit => _inner.SupportsPreedit;

        public override bool SupportsSurroundingText => _inner.SupportsSurroundingText;

        public override string SurroundingText => _inner.SurroundingText;

        public override Rect CursorRectangle => _inner.CursorRectangle;

        public override TextSelection Selection
        {
            get => _inner.Selection;
            set => _inner.Selection = value;
        }

        public override void SetPreeditText(string? preeditText)
        {
            IsComposing = !string.IsNullOrEmpty(preeditText);
            _inner.SetPreeditText(preeditText);
        }

        public override void SetPreeditText(string? preeditText, int? cursorPos)
        {
            IsComposing = !string.IsNullOrEmpty(preeditText);
            _inner.SetPreeditText(preeditText, cursorPos);
        }

        public override void ExecuteContextMenuAction(ContextMenuAction action) =>
            _inner.ExecuteContextMenuAction(action);
    }
}
