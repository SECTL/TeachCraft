using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TeachCraft.Roster.App;

/// <summary>「用新名单更新这份名单」的待确认草稿：先看差异，确认后才写入新版本。</summary>
public sealed record RosterUpdateDraft(
    string Name,
    string ClassName,
    IReadOnlyList<RosterEntry> Entries,
    RosterDiff Diff,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 名单库窗口的状态：搜索、预览、版本历史、差异确认与删除保护。
/// 只读名单库自己的文件夹，不扫描任何应用的数据，也不联网。
/// </summary>
public sealed class RosterLibraryViewModel : ObservableObject
{
    private readonly IRosterLibraryStore _store;
    private readonly List<RosterListItem> _all = new();

    private string _searchText = string.Empty;
    private RosterListItem? _selectedRoster;
    private RosterRevisionItem? _selectedRevision;
    private string _statusText = string.Empty;
    private string? _errorText;
    private string _diffTitle = string.Empty;
    private RosterUpdateDraft? _pendingUpdate;
    private string? _pendingSelectRosterId;

    public RosterLibraryViewModel(IRosterLibraryStore? store = null)
    {
        _store = store ?? RosterLibrary.Current;
        Refresh();
    }

    public IRosterLibraryStore Store => _store;

    public ObservableCollection<RosterListItem> Rosters { get; } = new();

    public ObservableCollection<RosterRevisionItem> Revisions { get; } = new();

    public ObservableCollection<RosterEntryRow> Entries { get; } = new();

    public ObservableCollection<RosterChangeRow> DiffRows { get; } = new();

    public ObservableCollection<string> DamagedMessages { get; } = new();

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value)) ApplyFilter();
        }
    }

    public RosterListItem? SelectedRoster
    {
        get => _selectedRoster;
        set
        {
            if (!SetProperty(ref _selectedRoster, value)) return;
            LoadRevisions();
        }
    }

    public RosterRevisionItem? SelectedRevision
    {
        get => _selectedRevision;
        set
        {
            if (!SetProperty(ref _selectedRevision, value)) return;
            LoadEntries();
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string? ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value)) OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public string DiffTitle
    {
        get => _diffTitle;
        private set => SetProperty(ref _diffTitle, value);
    }

    public bool HasDiff => DiffRows.Count > 0;

    public RosterUpdateDraft? PendingUpdate
    {
        get => _pendingUpdate;
        private set
        {
            if (SetProperty(ref _pendingUpdate, value)) OnPropertyChanged(nameof(HasPendingUpdate));
        }
    }

    public bool HasPendingUpdate => PendingUpdate is not null;

    public bool HasRosters => _all.Count > 0;

    public bool CanDelete => SelectedRoster is not null;

    /// <summary>重新读名单库。损坏的文件只报告、不覆盖。</summary>
    public void Refresh()
    {
        var load = _store.Load();
        _all.Clear();
        _all.AddRange(load.Rosters.Select(summary => new RosterListItem(summary)));

        DamagedMessages.Clear();
        foreach (var damaged in load.Damaged)
        {
            DamagedMessages.Add($"{damaged.Reason} 原文件已原样保留：{damaged.Path}");
        }

        ErrorText = load.Error;
        ApplyFilter();
        OnPropertyChanged(nameof(HasRosters));
        OnPropertyChanged(nameof(CanDelete));

        StatusText = _all.Count == 0
            ? "名单库还是空的。点「从文件新建」或「粘贴新建」把第一份名单存进来。"
            : $"名单库里有 {_all.Count} 份名单。";
    }

    /// <summary>从文件新建一份名单（生成第 1 版）。</summary>
    public bool CreateFromFile(string path)
    {
        try
        {
            var source = RosterSourceReader.ReadFile(path);
            return CreateFromSource(source);
        }
        catch (RosterException ex)
        {
            // 名单库的业务异常本身就是给老师看的中文，经 ErrorText 原样透传。
            ErrorText = TeachCraft.Shared.ErrorText.Describe(ex, "读取这份名单");
            return false;
        }
        catch (Exception)
        {
            ErrorText = "读取这份名单失败，请确认文件没有损坏、也没有被其他程序占用。";
            return false;
        }
    }

    /// <summary>从粘贴文本新建一份名单（生成第 1 版）。</summary>
    public bool CreateFromText(string? text, string? className = null)
    {
        try
        {
            var source = RosterSourceReader.ReadText(text, className);
            return CreateFromSource(source);
        }
        catch (RosterException ex)
        {
            ErrorText = TeachCraft.Shared.ErrorText.Describe(ex, "解析粘贴的名单");
            return false;
        }
    }

    /// <summary>
    /// 准备用文件里的名单更新当前选中的名单：**只算差异，不写盘**。
    /// 老师确认后由 <see cref="CommitPendingUpdate"/> 写入新版本。
    /// </summary>
    public bool PrepareUpdateFromFile(string path)
    {
        try
        {
            return PrepareUpdate(RosterSourceReader.ReadFile(path));
        }
        catch (RosterException ex)
        {
            ErrorText = TeachCraft.Shared.ErrorText.Describe(ex, "读取这份名单");
            return false;
        }
        catch (Exception)
        {
            ErrorText = "读取这份名单失败，请确认文件没有损坏、也没有被其他程序占用。";
            return false;
        }
    }

    public bool PrepareUpdateFromText(string? text, string? className = null)
    {
        try
        {
            return PrepareUpdate(RosterSourceReader.ReadText(text, className));
        }
        catch (RosterException ex)
        {
            ErrorText = TeachCraft.Shared.ErrorText.Describe(ex, "解析粘贴的名单");
            return false;
        }
    }

    /// <summary>放弃待确认的更新。</summary>
    public void DiscardPendingUpdate()
    {
        PendingUpdate = null;
        DiffRows.Clear();
        DiffTitle = string.Empty;
        OnPropertyChanged(nameof(HasDiff));
    }

    /// <summary>把待确认的更新写成新版本。失败时不改动任何已有文件。</summary>
    public bool CommitPendingUpdate()
    {
        if (PendingUpdate is not { } draft) return false;
        if (SelectedRoster is not { } roster)
        {
            ErrorText = "请先选中要更新的名单。";
            return false;
        }

        var result = _store.Update(
            roster.RosterId,
            roster.Revision,
            string.IsNullOrWhiteSpace(draft.Name) ? roster.Name : draft.Name,
            string.IsNullOrWhiteSpace(draft.ClassName) ? roster.ClassName : draft.ClassName,
            draft.Entries,
            "名单库窗口更新");

        if (!result.Ok)
        {
            ErrorText = result.Error;
            return false;
        }

        ErrorText = null;
        PendingUpdate = null;
        _pendingSelectRosterId = roster.RosterId;
        Refresh();
        StatusText = $"已生成第 {result.Snapshot!.Revision} 版。引用旧版本的工程不会跟着变。";
        return true;
    }

    /// <summary>把选中的版本与它的上一版比较，列出新增 / 移除 / 疑似匹配。</summary>
    public bool CompareSelectedWithPrevious()
    {
        if (SelectedRevision is not { } revision) return false;

        var previous = Revisions
            .Where(item => item.Revision < revision.Revision)
            .OrderByDescending(item => item.Revision)
            .FirstOrDefault();

        if (previous is null)
        {
            DiffRows.Clear();
            DiffTitle = $"第 {revision.Revision} 版是第一个版本，没有可比较的上一版。";
            OnPropertyChanged(nameof(HasDiff));
            return false;
        }

        var diff = RosterDiff.Compute(previous.Snapshot.Entries, revision.Snapshot.Entries);
        ShowDiff(diff, $"第 {previous.Revision} 版 → 第 {revision.Revision} 版");
        return true;
    }

    /// <summary>删除选中的名单。整份移进回收站，已引用它的工程保留自己的快照。</summary>
    public RosterDeleteResult DeleteSelected()
    {
        if (SelectedRoster is not { } roster)
            return new RosterDeleteResult(false, "请先选中要删除的名单。", null);

        var references = _store.ReferencesOf(roster.RosterId);
        var result = _store.Delete(roster.RosterId);
        if (!result.Ok)
        {
            ErrorText = result.Error;
            return result;
        }

        ErrorText = null;
        SelectedRoster = null;
        Refresh();
        StatusText = references.Count == 0
            ? $"已删除「{roster.Name}」，文件移进了名单库的回收站。"
            : $"已删除「{roster.Name}」。有 {references.Count} 个已打开的工程引用过它，它们的名单快照不受影响。";

        return result;
    }

    /// <summary>删除保护文案：谁引用过、删除后会怎样。</summary>
    public string DescribeDeleteImpact()
    {
        if (SelectedRoster is not { } roster) return string.Empty;

        var references = _store.ReferencesOf(roster.RosterId);
        var lines = new List<string>
        {
            $"将删除名单「{roster.Name}」（第 {roster.Revision} 版，{roster.EntryCount} 人）。",
            "名单文件会移进名单库的回收站，不会物理删除。",
        };

        if (references.Count > 0)
        {
            var apps = string.Join("、", references.Select(reference => $"{reference.AppKey}（第 {reference.Link.Revision} 版）"));
            lines.Add($"当前已打开并引用这份名单的工程：{apps}。");
        }

        lines.Add("已经引用过它的工程保留自己的名单快照，不会丢失学生；只是之后无法再从名单库升级。");
        return string.Join("\n", lines);
    }

    private bool CreateFromSource(RosterSourceResult source)
    {
        var result = _store.Create(
            source.SuggestedName,
            source.SuggestedClassName,
            source.Entries,
            "名单库窗口新建");

        if (!result.Ok)
        {
            ErrorText = result.Error;
            return false;
        }

        ErrorText = null;
        _pendingSelectRosterId = result.Snapshot!.RosterId;
        Refresh();
        StatusText = source.Warnings.Count > 0
            ? $"已新建「{result.Snapshot.Name}」（{result.Snapshot.EntryCount} 人）。{source.Warnings[0]}"
            : $"已新建「{result.Snapshot.Name}」（{result.Snapshot.EntryCount} 人）。";
        return true;
    }

    private bool PrepareUpdate(RosterSourceResult source)
    {
        if (SelectedRoster is not { } roster)
        {
            ErrorText = "请先选中要更新的名单。";
            return false;
        }

        var current = _store.Get(roster.RosterId, roster.Revision);
        if (!current.Ok)
        {
            ErrorText = current.Error;
            return false;
        }

        var diff = RosterDiff.Compute(current.Snapshot!.Entries, source.Entries);
        PendingUpdate = new RosterUpdateDraft(
            source.SuggestedName,
            source.SuggestedClassName,
            source.Entries,
            diff,
            source.Warnings);

        ErrorText = null;
        ShowDiff(diff, $"当前第 {roster.Revision} 版 → 待写入的新版本");
        StatusText = "确认差异后才会写入新版本；旧版本与引用它的工程都不会变。";
        return true;
    }

    private void ShowDiff(RosterDiff diff, string title)
    {
        DiffRows.Clear();
        foreach (var change in diff.Changes.OrderBy(change => change.Kind).ThenBy(change => change.OldIndex))
        {
            DiffRows.Add(new RosterChangeRow(change));
        }

        DiffTitle = $"{title}：延续 {diff.Matched.Count} 人、新增 {diff.Added.Count} 人、"
                    + $"移除 {diff.Removed.Count} 人、疑似匹配 {diff.Suspected.Count} 项。";
        OnPropertyChanged(nameof(HasDiff));
    }

    private void ApplyFilter()
    {
        var selectedId = SelectedRoster?.RosterId;
        Rosters.Clear();
        foreach (var item in _all.Where(item => item.Matches(SearchText)))
        {
            Rosters.Add(item);
        }

        var target = _pendingSelectRosterId ?? selectedId;
        _pendingSelectRosterId = null;

        var next = target is null
            ? Rosters.FirstOrDefault()
            : Rosters.FirstOrDefault(item => string.Equals(item.RosterId, target, StringComparison.Ordinal));

        SelectedRoster = next;
        OnPropertyChanged(nameof(CanDelete));
    }

    private void LoadRevisions()
    {
        Revisions.Clear();
        Entries.Clear();
        DiffRows.Clear();
        DiffTitle = string.Empty;
        OnPropertyChanged(nameof(HasDiff));
        PendingUpdate = null;

        if (SelectedRoster is not { } roster)
        {
            SelectedRevision = null;
            return;
        }

        for (var revision = roster.Revision; revision >= 1; revision--)
        {
            var snapshot = _store.Get(roster.RosterId, revision);
            if (!snapshot.Ok) continue;
            Revisions.Add(new RosterRevisionItem(snapshot.Snapshot!, revision == roster.Revision));
        }

        SelectedRevision = Revisions.FirstOrDefault();
    }

    private void LoadEntries()
    {
        Entries.Clear();
        if (SelectedRevision is not { } revision) return;

        var index = 1;
        foreach (var entry in revision.Snapshot.Entries)
        {
            Entries.Add(new RosterEntryRow(index++, entry));
        }
    }
}
