using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using TeachCraft.App.ViewModels;

namespace TeachCraft.App.Views;

public partial class SecurityPanelView : UserControl
{
    public event EventHandler? CloseRequested;
    public event EventHandler<bool>? ToggleAutoLockRequested;
    public event EventHandler? TestAuthRequested;
    public event EventHandler? LockNowRequested;

    public SecurityPanelView()
    {
        InitializeComponent();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnAutoLockSwitchClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || DataContext is not SecurityViewModel vm) return;
        var desired = toggle.IsChecked == true;
        // 保持 OneWay 绑定不被覆盖，同时在系统验证完成前恢复真实状态。
        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, vm.AutoLockEnabled);
        ToggleAutoLockRequested?.Invoke(this, desired);
    }

    private void OnPresetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: int minutes } && DataContext is SecurityViewModel vm)
            vm.SelectPresetMinutes(minutes);
    }

    private void OnApplyCustomMinutes(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SecurityViewModel vm)
            vm.ApplyCustomMinutes();
    }

    private void OnCustomMinutesKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not SecurityViewModel vm) return;
        vm.ApplyCustomMinutes();
        e.Handled = true;
    }

    private void OnTestAuth(object? sender, RoutedEventArgs e) =>
        TestAuthRequested?.Invoke(this, EventArgs.Empty);

    private void OnLockNow(object? sender, RoutedEventArgs e) =>
        LockNowRequested?.Invoke(this, EventArgs.Empty);
}
