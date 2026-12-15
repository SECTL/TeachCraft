using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TeachCraft.Roster.App;

/// <summary>
/// 「把当前名单存入名单库」：可以新建一份名单，也可以给名单库里已有的名单追加一个新版本。
/// 追加版本前先列出新增 / 移除 / 疑似匹配，确认后才写盘——不静默改写任何已有版本。
/// </summary>
public sealed class RosterSaveViewModel : ObservableObject
{
    private readonly IRosterLibraryStore _store;
    private readonly IReadOnlyList<RosterEntry> _entries;

    private string _name;
    private string _className;
    private string _note = string.Empty;
    private bool _updateExisting;
    private RosterListItem? _selectedTarget;
    private string? _errorText;
    private string _statusText = string.Empty;
    private string _diffTitle = string.Empty;

    public RosterSaveViewModel(
        IReadOnlyList<RosterEntry> entries,
        string appLabel,
        string? defaultName = null,
        string? defaultClassName = null,
        IRosterLibraryStore? store = null)
    {
        _entries = entries ?? Array.Empty<RosterEntry>();
        _store = store ?? RosterLibrary.Current;
        AppLabel = string.IsNullOrWhiteSpace(appLabel) ? "当前应用" : appLabel;
        _name = defaultName?.Trim() ?? string.Empty;
        _className = defaultClassName?.Trim() ?? string.Empty;
        Note = $"从 {AppLabel} 存入";

        foreach (var summary in _store.Load().Rosters)
        {
            Targets.Add(new RosterListItem(summary));
        }

        StatusText = _entries.Count == 0
            ? "当前名单是空的，没有可存入的内容。"
            : $"将存入 {_entries.Count} 人。";
    }

    public IRosterLibraryStore Store => _store;

    public string AppLabel { get; }

    public int EntryCount => _entries.Count;

    public ObservableCollection<RosterListItem> Targets { get; } = new();

    public ObservableCollection<RosterChangeRow> DiffRows { get; } = new();

    public RosterSnapshot? Result { get; private set; }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string ClassName
    {
        get => _className;
        set => SetProperty(ref _className, value);
    }

    public string Note
    {
        get => _note;
        set => SetProperty(ref _note, value);
    }

    /// <summary>false = 新建一份名单；true = 给名单库里已有的名单追加新版本。</summary>
    public bool UpdateExisting
    {
        get => _updateExisting;
        set
        {
            if (!SetProperty(ref _updateExisting, value)) return;
            OnPropertyChanged(nameof(CreateNew));
            RefreshDiff();
        }
    }

    public bool CreateNew
    {
        get => !_updateExisting;
        set => UpdateExisting = !value;
    }

    public RosterListItem? SelectedTarget
    {
        get => _selectedTarget;
        set
        {
            if (!SetProperty(ref _selectedTarget, value)) return;
            RefreshDiff();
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

    public bool CanAccept => _entries.Count > 0 && (!UpdateExisting || SelectedTarget is not null);

    /// <summary>确认存入。失败时不写任何文件，错误原样显示。</summary>
    public bool Accept()
    {
        if (_entries.Count == 0)
        {
            ErrorText = "当前名单是空的，没有可存入的内容。";
            return false;
        }

        RosterSaveResult result;
        if (UpdateExisting)
        {
            if (SelectedTarget is not { } target)
            {
                ErrorText = "请先选一份要更新的名单。";
                return false;
            }

            result = _store.Update(
                target.RosterId,
                target.Revision,
                string.IsNullOrWhiteSpace(Name) ? target.Name : Name,
                string.IsNullOrWhiteSpace(ClassName) ? target.ClassName : ClassName,
                _entries,
                Note);
        }
        else
        {
            result = _store.Create(
                string.IsNullOrWhiteSpace(Name) ? "未命名名单" : Name,
                ClassName,
                _entries,
                Note);
        }

        if (!result.Ok)
        {
            ErrorText = result.Error;
            return false;
        }

        ErrorText = null;
        Result = result.Snapshot;
        StatusText = UpdateExisting
            ? $"已生成第 {result.Snapshot!.Revision} 版；引用旧版本的工程不会跟着变。"
            : $"已新建「{result.Snapshot!.Name}」（第 1 版）。";
        return true;
    }

    private void RefreshDiff()
    {
        DiffRows.Clear();
        DiffTitle = string.Empty;
        OnPropertyChanged(nameof(HasDiff));
        OnPropertyChanged(nameof(CanAccept));

        if (!UpdateExisting || SelectedTarget is not { } target) return;

        var current = _store.Get(target.RosterId, target.Revision);
        if (!current.Ok)
        {
            ErrorText = current.Error;
            return;
        }

        var diff = RosterDiff.Compute(current.Snapshot!.Entries, _entries);
        foreach (var change in diff.Changes.OrderBy(change => change.Kind).ThenBy(change => change.OldIndex))
        {
            DiffRows.Add(new RosterChangeRow(change));
        }

        DiffTitle = $"与第 {target.Revision} 版相比：延续 {diff.Matched.Count} 人、新增 {diff.Added.Count} 人、"
                    + $"移除 {diff.Removed.Count} 人、疑似匹配 {diff.Suspected.Count} 项。";
        OnPropertyChanged(nameof(HasDiff));
        StatusText = "确认后才会写入新版本；旧版本与引用它的工程都不会变。";
    }
}
