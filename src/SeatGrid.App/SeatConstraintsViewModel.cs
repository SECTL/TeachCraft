using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using SeatGrid.Core.Models;
using SeatGrid.Core.Seating;

namespace SeatGrid.App;

/// <summary>配对约束类型。</summary>
public enum PairRuleKind
{
    Mutex,
    Deskmate,
    AvoidDeskmate,
}

/// <summary>一条约束规则在界面上的展示行。</summary>
public sealed class ConstraintRowViewModel
{
    private static readonly IBrush LockBg = new SolidColorBrush(Color.Parse("#F3F0E8"));
    private static readonly IBrush LockBorder = new SolidColorBrush(Color.Parse("#D6D0C0"));
    private static readonly IBrush LockFg = new SolidColorBrush(Color.Parse("#3D3B36"));

    private static readonly IBrush MutexBg = new SolidColorBrush(Color.Parse("#F7E8E5"));
    private static readonly IBrush MutexBorder = new SolidColorBrush(Color.Parse("#E1B2A8"));
    private static readonly IBrush MutexFg = new SolidColorBrush(Color.Parse("#8F3F2E"));

    private static readonly IBrush MateBg = new SolidColorBrush(Color.Parse("#EFF4EC"));
    private static readonly IBrush MateBorder = new SolidColorBrush(Color.Parse("#C6D7BD"));
    private static readonly IBrush MateFg = new SolidColorBrush(Color.Parse("#446038"));

    private static readonly IBrush AvoidBg = new SolidColorBrush(Color.Parse("#FBF3E6"));
    private static readonly IBrush AvoidBorder = new SolidColorBrush(Color.Parse("#E6CFA7"));
    private static readonly IBrush AvoidFg = new SolidColorBrush(Color.Parse("#8A5A17"));

    private static readonly IBrush ZoneBg = new SolidColorBrush(Color.Parse("#FBF0EA"));
    private static readonly IBrush ZoneBorder = new SolidColorBrush(Color.Parse("#E5AF97"));
    private static readonly IBrush ZoneFg = new SolidColorBrush(Color.Parse("#A34A36"));

    public required string Kind { get; init; }        // lock / mutex / deskmate / avoid-deskmate / zone
    public required string Label { get; init; }       // 「张三 ↔ 李四」「张三 · 第 1–2 排」
    public required string Detail { get; init; }      // ToolTip & subtitle
    public Guid? StudentA { get; init; }
    public Guid? StudentB { get; init; }
    public StudentPair? Pair { get; init; }
    public Guid? ZoneStudent { get; init; }

    public string BadgeText => Kind switch
    {
        "lock" => "锁定",
        "mutex" => "互斥",
        "deskmate" => "同桌",
        "avoid-deskmate" => "避开",
        "zone" => "区域",
        _ => "规则",
    };

    public string ShortHint => Kind switch
    {
        "lock" => "固定座位 · 重排不动",
        "mutex" => "前后左右都不相邻",
        "deskmate" => "坐同一张双人桌",
        "avoid-deskmate" => "上期同桌 · 尽量避开",
        "zone" => "限制可选座位范围",
        _ => string.Empty,
    };

    public IBrush BadgeBackground => Kind switch
    {
        "lock" => LockBg,
        "mutex" => MutexBg,
        "deskmate" => MateBg,
        "avoid-deskmate" => AvoidBg,
        "zone" => ZoneBg,
        _ => LockBg,
    };

    public IBrush BadgeBorder => Kind switch
    {
        "lock" => LockBorder,
        "mutex" => MutexBorder,
        "deskmate" => MateBorder,
        "avoid-deskmate" => AvoidBorder,
        "zone" => ZoneBorder,
        _ => LockBorder,
    };

    public IBrush BadgeForeground => Kind switch
    {
        "lock" => LockFg,
        "mutex" => MutexFg,
        "deskmate" => MateFg,
        "avoid-deskmate" => AvoidFg,
        "zone" => ZoneFg,
        _ => LockFg,
    };
}

/// <summary>
/// 排座约束的界面状态：锁定、互斥、结对、上期同桌、区域、分类筛选与排座说明。
/// 从主 ViewModel 里抽出来，避免 SeatGridViewModel 继续膨胀。
/// </summary>
public sealed partial class SeatConstraintsViewModel : ObservableObject
{
    private readonly List<StudentViewModel> _students;
    private StudentViewModel? _selectedStudent;
    private SeatChartLayout? _layoutHint;

    public SeatChartLayout? LayoutHint
    {
        get => _layoutHint;
        set
        {
            if (_layoutHint == value) return;
            _layoutHint = value;
            RefreshRows();
        }
    }

    public SeatConstraintsViewModel(IReadOnlyList<StudentViewModel> students)
    {
        _students = students.ToList();
        RefreshRows();
    }

    public ObservableCollection<ConstraintRowViewModel> Rules { get; } = new();

    public ObservableCollection<ConstraintRowViewModel> FilteredRules { get; } = new();

    /// <summary>已锁定的学生 Id → 座位。锁定的是「学生-座位绑定」。</summary>
    public Dictionary<Guid, SeatPosition> Pins { get; } = new();

    public List<StudentPair> Mutex { get; } = new();

    public List<StudentPair> Deskmates { get; } = new();

    public List<StudentPair> AvoidDeskmates { get; } = new();

    public Dictionary<Guid, StudentZone> Zones { get; } = new();

    [ObservableProperty] private IReadOnlyList<string> _issues = Array.Empty<string>();

    [ObservableProperty] private bool _issuesExpanded;

    [ObservableProperty] private string _activeFilter = "all";

    [ObservableProperty] private string _persistenceHint = "本机内存态 · 可导出配置留档";

    [ObservableProperty] private bool _hasMemoryRecord;

    public bool HasIssues => Issues.Count > 0;
    public bool HasRules => Rules.Count > 0;
    public bool HasFilteredRules => FilteredRules.Count > 0;
    public bool ShowEmptyState => !HasFilteredRules;
    public string IssuesTitle => $"排座说明 · {Issues.Count} 条";
    public string IssuesChevron => IssuesExpanded ? "▴" : "▾";

    public int PinnedCount => Pins.Count;
    public int MutexCount => Mutex.Count;
    public int DeskmateCount => Deskmates.Count;
    public int AvoidCount => AvoidDeskmates.Count;
    public int ZoneCount => Zones.Count;
    public int TotalRuleCount => Rules.Count;

    public string TotalCountBadge => $"{TotalRuleCount} 条";
    public string PinnedSummary => PinnedCount == 0 ? "没有锁定座位" : $"已锁定 {PinnedCount} 个座位";

    public string FilterAllLabel => $"全部 {TotalRuleCount}";
    public string FilterLockLabel => $"锁定 {PinnedCount}";
    public string FilterMutexLabel => $"互斥 {MutexCount}";
    public string FilterDeskmateLabel => $"同桌 {DeskmateCount}";
    public string FilterAvoidLabel => $"避开 {AvoidCount}";
    public string FilterZoneLabel => $"区域 {ZoneCount}";

    public bool IsFilterAll => ActiveFilter == "all";
    public bool IsFilterLock => ActiveFilter == "lock";
    public bool IsFilterMutex => ActiveFilter == "mutex";
    public bool IsFilterDeskmate => ActiveFilter == "deskmate";
    public bool IsFilterAvoid => ActiveFilter == "avoid-deskmate";
    public bool IsFilterZone => ActiveFilter == "zone";

    public bool HasSelectedStudent => _selectedStudent is not null;

    public string SelectedStudentHeader => _selectedStudent is { } s
        ? $"{s.Name}{(string.IsNullOrWhiteSpace(s.Model.Number) ? string.Empty : $"（{s.Model.Number}）")}"
        : "先在左侧名单里选一名学生";

    public string SelectedStudentZoneSummary => _selectedStudent is null
        ? "选中学生后，可限制到指定排或小组。"
        : GetZoneSummary(_selectedStudent.Id);

    public string EmptyFilterText => ActiveFilter switch
    {
        "lock" => "还没有锁定座位（选中座位按 L 锁定）",
        "mutex" => "还没有绝不相邻规则",
        "deskmate" => "还没有必须同桌规则",
        "avoid-deskmate" => "还没有上期同桌避开规则",
        "zone" => "还没有区域限制规则",
        _ => "还没有任何排座规则",
    };

    public string EmptyFilterHint => ActiveFilter switch
    {
        "all" => "点上方「+ 添加规则」设置互斥、同桌或上期同桌，选中座位按 L 锁定，或在下方限制区域。",
        _ => "切换到「全部」查看其它规则，或点「+ 添加规则」新增。",
    };

    partial void OnIssuesExpandedChanged(bool value) => OnPropertyChanged(nameof(IssuesChevron));

    partial void OnActiveFilterChanged(string value)
    {
        ApplyFilter();
        NotifyFilterFlags();
    }

    public void UpdateSelectedStudent(StudentViewModel? student)
    {
        _selectedStudent = student;
        OnPropertyChanged(nameof(HasSelectedStudent));
        OnPropertyChanged(nameof(SelectedStudentHeader));
        OnPropertyChanged(nameof(SelectedStudentZoneSummary));
    }

    public string GetZoneSummary(Guid studentId)
    {
        if (!Zones.TryGetValue(studentId, out var zone) || zone.IsEmpty)
            return "当前无区域限制（全教室可选）";
        return $"当前：{DescribeZone(zone, _layoutHint)}";
    }

    /// <summary>把当前约束打成 Core 引擎要的形状。</summary>
    public ArrangeConstraints Build(SeatChartLayout layout) => new()
    {
        Pins = new Dictionary<Guid, SeatPosition>(Pins),
        Mutex = Mutex.ToList(),
        Deskmates = Deskmates.ToList(),
        AvoidDeskmates = AvoidDeskmates.ToList(),
        Zones = Zones.ToDictionary(kv => kv.Key, kv => kv.Value.Normalize(layout)),
    };

    /// <summary>从 Core 读回的约束灌回界面状态。</summary>
    public void Apply(ArrangeConstraints? constraints)
    {
        Pins.Clear();
        Mutex.Clear();
        Deskmates.Clear();
        AvoidDeskmates.Clear();
        Zones.Clear();

        if (constraints is not null)
        {
            foreach (var (id, seat) in constraints.Pins) Pins[id] = seat;
            Mutex.AddRange(constraints.Mutex);
            Deskmates.AddRange(constraints.Deskmates);
            AvoidDeskmates.AddRange(constraints.AvoidDeskmates);
            foreach (var (id, zone) in constraints.Zones) Zones[id] = zone;
        }

        RefreshRows();
    }

    /// <summary>排座完成后写入报告。</summary>
    public void SetIssues(IEnumerable<string> issues)
    {
        Issues = issues.ToList();
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(IssuesTitle));
    }

    public void TogglePin(StudentViewModel student, SeatPosition seat)
    {
        if (Pins.TryGetValue(student.Id, out var current) && current == seat) Pins.Remove(student.Id);
        else Pins[student.Id] = seat;

        RefreshRows();
    }

    public bool IsPinned(Guid id) => Pins.ContainsKey(id);

    public bool IsPinnedSeat(SeatPosition seat) => Pins.ContainsValue(seat);

    public void UnpinAll()
    {
        Pins.Clear();
        RefreshRows();
    }

    /// <summary>清空全部规则（锁定、互斥、同桌、避开与区域）。</summary>
    public void ClearAllRules()
    {
        Pins.Clear();
        Mutex.Clear();
        Deskmates.Clear();
        AvoidDeskmates.Clear();
        Zones.Clear();
        RefreshRows();
    }

    /// <summary>按类别清空规则。</summary>
    public void ClearRulesByKind(string kind)
    {
        switch (kind)
        {
            case "lock":
                Pins.Clear();
                break;
            case "mutex":
                Mutex.Clear();
                break;
            case "deskmate":
                Deskmates.Clear();
                break;
            case "avoid-deskmate":
                AvoidDeskmates.Clear();
                break;
            case "zone":
                Zones.Clear();
                break;
            default:
                ClearAllRules();
                return;
        }

        RefreshRows();
    }

    /// <summary>整体替换锁定（周轮转后座位跟着学生走）。</summary>
    public void ReplacePins(IReadOnlyDictionary<Guid, SeatPosition> pins)
    {
        Pins.Clear();
        foreach (var (id, seat) in pins) Pins[id] = seat;
        RefreshRows();
    }

    /// <summary>布局缩小或删除学生时，把指向已不存在的座位 / 学生的锁清掉。</summary>
    public int DropInvalidPins(SeatChartLayout layout, IReadOnlyCollection<Guid> liveStudentIds)
    {
        var removed = 0;
        foreach (var (id, seat) in Pins.ToList())
        {
            if (layout.Contains(seat) && liveStudentIds.Contains(id)) continue;
            Pins.Remove(id);
            removed++;
        }

        if (removed > 0)
            RefreshRows();

        return removed;
    }

    public void RemoveRule(ConstraintRowViewModel row)
    {
        switch (row.Kind)
        {
            case "lock" when row.StudentA is Guid id:
                Pins.Remove(id);
                break;
            case "mutex" when row.Pair is { } pair:
                Mutex.RemoveAll(p => p == pair);
                break;
            case "deskmate" when row.Pair is { } pair:
                Deskmates.RemoveAll(p => p == pair);
                break;
            case "avoid-deskmate" when row.Pair is { } pair:
                AvoidDeskmates.RemoveAll(p => p == pair);
                break;
            case "zone" when row.ZoneStudent is Guid id:
                Zones.Remove(id);
                break;
        }

        RefreshRows();
    }

    public void AddPairRule(StudentViewModel a, StudentViewModel b, bool mustBeDeskmates) =>
        AddPairRule(a, b, mustBeDeskmates ? PairRuleKind.Deskmate : PairRuleKind.Mutex);

    public void AddPairRule(StudentViewModel a, StudentViewModel b, PairRuleKind kind)
    {
        if (a.Id == b.Id) return;
        var pair = StudentPair.Create(a.Id, b.Id);

        Mutex.RemoveAll(p => p == pair);
        Deskmates.RemoveAll(p => p == pair);
        AvoidDeskmates.RemoveAll(p => p == pair);

        switch (kind)
        {
            case PairRuleKind.Mutex:
                Mutex.Add(pair);
                break;
            case PairRuleKind.Deskmate:
                Deskmates.Add(pair);
                break;
            case PairRuleKind.AvoidDeskmate:
                AvoidDeskmates.Add(pair);
                break;
        }

        RefreshRows();
    }

    public void SetZone(StudentViewModel student, StudentZone zone)
    {
        if (zone.IsEmpty) Zones.Remove(student.Id);
        else Zones[student.Id] = zone;

        RefreshRows();
    }

    public void RefreshRows()
    {
        Rules.Clear();

        var byId = _students.ToDictionary(s => s.Id);

        foreach (var (id, seat) in Pins.OrderBy(kv => kv.Value.Group).ThenBy(kv => kv.Value.Row))
        {
            if (!byId.TryGetValue(id, out var student)) continue;
            Rules.Add(new ConstraintRowViewModel
            {
                Kind = "lock",
                Label = $"{student.Name} · {seat.Group + 1}组{seat.Row + 1}排{seat.Column + 1}列",
                Detail = "已锁定：重新排座时这位同学不动",
                StudentA = id,
            });
        }

        void AddPair(string kind, string symbol, string detail, IEnumerable<StudentPair> pairs)
        {
            foreach (var pair in pairs)
            {
                if (!byId.TryGetValue(pair.A, out var a) || !byId.TryGetValue(pair.B, out var b)) continue;
                Rules.Add(new ConstraintRowViewModel
                {
                    Kind = kind,
                    Label = $"{a.Name} {symbol} {b.Name}",
                    Detail = detail,
                    StudentA = pair.A,
                    StudentB = pair.B,
                    Pair = pair,
                });
            }
        }

        AddPair("mutex", "↔", "绝不相邻：前后左右都不挨着", Mutex);
        AddPair("deskmate", "=", "必须同桌：坐同一张双人桌", Deskmates);
        AddPair("avoid-deskmate", "≠", "上期同桌：尽量不重复安排", AvoidDeskmates);

        foreach (var (id, zone) in Zones)
        {
            if (!byId.TryGetValue(id, out var student)) continue;
            Rules.Add(new ConstraintRowViewModel
            {
                Kind = "zone",
                Label = $"{student.Name} · {DescribeZone(zone, _layoutHint)}",
                Detail = "区域限制：允许区域内还要减去禁止区域",
                StudentA = id,
                ZoneStudent = id,
            });
        }

        ApplyFilter();
        NotifyCounts();
    }

    private void ApplyFilter()
    {
        FilteredRules.Clear();
        foreach (var row in Rules)
        {
            if (ActiveFilter == "all" || row.Kind == ActiveFilter)
                FilteredRules.Add(row);
        }

        OnPropertyChanged(nameof(HasFilteredRules));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(EmptyFilterText));
        OnPropertyChanged(nameof(EmptyFilterHint));
    }

    private static string DescribeZone(StudentZone zone, SeatChartLayout? layout)
    {
        var parts = new List<string>();
        foreach (var rect in zone.Allowed.Take(2))
            parts.Add($"限 {DescribeRect(rect, layout)}");
        if (zone.Allowed.Count > 2)
            parts.Add($"等{zone.Allowed.Count}处");

        foreach (var rect in zone.Denied.Take(2))
            parts.Add($"避开 {DescribeRect(rect, layout)}");
        if (zone.Denied.Count > 2)
            parts.Add($"等{zone.Denied.Count}处");

        return parts.Count == 0 ? "区域" : string.Join(" / ", parts);
    }

    private static string DescribeRect(SeatRect rect, SeatChartLayout? layout)
    {
        var segments = new List<string>();
        var fullGroups = layout is { } l0 && rect.GroupFrom == 0 && rect.GroupTo >= l0.Groups - 1;
        var fullRows = layout is { } l1 && rect.RowFrom == 0 && rect.RowTo >= l1.Rows - 1;
        var fullCols = layout is { } l2 && rect.ColumnFrom == 0 && rect.ColumnTo >= l2.Columns - 1;

        if (!fullGroups)
        {
            segments.Add(rect.GroupFrom == rect.GroupTo
                ? $"第{rect.GroupFrom + 1}组"
                : $"第{rect.GroupFrom + 1}–{rect.GroupTo + 1}组");
        }

        if (!fullRows)
        {
            segments.Add(rect.RowFrom == rect.RowTo
                ? $"第{rect.RowFrom + 1}排"
                : $"第{rect.RowFrom + 1}–{rect.RowTo + 1}排");
        }

        if (!fullCols && layout is not null)
        {
            segments.Add(rect.ColumnFrom == rect.ColumnTo
                ? $"第{rect.ColumnFrom + 1}列"
                : $"第{rect.ColumnFrom + 1}–{rect.ColumnTo + 1}列");
        }

        return segments.Count == 0 ? "全教室" : string.Join(" ", segments);
    }

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(HasRules));
        OnPropertyChanged(nameof(PinnedCount));
        OnPropertyChanged(nameof(MutexCount));
        OnPropertyChanged(nameof(DeskmateCount));
        OnPropertyChanged(nameof(AvoidCount));
        OnPropertyChanged(nameof(ZoneCount));
        OnPropertyChanged(nameof(TotalRuleCount));
        OnPropertyChanged(nameof(TotalCountBadge));
        OnPropertyChanged(nameof(PinnedSummary));
        OnPropertyChanged(nameof(FilterAllLabel));
        OnPropertyChanged(nameof(FilterLockLabel));
        OnPropertyChanged(nameof(FilterMutexLabel));
        OnPropertyChanged(nameof(FilterDeskmateLabel));
        OnPropertyChanged(nameof(FilterAvoidLabel));
        OnPropertyChanged(nameof(FilterZoneLabel));
        OnPropertyChanged(nameof(SelectedStudentZoneSummary));
    }

    private void NotifyFilterFlags()
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterLock));
        OnPropertyChanged(nameof(IsFilterMutex));
        OnPropertyChanged(nameof(IsFilterDeskmate));
        OnPropertyChanged(nameof(IsFilterAvoid));
        OnPropertyChanged(nameof(IsFilterZone));
    }
}
