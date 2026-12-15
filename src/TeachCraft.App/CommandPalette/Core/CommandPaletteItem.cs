using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 一条命令。<see cref="Id"/> 是稳定契约（使用记录只记它），
/// <see cref="Title"/> 是给人看的名字，<see cref="Keywords"/> 是别名与检索词。
///
/// 执行只有两条路：声明式 <see cref="Target"/>（由宿主分发到真实入口），
/// 或自定义 <see cref="Execute"/>（必须走 <see cref="ICommandPaletteHost"/>，不得自己起窗口 / 起进程 / 联网）。
/// </summary>
public sealed class CommandPaletteItem
{
    /// <summary>稳定命令 ID，如 <c>open-seatgrid</c>、<c>open-tool-pdf-merge</c>、<c>open-agent</c>。</summary>
    public required string Id { get; init; }

    /// <summary>显示名。</summary>
    public required string Title { get; init; }

    /// <summary>副标题：英文 ID 或一句话定位。</summary>
    public string Subtitle { get; init; } = string.Empty;

    public CommandPaletteGroup Group { get; init; } = CommandPaletteGroup.Action;

    /// <summary>别名与检索词（不含标题本身）。中文别名会同时进拼音检索面。</summary>
    public IReadOnlyList<string> Keywords { get; init; } = Array.Empty<string>();

    /// <summary>行首的小标记文字（一个字或符号），留空则不显示。</summary>
    public string Glyph { get; init; } = string.Empty;

    public CommandPaletteTarget? Target { get; init; }

    /// <summary>自定义执行器。为 null 时按 <see cref="Target"/> 交给宿主。</summary>
    public Func<ICommandPaletteHost, CancellationToken, Task<CommandPaletteOutcome>>? Execute { get; init; }

    /// <summary>
    /// 可用性探针：返回 null 表示可用，否则返回禁用原因。
    /// 不写探针时，索引会改问宿主的 <see cref="ICommandPaletteHost.GetUnavailableReason"/>。
    /// </summary>
    public Func<ICommandPaletteHost, string?>? UnavailableProbe { get; init; }

    /// <summary>同一分组内的稳定次序（小的在前）。</summary>
    public int Order { get; init; }

    /// <summary>索引构建时解析出的禁用原因；null 表示可用。</summary>
    public string? DisabledReason { get; internal set; }

    public bool IsEnabled => string.IsNullOrEmpty(DisabledReason);
}

/// <summary>Provider 声明命令的标准构造器，保证 ID 拼法与分组不会各写各的。</summary>
public static class CommandPaletteItems
{
    public static CommandPaletteItem App(
        string appKey,
        string title,
        string subtitle,
        IReadOnlyList<string>? keywords = null,
        string? glyph = null,
        int order = 0,
        Func<ICommandPaletteHost, string?>? unavailableProbe = null) => new()
    {
        Id = CommandPaletteIds.App(appKey),
        Title = title,
        Subtitle = subtitle,
        Group = CommandPaletteGroup.App,
        Keywords = keywords ?? Array.Empty<string>(),
        Glyph = glyph ?? string.Empty,
        Target = CommandPaletteTarget.App(appKey),
        Order = order,
        UnavailableProbe = unavailableProbe,
    };

    public static CommandPaletteItem Tool(
        string toolId,
        string title,
        string subtitle,
        IReadOnlyList<string>? keywords = null,
        string? glyph = null,
        int order = 0,
        Func<ICommandPaletteHost, string?>? unavailableProbe = null) => new()
    {
        Id = CommandPaletteIds.Tool(toolId),
        Title = title,
        Subtitle = subtitle,
        Group = CommandPaletteGroup.Tool,
        Keywords = keywords ?? Array.Empty<string>(),
        Glyph = glyph ?? string.Empty,
        Target = CommandPaletteTarget.Tool(toolId),
        Order = order,
        UnavailableProbe = unavailableProbe,
    };

    public static CommandPaletteItem Panel(
        string panelKey,
        string title,
        string subtitle,
        IReadOnlyList<string>? keywords = null,
        string? glyph = null,
        int order = 0,
        Func<ICommandPaletteHost, string?>? unavailableProbe = null) => new()
    {
        Id = CommandPaletteIds.Panel(panelKey),
        Title = title,
        Subtitle = subtitle,
        Group = CommandPaletteGroup.Action,
        Keywords = keywords ?? Array.Empty<string>(),
        Glyph = glyph ?? string.Empty,
        Target = CommandPaletteTarget.Panel(panelKey),
        Order = order,
        UnavailableProbe = unavailableProbe,
    };

    public static CommandPaletteItem Action(
        string actionKey,
        string title,
        string subtitle,
        IReadOnlyList<string>? keywords = null,
        string? glyph = null,
        int order = 0,
        Func<ICommandPaletteHost, string?>? unavailableProbe = null) => new()
    {
        Id = CommandPaletteIds.Action(actionKey),
        Title = title,
        Subtitle = subtitle,
        Group = CommandPaletteGroup.Action,
        Keywords = keywords ?? Array.Empty<string>(),
        Glyph = glyph ?? string.Empty,
        Target = CommandPaletteTarget.Action(actionKey),
        Order = order,
        UnavailableProbe = unavailableProbe,
    };
}
