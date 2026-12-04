using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TeachCraft.App.Views;

public partial class WorkBuddyPanelView : UserControl
{
    public event EventHandler? CloseRequested;
    public event EventHandler? InstallAndLaunchRequested;
    public event EventHandler? InstallOnlyRequested;
    public event EventHandler? LaunchOnlyRequested;
    public event EventHandler? OpenConfigFolderRequested;
    public event EventHandler? RemoveRequested;
    public event EventHandler? CopySnippetRequested;
    public event EventHandler? OpenHomeworkRequested;
    public event EventHandler? DismissLiveActivityRequested;

    public WorkBuddyPanelView()
    {
        InitializeComponent();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
    private void OnInstallAndLaunch(object? sender, RoutedEventArgs e) => InstallAndLaunchRequested?.Invoke(this, EventArgs.Empty);
    private void OnInstallOnly(object? sender, RoutedEventArgs e) => InstallOnlyRequested?.Invoke(this, EventArgs.Empty);
    private void OnLaunchOnly(object? sender, RoutedEventArgs e) => LaunchOnlyRequested?.Invoke(this, EventArgs.Empty);
    private void OnOpenConfigFolder(object? sender, RoutedEventArgs e) => OpenConfigFolderRequested?.Invoke(this, EventArgs.Empty);
    private void OnRemove(object? sender, RoutedEventArgs e) => RemoveRequested?.Invoke(this, EventArgs.Empty);
    private void OnCopySnippet(object? sender, RoutedEventArgs e) => CopySnippetRequested?.Invoke(this, EventArgs.Empty);
    private void OnOpenHomework(object? sender, RoutedEventArgs e) => OpenHomeworkRequested?.Invoke(this, EventArgs.Empty);
    private void OnDismissLiveActivity(object? sender, RoutedEventArgs e) => DismissLiveActivityRequested?.Invoke(this, EventArgs.Empty);
}
