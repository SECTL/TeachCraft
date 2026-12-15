using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TeachCraft.Roster.App;

/// <summary>
/// 统一选择器：各应用通过它从名单库取一份名单的**某个具体版本**。
/// 选中后返回 <see cref="RosterSnapshot"/>，应用把它连同引用一起存进自己的工程。
/// </summary>
public sealed class RosterPickerViewModel : ObservableObject
{
    private readonly IRosterLibraryStore _store;
    private readonly List<RosterListItem> _all = new();

    private string _searchText = string.Empty;
    private RosterListItem? _selectedRoster;
    private RosterRevisionItem? _selectedRevision;
    private string _statusText = string.Empty;
    private string? _errorText;

    public RosterPickerViewModel(IRosterLibraryStore? store = null, string? title = null)
    {
        _store = store ?? RosterLibrary.Current;
        Title = string.IsNullOrWhiteSpace(title) ? "从名单库选择" : title;
        Refresh();
    }

    public IRosterLibraryStore Store => _store;

    public string Title { get; }

    public ObservableCollection<RosterListItem> Rosters { get; } = new();

    public ObservableCollection<RosterRevisionItem> Revisions { get; } = new();

    public ObservableCollection<RosterEntryRow> Entries { get; } = new();

    public RosterSnapshot? Result { get; private set; }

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
            OnPropertyChanged(nameof(CanAccept));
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

    public bool HasRosters => _all.Count > 0;

    public bool CanAccept => SelectedRevision is not null;

    public void Refresh()
    {
        var load = _store.Load();
        _all.Clear();
        _all.AddRange(load.Rosters.Select(summary => new RosterListItem(summary)));

        ErrorText = load.Error;
        ApplyFilter();
        OnPropertyChanged(nameof(HasRosters));

        StatusText = _all.Count == 0
            ? "名单库还是空的。请先在名单库里新建一份名单。"
            : "选一份名单，再选要用的版本（默认最新版）。";
    }

    /// <summary>确认选择：返回所选版本的快照。</summary>
    public bool Accept()
    {
        if (SelectedRevision is not { } revision)
        {
            ErrorText = "请先选一份名单。";
            return false;
        }

        Result = revision.Snapshot;
        ErrorText = null;
        return true;
    }

    private void ApplyFilter()
    {
        var selectedId = SelectedRoster?.RosterId;
        Rosters.Clear();
        foreach (var item in _all.Where(item => item.Matches(SearchText)))
        {
            Rosters.Add(item);
        }

        var next = selectedId is null
            ? Rosters.FirstOrDefault()
            : Rosters.FirstOrDefault(item => string.Equals(item.RosterId, selectedId, StringComparison.Ordinal))
              ?? Rosters.FirstOrDefault();

        SelectedRoster = next;
    }

    private void LoadRevisions()
    {
        Revisions.Clear();
        Entries.Clear();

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
