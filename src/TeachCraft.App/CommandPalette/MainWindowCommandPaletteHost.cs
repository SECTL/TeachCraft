using System.Threading;
using System.Threading.Tasks;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.App.CommandPalette;

/// <summary>
/// 命令面板的宿主适配层：把 <see cref="ICommandPaletteHost"/> 的每一次调用原样转给
/// 应用级窗口协调器。它不再持有 <c>MainWindow</c>——主窗口内嵌面板与全局唤起框
/// 因此走的是同一批真实入口，不会因为「谁拿着窗口引用」而分叉。
///
/// 这里不新增任何联网路径：打开更新页只是滑出抽屉，联网仍然只能由老师在页面里点「检查更新」。
/// 也不调用模型、不起外部进程、不写任何文件。
/// </summary>
internal sealed class MainWindowCommandPaletteHost : ICommandPaletteHost
{
    private readonly IAppWindowCoordinator _coordinator;

    public MainWindowCommandPaletteHost(IAppWindowCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new System.ArgumentNullException(nameof(coordinator));
    }

    public Task<CommandPaletteOutcome> OpenAppAsync(string appKey, CancellationToken cancellationToken = default) =>
        _coordinator.OpenAppAsync(appKey, cancellationToken);

    public Task<CommandPaletteOutcome> OpenToolAsync(string toolId, CancellationToken cancellationToken = default) =>
        _coordinator.OpenToolAsync(toolId, cancellationToken);

    public Task<CommandPaletteOutcome> OpenPanelAsync(string panelKey, CancellationToken cancellationToken = default) =>
        _coordinator.OpenPanelAsync(panelKey, cancellationToken);

    public Task<CommandPaletteOutcome> RunActionAsync(string actionKey, CancellationToken cancellationToken = default) =>
        _coordinator.RunActionAsync(actionKey, cancellationToken);

    public string? GetUnavailableReason(CommandPaletteTarget target) =>
        _coordinator.GetUnavailableReason(target);

    public object? GetOpenAppWindow(string appKey) => _coordinator.GetOpenAppWindow(appKey);
}
