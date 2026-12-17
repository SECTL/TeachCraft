using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TeachCraft.Shared;

namespace TeachCraft.App.Agent;

/// <summary>
/// 主界面「知微 Agent」本机工作台窗口。
/// 左栏专司会话导航，中栏聚焦对话与输入，右栏聚合记忆、任务与流程；所有命令在本地解析，不联网。
/// </summary>
public partial class AgentWindow : Window
{
    private readonly AgentViewModel _viewModel;

    public AgentWindow()
        : this(new AgentViewModel())
    {
    }

    public AgentWindow(AgentViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = _viewModel;
        WindowMotion.Attach(this);
        WindowFit.Clamp(this);
        SyncHomeLayout();
        _lastInspectorTab = _viewModel.ActiveInspectorTab;
        _wasInspectorOpen = _viewModel.IsInspectorOpen;
        _wasHoveredQuickModel = _viewModel.HasHoveredQuickModel;
        _wasBusy = _viewModel.IsBusy;
        _wasUndoAvailable = _viewModel.CanUndoLastToolAction;
        _wasHomeEmpty = _viewModel.IsHomeEmpty;
        _wasSidebarOpen = _viewModel.IsSidebarOpen;
        _wasRenamingSession = _viewModel.IsRenamingSession;
        UndoToolHost.IsVisible = _wasUndoAvailable;
        if (_wasHoveredQuickModel)
        {
            SyncHoverSpecContent();
            HoverSpecCard.IsHitTestVisible = true;
        }

        _viewModel.SetConfirmToolHandler(req => ConfirmDialog.ShowAsync(
            this,
            req.Title,
            req.Message,
            "确认执行",
            "取消",
            danger: req.IsDanger));

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.StreamingUpdated += OnStreamingUpdated;
        ConversationScroll.ScrollChanged += (_, _) => UpdateAutoFollowFromScroll();
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.StreamingUpdated -= OnStreamingUpdated;
            _viewModel.SetConfirmToolHandler(null);
            _viewModel.CancelGeneration();
            ResetHoverSpecCard();
            StopAllCopyFeedback();
        };
        Opened += (_, _) =>
        {
            ScrollToEnd();
            ComposerInput.Focus();
        };
    }

    private bool _autoFollowStream = true;
    private bool _allowCloseWhenBusy;
    private bool _confirmingClose;
    private DispatcherTimer? _hoverClearTimer;
    private AgentInspectorTab _lastInspectorTab;
    private bool _wasInspectorOpen;
    private bool _wasHoveredQuickModel;
    private bool _wasBusy;
    private bool _wasUndoAvailable;
    private bool _wasHomeEmpty;
    private bool _wasSidebarOpen;
    private bool _wasRenamingSession;
    private bool _scrollToBottomShown;
    private readonly Dictionary<Button, (string OriginalLabel, DispatcherTimer Timer)> _copyFeedback = new();

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowCloseWhenBusy || !_viewModel.IsBusy) return;

        e.Cancel = true;
        if (_confirmingClose) return;

        _confirmingClose = true;
        try
        {
            var confirmed = await ConfirmDialog.ShowAsync(
                this,
                "模型仍在生成回答",
                "现在关闭窗口会中止当前输出；已生成的片段仍会保留在会话中。确定停止并关闭吗？",
                "停止并关闭",
                "继续等待",
                danger: true);
            if (!confirmed) return;

            _allowCloseWhenBusy = true;
            _viewModel.CancelGeneration();
            Close();
        }
        finally
        {
            _confirmingClose = false;
        }
    }

    private void UpdateAutoFollowFromScroll()
    {
        var maxOffset = Math.Max(0, ConversationScroll.Extent.Height - ConversationScroll.Viewport.Height);
        var distanceFromBottom = maxOffset - ConversationScroll.Offset.Y;
        if (distanceFromBottom > 120)
            _autoFollowStream = false;
        else if (distanceFromBottom <= 48)
            _autoFollowStream = true;

        var shouldShowJump = !_viewModel.IsHomeEmpty && distanceFromBottom > 140;
        if (shouldShowJump != _scrollToBottomShown)
        {
            _scrollToBottomShown = shouldShowJump;
            if (shouldShowJump)
            {
                ScrollToBottomHost.IsVisible = true;
                AgentEntranceMotion.RunPopIn(ScrollToBottomHost, startOffsetX: 0, startScale: 0.94, responseSeconds: 0.14);
            }
            else
            {
                AgentEntranceMotion.RunPopOut(
                    ScrollToBottomHost,
                    toOffsetX: 0,
                    toScale: 0.94,
                    responseSeconds: 0.11,
                    () =>
                    {
                        if (!_scrollToBottomShown)
                            ScrollToBottomHost.IsVisible = false;
                    });
            }
        }
    }

    private void OnScrollToBottomClick(object? sender, RoutedEventArgs e)
    {
        _autoFollowStream = true;
        _scrollToBottomShown = false;
        AgentEntranceMotion.RunPopOut(
            ScrollToBottomHost,
            toOffsetX: 0,
            toScale: 0.94,
            responseSeconds: 0.11,
            () =>
            {
                if (!_scrollToBottomShown)
                    ScrollToBottomHost.IsVisible = false;
            });
        ScrollToEnd();
    }

    private void OnStreamingUpdated()
    {
        if (!_autoFollowStream) return;
        Dispatcher.UIThread.Post(() => ConversationScroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    internal void ScrollConversationToEndForAudit() => ConversationScroll.ScrollToEnd();

    public AgentViewModel ViewModel => _viewModel;

    /// <summary>
    /// 把一句话放进输入框并把光标停在末尾——**只预填，不发送**。
    /// 全局唤起框的「询问知微 Agent」走这里：老师确认之前不会产生任何请求，
    /// 模型是否联网仍由 Agent 设置里的开关决定。
    /// </summary>
    public void PrefillInput(string text)
    {
        _viewModel.Input = text ?? string.Empty;
        Dispatcher.UIThread.Post(() =>
        {
            ComposerInput.Focus();
            ComposerInput.CaretIndex = ComposerInput.Text?.Length ?? 0;
        }, DispatcherPriority.Input);
    }

    /// <summary>走查取证用的一行状态（含窗口尺寸）。</summary>
    public string DescribeState() => $"{_viewModel.DescribeState()}; window={Width:0},{Height:0}";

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

    internal bool CaptureFlyoutTo(string path, double scale = 1)
    {
        if (ModelSwitcherButton.Flyout is not Flyout flyout
            || flyout.Content is not Control content)
            return false;

        flyout.ShowAt(ModelSwitcherButton);
        var root = TopLevel.GetTopLevel(content);
        if (root is null || root.Bounds.Width < 1 || root.Bounds.Height < 1)
            return false;

        root.UpdateLayout();
        var pixelSize = new PixelSize(
            (int)Math.Max(1, root.Bounds.Width * scale),
            (int)Math.Max(1, root.Bounds.Height * scale));
        using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scale, 96 * scale));
        bitmap.Render(root);
        using var stream = File.Create(path);
        bitmap.Save(stream, new PngBitmapEncoderOptions());
        return true;
    }

    /// <summary>走查取证：用真实控件走一遍快捷指令、记忆表单、会话改名与发送，逐条回读结果。</summary>
    public string RunInteractionProbe()
    {
        var lines = new List<string>();

        var quick = FindButton("记住", "记住") ?? FindButton("快捷命令", "记住");
        quick?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        lines.Add($"点快捷指令「记住」→ input=[{_viewModel.Input}] 输入框聚焦={ComposerInput.IsFocused} 光标={ComposerInput.CaretIndex}");

        FindButton("新增记忆")?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        lines.Add($"点「新增记忆」→ 展开={_viewModel.IsMemoryComposerOpen} 按钮文字=[{_viewModel.MemoryComposerLabel}]");

        _viewModel.NewMemoryText = "周三下午不排公开课";
        FindButton("添加记忆")?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        lines.Add($"填正文后点「添加」→ 记忆数={_viewModel.MemoryCount} 表单收起={!_viewModel.IsMemoryComposerOpen}");

        FindButton("重命名当前会话")?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        lines.Add($"点「改名」→ 改名态={_viewModel.IsRenamingSession} 草稿=[{_viewModel.RenameDraft}]");
        RenameBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        lines.Add($"按 Esc → 改名态={_viewModel.IsRenamingSession} 草稿=[{_viewModel.RenameDraft}]");

        var turnsBefore = _viewModel.TurnCount;
        FindButton("发送消息")?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        lines.Add($"点「发送」→ 对话 {turnsBefore} → {_viewModel.TurnCount} 条，输入框已清空={_viewModel.Input.Length == 0}");

        return string.Join(Environment.NewLine, lines);
    }

    private Button? FindButton(string automationName, string? content = null) =>
        this.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
            AutomationProperties.GetName(button) == automationName &&
            (content is null || (button.Content as string) == content));

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AgentViewModel.IsHomeEmpty) or null)
            SyncHomeLayout();

        if (!IsLoaded) return;

        if (e.PropertyName == nameof(AgentViewModel.ActiveInspectorTab))
        {
            var next = _viewModel.ActiveInspectorTab;
            if (next != _lastInspectorTab && _wasInspectorOpen)
            {
                PaperEntrance.CancelCascade(InspectorPanelFor(_lastInspectorTab));
                PaperEntrance.RunStaggeredCascade(InspectorPanelFor(next), fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
            }
            _lastInspectorTab = next;
        }
        else if (e.PropertyName == nameof(AgentViewModel.IsInspectorOpen))
        {
            var open = _viewModel.IsInspectorOpen;
            if (open != _wasInspectorOpen)
            {
                _wasInspectorOpen = open;
                if (open)
                    PaperEntrance.RunStaggeredCascade(InspectorPanelFor(_viewModel.ActiveInspectorTab), fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
            }
        }
        else if (e.PropertyName == nameof(AgentViewModel.HoveredQuickModel))
        {
            // 内容跟随最近一次悬停的模型；置空时保留上一次内容，卡片不塌缩（尺寸不跳）。
            SyncHoverSpecContent();
        }
        else if (e.PropertyName == nameof(AgentViewModel.HasHoveredQuickModel))
        {
            var hasHover = _viewModel.HasHoveredQuickModel;
            if (hasHover != _wasHoveredQuickModel)
            {
                _wasHoveredQuickModel = hasHover;
                if (hasHover)
                    ShowHoverSpecCard();
                else
                    HideHoverSpecCard();
            }
        }
        else if (e.PropertyName == nameof(AgentViewModel.IsBusy))
        {
            var busy = _viewModel.IsBusy;
            if (busy != _wasBusy)
            {
                _wasBusy = busy;
                var target = busy ? StopButtonHost : SendButtonHost;
                AgentEntranceMotion.RunPopIn(target, startOffsetX: 0, startScale: 0.86, responseSeconds: 0.15);
            }
        }
        else if (e.PropertyName == nameof(AgentViewModel.CanUndoLastToolAction))
        {
            var canUndo = _viewModel.CanUndoLastToolAction;
            if (canUndo != _wasUndoAvailable)
            {
                _wasUndoAvailable = canUndo;
                if (canUndo)
                {
                    UndoToolHost.IsVisible = true;
                    AgentEntranceMotion.RunPopIn(UndoToolHost, startOffsetX: 8, startScale: 0.95, responseSeconds: 0.16);
                }
                else
                {
                    AgentEntranceMotion.RunPopOut(
                        UndoToolHost,
                        toOffsetX: 6,
                        toScale: 0.95,
                        responseSeconds: 0.11,
                        () =>
                        {
                            if (!_wasUndoAvailable)
                                UndoToolHost.IsVisible = false;
                        });
                }
            }
        }
        else if (e.PropertyName == nameof(AgentViewModel.IsSidebarOpen))
        {
            var open = _viewModel.IsSidebarOpen;
            if (open != _wasSidebarOpen)
            {
                _wasSidebarOpen = open;
                if (open)
                    PaperEntrance.RunStaggeredCascade(SidebarContentGrid, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
                else
                    AgentEntranceMotion.RunPopIn(SidebarExpandHost, startOffsetX: -6, startScale: 0.94, responseSeconds: 0.14);
            }
        }
        else if (e.PropertyName == nameof(AgentViewModel.IsRenamingSession))
        {
            var renaming = _viewModel.IsRenamingSession;
            if (renaming != _wasRenamingSession)
            {
                _wasRenamingSession = renaming;
                if (renaming)
                    AgentEntranceMotion.RunPopIn(RenamePanel, startOffsetX: -6, startScale: 0.97, responseSeconds: 0.13);
            }
        }
    }

    private void SyncHomeLayout()
    {
        var home = _viewModel.IsHomeEmpty;
        CenterStageGrid.RowDefinitions[2].Height = home ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ComposerHost.Margin = home ? new Thickness(28, 0, 28, 0) : new Thickness(28, 8, 28, 10);
        if (home)
        {
            _scrollToBottomShown = false;
            if (IsLoaded && ScrollToBottomHost.IsVisible)
            {
                AgentEntranceMotion.RunPopOut(
                    ScrollToBottomHost,
                    toOffsetX: 0,
                    toScale: 0.94,
                    responseSeconds: 0.11,
                    () =>
                    {
                        if (!_scrollToBottomShown)
                            ScrollToBottomHost.IsVisible = false;
                    });
            }
            else
            {
                ScrollToBottomHost.IsVisible = false;
            }
        }

        if (IsLoaded && home != _wasHomeEmpty)
        {
            if (home)
                PaperEntrance.RunStaggeredCascade(HomeHeroPanel, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 10);
            else
                AgentEntranceMotion.RunDirectionalReveal(ConversationScroll, direction: 1, distance: 8, responseSeconds: 0.15);
        }
        _wasHomeEmpty = home;
    }

    private Grid? InspectorPanelFor(AgentInspectorTab tab) => tab switch
    {
        AgentInspectorTab.Memories => MemoryInspectorPanel,
        AgentInspectorTab.Tasks => TaskInspectorPanel,
        AgentInspectorTab.Workflows => WorkflowInspectorPanel,
        _ => null,
    };

    private bool _sending;

    private void OnSend(object? sender, RoutedEventArgs e) => _ = SendAsync();

    private void OnStopGeneration(object? sender, RoutedEventArgs e)
    {
        _viewModel.CancelGeneration();
        ComposerInput.Focus();
    }

    private async Task SendAsync()
    {
        if (_sending) return;

        // 发送键的 IsEnabled 绑在 HasInput 上；这里不能再写 IsEnabled，否则会把绑定顶掉。
        _sending = true;
        _autoFollowStream = true;
        SendButton.Opacity = 0.55;
        try
        {
            var task = _viewModel.SendAsync();
            ScrollToEnd();
            await task;
            _autoFollowStream = true;
            ScrollToEnd();
            ComposerInput.Focus();
        }
        finally
        {
            _sending = false;
            SendButton.Opacity = 1;
        }
    }

    private void ScrollToEnd() =>
        Dispatcher.UIThread.Post(() => ConversationScroll.ScrollToEnd(), DispatcherPriority.Background);

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel.IsRenamingSession)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _viewModel.CancelRenameSession();
            }
            return;
        }

        if (e.Key == Key.Escape && _viewModel.IsBusy)
        {
            e.Handled = true;
            _viewModel.CancelGeneration();
            ComposerInput.Focus();
            return;
        }

        var hasCommand = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (!hasCommand) return;

        switch (e.Key)
        {
            case Key.N:
                e.Handled = true;
                _viewModel.NewSession();
                ScrollToEnd();
                ComposerInput.Focus();
                break;
            case Key.OemBackslash or Key.OemPipe:
                e.Handled = true;
                _viewModel.ToggleSidebar();
                break;
            case Key.I:
                e.Handled = true;
                _viewModel.ToggleInspector();
                break;
        }
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Meta)) return;

        e.Handled = true;
        _ = SendAsync();
    }

    private void OnTaskInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;

        e.Handled = true;
        _viewModel.AddTask();
    }

    private void OnQuickCommand(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentQuickCommand command }) return;

        _viewModel.UseQuickCommand(command);
        ComposerInput.Focus();
        ComposerInput.CaretIndex = ComposerInput.Text?.Length ?? 0;
    }

    private void OnToggleSidebar(object? sender, RoutedEventArgs e) => _viewModel.ToggleSidebar();

    private void OnToggleInspector(object? sender, RoutedEventArgs e) => _viewModel.ToggleInspector();

    private void OnSelectMemoriesTab(object? sender, RoutedEventArgs e) =>
        _viewModel.SelectInspectorTab(AgentInspectorTab.Memories);

    private void OnSelectTasksTab(object? sender, RoutedEventArgs e) =>
        _viewModel.SelectInspectorTab(AgentInspectorTab.Tasks);

    private void OnSelectWorkflowsTab(object? sender, RoutedEventArgs e) =>
        _viewModel.SelectInspectorTab(AgentInspectorTab.Workflows);

    private void OnJumpToMemories(object? sender, RoutedEventArgs e) =>
        _viewModel.SelectInspectorTab(AgentInspectorTab.Memories);

    private void OnJumpToTasks(object? sender, RoutedEventArgs e) =>
        _viewModel.SelectInspectorTab(AgentInspectorTab.Tasks);

    private void OnJumpToWorkflows(object? sender, RoutedEventArgs e) =>
        _viewModel.SelectInspectorTab(AgentInspectorTab.Workflows);

    private void OnNewSession(object? sender, RoutedEventArgs e)
    {
        _viewModel.NewSession();
        ScrollToEnd();
        ComposerInput.Focus();
    }

    private void OnOpenSettings(object? sender, RoutedEventArgs e)
    {
        var dialog = new AgentSettingsWindow(_viewModel);
        dialog.ShowDialog(this);
    }

    private void OnOpenSettingsFromFlyout(object? sender, RoutedEventArgs e)
    {
        ModelSwitcherButton.Flyout?.Hide();
        var dialog = new AgentSettingsWindow(_viewModel);
        dialog.ShowDialog(this);
    }

    private void OnToggleModelEnabledFromFlyout(object? sender, RoutedEventArgs e) =>
        _viewModel.ToggleModelEnabled();

    private void OnQuickSelectModel(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentQuickModelOption option }) return;
        _viewModel.SwitchActiveModel(option.Id);
        ModelSwitcherButton.Flyout?.Hide();
        ComposerInput.Focus();
    }

    private void OnQuickModelRowPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Button { Tag: AgentQuickModelOption option })
        {
            CancelHoverClearTimer();
            _viewModel.HoveredQuickModel = option;
        }
    }

    private void OnQuickModelRowGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (sender is Button { Tag: AgentQuickModelOption option })
        {
            CancelHoverClearTimer();
            _viewModel.HoveredQuickModel = option;
        }
    }

    private void OnFlyoutMainCardPointerEntered(object? sender, PointerEventArgs e) =>
        CancelHoverClearTimer();

    private void OnHoverSpecPanelPointerEntered(object? sender, PointerEventArgs e) =>
        CancelHoverClearTimer();

    private void OnFlyoutRootPointerExited(object? sender, PointerEventArgs e)
    {
        _hoverClearTimer ??= BuildHoverClearTimer();
        _hoverClearTimer.Stop();
        _hoverClearTimer.Start();
    }

    private DispatcherTimer BuildHoverClearTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _viewModel.HoveredQuickModel = null;
        };
        return timer;
    }

    private void CancelHoverClearTimer() => _hoverClearTimer?.Stop();

    /// <summary>
    /// 规格卡内容跟随最近悬停 / 聚焦的模型；HoveredQuickModel 被置空时保留上一次内容，
    /// 让卡片在淡出过程中保持原有高度，浮窗尺寸不跳。
    /// </summary>
    private void SyncHoverSpecContent()
    {
        if (_viewModel.HoveredQuickModel is { } hovered)
            HoverSpecContent.DataContext = hovered;
    }

    // 悬停规格卡常驻在浮窗右侧固定列里，只切换透明度与可点性：
    // 浮窗尺寸在整个悬停过程中保持不变，不再随悬停重排/缩放（此前逐帧改根网格高度会一抽一抽）。
    private void ShowHoverSpecCard()
    {
        SyncHoverSpecContent();
        HoverSpecCard.IsHitTestVisible = true;
        AgentEntranceMotion.RunPopIn(HoverSpecCard, startOffsetX: -10, startScale: 0.96, responseSeconds: 0.14);
    }

    private void HideHoverSpecCard()
    {
        AgentEntranceMotion.RunPopOut(
            HoverSpecCard,
            toOffsetX: -6,
            toScale: 0.96,
            responseSeconds: 0.11,
            () =>
            {
                if (_wasHoveredQuickModel) return;
                HoverSpecCard.Opacity = 0;
                HoverSpecCard.IsHitTestVisible = false;
                HoverSpecCard.RenderTransform = null;
            });
    }

    /// <summary>把规格卡恢复为隐藏初态（浮窗每次打开时调用；入场动画的脱离钩子会把透明度复位，这里重新压回 0）。</summary>
    private void ResetHoverSpecCard()
    {
        HoverSpecCard.Opacity = 0;
        HoverSpecCard.IsHitTestVisible = false;
        HoverSpecCard.RenderTransform = null;
    }

    private void OnModelSwitcherFlyoutOpened(object? sender, EventArgs e)
    {
        ResetHoverSpecCard();
        // 打开时就给规格卡填入一个真实模型（主模型优先），让浮窗初始尺寸已经稳定，悬停时不再撑开。
        if (_viewModel.SessionModelOptions.Count > 0)
            HoverSpecContent.DataContext = _viewModel.SessionModelOptions.FirstOrDefault(m => m.IsPrimary)
                                           ?? _viewModel.SessionModelOptions[0];
        ModelFlyoutChevron.Classes.Set("open", true);
        if (sender is Flyout { Content: Control content })
        {
            content.RenderTransformOrigin = new RelativePoint(0.2, 1.0, RelativeUnit.Relative);
            AgentEntranceMotion.RunPopIn(content, startOffsetX: 0, startScale: 0.97, responseSeconds: 0.14);
        }
    }

    private void OnModelSwitcherFlyoutClosed(object? sender, EventArgs e)
    {
        ModelFlyoutChevron.Classes.Set("open", false);
        CancelHoverClearTimer();
        _viewModel.HoveredQuickModel = null;
        ResetHoverSpecCard();
    }

    private void OnSelectHoverEffort(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentQuickEffortChoice choice })
        {
            CancelHoverClearTimer();
            _viewModel.UpdateModelReasoningEffort(choice.ModelId, choice.Key);
        }
    }

    private void OnSelectHoverContextLength(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentQuickContextChoice choice })
        {
            CancelHoverClearTimer();
            _viewModel.UpdateModelContextLength(choice.ModelId, choice.Tokens);
        }
    }

    internal void OpenModelSwitcherFlyoutForAudit(bool hoverFirstModel = false)
    {
        _viewModel.HoveredQuickModel = null;
        ModelSwitcherButton.Flyout?.ShowAt(ModelSwitcherButton);
        if (hoverFirstModel)
            Dispatcher.UIThread.Post(
                () => _viewModel.HoveredQuickModel = _viewModel.SessionModelOptions.FirstOrDefault(),
                DispatcherPriority.Background);
    }

    private void OnQuickSelectProfile(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentQuickProfileOption option }) return;
        _viewModel.SwitchActiveProfile(option.Id);
    }

    private void OnOpenWorkflowSettings(object? sender, RoutedEventArgs e)
    {
        var dialog = new AgentSettingsWindow(_viewModel, AgentSettingsPage.Workflows);
        dialog.ShowDialog(this);
    }

    private void OnEditWorkflowRow(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentWorkflowRowViewModel row })
            _viewModel.EditWorkflow(row);

        var dialog = new AgentSettingsWindow(_viewModel, AgentSettingsPage.Workflows);
        dialog.ShowDialog(this);
    }

    private void OnToggleWorkflow(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentWorkflowRowViewModel row })
            _viewModel.ToggleWorkflowPreview(row);
    }

    /// <summary>流程只在这一下点击里执行：模型写出来的内容不会走到这里。</summary>
    private async void OnRunWorkflow(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentWorkflowRowViewModel row }) return;

        if (row.HasIrreversibleSteps)
        {
            var confirmed = await ConfirmDialog.ShowAsync(
                this,
                "确认运行流程",
                $"流程「{row.Name}」包含「打开应用」步骤，将在保存记忆与待办改动后自动打开对应窗口。确定立即运行吗？",
                "立即运行",
                "取消",
                danger: false);
            if (!confirmed) return;
        }

        _viewModel.RunWorkflow(row);
        ScrollToEnd();
    }

    private void OnUndoWorkflowRun(object? sender, RoutedEventArgs e)
    {
        _viewModel.UndoLastWorkflowRun();
        ScrollToEnd();
    }

    private void OnClearSessionSearch(object? sender, RoutedEventArgs e) => _viewModel.ClearSessionSearch();

    private void OnToggleArchivedList(object? sender, RoutedEventArgs e) => _viewModel.ToggleArchivedList();

    private void OnSelectSession(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentSessionRowViewModel row })
            _viewModel.SelectSession(row);
    }

    private void OnSelectSessionMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: AgentSessionRowViewModel row })
            _viewModel.SelectSession(row);
    }

    private void OnArchiveSession(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentSessionRowViewModel row })
            _viewModel.ArchiveSession(row);
    }

    private void OnArchiveSessionMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: AgentSessionRowViewModel row })
            _viewModel.ArchiveSession(row);
    }

    private void OnUnarchiveSession(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentSessionRowViewModel row })
            _viewModel.UnarchiveSession(row);
    }

    private void OnUnarchiveSessionMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: AgentSessionRowViewModel row })
            _viewModel.UnarchiveSession(row);
    }

    private async void OnDeleteSession(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentSessionRowViewModel row })
            await ConfirmDeleteSessionAsync(row);
    }

    private async void OnDeleteSessionMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: AgentSessionRowViewModel row })
            await ConfirmDeleteSessionAsync(row);
    }

    private async Task ConfirmDeleteSessionAsync(AgentSessionRowViewModel row)
    {
        if (!row.CanDelete)
        {
            _viewModel.DeleteSession(row);
            return;
        }

        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "删除会话",
            $"确定永久删除会话「{row.Title}」（共 {row.TurnCount} 条对话）吗？此操作无法撤销。",
            "删除会话",
            "保留",
            danger: true);
        if (confirmed)
            _viewModel.DeleteSession(row);
    }

    private void OnBeginRenameRow(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: AgentSessionRowViewModel row }) return;
        _viewModel.BeginRenameRow(row);
        Dispatcher.UIThread.Post(() =>
        {
            RenameBox.Focus();
            RenameBox.SelectAll();
        });
    }

    private void OnCopySessionRow(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: AgentSessionRowViewModel row }) return;
        var text = _viewModel.BuildSessionTranscript(row);
        if (string.IsNullOrWhiteSpace(text))
        {
            _viewModel.SetStatus($"「{row.Title}」还没有可复制的内容。", error: true);
            return;
        }
        _ = CopyTextToClipboardAsync(text, $"已复制「{row.Title}」全部对话到剪贴板");
    }

    private void OnToggleTurnThinking(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentTurnRowViewModel turn })
            turn.ToggleThinkingExpanded();
    }

    private void OnToggleAllSteps(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentTurnRowViewModel turn })
            turn.ToggleAllStepsExpanded();
    }

    private void OnToggleStepDetails(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentStepRowViewModel step })
            step.ToggleDetails();
    }

    private void OnCopyTextFromTag(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string text } button && !string.IsNullOrEmpty(text))
            _ = CopyTextToClipboardAsync(text, "已复制到剪贴板", button);
    }

    private void OnActionChipClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentActionChipRowViewModel chip } || !chip.HasAppKey)
            return;

        if (!_viewModel.OpenAppFromTool(chip.AppKey!, out _, out var error) && error is not null)
            _viewModel.SetStatus(error, error: true);
    }

    private void OnConfirmPendingAction(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentPendingActionRowViewModel row }) return;
        _viewModel.ConfirmPendingAction(row);
        ScrollToEnd();
    }

    private void OnRejectPendingAction(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentPendingActionRowViewModel row }) return;
        _viewModel.RejectPendingAction(row);
    }

    private void OnConfirmAllPendingActions(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentTurnRowViewModel turn }) return;
        _viewModel.ConfirmAllPendingActions(turn);
        ScrollToEnd();
    }

    private void OnUndoLastToolAction(object? sender, RoutedEventArgs e)
    {
        _viewModel.UndoLastToolAction();
    }

    private void OnRenameSession(object? sender, RoutedEventArgs e) => _viewModel.RenameActiveSession();

    private void OnBeginRename(object? sender, RoutedEventArgs e)
    {
        _viewModel.BeginRenameSession();
        Dispatcher.UIThread.Post(() =>
        {
            RenameBox.Focus();
            RenameBox.SelectAll();
        });
    }

    private void OnCancelRename(object? sender, RoutedEventArgs e) => _viewModel.CancelRenameSession();

    private void OnRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _viewModel.RenameActiveSession();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.CancelRenameSession();
        }
    }

    private void OnToggleMemoryComposer(object? sender, RoutedEventArgs e)
    {
        _viewModel.ToggleMemoryComposer();
        if (_viewModel.IsMemoryComposerOpen)
            Dispatcher.UIThread.Post(() => NewMemoryBox.Focus());
    }

    private void OnClearMemorySearch(object? sender, RoutedEventArgs e) => _viewModel.ClearMemorySearch();

    private async void OnClearSession(object? sender, RoutedEventArgs e)
    {
        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "清空当前会话",
            "确定清空当前会话的对话记录吗？右侧的长期记忆与待办清单会原样保留，并重新同步常驻记忆快照。",
            "清空对话",
            "取消",
            danger: true);
        if (!confirmed) return;

        _viewModel.ClearActiveSession();
        ScrollToEnd();
    }

    private void OnAddMemory(object? sender, RoutedEventArgs e) => _viewModel.AddMemory();

    private void OnNewMemoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.IsMemoryComposerOpen = false;
            ComposerInput.Focus();
            return;
        }

        if (e.Key == Key.Enter && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
        {
            e.Handled = true;
            _viewModel.AddMemory();
        }
    }

    private void OnTogglePin(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentMemoryRowViewModel row })
            _viewModel.TogglePin(row);
    }

    private async void OnRemoveMemory(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentMemoryRowViewModel row }) return;

        var preview = row.Content.Length <= 80 ? row.Content : row.Content[..80] + "…";
        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "删除记忆",
            $"确定删除这条长期记忆吗？此操作无法撤销。\n\n「{preview}」",
            "删除记忆",
            "取消",
            danger: true);
        if (confirmed)
            _viewModel.RemoveMemory(row);
    }

    private void OnMemoryEditCommit(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { Tag: AgentMemoryRowViewModel row })
            _viewModel.CommitMemoryEdit(row);
    }

    private void OnMemoryEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { Tag: AgentMemoryRowViewModel row }) return;

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.RevertMemoryEdit(row);
            ComposerInput.Focus();
            return;
        }

        if (e.Key == Key.Enter && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
        {
            e.Handled = true;
            _viewModel.CommitMemoryEdit(row);
            ComposerInput.Focus();
        }
    }

    private void OnAddTask(object? sender, RoutedEventArgs e) => _viewModel.AddTask();

    private void OnToggleTask(object? sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: AgentTaskRowViewModel row })
            _viewModel.ToggleTask(row);
    }

    private async void OnRemoveTask(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentTaskRowViewModel row }) return;

        var preview = row.Title.Length <= 80 ? row.Title : row.Title[..80] + "…";
        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "删除任务",
            $"确定删除待办任务「{preview}」吗？此操作无法撤销。",
            "删除任务",
            "取消",
            danger: true);
        if (confirmed)
            _viewModel.RemoveTask(row);
    }

    private void OnCopyTurn(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentTurnRowViewModel turn } button) return;
        _ = CopyTextToClipboardAsync(turn.Text, "已复制这条回复到剪贴板", button);
    }

    private void OnCopyConversation(object? sender, RoutedEventArgs e)
    {
        var text = string.Join(
            Environment.NewLine,
            _viewModel.Turns.Select(turn => $"[{turn.TimeLabel}] {turn.RoleLabel}：{turn.Text}"));

        if (string.IsNullOrWhiteSpace(text))
        {
            _viewModel.SetStatus("当前会话还没有可复制的内容。", error: true);
            return;
        }

        _ = CopyTextToClipboardAsync(text, $"已复制 {_viewModel.Turns.Count} 条对话到剪贴板");
    }

    private async Task CopyTextToClipboardAsync(string text, string successMessage, Button? feedbackButton = null)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            _viewModel.SetStatus("这台机器没有可用的剪贴板。", error: true);
            return;
        }

        try
        {
            await clipboard.SetValueAsync(DataFormat.Text, text);
            _viewModel.SetStatus(successMessage);
            if (feedbackButton is not null)
                FlashCopiedLabel(feedbackButton);
        }
        catch (Exception)
        {
            _viewModel.SetStatus("写入剪贴板失败，请重试。", error: true);
        }
    }

    private void FlashCopiedLabel(Button button)
    {
        if (_copyFeedback.TryGetValue(button, out var existing))
        {
            button.Content = "已复制";
            existing.Timer.Stop();
            existing.Timer.Start();
            return;
        }

        if (button.Content is not string original) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _copyFeedback.Remove(button);
            button.Content = original;
        };
        _copyFeedback[button] = (original, timer);
        button.Content = "已复制";
        timer.Start();
    }

    private void StopAllCopyFeedback()
    {
        foreach (var (button, entry) in _copyFeedback.ToArray())
        {
            entry.Timer.Stop();
            button.Content = entry.OriginalLabel;
        }
        _copyFeedback.Clear();
    }
}
