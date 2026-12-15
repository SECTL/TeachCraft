using SeatGrid.Core.Models;
using SeatGrid.Core.Seating;
using TeachCraft.Roster;

namespace SeatGrid.App;

/// <summary>
/// 归位接本机名单库：引用具体版本、取用（明确是否保留座位映射）、存入与经差异确认的升级。
/// 名单库只读写自己的文件夹；这里不扫描别的应用的数据，也不联网。
/// </summary>
public partial class SeatGridViewModel
{
    private IRosterLibraryStore? _rosterLibraryStore;
    private EventHandler<RosterLibraryChangedEventArgs>? _rosterLibraryHandler;
    private RosterLink? _rosterLibraryLink;
    private bool _canUpgradeRosterLibrary;
    private string _rosterLibraryHint = string.Empty;

    /// <summary>当前名单引用的名单库版本；null 表示名单不是从名单库来的。</summary>
    public RosterLink? RosterLibraryLink => _rosterLibraryLink;

    public bool HasRosterLibraryLink => _rosterLibraryLink is not null;

    public string RosterLibrarySummary => _rosterLibraryLink is null
        ? string.Empty
        : $"名单库「{_rosterLibraryLink.RosterName}」第 {_rosterLibraryLink.Revision} 版";

    /// <summary>名单库里确实有比当前引用更新的版本，可以升级。</summary>
    public bool CanUpgradeRosterLibrary => _canUpgradeRosterLibrary;

    public string RosterLibraryHint => _rosterLibraryHint;

    public bool HasRosterLibraryHint => _rosterLibraryHint.Length > 0;

    /// <summary>接上名单库（本进程事件通知，不轮询、不联网）。窗口打开时调用。</summary>
    public void AttachRosterLibrary(IRosterLibraryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        DetachRosterLibrary();
        _rosterLibraryStore = store;
        _rosterLibraryHandler = (_, _) => RefreshRosterLibraryState();
        store.Changed += _rosterLibraryHandler;
        RefreshRosterLibraryState();
    }

    /// <summary>断开名单库（窗口关闭时调用）。名单与座位都不受影响。</summary>
    public void DetachRosterLibrary()
    {
        if (_rosterLibraryStore is not null && _rosterLibraryHandler is not null)
            _rosterLibraryStore.Changed -= _rosterLibraryHandler;

        _rosterLibraryStore = null;
        _rosterLibraryHandler = null;
    }

    /// <summary>重新看一眼名单库：有没有更新的版本、这份名单还在不在。只读，不写任何文件。</summary>
    public void RefreshRosterLibraryState()
    {
        var hint = string.Empty;
        var canUpgrade = false;

        if (_rosterLibraryStore is { } store && _rosterLibraryLink is { } link)
        {
            try
            {
                if (store.IsMissing(link))
                {
                    hint = "名单库里的这份名单已删除，工程里的名单不受影响。";
                }
                else if (store.HasNewerRevision(link))
                {
                    canUpgrade = true;
                    hint = "名单库里有新版本可用，确认升级后才会更新这份座位表。";
                }
            }
            catch (Exception)
            {
                // 读名单库失败不影响当前名单：不给提示，也不假装能升级。
                hint = string.Empty;
                canUpgrade = false;
            }
        }

        if (!string.Equals(_rosterLibraryHint, hint, StringComparison.Ordinal))
        {
            _rosterLibraryHint = hint;
            OnPropertyChanged(nameof(RosterLibraryHint));
            OnPropertyChanged(nameof(HasRosterLibraryHint));
        }

        if (_canUpgradeRosterLibrary != canUpgrade)
        {
            _canUpgradeRosterLibrary = canUpgrade;
            OnPropertyChanged(nameof(CanUpgradeRosterLibrary));
        }
    }

    /// <summary>当前名单 → 名单库条目（顺序与名单一致，升级方案按索引套用）。</summary>
    public IReadOnlyList<RosterEntry> CurrentRosterEntries() =>
        SeatGridRosterLibrary.ToEntries(_students.Select(student => student.Model).ToList());

    /// <summary>用当前实际名单拼出「当前引用的那一版」，交给升级确认页做差异。</summary>
    public RosterSnapshot? CurrentRosterSnapshot() =>
        _rosterLibraryLink?.ToSnapshot(CurrentRosterEntries());

    /// <summary>把当前名单存入名单库之后调用：名单本身不变，只把引用改到刚存下的那一版。</summary>
    public void LinkRosterLibrary(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (_students.Count == 0)
        {
            SetStatus("当前没有名单，没有可存入名单库的内容。", true);
            return;
        }

        SetRosterLibraryLink(snapshot.ToLink());
        SetStatus($"已存入名单库：「{snapshot.Name}」第 {snapshot.Revision} 版。");
    }

    /// <summary>解除与名单库的引用关系（名单与座位都不变）。</summary>
    public void ClearRosterLibraryLink()
    {
        if (_rosterLibraryLink is null) return;

        SetRosterLibraryLink(null);
        RefreshRosterLibraryState();
    }

    /// <summary>
    /// 套用名单库里的某个版本。<paramref name="keepSeatMapping"/> 为真时按学号优先、唯一姓名辅助
    /// 把座位与约束搬到同一个人身上（无法确认的人按新增处理）；为假时清空全部座位与约束。
    /// 两种都是一次可撤销的变更。
    /// </summary>
    public void ApplyLibraryRoster(RosterSnapshot snapshot, bool keepSeatMapping)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.Entries.Count == 0)
        {
            SetStatus("名单库里这份名单是空的，没有套用。", true);
            return;
        }

        if (IsExamMode)
        {
            SetStatus("考场模式下不能替换名单，请先返回日常座位。", true);
            return;
        }

        if (keepSeatMapping && _students.Count > 0)
        {
            var plan = RosterUpgradePlan.FromDiff(
                RosterDiff.Compute(CurrentRosterEntries(), snapshot.Entries));
            RecordChange("从名单库替换名单（保留座位映射）", () => ApplyPlanCore(plan, snapshot.Entries));
        }
        else
        {
            RecordChange("从名单库替换名单", () => ReplaceAllCore(snapshot.Entries));
        }

        SetRosterLibraryLink(snapshot.ToLink());
        SetStatus(keepSeatMapping
            ? $"已套用名单库「{snapshot.Name}」第 {snapshot.Revision} 版，并尽量保留原有座位映射。"
            : $"已套用名单库「{snapshot.Name}」第 {snapshot.Revision} 版，座位与约束已清空。");
    }

    /// <summary>
    /// 套用老师确认过的升级方案：延续的学生保留 Id、座位与约束，只更新字段；
    /// 移除的连同座位与约束一起删掉；新增的补进来（未排座）。整套改动是一次可撤销的变更。
    /// </summary>
    public void ApplyLibraryRosterUpgrade(RosterSnapshot target, RosterUpgradePlan plan)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(plan);

        if (_rosterLibraryLink is null || !_rosterLibraryLink.IsSameRoster(target.RosterId))
        {
            SetStatus("当前名单不是从名单库的这份名单来的，没有升级。", true);
            return;
        }

        if (IsExamMode)
        {
            SetStatus("考场模式下不能升级名单，请先返回日常座位。", true);
            return;
        }

        RecordChange("升级到名单库新版本", () => ApplyPlanCore(plan, target.Entries));
        SetRosterLibraryLink(target.ToLink());
        SetStatus($"已升级到名单库「{target.Name}」第 {target.Revision} 版，延续的学生保留原有座位与约束。");
    }

    private void SetRosterLibraryLink(RosterLink? link)
    {
        var previous = _rosterLibraryLink;
        _rosterLibraryLink = link;

        if (_rosterLibraryStore is { } store)
        {
            if (previous is not null && (link is null || !previous.IsSameRoster(link.RosterId)))
                store.ClearReference(SeatGridRosterLibrary.AppKey, previous.RosterId);
            if (link is not null)
                store.ReportReference(link, SeatGridRosterLibrary.AppKey);
        }

        OnPropertyChanged(nameof(RosterLibraryLink));
        OnPropertyChanged(nameof(HasRosterLibraryLink));
        OnPropertyChanged(nameof(RosterLibrarySummary));
        RefreshRosterLibraryState();
    }

    /// <summary>整体替换：清空座位与约束，按名单库版本重建学生。</summary>
    private void ReplaceAllCore(IReadOnlyList<RosterEntry> entries)
    {
        _students.Clear();
        _assignments.Clear();
        SelectedStudent = null;

        foreach (var entry in entries)
            _students.Add(new StudentViewModel(SeatGridRosterLibrary.ToStudent(entry)));

        Constraints = new SeatConstraintsViewModel(_students);
        OnPropertyChanged(nameof(Constraints));

        BuildGrid();
        RefreshSeatVisuals();
        RefreshStudents();
        NotifyCounts();
    }

    /// <summary>按方案套用：延续的保留身份与座位，移除的清座位与约束，新增的未排座。</summary>
    private void ApplyPlanCore(RosterUpgradePlan plan, IReadOnlyList<RosterEntry> targetEntries)
    {
        var oldStudents = _students.ToList();
        var reused = new Dictionary<int, StudentViewModel>();
        foreach (var pair in plan.Pairs)
        {
            if (pair.OldIndex < 0 || pair.OldIndex >= oldStudents.Count) continue;
            if (pair.NewIndex < 0 || pair.NewIndex >= targetEntries.Count) continue;
            reused[pair.NewIndex] = oldStudents[pair.OldIndex];
        }

        foreach (var (newIndex, student) in reused)
            SeatGridRosterLibrary.UpdateModel(student.Model, targetEntries[newIndex]);

        var removedIds = plan.RemovedOldIndexes
            .Where(index => index >= 0 && index < oldStudents.Count)
            .Select(index => oldStudents[index].Id)
            .ToHashSet();

        _students.Clear();
        for (var newIndex = 0; newIndex < targetEntries.Count; newIndex++)
        {
            if (reused.TryGetValue(newIndex, out var student))
            {
                student.Refresh();
                _students.Add(student);
            }
            else
            {
                _students.Add(new StudentViewModel(SeatGridRosterLibrary.ToStudent(targetEntries[newIndex])));
            }
        }

        // 被移除的学生连同座位一起清掉：座位表里不能留着名单里已经没有的人。
        foreach (var seat in _assignments
                     .Where(pair => removedIds.Contains(pair.Value.Id))
                     .Select(pair => pair.Key)
                     .ToList())
        {
            _assignments.Remove(seat);
        }

        PruneConstraints();

        if (SelectedStudent is not null && !_students.Contains(SelectedStudent))
            SelectedStudent = null;

        BuildGrid();
        RefreshSeatVisuals();
        RefreshStudents();
        NotifyCounts();
    }

    /// <summary>约束里指向已不在名单中的学生的条目一律清掉——不静默留幽灵约束。</summary>
    private void PruneConstraints()
    {
        var live = _students.Select(student => student.Id).ToHashSet();
        var built = Constraints.Build(CurrentLayout);

        Constraints.Apply(new ArrangeConstraints
        {
            Pins = built.Pins.Where(pair => live.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value),
            Mutex = built.Mutex.Where(pair => live.Contains(pair.A) && live.Contains(pair.B)).ToList(),
            Deskmates = built.Deskmates.Where(pair => live.Contains(pair.A) && live.Contains(pair.B)).ToList(),
            AvoidDeskmates = built.AvoidDeskmates.Where(pair => live.Contains(pair.A) && live.Contains(pair.B)).ToList(),
            Zones = built.Zones.Where(pair => live.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value),
        });

        Constraints.RefreshRows();
    }
}
