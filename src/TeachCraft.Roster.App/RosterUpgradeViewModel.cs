using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TeachCraft.Roster.App;

/// <summary>
/// 升级确认页：把工程从「当前引用的版本」升级到名单库里的另一个版本。
/// 列出新增、移除、疑似匹配与字段变更；疑似匹配默认不合并，由老师逐条确认。
/// </summary>
public sealed class RosterUpgradeViewModel : ObservableObject
{
    private string _statusText;

    public RosterUpgradeViewModel(RosterSnapshot current, RosterSnapshot target)
    {
        Current = current ?? throw new ArgumentNullException(nameof(current));
        Target = target ?? throw new ArgumentNullException(nameof(target));
        Diff = RosterDiff.Compute(current.Entries, target.Entries);

        // 疑似匹配排最前：那是唯一需要老师做决定的部分。
        foreach (var change in Diff.Changes
                     .OrderBy(change => change.Kind switch
                     {
                         RosterChangeKind.Suspected => 0,
                         RosterChangeKind.Added => 1,
                         RosterChangeKind.Removed => 2,
                         _ => 3,
                     })
                     .ThenBy(change => change.OldIndex)
                     .ThenBy(change => change.NewIndex))
        {
            Rows.Add(new RosterChangeRow(change));
        }

        _statusText = Diff.HasChanges
            ? "确认后才会改动当前工程；取消则保持原样。"
            : "两个版本的内容完全一致，不需要升级。";
    }

    public RosterSnapshot Current { get; }

    public RosterSnapshot Target { get; }

    public RosterDiff Diff { get; }

    public ObservableCollection<RosterChangeRow> Rows { get; } = new();

    public RosterUpgradePlan? Plan { get; private set; }

    public string Headline =>
        $"「{Current.Name}」第 {Current.Revision} 版 → 第 {Target.Revision} 版";

    public string SummaryText =>
        $"延续 {Diff.Matched.Count} 人、新增 {Diff.Added.Count} 人、移除 {Diff.Removed.Count} 人、"
        + $"疑似匹配 {Diff.Suspected.Count} 项。";

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool HasSuspected => Diff.Suspected.Count > 0;

    public bool HasChanges => Diff.HasChanges;

    public int ConfirmedSuspectCount => Rows.Count(row => row.CanConfirm && row.IsConfirmed);

    /// <summary>确认升级：产出应用要套用的方案。没确认的疑似匹配按「移除 + 新增」处理。</summary>
    public bool Accept()
    {
        var confirmed = Rows
            .Where(row => row.CanConfirm && row.IsConfirmed)
            .Select(row => new RosterUpgradePair(row.Change.OldIndex, row.Change.NewIndex))
            .ToArray();

        Plan = RosterUpgradePlan.FromDiff(Diff, confirmed);
        StatusText = Plan.Describe(confirmed.Length);
        return true;
    }
}
