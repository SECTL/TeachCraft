using Avalonia.Controls;

namespace TeachCraft.Roster.App;

/// <summary>升级确认的结果：目标版本 + 应用要套用的方案。</summary>
public sealed record RosterUpgradeDecision(RosterSnapshot Target, RosterUpgradePlan Plan);

/// <summary>
/// 名单库界面的统一入口。各应用只调用这几个方法，不直接碰名单库文件。
/// </summary>
public static class RosterWindows
{
    /// <summary>打开统一选择器，返回所选名单的具体版本；取消返回 null。</summary>
    public static Task<RosterSnapshot?> PickAsync(
        Window owner,
        IRosterLibraryStore? store = null,
        string? title = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var window = new RosterPickerWindow(store, title);
        return window.ShowDialog<RosterSnapshot?>(owner);
    }

    /// <summary>把当前名单存入名单库（新建或追加新版本）；取消返回 null。</summary>
    public static Task<RosterSnapshot?> SaveAsync(
        Window owner,
        IReadOnlyList<RosterEntry> entries,
        string appLabel,
        string? defaultName = null,
        string? defaultClassName = null,
        IRosterLibraryStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var window = new RosterSaveWindow(entries, appLabel, defaultName, defaultClassName, store);
        return window.ShowDialog<RosterSnapshot?>(owner);
    }

    /// <summary>打开升级确认页；取消返回 null，当前工程保持原样。</summary>
    public static Task<RosterUpgradeDecision?> ConfirmUpgradeAsync(
        Window owner,
        RosterSnapshot current,
        RosterSnapshot target)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var window = new RosterUpgradeWindow(current, target);
        return window.ShowDialog<RosterUpgradeDecision?>(owner);
    }

    /// <summary>创建名单库窗口（由宿主决定单实例与显示方式）。</summary>
    public static RosterLibraryWindow CreateLibraryWindow(IRosterLibraryStore? store = null) =>
        new(store);
}
