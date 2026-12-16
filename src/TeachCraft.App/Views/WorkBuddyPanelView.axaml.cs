using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace TeachCraft.App.Views;

public partial class WorkBuddyPanelView : UserControl
{
    private bool _isEmbeddedInSettings;

    /// <summary>
    /// 嵌进设置中心时收起抽屉外壳（眉头关闭钮与大标题），并收起「Agent 实时活动台」：
    /// 实时活动条留在工作台，不迁进设置页。
    /// </summary>
    public bool IsEmbeddedInSettings
    {
        get => _isEmbeddedInSettings;
        set
        {
            _isEmbeddedInSettings = value;
            DrawerChrome.IsVisible = !value;
            DrawerTitle.IsVisible = !value;
            // 活动台原本绑着 HasLiveActivity：嵌入时直接压掉，退出嵌入时把本地值清掉让绑定回来，
            // 否则它会永远停在「显示」上。
            if (value) LiveActivitySection.IsVisible = false;
            else LiveActivitySection.ClearValue(IsVisibleProperty);
        }
    }

    public event EventHandler? CloseRequested;
    public event EventHandler? InstallAndLaunchRequested;
    public event EventHandler? InstallOnlyRequested;
    public event EventHandler? LaunchOnlyRequested;
    public event EventHandler? OpenConfigFolderRequested;
    public event EventHandler? RemoveRequested;
    public event EventHandler? CopySnippetRequested;
    public event EventHandler? OpenHomeworkRequested;
    public event EventHandler? DismissLiveActivityRequested;

    private DispatcherTimer? _copyFeedbackTimer;

    public WorkBuddyPanelView()
    {
        InitializeComponent();
        DetachedFromVisualTree += (_, _) => ResetCopyFeedback();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
    private void OnInstallAndLaunch(object? sender, RoutedEventArgs e) => InstallAndLaunchRequested?.Invoke(this, EventArgs.Empty);
    private void OnInstallOnly(object? sender, RoutedEventArgs e) => InstallOnlyRequested?.Invoke(this, EventArgs.Empty);
    private void OnLaunchOnly(object? sender, RoutedEventArgs e) => LaunchOnlyRequested?.Invoke(this, EventArgs.Empty);
    private void OnOpenConfigFolder(object? sender, RoutedEventArgs e) => OpenConfigFolderRequested?.Invoke(this, EventArgs.Empty);
    private void OnRemove(object? sender, RoutedEventArgs e) => RemoveRequested?.Invoke(this, EventArgs.Empty);
    private void OnCopySnippet(object? sender, RoutedEventArgs e)
    {
        CopySnippetRequested?.Invoke(this, EventArgs.Empty);
        if (TopLevel.GetTopLevel(this)?.Clipboard is null) return;

        CopySnippetButton.Content = "已复制 ✓";
        _copyFeedbackTimer ??= CreateCopyFeedbackTimer();
        _copyFeedbackTimer.Stop();
        _copyFeedbackTimer.Start();
    }

    private DispatcherTimer CreateCopyFeedbackTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        timer.Tick += (_, _) => ResetCopyFeedback();
        return timer;
    }

    private void ResetCopyFeedback()
    {
        _copyFeedbackTimer?.Stop();
        if (CopySnippetButton is not null)
            CopySnippetButton.Content = "复制 MCP 配置片段";
    }
    private void OnOpenHomework(object? sender, RoutedEventArgs e) => OpenHomeworkRequested?.Invoke(this, EventArgs.Empty);
    private void OnDismissLiveActivity(object? sender, RoutedEventArgs e) => DismissLiveActivityRequested?.Invoke(this, EventArgs.Empty);
}
