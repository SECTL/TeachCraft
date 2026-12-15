using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 全局唤起设置的内容本体。设置中心与独立设置窗口**共用这一份**：
/// 开关、组合键与状态文案都只在 <see cref="GlobalSummonSettingsViewModel"/> 里，
/// 两处宿主不会各写一套行为。
/// </summary>
public partial class GlobalSummonSettingsView : UserControl
{
    public GlobalSummonSettingsView()
    {
        InitializeComponent();
    }

    private void OnEnableClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is GlobalSummonSettingsViewModel vm) vm.SetEnabled(true);
        e.Handled = true;
    }

    private void OnDisableClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is GlobalSummonSettingsViewModel vm) vm.SetEnabled(false);
        e.Handled = true;
    }

    private void OnSuggestedClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is GlobalSummonSettingsViewModel vm) vm.UseSuggestedGesture();
        e.Handled = true;
    }
}
