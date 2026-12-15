using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.App.CommandPalette.Commands;

/// <summary>
/// 知微 Agent 本机工作台。它是一个窗口而不是抽屉，所以目标是 App（宿主在
/// <c>OpenAppAsync</c> 里单独认 <c>agent</c>）；但它不属于 8 件案头常备，
/// 分组上归「设置与操作」——与账号、更新、安全、集控并列。
///
/// 只声明入口：打开工作台不启用模型连接、不发起任何网络请求，
/// 联网仍然只能在 Agent 设置里由老师显式开启。
/// </summary>
public sealed class AgentCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "agent";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        new CommandPaletteItem
        {
            Id = CommandPaletteIds.App(CommandPaletteKeys.AgentApp),
            Title = "知微 Agent",
            Subtitle = "本机工作台 · 会话、记忆与任务清单",
            Group = CommandPaletteGroup.Action,
            Keywords = new[] { "agent", "智能体", "工作台", "记忆", "任务清单", "对话" },
            Target = CommandPaletteTarget.App(CommandPaletteKeys.AgentApp),
            Order = 10,
        },
    };
}
