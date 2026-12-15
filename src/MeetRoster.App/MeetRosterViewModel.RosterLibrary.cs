using MeetRoster.Core.Import;
using MeetRoster.Core.Models;
using TeachCraft.Roster;
using LibraryEntry = TeachCraft.Roster.RosterEntry;
using MeetEntry = MeetRoster.Core.Import.RosterEntry;

namespace MeetRoster.App;

/// <summary>
/// 竞名与本机名单库的接线：创建报名名单（取用某个具体版本）、存入与经差异确认的升级。
/// <para>
/// 竞名不落工程文件，名单与引用都只在本次会话里有效；名单库本身只读写它自己的文件夹，
/// 这里不读任何其它应用的数据，也不发起网络请求。
/// </para>
/// <para>
/// 学籍信息不继承：竞名的号码布是运动会号码、不是学号，名单库里的学号不写进报名表。
/// </para>
/// </summary>
public sealed partial class MeetRosterViewModel
{
    private RosterSnapshot? _rosterLibrarySnapshot;
    private IRosterLibraryStore? _rosterLibraryStore;
    private EventHandler<RosterLibraryChangedEventArgs>? _rosterLibraryHandler;
    private bool _hasNewerRosterLibraryRevision;
    private string _rosterLibraryHint = string.Empty;

    /// <summary>
    /// 与班级运动员一一对应的名单库学号。竞名不把学号写进报名表，但升级时要用它确认「是不是同一个人」；
    /// 老师手工增删运动员后条数对不上，就退回「只按唯一姓名」的保守口径。
    /// </summary>
    private List<string> _rosterLibraryNumbers = [];

    /// <summary>当前引用的名单库版本；没有取用也没有存入过时为 null。</summary>
    public RosterSnapshot? RosterLibrarySnapshot => _rosterLibrarySnapshot;

    public bool HasRosterLibraryLink => _rosterLibrarySnapshot is not null;

    /// <summary>名单库里有没有比当前引用更新的版本（跟随名单库事件刷新，不轮询）。</summary>
    public bool HasNewerRosterLibraryRevision => _hasNewerRosterLibraryRevision;

    /// <summary>给老师看的提示：有新版本 / 名单已删除 / 什么都没有。</summary>
    public string RosterLibraryHint => _rosterLibraryHint;

    public bool CanSaveToRosterLibrary => !IsBusy && AllClasses.Any(c => c.AthleteCount > 0);

    /// <summary>存入名单库时预填的名称：选中班级用班级名，否则用运动会名称。</summary>
    public string RosterLibraryDefaultName => SelectedClass?.Name ?? _project.Title;

    public string RosterLibraryDefaultClassName => SelectedClass?.Name ?? string.Empty;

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

    /// <summary>断开名单库（窗口关闭时调用）。工程与名单都不受影响。</summary>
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
        var hasNewer = false;

        if (_rosterLibraryStore is { } store && _rosterLibrarySnapshot is { } snapshot)
        {
            try
            {
                var link = snapshot.ToLink();
                if (store.IsMissing(link)) hint = "名单库里的这份名单已删除，工程里的报名名单不受影响。";
                else if (store.HasNewerRevision(link))
                {
                    hasNewer = true;
                    hint = "名单库里有新版本可用，确认升级后才会更新这份报名名单。";
                }
            }
            catch (Exception)
            {
                // 读名单库失败不影响当前工程：不给提示，也不假装能升级。
                hint = string.Empty;
                hasNewer = false;
            }
        }

        if (!string.Equals(_rosterLibraryHint, hint, StringComparison.Ordinal))
        {
            _rosterLibraryHint = hint;
            OnPropertyChanged(nameof(RosterLibraryHint));
        }

        if (_hasNewerRosterLibraryRevision != hasNewer)
        {
            _hasNewerRosterLibraryRevision = hasNewer;
            OnPropertyChanged(nameof(HasNewerRosterLibraryRevision));
        }
    }

    /// <summary>
    /// 从名单库取用一份名单：按名单的班级名**新建或整班替换报名名单**（姓名 + 性别），
    /// 同时刷新「添加运动员」用的候选名单，并记下引用的是哪一版。
    /// 取用是「重来」：同班原有运动员、团体项目与赛程记录一并清掉。
    /// </summary>
    public void ApplyRosterFromLibrary(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var entries = snapshot.Entries.Where(entry => entry.CleanName.Length > 0).ToArray();
        if (entries.Length == 0)
        {
            FailRosterImport("名单库里这份名单没有学生");
            return;
        }

        var className = ResolveClassName(snapshot);

        // 报名名单：整班替换。同班旧的运动员、团体项目与它在赛程里的参赛记录都不能留着串名。
        if (_project.Classes.Any(c => string.Equals(c.Name, className, StringComparison.Ordinal)))
            RemoveClass(className);

        var meetClass = new MeetClass { Name = className };
        foreach (var entry in entries)
        {
            meetClass.Athletes.Add(new Athlete
            {
                Name = entry.CleanName,
                Gender = MeetRosterRosterLibrary.ToMeetGender(entry.Gender),
            });
        }

        _project.Classes.Add(meetClass);
        _rosterLibraryNumbers = entries.Select(entry => entry.Number).ToList();

        // 候选名单（「添加运动员」按名单挑选）同步换成这一版。
        _roster.RemoveAll(entry => string.Equals(entry.ClassName, className, StringComparison.Ordinal));
        _roster.AddRange(MeetRosterRosterLibrary.ToRosterEntries(snapshot));

        LoadProject(_project, _isDemo, _scheduleImported, className);
        IsDirty = true;

        SetRosterLibraryLink(snapshot);

        _importIssues[RosterIssueKey] =
        [
            new RegistrationIssue(
                $"已从名单库取用「{snapshot.Name}」第 {snapshot.Revision} 版 · {entries.Length} 人", false),
        ];
        RebuildImportNotices();
        SetStatus(
            $"已从名单库创建「{className}」的报名名单（{entries.Length} 人）；名单库里的学号不会写进报名表",
            success: true);
    }

    /// <summary>要存入名单库的学生：选中班级时只存该班，否则存全部班级；顺序与报名表一致。</summary>
    public IReadOnlyList<LibraryEntry> BuildRosterLibraryEntries()
    {
        var athletes = SelectedClass is { } selected
            ? selected.Athletes.Select(row => row.Source)
            : AllClasses.SelectMany(c => c.Athletes).Select(row => row.Source);

        return MeetRosterRosterLibrary.ToLibraryEntries(athletes);
    }

    /// <summary>存入名单库成功后登记引用：这份名单之后有更新时可以升级。</summary>
    public void LinkRosterLibrarySave(RosterSnapshot saved)
    {
        ArgumentNullException.ThrowIfNull(saved);

        SetRosterLibraryLink(saved);
        SetStatus($"已存入名单库「{saved.Name}」第 {saved.Revision} 版 · {saved.EntryCount} 人", success: true);
    }

    /// <summary>名单库里的最新版本；没有比当前引用更新的版本时返回 null。</summary>
    public RosterSnapshot? GetRosterLibraryUpgradeTarget()
    {
        if (_rosterLibrarySnapshot is null || _rosterLibraryStore is null) return null;

        var latest = _rosterLibraryStore.GetLatest(_rosterLibrarySnapshot.RosterId);
        if (!latest.Ok || latest.Snapshot is null) return null;

        return latest.Snapshot.Revision > _rosterLibrarySnapshot.Revision ? latest.Snapshot : null;
    }

    /// <summary>
    /// 用当前报名名单拼出「当前引用的那一版」，交给升级确认页做差异。
    /// 顺序必须与班级里的运动员一致——升级方案是按索引套用的。
    /// </summary>
    public RosterSnapshot? CurrentRosterLibrarySnapshot()
    {
        if (_rosterLibrarySnapshot is not { } snapshot) return null;

        var className = ResolveClassName(snapshot);
        var meetClass = _project.Classes
            .FirstOrDefault(c => string.Equals(c.Name, className, StringComparison.Ordinal));
        if (meetClass is null) return null;

        var entries = meetClass.Athletes
            .Select((athlete, index) => new LibraryEntry(
                athlete.Name?.Trim() ?? string.Empty,
                _rosterLibraryNumbers.Count == meetClass.Athletes.Count ? _rosterLibraryNumbers[index] : string.Empty,
                MeetRosterRosterLibrary.ToLibraryGender(athlete.Gender)))
            .ToArray();

        return snapshot.ToLink().ToSnapshot(entries);
    }

    /// <summary>
    /// 按老师确认的方案升级报名名单：延续的运动员**保留原有对象**（号码布与项目报名都还在），
    /// 只更新姓名与性别；移除的删掉；新增的新建；顺序严格按名单库新版本。
    /// 方案不完整（没覆盖到每一位）时整份拒绝，当前报名名单保持原样。
    /// </summary>
    public void ApplyRosterLibraryUpgrade(TeachCraft.Roster.App.RosterUpgradeDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (_rosterLibrarySnapshot is null) return;

        var target = decision.Target;
        var plan = decision.Plan;
        var className = ResolveClassName(target);
        var meetClass = _project.Classes
            .FirstOrDefault(c => string.Equals(c.Name, className, StringComparison.Ordinal));

        if (meetClass is null)
        {
            SetStatus("当前工程里没有这份名单对应的班级，报名名单保持不变。", error: true);
            return;
        }

        var oldAthletes = meetClass.Athletes.ToList();
        if (!TryValidatePlan(plan, oldAthletes.Count, target.Entries.Count, out var problem))
        {
            SetStatus(problem, error: true);
            return;
        }

        var reused = plan.Pairs.ToDictionary(pair => pair.NewIndex, pair => oldAthletes[pair.OldIndex]);
        var added = plan.AddedNewIndexes.ToHashSet();

        var next = new List<Athlete>(target.Entries.Count);
        for (var newIndex = 0; newIndex < target.Entries.Count; newIndex++)
        {
            var entry = target.Entries[newIndex];
            if (reused.TryGetValue(newIndex, out var athlete))
            {
                athlete.Name = entry.CleanName;
                athlete.Gender = MeetRosterRosterLibrary.ToMeetGender(entry.Gender);
                next.Add(athlete);
            }
            else if (added.Contains(newIndex))
            {
                next.Add(new Athlete
                {
                    Name = entry.CleanName,
                    Gender = MeetRosterRosterLibrary.ToMeetGender(entry.Gender),
                });
            }
        }

        meetClass.Athletes.Clear();
        meetClass.Athletes.AddRange(next);
        _rosterLibraryNumbers = target.Entries.Select(entry => entry.Number).ToList();

        _roster.RemoveAll(entry => string.Equals(entry.ClassName, className, StringComparison.Ordinal));
        _roster.AddRange(MeetRosterRosterLibrary.ToRosterEntries(target));

        LoadProject(_project, _isDemo, _scheduleImported, className);
        IsDirty = true;

        SetRosterLibraryLink(target);
        SetStatus(
            $"已升级到名单库「{target.Name}」第 {target.Revision} 版：{plan.Describe()}",
            success: true);
    }

    private void SetRosterLibraryLink(RosterSnapshot snapshot)
    {
        var previous = _rosterLibrarySnapshot;
        _rosterLibrarySnapshot = snapshot;

        var store = _rosterLibraryStore ?? RosterLibrary.Current;
        if (previous is not null && !previous.RosterId.Equals(snapshot.RosterId, StringComparison.Ordinal))
            store.ClearReference(MeetRosterRosterLibrary.AppKey, previous.RosterId);
        store.ReportReference(snapshot.ToLink(), MeetRosterRosterLibrary.AppKey);

        OnPropertyChanged(nameof(RosterLibrarySnapshot));
        OnPropertyChanged(nameof(HasRosterLibraryLink));
        RefreshRosterLibraryState();
    }

    private static string ResolveClassName(RosterSnapshot snapshot)
    {
        var className = snapshot.ClassName?.Trim() ?? string.Empty;
        if (className.Length > 0) return className;

        var name = snapshot.Name?.Trim() ?? string.Empty;
        return name.Length > 0 ? name : "未命名班级";
    }

    /// <summary>方案必须恰好覆盖每一位旧运动员与每一个新条目，且不重复、不越界。</summary>
    private static bool TryValidatePlan(
        RosterUpgradePlan plan,
        int oldCount,
        int newCount,
        out string problem)
    {
        problem = string.Empty;

        var oldHandled = new bool[oldCount];
        var newHandled = new bool[newCount];

        foreach (var pair in plan.Pairs)
        {
            if (pair.OldIndex < 0 || pair.OldIndex >= oldCount
                || pair.NewIndex < 0 || pair.NewIndex >= newCount)
            {
                problem = "升级方案里的序号超出名单范围，报名名单没有改动。";
                return false;
            }

            if (oldHandled[pair.OldIndex] || newHandled[pair.NewIndex])
            {
                problem = "升级方案里同一名学生出现了两次，报名名单没有改动。";
                return false;
            }

            oldHandled[pair.OldIndex] = true;
            newHandled[pair.NewIndex] = true;
        }

        foreach (var index in plan.RemovedOldIndexes)
        {
            if (index < 0 || index >= oldCount || oldHandled[index])
            {
                problem = "升级方案里的序号超出名单范围或重复，报名名单没有改动。";
                return false;
            }

            oldHandled[index] = true;
        }

        foreach (var index in plan.AddedNewIndexes)
        {
            if (index < 0 || index >= newCount || newHandled[index])
            {
                problem = "升级方案里的序号超出名单范围或重复，报名名单没有改动。";
                return false;
            }

            newHandled[index] = true;
        }

        if (oldHandled.Any(handled => !handled) || newHandled.Any(handled => !handled))
        {
            problem = "升级方案没有覆盖每一位学生，报名名单没有改动。";
            return false;
        }

        return true;
    }
}
