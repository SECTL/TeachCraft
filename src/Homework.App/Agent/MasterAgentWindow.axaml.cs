using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TeachCraft.Shared;

namespace Homework.App.Agent;

public sealed partial class MasterAgentWindow : Window
{
    public MasterAgentWindow()
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        Opened += (_, _) =>
        {
            WindowFit.Clamp(this);
            ScrollToLatestTurn();
        };
        DataContextChanged += OnDataContextChanged;
        Closed += OnWindowClosed;
    }

    public MasterAgentWindow(MasterAgentViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private MasterAgentViewModel? _subscribedVm;

    private MasterAgentViewModel? ViewModel => DataContext as MasterAgentViewModel;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.Messages.CollectionChanged -= OnMessagesChanged;
            _subscribedVm.LiveThinkingSteps.CollectionChanged -= OnLiveThinkingStepsChanged;
        }
        _subscribedVm = ViewModel;
        if (_subscribedVm is not null)
        {
            _subscribedVm.Messages.CollectionChanged += OnMessagesChanged;
            _subscribedVm.LiveThinkingSteps.CollectionChanged += OnLiveThinkingStepsChanged;
        }
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add) return;
        ScrollToLatestTurn();
    }

    private void OnLiveThinkingStepsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is not (NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace))
            return;
        Dispatcher.UIThread.Post(
            () => PaperEntrance.SmoothScrollTo(
                LiveThinkingScroll,
                new Vector(LiveThinkingScroll.Offset.X, LiveThinkingScroll.Extent.Height),
                responseSeconds: 0.14),
            DispatcherPriority.Loaded);
    }

    private void ScrollToLatestTurn()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (ViewModel is not { Messages.Count: > 0 } vm)
                return;
            var lastIdx = vm.Messages.Count - 1;
            if (MessagesItems.ContainerFromIndex(lastIdx) is Control lastCard
                && lastCard.Bounds.Height > 0
                && ChatScroll.Viewport.Height > 0
                && lastCard.Bounds.Height > ChatScroll.Viewport.Height * 0.88)
            {
                var targetY = Math.Max(0, lastCard.Bounds.Y - 4);
                PaperEntrance.SmoothScrollTo(
                    ChatScroll,
                    new Vector(ChatScroll.Offset.X, targetY),
                    responseSeconds: 0.16);
                return;
            }
            PaperEntrance.SmoothScrollTo(
                ChatScroll,
                new Vector(ChatScroll.Offset.X, ChatScroll.Extent.Height),
                responseSeconds: 0.16);
        }, DispatcherPriority.Loaded);
    }

    private async void OnSendClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
            await vm.SendAsync();
    }

    private async void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            if (ViewModel is { } vm)
                await vm.SendAsync();
        }
    }

    private void OnQuickPromptClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string prompt } && ViewModel is { } vm)
        {
            vm.ApplyQuickPrompt(prompt);
            InputBox.Focus();
            InputBox.CaretIndex = vm.InputText.Length;
        }
    }

    private void OnInjectPageContext(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            vm.InjectCurrentPageContext();
            InputBox.Focus();
            InputBox.CaretIndex = vm.InputText.Length;
        }
    }

    private async void OnApprovePending(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MasterAgentTurnViewModel turn } && ViewModel is { } vm)
            await vm.ApprovePendingAsync(turn);
    }

    private void OnRejectPending(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MasterAgentTurnViewModel turn } && ViewModel is { } vm)
            vm.RejectPending(turn);
    }

    private void OnUndoWorkspace(object? sender, RoutedEventArgs e) =>
        ViewModel?.UndoLastWorkspaceAction();

    private void OnClearConversation(object? sender, RoutedEventArgs e) =>
        ViewModel?.ClearConversation();

    private void OnCancelRun(object? sender, RoutedEventArgs e) =>
        ViewModel?.CancelCurrentRun();

    private void OnOpenSettings(object? sender, RoutedEventArgs e) =>
        ViewModel?.OpenAiSettings();

    private void OnToggleTrace(object? sender, RoutedEventArgs e) =>
        ViewModel?.ToggleTraceExpanded();

    private void OnToggleTurnThinking(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MasterAgentTurnViewModel turn })
            turn.ToggleThinkingExpanded();
    }

    private void OnToggleStepBody(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MasterAgentThinkingStepViewModel step })
            step.ToggleBodyExpanded();
    }

    private void OnToggleStepIo(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MasterAgentThinkingStepViewModel step })
            step.ToggleIoExpanded();
    }

    private void OnJumpToStepPage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MasterAgentThinkingStepViewModel { PageId: { } pid } })
            ViewModel?.JumpToPage(pid);
    }

    private async void OnCopyTagText(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string text } btn || string.IsNullOrEmpty(text))
            return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        try
        {
            await clipboard.SetValueAsync(DataFormat.Text, text);
            var original = btn.Content;
            btn.Content = "已复制";
            _ = DispatcherTimer.RunOnce(() => btn.Content = original, TimeSpan.FromSeconds(1.5));
        }
        catch (Exception)
        {
        }
    }

    private void OnJumpToActionPage(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: MasterAgentActionChipViewModel chip } && chip.PageId is { } pid)
            ViewModel?.JumpToPage(pid);
    }

    private void OnJumpToTracePage(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: MasterAgentTraceRowViewModel row } && row.PageId is { } pid)
            ViewModel?.JumpToPage(pid);
    }

    private void OnJumpToWorkerPage(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: ExternalAgentWorkerBadge worker } && worker.PageId is { } pid)
            ViewModel?.JumpToPage(pid);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.Messages.CollectionChanged -= OnMessagesChanged;
            _subscribedVm.LiveThinkingSteps.CollectionChanged -= OnLiveThinkingStepsChanged;
            _subscribedVm = null;
        }
        ViewModel?.Dispose();
    }
}
