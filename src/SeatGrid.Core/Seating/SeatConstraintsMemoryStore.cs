using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SeatGrid.Core.Models;

namespace SeatGrid.Core.Seating;

/// <summary>从本机记忆恢复排座约束的结果。</summary>
public sealed record SeatConstraintsMemoryRestore(
    ArrangeConstraints Constraints,
    int RestoredRuleCount,
    IReadOnlyList<string> Warnings,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// 排座约束的本机记忆接口（默认不联网，仅保存在本机）。
/// 单元测试与走查使用 <see cref="NullSeatConstraintsMemoryStore"/>，避免污染用户目录。
/// </summary>
public interface ISeatConstraintsMemoryStore
{
    bool IsPersistent { get; }

    bool HasRecord(IReadOnlyList<Student> students);

    SeatConstraintsMemoryRestore? Load(IReadOnlyList<Student> students, SeatChartLayout layout);

    void Save(IReadOnlyList<Student> students, ArrangeConstraints constraints, SeatChartLayout layout, string? label = null);

    void Clear(IReadOnlyList<Student> students);
}

/// <summary>空实现：不读写任何文件。</summary>
public sealed class NullSeatConstraintsMemoryStore : ISeatConstraintsMemoryStore
{
    public static NullSeatConstraintsMemoryStore Instance { get; } = new();

    private NullSeatConstraintsMemoryStore()
    {
    }

    public bool IsPersistent => false;

    public bool HasRecord(IReadOnlyList<Student> students) => false;

    public SeatConstraintsMemoryRestore? Load(IReadOnlyList<Student> students, SeatChartLayout layout) => null;

    public void Save(IReadOnlyList<Student> students, ArrangeConstraints constraints, SeatChartLayout layout, string? label = null)
    {
    }

    public void Clear(IReadOnlyList<Student> students)
    {
    }
}

/// <summary>
/// 按班级名单指纹把排座约束保存在本机 JSON（默认 %LOCALAPPDATA%\TeachCraft\SeatGrid\constraints-memory.json）。
/// 采用「序号 + 姓名 + 学号」校验定位，不依赖临时 Guid，不联网、不上传。
/// </summary>
public sealed class FileSeatConstraintsMemoryStore : ISeatConstraintsMemoryStore
{
    private const int CurrentSchemaVersion = 1;
    private const int MaxRecords = 30;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _filePath;
    private readonly object _gate = new();

    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TeachCraft", "SeatGrid", "constraints-memory.json");

    public static FileSeatConstraintsMemoryStore Default { get; } = new(DefaultFilePath);

    public FileSeatConstraintsMemoryStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("记忆文件路径不能为空。", nameof(filePath));
        _filePath = filePath;
    }

    public string FilePath => _filePath;

    public bool IsPersistent => true;

    public bool HasRecord(IReadOnlyList<Student> students)
    {
        if (students.Count == 0) return false;
        var key = ComputeRosterKey(students);
        lock (_gate)
        {
            var doc = ReadDocument();
            return doc.Records.Any(r => string.Equals(r.RosterKey, key, StringComparison.Ordinal));
        }
    }

    public SeatConstraintsMemoryRestore? Load(IReadOnlyList<Student> students, SeatChartLayout layout)
    {
        if (students.Count == 0) return null;
        var key = ComputeRosterKey(students);
        MemoryRecord? record;
        lock (_gate)
        {
            record = ReadDocument().Records
                .FirstOrDefault(r => string.Equals(r.RosterKey, key, StringComparison.Ordinal));
        }

        if (record is null) return null;

        var warnings = new List<string>();
        var pins = new Dictionary<Guid, SeatPosition>();
        var mutex = new List<StudentPair>();
        var deskmates = new List<StudentPair>();
        var avoid = new List<StudentPair>();
        var allowed = new Dictionary<Guid, List<SeatRect>>();
        var denied = new Dictionary<Guid, List<SeatRect>>();

        foreach (var entry in record.Pins)
        {
            var student = Resolve(entry.Index, entry.Name, entry.Number, students, warnings);
            if (student is null) continue;
            var pos = new SeatPosition(entry.Group - 1, entry.Row - 1, entry.Column - 1);
            if (!layout.Contains(pos))
            {
                warnings.Add($"「{student.Name}」的锁定座位超出当前布局，已忽略。");
                continue;
            }
            pins[student.Id] = pos;
        }

        void AddPairs(IEnumerable<PairEntry> source, List<StudentPair> target)
        {
            foreach (var entry in source)
            {
                var a = Resolve(entry.IndexA, entry.NameA, entry.NumberA, students, warnings);
                var b = Resolve(entry.IndexB, entry.NameB, entry.NumberB, students, warnings);
                if (a is null || b is null || a.Id == b.Id) continue;
                var pair = StudentPair.Create(a.Id, b.Id);
                if (!target.Contains(pair)) target.Add(pair);
            }
        }

        void AddZones(IEnumerable<ZoneEntry> source, Dictionary<Guid, List<SeatRect>> target)
        {
            foreach (var entry in source)
            {
                var student = Resolve(entry.Index, entry.Name, entry.Number, students, warnings);
                if (student is null) continue;
                var rect = new SeatRect(
                    entry.GroupFrom - 1, entry.GroupTo - 1,
                    entry.RowFrom - 1, entry.RowTo - 1,
                    entry.ColumnFrom - 1, entry.ColumnTo - 1).Normalize(layout);
                if (!target.TryGetValue(student.Id, out var list))
                    target[student.Id] = list = new List<SeatRect>();
                list.Add(rect);
            }
        }

        AddPairs(record.Mutex, mutex);
        AddPairs(record.Deskmates, deskmates);
        AddPairs(record.AvoidDeskmates, avoid);
        AddZones(record.ZoneAllow, allowed);
        AddZones(record.ZoneDeny, denied);

        var zones = new Dictionary<Guid, StudentZone>();
        foreach (var id in allowed.Keys.Union(denied.Keys))
        {
            zones[id] = new StudentZone(
                allowed.GetValueOrDefault(id, new List<SeatRect>()),
                denied.GetValueOrDefault(id, new List<SeatRect>()));
        }

        var constraints = new ArrangeConstraints
        {
            Pins = pins,
            Mutex = mutex,
            Deskmates = deskmates,
            AvoidDeskmates = avoid,
            Zones = zones,
            MentorEnabled = record.MentorEnabled,
            MentorSeat = record.MentorSeat,
        };

        var count = pins.Count + mutex.Count + deskmates.Count + avoid.Count + zones.Count;
        if (count == 0 && !constraints.MentorEnabled)
            return null;

        return new SeatConstraintsMemoryRestore(constraints, count, warnings, record.UpdatedAtUtc);
    }

    public void Save(
        IReadOnlyList<Student> students,
        ArrangeConstraints constraints,
        SeatChartLayout layout,
        string? label = null)
    {
        if (students.Count == 0) return;

        if (constraints.IsEmpty)
        {
            Clear(students);
            return;
        }

        var indexOf = new Dictionary<Guid, int>(students.Count);
        var byId = new Dictionary<Guid, Student>(students.Count);
        for (var i = 0; i < students.Count; i++)
        {
            indexOf[students[i].Id] = i + 1;
            byId[students[i].Id] = students[i];
        }

        var record = new MemoryRecord
        {
            RosterKey = ComputeRosterKey(students),
            Label = label?.Trim() ?? string.Empty,
            StudentCount = students.Count,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            MentorEnabled = constraints.MentorEnabled,
            MentorSeat = constraints.MentorSeat,
        };

        foreach (var (id, seat) in constraints.Pins.OrderBy(kv => kv.Value.Group).ThenBy(kv => kv.Value.Row).ThenBy(kv => kv.Value.Column))
        {
            if (!byId.TryGetValue(id, out var student)) continue;
            record.Pins.Add(new PinEntry
            {
                Index = indexOf[id],
                Name = student.Name,
                Number = student.Number,
                Group = seat.Group + 1,
                Row = seat.Row + 1,
                Column = seat.Column + 1,
            });
        }

        PairEntry? ToPair(StudentPair pair)
        {
            if (!byId.TryGetValue(pair.A, out var a) || !byId.TryGetValue(pair.B, out var b)) return null;
            return new PairEntry
            {
                IndexA = indexOf[pair.A],
                NameA = a.Name,
                NumberA = a.Number,
                IndexB = indexOf[pair.B],
                NameB = b.Name,
                NumberB = b.Number,
            };
        }

        foreach (var pair in constraints.Mutex)
            if (ToPair(pair) is { } e) record.Mutex.Add(e);
        foreach (var pair in constraints.Deskmates)
            if (ToPair(pair) is { } e) record.Deskmates.Add(e);
        foreach (var pair in constraints.AvoidDeskmates)
            if (ToPair(pair) is { } e) record.AvoidDeskmates.Add(e);

        ZoneEntry ToZone(Student student, int index, SeatRect rect)
        {
            var r = rect.Normalize(layout);
            return new ZoneEntry
            {
                Index = index,
                Name = student.Name,
                Number = student.Number,
                GroupFrom = r.GroupFrom + 1,
                GroupTo = r.GroupTo + 1,
                RowFrom = r.RowFrom + 1,
                RowTo = r.RowTo + 1,
                ColumnFrom = r.ColumnFrom + 1,
                ColumnTo = r.ColumnTo + 1,
            };
        }

        foreach (var (id, zone) in constraints.Zones)
        {
            if (!byId.TryGetValue(id, out var student)) continue;
            var index = indexOf[id];
            foreach (var rect in zone.Allowed)
                record.ZoneAllow.Add(ToZone(student, index, rect));
            foreach (var rect in zone.Denied)
                record.ZoneDeny.Add(ToZone(student, index, rect));
        }

        lock (_gate)
        {
            var doc = ReadDocument();
            doc.SchemaVersion = CurrentSchemaVersion;
            doc.Records.RemoveAll(r => string.Equals(r.RosterKey, record.RosterKey, StringComparison.Ordinal));
            doc.Records.Add(record);
            if (doc.Records.Count > MaxRecords)
            {
                doc.Records = doc.Records
                    .OrderByDescending(r => r.UpdatedAtUtc)
                    .Take(MaxRecords)
                    .ToList();
            }
            WriteDocument(doc);
        }
    }

    public void Clear(IReadOnlyList<Student> students)
    {
        if (students.Count == 0) return;
        var key = ComputeRosterKey(students);
        lock (_gate)
        {
            var doc = ReadDocument();
            var removed = doc.Records.RemoveAll(r => string.Equals(r.RosterKey, key, StringComparison.Ordinal));
            if (removed > 0) WriteDocument(doc);
        }
    }

    /// <summary>生成顺序无关的班级名单指纹（只在本机计算，不上传）。</summary>
    public static string ComputeRosterKey(IReadOnlyList<Student> students)
    {
        var tokens = students
            .Select(s => $"{s.Name.Trim()}\u001f{s.Number.Trim()}")
            .OrderBy(t => t, StringComparer.Ordinal);
        var payload = string.Join('\n', tokens);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    private static Student? Resolve(
        int index,
        string name,
        string? number,
        IReadOnlyList<Student> students,
        List<string> warnings)
    {
        var num = number?.Trim() ?? string.Empty;
        if (index >= 1 && index <= students.Count)
        {
            var candidate = students[index - 1];
            var nameMatches = string.Equals(candidate.Name, name, StringComparison.Ordinal);
            var numMatches = num.Length == 0 || string.Equals(candidate.Number.Trim(), num, StringComparison.Ordinal);
            if (nameMatches && numMatches) return candidate;
        }

        if (num.Length > 0)
        {
            var exact = students
                .Where(s => string.Equals(s.Name, name, StringComparison.Ordinal)
                            && string.Equals(s.Number.Trim(), num, StringComparison.Ordinal))
                .ToList();
            if (exact.Count == 1) return exact[0];
        }

        var byName = students
            .Where(s => string.Equals(s.Name, name, StringComparison.Ordinal))
            .ToList();
        if (byName.Count == 1) return byName[0];

        if (byName.Count > 1)
            warnings.Add($"「{name}」存在多名同名学生且学号无法唯一匹配，已跳过该条记忆约束。");
        return null;
    }

    private MemoryDocument ReadDocument()
    {
        try
        {
            if (!File.Exists(_filePath)) return new MemoryDocument();
            var json = File.ReadAllText(_filePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<MemoryDocument>(json, JsonOptions) ?? new MemoryDocument();
        }
        catch
        {
            return new MemoryDocument();
        }
    }

    private void WriteDocument(MemoryDocument document)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var json = JsonSerializer.Serialize(document, JsonOptions);
        File.WriteAllText(temp, json, Encoding.UTF8);
        File.Move(temp, _filePath, overwrite: true);
    }

    private sealed class MemoryDocument
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public List<MemoryRecord> Records { get; set; } = new();
    }

    private sealed class MemoryRecord
    {
        public string RosterKey { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public int StudentCount { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
        public bool MentorEnabled { get; set; }
        public MentorSeat MentorSeat { get; set; } = MentorSeat.Center;
        public List<PinEntry> Pins { get; set; } = new();
        public List<PairEntry> Mutex { get; set; } = new();
        public List<PairEntry> Deskmates { get; set; } = new();
        public List<PairEntry> AvoidDeskmates { get; set; } = new();
        public List<ZoneEntry> ZoneAllow { get; set; } = new();
        public List<ZoneEntry> ZoneDeny { get; set; } = new();
    }

    private sealed class PinEntry
    {
        public int Index { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Number { get; set; }
        public int Group { get; set; }
        public int Row { get; set; }
        public int Column { get; set; }
    }

    private sealed class PairEntry
    {
        public int IndexA { get; set; }
        public string NameA { get; set; } = string.Empty;
        public string? NumberA { get; set; }
        public int IndexB { get; set; }
        public string NameB { get; set; } = string.Empty;
        public string? NumberB { get; set; }
    }

    private sealed class ZoneEntry
    {
        public int Index { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Number { get; set; }
        public int GroupFrom { get; set; }
        public int GroupTo { get; set; }
        public int RowFrom { get; set; }
        public int RowTo { get; set; }
        public int ColumnFrom { get; set; }
        public int ColumnTo { get; set; }
    }
}
