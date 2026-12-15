namespace TeachCraft.Roster;

/// <summary>
/// 应用侧的名单引用绑定：记住「这份工程引用的是名单库里的哪份名单、哪一版」，
/// 并在名单库变化时刷新「有新版本可用 / 名单已被删除」。
/// <para>
/// 只订阅名单库的本进程事件——不轮询、不定时器、不联网，也不去扫描别的应用的数据。
/// 应用在链接 / 解链时调用 <see cref="Attach"/> / <see cref="Detach"/>，
/// 界面订阅 <see cref="Changed"/> 刷新提示即可。
/// </para>
/// </summary>
public sealed class RosterBinding
{
    private readonly IRosterLibraryStore _store;
    private readonly EventHandler<RosterLibraryChangedEventArgs> _onStoreChanged;

    private RosterLink? _link;
    private bool _hasNewer;
    private bool _isMissing;
    private bool _subscribed;

    public RosterBinding(string appKey, IRosterLibraryStore? store = null)
    {
        AppKey = string.IsNullOrWhiteSpace(appKey) ? "app" : appKey;
        _store = store ?? RosterLibrary.Current;
        _onStoreChanged = (_, _) => Refresh();
    }

    public string AppKey { get; }

    public IRosterLibraryStore Store => _store;

    public RosterLink? Link => _link;

    public bool IsLinked => _link is not null;

    /// <summary>名单库里已经有比当前引用更新的版本。</summary>
    public bool HasNewerRevision => _hasNewer;

    /// <summary>名单库里的这份名单已经不在了（被删除或文件损坏）；工程自己的名单快照不受影响。</summary>
    public bool IsMissing => _isMissing;

    /// <summary>给老师看的引用说明；没有引用时为空。</summary>
    public string LinkedText =>
        _link is null ? string.Empty : $"名单库：{_link.RosterName} 第 {_link.Revision} 版";

    /// <summary>给老师看的提示：有新版本 / 名单已删除 / 什么都没有。</summary>
    public string StatusText
    {
        get
        {
            if (_link is null) return string.Empty;
            if (_isMissing) return "名单库里的这份名单已删除，工程里的名单不受影响。";
            if (_hasNewer) return "名单库里有新版本可用，确认升级后才会更新这份工程。";
            return string.Empty;
        }
    }

    /// <summary>引用、可用性或提示变化时触发（本进程内，不联网）。</summary>
    public event EventHandler? Changed;

    /// <summary>把工程指向名单库里的某个具体版本，并登记引用。</summary>
    public void Attach(RosterLink link)
    {
        ArgumentNullException.ThrowIfNull(link);

        if (_link is not null && !_link.IsSameRoster(link.RosterId))
            _store.ClearReference(AppKey, _link.RosterId);

        _link = link;
        _store.ReportReference(link, AppKey);
        EnsureSubscribed();
        Refresh();
        // 引用本身变了（即使可用性没变），界面也要跟着刷新。
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>解除引用（工程换了名单，或窗口关闭）。</summary>
    public void Detach()
    {
        if (_link is not null) _store.ClearReference(AppKey, _link.RosterId);
        _link = null;
        _hasNewer = false;
        _isMissing = false;
        Unsubscribe();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>重新核对名单库状态。</summary>
    public void Refresh()
    {
        var hasNewer = false;
        var missing = false;

        if (_link is { } link)
        {
            var summary = _store.Load().Rosters
                .FirstOrDefault(roster => string.Equals(roster.RosterId, link.RosterId, StringComparison.Ordinal));

            if (summary is null) missing = true;
            else hasNewer = summary.CurrentRevision > link.Revision;
        }

        var changed = hasNewer != _hasNewer || missing != _isMissing;
        _hasNewer = hasNewer;
        _isMissing = missing;

        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>名单库里的最新版本；没有引用时返回一句说明。</summary>
    public RosterGetResult GetLatest() =>
        _link is null
            ? new RosterGetResult(null, "这份工程还没有引用名单库里的名单。")
            : _store.Get(_link.RosterId);

    /// <summary>用工程当前的名单拼出「当前版本」快照，交给升级确认页做差异。</summary>
    public RosterSnapshot? CurrentSnapshot(IReadOnlyList<RosterEntry> currentEntries) =>
        _link?.ToSnapshot(currentEntries);

    /// <summary>应用当前名单与目标版本的差异（升级确认页用）。</summary>
    public RosterDiff? DiffAgainst(IReadOnlyList<RosterEntry> currentEntries, RosterSnapshot target) =>
        _link is null ? null : RosterDiff.Compute(currentEntries, target.Entries);

    private void EnsureSubscribed()
    {
        if (_subscribed) return;
        _store.Changed += _onStoreChanged;
        _subscribed = true;
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _store.Changed -= _onStoreChanged;
        _subscribed = false;
    }
}
