using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Homework.App.Grading;
using TeachCraft.Shared;

namespace RetryBook.App.Agent;

/// <summary>「温题 Agent」对话台（非模态，便于边说边看右侧错题本与卷面预览）。</summary>
public sealed partial class RetryBookAgentWindow : Window
{
    public RetryBookAgentWindow()
        : this(new RetryBookAgentViewModel(new RetryBookViewModel()))
    {
    }

    public RetryBookAgentWindow(RetryBookAgentViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        WindowMotion.Attach(this);
        DataContext = ViewModel;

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

    public RetryBookAgentViewModel ViewModel { get; }

    /// <summary>走查取证用的一行状态（含窗口尺寸与是否已接通模型）。</summary>
    public string DescribeState() =>
        $"agentWindow={Width:0},{Height:0}; aiConfigured={ViewModel.IsAiConfigured}; model={ViewModel.SettingsBadgeText}; " +
        $"turns={ViewModel.Messages.Count}; busy={ViewModel.IsBusy}; confirmMode={ViewModel.RequireConfirmBeforeMutation}";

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

    private async void OnSendClick(object? sender, RoutedEventArgs e) => await ViewModel.SendAsync();

    private async void OnStarterClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is string prompt && !string.IsNullOrWhiteSpace(prompt))
            await ViewModel.SendAsync(prompt);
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
    private void OnUndoClick(object? sender, RoutedEventArgs e) => ViewModel.UndoBook();
    private void OnClearClick(object? sender, RoutedEventArgs e) => ViewModel.ClearConversation();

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
        if ((sender as Control)?.Tag is RetryBookTurnViewModel turn)
            turn.ToggleThinking();
    }

    private void OnToggleStepDetails(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is RetryBookStepViewModel step)
            step.ToggleDetails();
    }

    private void OnActionChipTapped(object? sender, TappedEventArgs e)
    {
        var chip = (sender as Control)?.Tag as RetryBookActionChipViewModel
                   ?? (sender as Control)?.DataContext as RetryBookActionChipViewModel;
        if (chip is not null) ViewModel.FocusActionTarget(chip);
    }

    private async void OnApprovePending(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is RetryBookTurnViewModel turn)
            await ViewModel.ApprovePendingAsync(turn);
    }

    private void OnRejectPending(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is RetryBookTurnViewModel turn)
            ViewModel.RejectPending(turn);
    }
}
