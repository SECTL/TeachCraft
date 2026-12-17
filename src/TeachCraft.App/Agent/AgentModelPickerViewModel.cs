using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TeachCraft.App.Agent;

/// <summary>「选择模型」弹窗里的一行：模型 ID 与是否勾选。</summary>
public sealed partial class AgentModelPickerRow : ObservableObject
{
    public AgentModelPickerRow(string id, bool isSelected)
    {
        Id = id;
        _isSelected = isSelected;
    }

    public string Id { get; }

    [ObservableProperty] private bool _isSelected;
}

/// <summary>
/// 「获取模型列表」后的勾选弹窗状态：接口返回的可用模型、搜索过滤、只看已选、全选 / 全不选与计数。
/// 勾选只作用于弹窗内部，点「应用」后才由设置草稿统一套用。
/// </summary>
public sealed partial class AgentModelPickerViewModel : ObservableObject
{
    private readonly List<AgentModelPickerRow> _all = [];

    public AgentModelPickerViewModel(IReadOnlyList<string> availableIds, IReadOnlyList<string> selectedIds)
    {
        var selected = new HashSet<string>(
            (selectedIds ?? Array.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()),
            StringComparer.OrdinalIgnoreCase);

        foreach (var raw in availableIds ?? Array.Empty<string>())
        {
            var id = (raw ?? string.Empty).Trim();
            if (id.Length == 0) continue;
            if (_all.Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))) continue;

            var row = new AgentModelPickerRow(id, selected.Contains(id));
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AgentModelPickerRow.IsSelected))
                    OnSelectionChanged();
            };
            _all.Add(row);
        }

        ApplyFilter();
    }

    public ObservableCollection<AgentModelPickerRow> VisibleRows { get; } = [];

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _onlySelected;
    [ObservableProperty] private string _selectedSummary = string.Empty;
    [ObservableProperty] private bool _isEmpty;

    public int TotalCount => _all.Count;

    public int SelectedCount => _all.Count(r => r.IsSelected);

    /// <summary>当前勾选的模型 ID（按接口返回顺序）。</summary>
    public IReadOnlyList<string> SelectedIds => _all.Where(r => r.IsSelected).Select(r => r.Id).ToArray();

    /// <summary>接口当前返回的全部模型 ID（刷新后更新，供草稿套用勾选结果）。</summary>
    public IReadOnlyList<string> AvailableIds => _all.Select(r => r.Id).ToArray();

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnOnlySelectedChanged(bool value) => ApplyFilter();

    /// <summary>全选当前可见（经过搜索 / 只看已选过滤后）的模型。</summary>
    public void SelectAll()
    {
        foreach (var row in _all.Where(IsVisible).ToArray())
            row.IsSelected = true;
    }

    /// <summary>取消勾选当前可见的模型。</summary>
    public void ClearVisibleSelection()
    {
        foreach (var row in _all.Where(IsVisible).ToArray())
            row.IsSelected = false;
    }

    /// <summary>
    /// 刷新后替换可用列表：仍存在的模型保留勾选状态，新出现的模型未勾选，消失的模型从列表移除。
    /// </summary>
    public void ReplaceAvailable(IReadOnlyList<string> availableIds)
    {
        var selected = new HashSet<string>(SelectedIds, StringComparer.OrdinalIgnoreCase);
        var next = new List<AgentModelPickerRow>();
        foreach (var raw in availableIds ?? Array.Empty<string>())
        {
            var id = (raw ?? string.Empty).Trim();
            if (id.Length == 0) continue;
            if (next.Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))) continue;

            var row = new AgentModelPickerRow(id, selected.Contains(id));
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AgentModelPickerRow.IsSelected))
                    OnSelectionChanged();
            };
            next.Add(row);
        }

        _all.Clear();
        _all.AddRange(next);
        ApplyFilter();
    }

    private bool IsVisible(AgentModelPickerRow row)
    {
        if (OnlySelected && !row.IsSelected) return false;
        var query = (SearchText ?? string.Empty).Trim();
        return query.Length == 0 || row.Id.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyFilter()
    {
        var visible = _all.Where(IsVisible).ToArray();
        VisibleRows.Clear();
        foreach (var row in visible)
            VisibleRows.Add(row);

        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedIds));
        OnPropertyChanged(nameof(AvailableIds));
        IsEmpty = VisibleRows.Count == 0;
        SelectedSummary = $"已选 {SelectedCount} / 共 {TotalCount}";
    }

    private void OnSelectionChanged() => ApplyFilter();
}
