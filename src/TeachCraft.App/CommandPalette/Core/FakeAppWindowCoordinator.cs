using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 测试与走查用的假协调器：记下每一次调用（含预填给 Agent 的那句话），
/// 并可按目标声明「不可用」与执行结果。两层入口的执行路径因此可以在没有窗口的单元测试里走完。
///
/// 它不打开任何窗口、不联网、不调用模型；预填只把文字记下来。
/// </summary>
public sealed class FakeAppWindowCoordinator : IAppWindowCoordinator
{
    private readonly Dictionary<string, string> _unavailable = new(StringComparer.OrdinalIgnoreCase);

    public FakeAppWindowCoordinator(ICommandPaletteUsageStore? usageStore = null)
    {
        UsageStore = usageStore ?? new InMemoryCommandPaletteUsageStore();
    }

    public ICommandPaletteUsageStore UsageStore { get; }

    public List<CommandPaletteTarget> Calls { get; } = new();

    /// <summary>各目标类型的执行结果；未设置时按成功处理。</summary>
    public Dictionary<CommandPaletteTargetKind, CommandPaletteOutcome> Outcomes { get; } = new();

    public Dictionary<string, object> OpenWindows { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>预填给 Agent 的每一句话（顺序即调用顺序）。只预填、不发送。</summary>
    public List<string> PrefilledQuestions { get; } = new();

    /// <summary>预填的结果；未设置时按成功处理。</summary>
    public CommandPaletteOutcome? NextPrefillOutcome { get; set; }

    public int ShowMainWindowCount { get; private set; }

    /// <summary>模型请求次数。预填路径永远不会让它变成非 0。</summary>
    public int ModelRequestCount { get; private set; }

    public int NetworkRequestCount { get; private set; }

    /// <summary>声明某个目标不可用。</summary>
    public FakeAppWindowCoordinator MarkUnavailable(CommandPaletteTarget target, string reason)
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

    public Task<bool> ShowMainWindowAsync(CancellationToken cancellationToken = default)
    {
        ShowMainWindowCount++;
        return Task.FromResult(true);
    }

    public Task<CommandPaletteOutcome> PrefillAgentAsync(
        string question,
        CancellationToken cancellationToken = default)
    {
        PrefilledQuestions.Add(question);
        return Task.FromResult(NextPrefillOutcome ?? CommandPaletteOutcome.Ok(string.Empty, returnFocus: false));
    }

    public string? GetUnavailableReason(CommandPaletteTarget target) =>
        _unavailable.TryGetValue(Key(target), out var reason) ? reason : null;

    public object? GetOpenAppWindow(string appKey) =>
        OpenWindows.TryGetValue(appKey, out var window) ? window : null;

    /// <summary>测试用：模拟一次联网请求（真实协调器永远不该让面板走到这里）。</summary>
    public void RecordNetworkRequest() => NetworkRequestCount++;

    /// <summary>测试用：模拟一次模型请求（预填路径永远不该走到这里）。</summary>
    public void RecordModelRequest() => ModelRequestCount++;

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
