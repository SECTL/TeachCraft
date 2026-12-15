using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.Shared;

namespace TeachCraft.App.CommandPalette;

/// <summary>面板关闭事件：是否归还焦点、打开面板前焦点在哪。</summary>
public sealed record CommandPaletteClosedEventArgs(bool ReturnFocus, object? FocusOrigin);

/// <summary>命令执行事件：执行了哪条、结果如何。</summary>
public sealed record CommandPaletteExecutedEventArgs(CommandPaletteItem Item, CommandPaletteOutcome Outcome);

/// <summary>
/// 命令面板的状态机。刻意不引用任何 Avalonia 控件类型，
/// 因此键盘导航、禁用项、使用记录与焦点归还都能在没有窗口的单元测试里走完。
///
/// 它只做四件事：把查询交给索引、把选择停在某一行、把回车交给宿主、把用过的命令记下来。
/// 它不碰窗口、不起进程、不联网、不调用模型。
/// </summary>
public sealed partial class CommandPaletteViewModel : ObservableObject
{
    private readonly CommandPaletteIndex _index;
    private readonly ICommandPaletteHost _host;
    private readonly ICommandPaletteUsageStore _usageStore;
    private readonly Func<DateTimeOffset> _clock;

    private CommandPaletteUsage _usage;
    private object? _focusOrigin;

    public CommandPaletteViewModel(
        CommandPaletteIndex index,
        ICommandPaletteHost host,
        ICommandPaletteUsageStore usageStore,
        Func<DateTimeOffset>? clock = null)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _usageStore = usageStore ?? throw new ArgumentNullException(nameof(usageStore));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        // 读盘永不抛：记录损坏时存储自己按空记录处理并留备份，主界面启动不能被它挡住。
        _usage = _usageStore.Load() ?? CommandPaletteUsage.Empty;
    }

    /// <summary>
    /// 打开守卫。由窗口注入：引导遮罩、只读锁定、输出对话框打开期间都不许开面板。
    /// </summary>
    public Func<bool>? CanOpen { get; set; }

    public CommandPaletteIndex Index => _index;

    /// <summary>面板是否打开。必须是可观察属性：界面层的 IsVisible 绑在它上面。</summary>
    [ObservableProperty] private bool _isOpen;

    [ObservableProperty] private string _query = string.Empty;

    /// <summary>扁平结果行（展示顺序即键盘导航顺序）。</summary>
    public ObservableCollection<CommandPaletteRowViewModel> Rows { get; } = new();

    [ObservableProperty] private int _selectedIndex = -1;

    /// <summary>底栏提示：禁用原因或执行失败时的一句话。</summary>
    [ObservableProperty] private string _hintText = string.Empty;

    public CommandPaletteRowViewModel? SelectedRow =>
        SelectedIndex >= 0 && SelectedIndex < Rows.Count ? Rows[SelectedIndex] : null;

    public bool HasResults => Rows.Count > 0;

    public bool HasNoResults => Rows.Count == 0;

    public bool HasQuery => !string.IsNullOrWhiteSpace(Query);

    public string ResultSummary => HasResults ? $"{Rows.Count} 条命令" : "没有匹配的命令";

    /// <summary>最近使用记录（只含稳定命令 ID 与时间）。</summary>
    public CommandPaletteUsage Usage => _usage;

    public event EventHandler<object?>? Opened;

    public event EventHandler<CommandPaletteClosedEventArgs>? Closed;

    public event EventHandler<CommandPaletteExecutedEventArgs>? Executed;

    /// <summary>打开面板。<paramref name="focusOrigin"/> 是打开前的焦点控件，关闭时原样还回去。</summary>
    public bool Open(object? focusOrigin = null)
    {
        if (IsOpen) return true;
        if (CanOpen is { } guard && !guard()) return false;

        _focusOrigin = focusOrigin;
        IsOpen = true;
        HintText = string.Empty;

        // 打开时重新读一次记录：全局唤起框与本面板共用同一份文件，
        // 另一边刚用过的命令必须立刻排到前面，而不是被本面板的旧快照覆盖掉。
        _usage = _usageStore.Load() ?? CommandPaletteUsage.Empty;

        // 每次打开都从空查询开始：面板不替老师记住上一段输入的文字。
        if (Query.Length > 0) Query = string.Empty;
        Refresh();

        Opened?.Invoke(this, focusOrigin);
        return true;
    }

    /// <summary>关闭面板。<paramref name="returnFocus"/> 为 false 表示焦点交给刚打开的窗口。</summary>
    public void Close(bool returnFocus = true)
    {
        if (!IsOpen) return;

        IsOpen = false;
        var origin = _focusOrigin;
        _focusOrigin = null;
        Closed?.Invoke(this, new CommandPaletteClosedEventArgs(returnFocus, origin));
    }

    /// <summary>上下移动选择（到头回绕）。返回是否真的动了。</summary>
    public bool MoveSelection(int delta)
    {
        if (!IsOpen || Rows.Count == 0)
        {
            SetSelectedIndex(-1);
            return false;
        }

        var next = SelectedIndex + delta;
        if (next < 0) next = Rows.Count - 1;
        else if (next >= Rows.Count) next = 0;

        SetSelectedIndex(next);
        return true;
    }

    /// <summary>回车：执行当前选中的命令。</summary>
    public Task<CommandPaletteOutcome> ActivateAsync(CancellationToken cancellationToken = default)
    {
        if (!IsOpen) return Task.FromResult(CommandPaletteOutcome.Stay("命令面板没有打开。"));
        if (SelectedRow is not { } row) return Task.FromResult(CommandPaletteOutcome.Stay("没有可执行的命令。"));
        return ActivateAsync(row, cancellationToken);
    }

    /// <summary>执行指定的一行（鼠标点击与回车共用）。</summary>
    public async Task<CommandPaletteOutcome> ActivateAsync(
        CommandPaletteRowViewModel row,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(row);

        var item = row.Item;

        // 禁用项：把原因摆在底栏，面板保持打开——绝不静默吞掉这次点击。
        if (!item.IsEnabled)
        {
            var reason = string.IsNullOrWhiteSpace(item.DisabledReason) ? "这个命令现在不可用。" : item.DisabledReason!;
            HintText = reason;
            return CommandPaletteOutcome.Stay(reason);
        }

        CommandPaletteOutcome outcome;
        try
        {
            outcome = await DispatchAsync(item, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            outcome = CommandPaletteOutcome.Stay(ErrorText.Describe(ex, "执行命令"));
        }

        if (!outcome.Succeeded)
        {
            HintText = outcome.Message;
            Executed?.Invoke(this, new CommandPaletteExecutedEventArgs(item, outcome));
            return outcome;
        }

        RecordUsage(item.Id);
        Executed?.Invoke(this, new CommandPaletteExecutedEventArgs(item, outcome));

        if (outcome.ClosePalette)
        {
            HintText = string.Empty;
            Close(outcome.ReturnFocus);
        }
        else
        {
            HintText = outcome.Message;
        }

        return outcome;
    }

    /// <summary>空态里的「清空查询」。</summary>
    public void ClearQuery()
    {
        Query = string.Empty;
        HintText = string.Empty;
    }

    /// <summary>空态里的「查看全部应用」：走同一条命令入口，而不是另写一套动作。</summary>
    public Task<CommandPaletteOutcome> ShowAllAppsAsync(CancellationToken cancellationToken = default)
    {
        var item = _index.Find(CommandPaletteIds.Action("show-all-apps"));
        if (item is null)
            return Task.FromResult(CommandPaletteOutcome.Stay("当前没有「查看全部应用」这个命令。"));

        return ActivateAsync(new CommandPaletteRowViewModel(
            new CommandPaletteResultEntry(item, 0, item.Group, false), showGroupHeader: false), cancellationToken);
    }

    /// <summary>
    /// 分发只走 <see cref="CommandPaletteDispatcher"/>：全局唤起框用的是同一份，
    /// 两层入口因此不可能出现「面板能执行、唤起框执行不了」的偏差。
    /// </summary>
    private Task<CommandPaletteOutcome> DispatchAsync(CommandPaletteItem item, CancellationToken cancellationToken) =>
        CommandPaletteDispatcher.ExecuteAsync(_host, item, cancellationToken);

    private void RecordUsage(string commandId)
    {
        _usage = _usage.WithUse(commandId, _clock())
            .PrunedTo(_index.Items.Select(i => i.Id).ToArray());

        // 存不下来不影响本次使用：最近使用只是排序偏好，不是必须落盘的状态。
        _usageStore.Save(_usage);
    }

    private void Refresh()
    {
        var results = _index.Search(Query, _usage);

        Rows.Clear();
        CommandPaletteGroup? previousGroup = null;
        foreach (var entry in results.Entries)
        {
            var showHeader = previousGroup != entry.Group;
            previousGroup = entry.Group;
            Rows.Add(new CommandPaletteRowViewModel(entry, showHeader));
        }

        SetSelectedIndex(Rows.Count > 0 ? 0 : -1);
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(HasNoResults));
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
