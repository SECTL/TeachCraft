using System.Threading;
using System.Threading.Tasks;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 命令面板与主窗口之间的全部接触面。Provider 只认这个接口，
/// 因此 Provider 可以在没有窗口的单元测试里跑完注册、检索与执行判定。
///
/// 宿主只做「把已经存在的入口再走一遍」：打开应用走 Ensure*WindowOpen，
/// 打开抽屉走 ViewModel.Open*Panel，工具走 ViewModel.FindTool + OpenTool。
/// 这里不新增任何联网路径，也没有任何地方会调用模型。
/// </summary>
public interface ICommandPaletteHost
{
    Task<CommandPaletteOutcome> OpenAppAsync(string appKey, CancellationToken cancellationToken = default);

    Task<CommandPaletteOutcome> OpenToolAsync(string toolId, CancellationToken cancellationToken = default);

    Task<CommandPaletteOutcome> OpenPanelAsync(string panelKey, CancellationToken cancellationToken = default);

    Task<CommandPaletteOutcome> RunActionAsync(string actionKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// 目标当前是否不可用；可用返回 null，不可用返回一句中文原因。
    /// 不可用的命令要显示成禁用项并写明原因，绝不能静默吞掉点击。
    /// </summary>
    string? GetUnavailableReason(CommandPaletteTarget target);

    /// <summary>已经打开的应用窗口（没有则返回 null）。只给确实需要直达窗口内部公开入口的 Provider 用。</summary>
    object? GetOpenAppWindow(string appKey);
}
