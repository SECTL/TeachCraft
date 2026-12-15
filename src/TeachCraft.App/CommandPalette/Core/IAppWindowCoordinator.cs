using System.Threading;
using System.Threading.Tasks;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 应用级窗口协调器。两层命令入口（主窗口内嵌面板与全局唤起框）都只认它，
/// 不再各自持有主窗口：打开、创建或唤回主窗口与各常备应用都从这里走同一批真实入口。
///
/// 它是 <see cref="ICommandPaletteHost"/> 的超集——命令的声明式目标照旧由它分发，
/// 额外多出「唤回主窗口」「把问题预填进 Agent 输入框」这两个只有全局入口才需要的动作。
/// </summary>
public interface IAppWindowCoordinator : ICommandPaletteHost
{
    /// <summary>
    /// 两层入口共用的最近使用记录。必须是同一份：两个入口各读各的会互相覆盖，
    /// 老师攒下的排序偏好会在下一次唤起时悄悄丢一半。
    /// </summary>
    ICommandPaletteUsageStore UsageStore { get; }

    /// <summary>
    /// 唤回主窗口（最小化则还原后再置前）。主窗口还没创建时返回 false。
    /// 主窗口已经是活动窗口时什么都不做——应用内面板不该因此丢掉焦点。
    /// </summary>
    Task<bool> ShowMainWindowAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 打开或唤回 Agent 窗口并把问题填进输入框。
    /// 只预填、不发送：模型是否联网仍由 Agent 设置里的开关决定，这里不构造请求、不建立连接。
    /// </summary>
    Task<CommandPaletteOutcome> PrefillAgentAsync(string question, CancellationToken cancellationToken = default);
}
