using System;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>命令要触达的真实入口类型。</summary>
public enum CommandPaletteTargetKind
{
    /// <summary>常备应用窗口（key 取 ToolDescriptionCatalog.AppKeys）。</summary>
    App,

    /// <summary>工具抽屉（id 取 ToolDescriptionCatalog.ToolIds）。</summary>
    Tool,

    /// <summary>主窗口侧栏抽屉：account / update / security / control / workbuddy / privacy / oobe / project。</summary>
    Panel,

    /// <summary>主窗口内的一次性动作：lock-now / clear-search / show-all-apps 等。</summary>
    Action,
}

/// <summary>
/// 命令的声明式目标。执行器（宿主）按类型分发到真实入口，
/// Provider 只声明「点这条命令要去哪」，不自己碰窗口。
/// </summary>
public sealed record CommandPaletteTarget(CommandPaletteTargetKind Kind, string Key)
{
    public static CommandPaletteTarget App(string key) => new(CommandPaletteTargetKind.App, key);

    public static CommandPaletteTarget Tool(string id) => new(CommandPaletteTargetKind.Tool, id);

    public static CommandPaletteTarget Panel(string key) => new(CommandPaletteTargetKind.Panel, key);

    public static CommandPaletteTarget Action(string key) => new(CommandPaletteTargetKind.Action, key);
}

/// <summary>
/// 稳定命令 ID 的唯一拼法。使用记录只记这个 ID，所以它必须跨版本不变：
/// 应用与抽屉是 <c>open-&lt;key&gt;</c>，工具是 <c>open-tool-&lt;id&gt;</c>，动作是 <c>action-&lt;key&gt;</c>。
/// </summary>
public static class CommandPaletteIds
{
    public static string App(string appKey) => $"open-{appKey}";

    public static string Tool(string toolId) => $"open-tool-{toolId}";

    public static string Panel(string panelKey) => $"open-{panelKey}";

    public static string Action(string actionKey) => $"action-{actionKey}";
}
