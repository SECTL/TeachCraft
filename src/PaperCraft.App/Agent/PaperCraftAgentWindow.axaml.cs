using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Homework.App.Grading;
using TeachCraft.Shared;

namespace PaperCraft.App.Agent;

public sealed partial class PaperCraftAgentWindow : Window
{
    private readonly Action? _openWorkBuddyRequested;

    public PaperCraftAgentWindow()
        : this(new PaperCraftAgentViewModel(new PaperCraftViewModel()))
    {
    }

    public PaperCraftAgentWindow(
        PaperCraftAgentViewModel viewModel,
        Action? openWorkBuddyRequested = null)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _openWorkBuddyRequested = openWorkBuddyRequested;
        InitializeComponent();
        WindowMotion.Attach(this);
        DataContext = ViewModel;

        WorkBuddyButton.IsVisible = _openWorkBuddyRequested is not null;
        ViewModel.MessagesChanged += ScrollChatToBottom;
        Opened += (_, _) =>
        {
            WindowFit.Clamp(this);
            ViewModel.RefreshSettingsStatus();
            InputBox.Focus();
        };
        Closed += (_, _) =>
        {
            ViewModel.MessagesChanged -= ScrollChatToBottom;
            ViewModel.Dispose();
        };
    }

    public PaperCraftAgentViewModel ViewModel { get; }

    private void ScrollChatToBottom()
    {
        Dispatcher.UIThread.Post(() =>
        {
            PaperEntrance.SmoothScrollTo(
                ChatScroll,
                new Vector(ChatScroll.Offset.X, ChatScroll.Extent.Height),
                responseSeconds: 0.16);
        }, DispatcherPriority.Background);
    }

    private async void OnSendClick(object? sender, RoutedEventArgs e)
    {
        await ViewModel.SendAsync();
    }

    private async void OnQuickPromptClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is string prompt && !string.IsNullOrWhiteSpace(prompt))
            await ViewModel.SendAsync(prompt);
    }

    private void OnInjectContextClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.InjectCurrentContext();
        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text?.Length ?? 0;
    }

    private async void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            await ViewModel.SendAsync();
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => ViewModel.CancelRun();
    private void OnUndoClick(object? sender, RoutedEventArgs e) => ViewModel.UndoPaper();
    private void OnClearClick(object? sender, RoutedEventArgs e) => ViewModel.ClearConversation();

    private void OnOpenWorkBuddyClick(object? sender, RoutedEventArgs e) =>
        _openWorkBuddyRequested?.Invoke();

    private async void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        var settingsVm = new GradingSettingsViewModel(
            ViewModel.SettingsStore,
            onSaved: () => ViewModel.RefreshSettingsStatus());
        settingsVm.Load();

        var panel = new GradingSettingsPanel { DataContext = settingsVm };
        var dialog = new Window
        {
            Title = "AI 模型接口设置（与辑册共用）",
            Width = 520,
            Height = 640,
            MinWidth = 420,
            MinHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Background ?? new SolidColorBrush(Color.Parse("#FAF9F5")),
            Content = new ScrollViewer
            {
                Padding = new Thickness(18, 14),
                Content = panel,
            },
        };
        panel.CloseRequested += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
        ViewModel.RefreshSettingsStatus();
    }

    private void OnToggleTurnThinking(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is PaperCraftTurnViewModel turn)
            turn.ToggleThinking();
    }

    private void OnToggleStepDetails(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is PaperCraftStepViewModel step)
            step.ToggleDetails();
    }

    private async void OnCopyTagText(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string text && !string.IsNullOrEmpty(text))
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;
            try
            {
                await clipboard.SetValueAsync(DataFormat.Text, text);
                var original = btn.Content;
                btn.Content = "已复制";
                await Task.Delay(1200);
                btn.Content = original;
            }
            catch (Exception)
            {
                // 剪贴板暂不可用时静默忽略
            }
        }
    }

    private void OnActionChipTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.Tag is PaperCraftActionChipViewModel chip ||
            (sender as Control)?.DataContext is PaperCraftActionChipViewModel dcChip && (chip = dcChip) is not null)
        {
            ViewModel.FocusActionTarget(chip);
        }
    }

    private async void OnApprovePending(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is PaperCraftTurnViewModel turn)
            await ViewModel.ApprovePendingAsync(turn);
    }

    private void OnRejectPending(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is PaperCraftTurnViewModel turn)
            ViewModel.RejectPending(turn);
    }
}
