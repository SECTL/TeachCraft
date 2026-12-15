using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TeachCraft.Roster.App;

/// <summary>名单库列表里的一行。</summary>
public sealed class RosterListItem
{
    public RosterListItem(RosterSummary summary) => Summary = summary;

    public RosterSummary Summary { get; }

    public string RosterId => Summary.RosterId;

    public string Name => Summary.Name;

    public string ClassName => Summary.ClassName;

    public int Revision => Summary.CurrentRevision;

    public int EntryCount => Summary.EntryCount;

    public string UpdatedText => Summary.UpdatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public string Headline => string.IsNullOrWhiteSpace(ClassName) ? Name : $"{Name} · {ClassName}";

    public string Meta => $"第 {Revision} 版 · {EntryCount} 人 · {UpdatedText}";

    /// <summary>搜索用：名称、班级名、编号都算命中。</summary>
    public bool Matches(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return true;

        var text = keyword.Trim();
        return Name.Contains(text, StringComparison.OrdinalIgnoreCase)
               || ClassName.Contains(text, StringComparison.OrdinalIgnoreCase)
               || RosterId.Contains(text, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>版本历史里的一行。</summary>
public sealed class RosterRevisionItem
{
    public RosterRevisionItem(RosterSnapshot snapshot, bool isLatest)
    {
        Snapshot = snapshot;
        IsLatest = isLatest;
    }

    public RosterSnapshot Snapshot { get; }

    public int Revision => Snapshot.Revision;

    public bool IsLatest { get; }

    public int EntryCount => Snapshot.EntryCount;

    public string Note => string.IsNullOrWhiteSpace(Snapshot.Note) ? "（没有备注）" : Snapshot.Note;

    public string CreatedText => Snapshot.UpdatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public string Headline => IsLatest ? $"第 {Revision} 版（最新）" : $"第 {Revision} 版";

    public string Meta => $"{EntryCount} 人 · {CreatedText} · {Note}";
}

/// <summary>预览里的一名学生。</summary>
public sealed class RosterEntryRow
{
    public RosterEntryRow(int index, RosterEntry entry)
    {
        Index = index;
        Entry = entry;
    }

    public int Index { get; }

    public RosterEntry Entry { get; }

    public string Number => Entry.Number;

    public string Name => Entry.Name;

    public string Gender => string.IsNullOrWhiteSpace(Entry.Gender) ? "—" : Entry.Gender;

    public string Group => string.IsNullOrWhiteSpace(Entry.OriginalGroup) ? "—" : Entry.OriginalGroup;

    public string Notes => string.IsNullOrWhiteSpace(Entry.Notes) ? "—" : Entry.Notes;

    public string HeightText => Format(Entry.Height);

    public string VisionText => Format(Entry.Vision);

    public string ScoreText => Format(Entry.Score);

    private static string Format(double? value) =>
        value is null ? "—" : value.Value.ToString("0.##", CultureInfo.InvariantCulture);
}

/// <summary>差异确认页里的一行。疑似匹配可以由老师逐条确认。</summary>
public sealed class RosterChangeRow : ObservableObject
{
    private bool _isConfirmed;

    public RosterChangeRow(RosterChange change) => Change = change;

    public RosterChange Change { get; }

    public RosterChangeKind Kind => Change.Kind;

    public bool CanConfirm => Change.Kind == RosterChangeKind.Suspected;

    /// <summary>老师是否确认这两个人是同一个人。默认不勾选——不擅自合并。</summary>
    public bool IsConfirmed
    {
        get => _isConfirmed;
        set
        {
            if (!CanConfirm) return;
            if (SetProperty(ref _isConfirmed, value)) OnPropertyChanged(nameof(ConfirmText));
        }
    }

    public string ConfirmText => CanConfirm
        ? (IsConfirmed ? "已确认是同一人" : "未确认：按「移除 + 新增」处理")
        : string.Empty;

    public string KindText => Change.Kind switch
    {
        RosterChangeKind.Added => "新增",
        RosterChangeKind.Removed => "移除",
        RosterChangeKind.Suspected => "疑似匹配",
        _ => "延续",
    };

    public string OldText => Describe(Change.OldEntry);

    public string NewText => Describe(Change.NewEntry);

    public string DetailText
    {
        get
        {
            var parts = new List<string>();
            if (Change.FieldChanges.Count > 0) parts.Add(string.Join("；", Change.FieldChanges));
            parts.Add(Change.Reason);
            return string.Join("　", parts);
        }
    }

    private static string Describe(RosterEntry? entry)
    {
        if (entry is null) return "—";

        var number = entry.HasNumber ? $"学号 {entry.CleanNumber}" : "无学号";
        var gender = string.IsNullOrWhiteSpace(entry.Gender) ? string.Empty : $" · {entry.Gender}";
        return $"{entry.CleanName}（{number}{gender}）";
    }
}
