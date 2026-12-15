using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 测试用的假宿主：记下每次调用，并可按目标声明「不可用」。
/// 命令面板的执行路径因此可以在没有窗口的单元测试里走完。
/// </summary>
public sealed class FakeCommandPaletteHost : ICommandPaletteHost
{
    private readonly Dictionary<string, string> _unavailable = new(StringComparer.OrdinalIgnoreCase);

    public List<CommandPaletteTarget> Calls { get; } = new();

    /// <summary>各目标类型的执行结果；未设置时按成功处理。</summary>
    public Dictionary<CommandPaletteTargetKind, CommandPaletteOutcome> Outcomes { get; } = new();

    public Dictionary<string, object> OpenWindows { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int NetworkRequestCount { get; private set; }

    /// <summary>声明某个目标不可用（key 形如 <c>app:seatgrid</c>）。</summary>
    public FakeCommandPaletteHost MarkUnavailable(CommandPaletteTarget target, string reason)
    {
        _unavailable[Key(target)] = reason;
        return this;
    }

    public Task<CommandPaletteOutcome> OpenAppAsync(string appKey, CancellationToken cancellationToken = default) =>
        Invoke(CommandPaletteTarget.App(appKey));

    public Task<CommandPaletteOutcome> OpenToolAsync(string toolId, CancellationToken cancellationToken = default) =>
        Invoke(CommandPaletteTarget.Tool(toolId));

    public Task<CommandPaletteOutcome> OpenPanelAsync(string panelKey, CancellationToken cancellationToken = default) =>
        Invoke(CommandPaletteTarget.Panel(panelKey));

    public Task<CommandPaletteOutcome> RunActionAsync(string actionKey, CancellationToken cancellationToken = default) =>
        Invoke(CommandPaletteTarget.Action(actionKey));

    public string? GetUnavailableReason(CommandPaletteTarget target) =>
        _unavailable.TryGetValue(Key(target), out var reason) ? reason : null;

    public object? GetOpenAppWindow(string appKey) =>
        OpenWindows.TryGetValue(appKey, out var window) ? window : null;

    /// <summary>测试用：模拟一次联网请求（真实宿主永远不该让面板走到这里）。</summary>
    public void RecordNetworkRequest() => NetworkRequestCount++;

    private Task<CommandPaletteOutcome> Invoke(CommandPaletteTarget target)
    {
        Calls.Add(target);
        var outcome = Outcomes.TryGetValue(target.Kind, out var configured)
            ? configured
            : CommandPaletteOutcome.Ok();
        return Task.FromResult(outcome);
    }

    private static string Key(CommandPaletteTarget target) => $"{target.Kind}:{target.Key}";
}
