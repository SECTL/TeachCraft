using TeachCraft.App.ViewModels;
using TeachCraft.App.Views;
using TeachCraft.Core.Security;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 真实守卫来源：把主窗口与锁定服务的状态如实喂给全局唤起框。
/// 全局入口因此和内嵌面板认同一批规则——锁定、引导、隐私浮层与运行中的对话框
/// 期间，它都不会成为绕过守卫的后门。
/// </summary>
internal sealed class MainWindowGlobalSummonGuardSource : IGlobalSummonGuardSource
{
    private readonly MainWindow _window;
    private readonly MainViewModel _viewModel;
    private readonly WorkspaceLockService? _lockService;

    public MainWindowGlobalSummonGuardSource(
        MainWindow window,
        MainViewModel viewModel,
        WorkspaceLockService? lockService)
    {
        _window = window;
        _viewModel = viewModel;
        _lockService = lockService;
    }

    public GlobalSummonGuardState GetState() => new(
        IsWorkspaceLocked: _viewModel.SecurityPanel.IsLocked || (_lockService?.IsLocked ?? false),
        IsOnboardingOpen: _viewModel.Oobe.IsOpen,
        IsPrivacyPopoverOpen: _viewModel.IsPrivacyPopoverOpen,
        IsRunDialogOpen: _window.IsRunDialogOpen);
}
