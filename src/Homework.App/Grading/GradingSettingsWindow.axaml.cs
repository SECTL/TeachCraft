using Avalonia.Controls;
using Avalonia.Interactivity;
using Homework.Core.Grading;
using TeachCraft.Shared;

namespace Homework.App.Grading;

/// <summary>
/// 「辑册 · 批改设置」独立双栏纸墨弹窗。所有读写与校验都在 <see cref="GradingSettingsViewModel"/>，
/// 本类只负责路由保存、关闭、探测并行上限与打开留痕设置。
/// </summary>
public sealed partial class GradingSettingsWindow : Window
{
    public GradingSettingsWindow()
        : this(new GradingSettingsViewModel(new NoopHomeworkGradingSettingsStore(), () => { }))
    {
    }

    public GradingSettingsWindow(GradingSettingsViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        WindowMotion.Attach(this);
        DataContext = ViewModel;
        Opened += (_, _) => WindowFit.Clamp(this);
    }

    public GradingSettingsViewModel ViewModel { get; }

    public event EventHandler? ProbeRequested;

    public event EventHandler? MarkSettingsRequested;

    private void OnSave(object? sender, RoutedEventArgs e) => ViewModel.Save();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnProbe(object? sender, RoutedEventArgs e) =>
        ProbeRequested?.Invoke(this, EventArgs.Empty);

    private void OnMarkSettings(object? sender, RoutedEventArgs e) =>
        MarkSettingsRequested?.Invoke(this, EventArgs.Empty);
}
