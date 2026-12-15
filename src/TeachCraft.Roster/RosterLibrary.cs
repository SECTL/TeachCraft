namespace TeachCraft.Roster;

/// <summary>
/// 名单库入口：各应用通过 <see cref="Current"/> 拿到同一个存储实例。
/// 走查与测试用 <see cref="UseInMemory"/> 换成内存实现，绝不碰开发者本机的名单库。
/// </summary>
public static class RosterLibrary
{
    private static IRosterLibraryStore _current = new FileRosterLibraryStore();

    public static IRosterLibraryStore Current => _current;

    public static void Use(IRosterLibraryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _current = store;
    }

    public static InMemoryRosterLibraryStore UseInMemory(IEnumerable<RosterSnapshot>? seed = null)
    {
        var store = new InMemoryRosterLibraryStore(seed);
        _current = store;
        return store;
    }

    public static IRosterLibraryStore UseDefault()
    {
        _current = new FileRosterLibraryStore();
        return _current;
    }
}

/// <summary>应用侧常用的小工具。</summary>
public static class RosterLibraryExtensions
{
    /// <summary>
    /// 名单库里这份名单是否已经有比引用更新的版本。
    /// 只读名单库自己的文件夹，不扫描任何应用的数据；名单已被删除时返回 false。
    /// </summary>
    public static bool HasNewerRevision(this IRosterLibraryStore store, RosterLink link)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (link is null || string.IsNullOrWhiteSpace(link.RosterId)) return false;

        var summary = store.Load().Rosters
            .FirstOrDefault(roster => string.Equals(roster.RosterId, link.RosterId, StringComparison.Ordinal));

        return summary is not null && summary.CurrentRevision > link.Revision;
    }

    /// <summary>取这份名单的最新版本。</summary>
    public static RosterGetResult GetLatest(this IRosterLibraryStore store, string rosterId)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.Get(rosterId);
    }

    /// <summary>
    /// 名单库里已经没有这份名单（被删除或文件损坏）。
    /// 工程自己的名单快照不受影响，只是之后不能再升级。
    /// </summary>
    public static bool IsMissing(this IRosterLibraryStore store, RosterLink link)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (link is null || string.IsNullOrWhiteSpace(link.RosterId)) return true;

        return !store.Load().Rosters
            .Any(roster => string.Equals(roster.RosterId, link.RosterId, StringComparison.Ordinal));
    }

    /// <summary>把某个应用对名单的引用登记到名单库（只在本进程内存里）。</summary>
    public static void Link(this IRosterLibraryStore store, string appKey, RosterLink link)
    {
        ArgumentNullException.ThrowIfNull(store);
        store.ReportReference(link, appKey);
    }
}
