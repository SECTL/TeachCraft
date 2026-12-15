using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.Shared;

namespace TeachCraft.App.GlobalSummon;

/// <summary>悬浮框关闭事件：这次关闭是不是由一条命令引起的（焦点归谁）。</summary>
public sealed record GlobalSummonClosedEventArgs(bool CommandTookFocus);

/// <summary>
/// 全局唤起框的状态机。刻意不引用任何 Avalonia 控件类型，
/// 因此「本地结果永远优先」「本地无结果也不自动发给模型」「查询文字不进最近使用」
/// 这几条都能在没有窗口的单元测试里走完。
///
/// 检索、分组、最近使用排序与执行分发全部复用命令面板的那一套：
/// <see cref="CommandPaletteIndex"/> + <see cref="CommandPaletteDispatcher"/>，这里不另写一份。
/// 它不碰窗口、不起进程、不联网、不调用模型。
/// </summary>
public sealed partial class GlobalSummonViewModel : ObservableObject
{
    /// <summary>翻页一次移动的行数。</summary>
    public const int PageSize = 8;

    private readonly CommandPaletteIndex _index;
    private readonly IAppWindowCoordinator _coordinator;
    private readonly ICommandPaletteUsageStore _usageStore;
    private readonly Func<DateTimeOffset> _clock;

    private CommandPaletteUsage _usage;

    public GlobalSummonViewModel(
        CommandPaletteIndex index,
        IAppWindowCoordinator coordinator,
        ICommandPaletteUsageStore usageStore,
        Func<DateTimeOffset>? clock = null)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _usageStore = usageStore ?? throw new ArgumentNullException(nameof(usageStore));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        // 读盘永不抛：记录损坏时存储自己按空记录处理，唤起框不能因为它起不来。
        _usage = _usageStore.Load() ?? CommandPaletteUsage.Empty;
    }

    public CommandPaletteIndex Index => _index;

    [ObservableProperty] private bool _isOpen;

    [ObservableProperty] private string _query = string.Empty;

    /// <summary>扁平结果行（展示顺序即键盘导航顺序）。</summary>
    public ObservableCollection<GlobalSummonRowViewModel> Rows { get; } = new();

    [ObservableProperty] private int _selectedIndex = -1;

    /// <summary>底栏提示：禁用原因、执行失败或「没有选中」时的一句话。</summary>
    [ObservableProperty] private string _hintText = string.Empty;

    /// <summary>守卫拦下：只显示原因，一条命令都不执行。</summary>
    [ObservableProperty] private bool _isBlocked;

    [ObservableProperty] private string _blockedReason = string.Empty;

    public GlobalSummonRowViewModel? SelectedRow =>
        SelectedIndex >= 0 && SelectedIndex < Rows.Count ? Rows[SelectedIndex] : null;

    public bool HasResults => Rows.Count > 0;

    public bool HasNoResults => Rows.Count == 0;

    public bool HasQuery => !string.IsNullOrWhiteSpace(Query);

    /// <summary>有没有本地命令命中（Agent 提问行不算）。</summary>
    public bool HasLocalResults => Rows.Any(row => !row.IsAskAgent);

    public bool HasAskAgentRow => Rows.Any(row => row.IsAskAgent);

    public string ResultSummary => HasLocalResults
        ? $"{Rows.Count(row => !row.IsAskAgent)} 条本机命令"
        : HasQuery ? "没有匹配的本机命令" : "没有可显示的命令";

    /// <summary>最近使用记录（只含稳定命令 ID 与时间）。</summary>
    public CommandPaletteUsage Usage => _usage;

    public event EventHandler<GlobalSummonClosedEventArgs>? Closed;

    public event EventHandler<GlobalSummonExecutedEventArgs>? Executed;

    /// <summary>
    /// 打开悬浮框。<paramref name="blockedReason"/> 非空时进入「被拦下」状态：
    /// 输入框禁用、不列命令、不执行任何东西，只把原因摆出来。
    /// </summary>
    public void Open(string? blockedReason = null)
    {
        IsBlocked = !string.IsNullOrWhiteSpace(blockedReason);
        BlockedReason = IsBlocked ? blockedReason! : string.Empty;
        HintText = string.Empty;
        IsOpen = true;

        // 打开时重新读一次记录：内嵌面板与悬浮框共用同一份文件，
        // 另一边刚用过的命令必须立刻排到前面，而不是被这里的旧快照覆盖掉。
        _usage = _usageStore.Load() ?? CommandPaletteUsage.Empty;

        // 每次打开都从空查询开始：悬浮框不替老师记住上一段输入的文字。
        if (Query.Length > 0) Query = string.Empty;
        Refresh();
    }

    /// <summary>关闭悬浮框。<paramref name="commandTookFocus"/> 为 true 表示焦点交给刚打开的窗口。</summary>
    public void Close(bool commandTookFocus = false)
    {
        if (!IsOpen) return;

        IsOpen = false;
        Closed?.Invoke(this, new GlobalSummonClosedEventArgs(commandTookFocus));
    }

    /// <summary>上下移动选择（到头回绕）。返回是否真的动了。</summary>
    public bool MoveSelection(int delta)
    {
        if (!IsOpen || IsBlocked || Rows.Count == 0)
        {
            SetSelectedIndex(-1);
            return false;
        }

        var next = SelectedIndex < 0
            ? (delta > 0 ? 0 : Rows.Count - 1)
            : SelectedIndex + delta;

        if (next < 0) next = Rows.Count - 1;
        else if (next >= Rows.Count) next = 0;

        SetSelectedIndex(next);
        return true;
    }

    /// <summary>翻页：PageUp / PageDown。</summary>
    public bool MovePage(int direction) => MoveSelection(direction * PageSize);

    /// <summary>
    /// 明确选中某一行（鼠标点击与走查通道用）。键盘导航走 <see cref="MoveSelection"/>。
    /// 「询问知微 Agent」只有在被明确选中之后才会进入 Agent 流程。
    /// </summary>
    public bool SelectRow(int index)
    {
        if (!IsOpen || IsBlocked || index < 0 || index >= Rows.Count) return false;
        SetSelectedIndex(index);
        return true;
    }

    /// <summary>回车：执行当前选中的行。没有选中时什么也不做——不会因此把问题发给模型。</summary>
    public Task<CommandPaletteOutcome> ActivateAsync(CancellationToken cancellationToken = default)
    {
        if (!IsOpen) return Task.FromResult(CommandPaletteOutcome.Stay("悬浮框没有打开。"));
        if (IsBlocked) return Task.FromResult(CommandPaletteOutcome.Stay(BlockedReason));
        if (SelectedRow is not { } row)
            return Task.FromResult(CommandPaletteOutcome.Stay("没有选中的命令；如需询问 Agent，请先用 ↑↓ 选中那一行。"));

        return ActivateAsync(row, cancellationToken);
    }

    /// <summary>执行指定的一行（鼠标点击与回车共用）。</summary>
    public async Task<CommandPaletteOutcome> ActivateAsync(
        GlobalSummonRowViewModel row,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (!IsOpen) return CommandPaletteOutcome.Stay("悬浮框没有打开。");

        if (IsBlocked)
        {
            HintText = BlockedReason;
            return CommandPaletteOutcome.Stay(BlockedReason);
        }

        // 「询问知微 Agent」：只预填、不发送；它不是命令，永远不进最近使用记录。
        if (row.IsAskAgent)
        {
            var question = row.AskAgentQuery;
            CommandPaletteOutcome asked;
            try
            {
                asked = await _coordinator.PrefillAgentAsync(question, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                asked = CommandPaletteOutcome.Stay(ErrorText.Describe(ex, "打开 Agent"));
            }

            if (!asked.Succeeded)
            {
                HintText = asked.Message;
                Executed?.Invoke(this, new GlobalSummonExecutedEventArgs(row, asked));
                return asked;
            }

            HintText = string.Empty;
            Executed?.Invoke(this, new GlobalSummonExecutedEventArgs(row, asked));
            Close(commandTookFocus: true);
            return asked;
        }

        var item = row.Command!.Item;

        // 禁用项：把原因摆在底栏，悬浮框保持打开——绝不静默吞掉这次点击。
        if (!item.IsEnabled)
        {
            var reason = string.IsNullOrWhiteSpace(item.DisabledReason) ? "这个命令现在不可用。" : item.DisabledReason!;
            HintText = reason;
            return CommandPaletteOutcome.Stay(reason);
        }

        CommandPaletteOutcome outcome;
        try
        {
            outcome = await CommandPaletteDispatcher
                .ExecuteAsync(_coordinator, item, cancellationToken)
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            outcome = CommandPaletteOutcome.Stay(ErrorText.Describe(ex, "执行命令"));
        }

        if (!outcome.Succeeded)
        {
            HintText = outcome.Message;
            Executed?.Invoke(this, new GlobalSummonExecutedEventArgs(row, outcome));
            return outcome;
        }

        // 只记稳定命令 ID 与时间：查询文字与提问正文一个都不落盘。
        RecordUsage(item.Id);
        Executed?.Invoke(this, new GlobalSummonExecutedEventArgs(row, outcome));

        if (outcome.ClosePalette)
        {
            HintText = string.Empty;
            // 命令打开了别的窗口（或把主窗口唤回了前台）：焦点归它，不还回召唤前的系统窗口。
            Close(commandTookFocus: true);
        }
        else
        {
            HintText = outcome.Message;
        }

        return outcome;
    }

    private void RecordUsage(string commandId)
    {
        _usage = _usage.WithUse(commandId, _clock())
            .PrunedTo(_index.Items.Select(i => i.Id).ToArray());

        // 存不下来不影响本次使用：最近使用只是排序偏好，不是必须落盘的状态。
        _usageStore.Save(_usage);
    }

    private void Refresh()
    {
        Rows.Clear();

        // 被守卫拦下时一条命令都不列：悬浮框只负责把原因摆出来。
        if (IsBlocked)
        {
            SetSelectedIndex(-1);
            OnPropertyChanged(nameof(HasResults));
            OnPropertyChanged(nameof(HasNoResults));
            OnPropertyChanged(nameof(HasLocalResults));
            OnPropertyChanged(nameof(HasAskAgentRow));
            OnPropertyChanged(nameof(ResultSummary));
            return;
        }

        var results = _index.Search(Query, _usage);

        CommandPaletteGroup? previousGroup = null;
        foreach (var entry in results.Entries)
        {
            var showHeader = previousGroup != entry.Group;
            previousGroup = entry.Group;
            Rows.Add(GlobalSummonRowViewModel.ForCommand(entry, showHeader));
        }

        // 「询问知微 Agent」只在有查询时出现，并且永远排在本地结果之后。
        if (HasQuery) Rows.Add(GlobalSummonRowViewModel.ForAskAgent(Query));

        // 本地结果永远优先：有命中就默认选中第一条本地命令；
        // 一条本地命令都没有时默认不选中任何行——回车因此什么也不会发出去。
        SetSelectedIndex(results.Entries.Count > 0 ? 0 : -1);

        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(HasNoResults));
        OnPropertyChanged(nameof(HasLocalResults));
        OnPropertyChanged(nameof(HasAskAgentRow));
        OnPropertyChanged(nameof(ResultSummary));
    }

    private void SetSelectedIndex(int index)
    {
        SelectedIndex = index;
        for (var i = 0; i < Rows.Count; i++)
            Rows[i].IsSelected = i == index;
        OnPropertyChanged(nameof(SelectedRow));
    }

    partial void OnQueryChanged(string value) => Refresh();

    partial void OnSelectedIndexChanged(int value) => OnPropertyChanged(nameof(SelectedRow));
}

/// <summary>执行事件：执行了哪一行、结果如何。</summary>
public sealed record GlobalSummonExecutedEventArgs(GlobalSummonRowViewModel Row, CommandPaletteOutcome Outcome);
