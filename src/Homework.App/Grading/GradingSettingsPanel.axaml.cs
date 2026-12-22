using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Homework.App.Grading;

/// <summary>
/// 批改设置编辑面板。字段读写与落盘都在 <see cref="GradingSettingsViewModel"/>，
/// 本类只路由保存 / 收起按钮；不写局部样式、不触碰存储。
/// </summary>
public sealed partial class GradingSettingsPanel : UserControl
{
    public GradingSettingsPanel()
    {
        InitializeComponent();
    }

    /// <summary>收起请求；宿主把它翻译成工作区的 IsGradingSettingsOpen = false。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>自动检测并行上限的请求；宿主窗口负责确认弹窗、忙碌、引擎装配与保存。</summary>
    public event EventHandler? ProbeRequested;

    /// <summary>打开「留痕与批改设置」弹窗的请求。</summary>
    public event EventHandler? MarkSettingsRequested;

    private GradingSettingsViewModel? Settings => DataContext as GradingSettingsViewModel;

    private void OnSave(object? sender, RoutedEventArgs e) => Settings?.Save();

    private void OnClose(object? sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnProbe(object? sender, RoutedEventArgs e) =>
        ProbeRequested?.Invoke(this, EventArgs.Empty);

    private void OnMarkSettings(object? sender, RoutedEventArgs e) =>
        MarkSettingsRequested?.Invoke(this, EventArgs.Empty);
}
