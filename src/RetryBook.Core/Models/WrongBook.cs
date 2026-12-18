using Homework.Core.Recognition;
using RetryBook.Core.Models;
using TeachCraft.Roster;

namespace RetryBook.Core.Models;

/// <summary>
/// 错题本聚合：名称、学科、条目与名单库引用。每次修改在内存里一次完成，
/// 落盘由 <see cref="Persistence.IRetryBookStore"/> 负责；乐观并发靠 <see cref="Revision"/>（只前进、不回退）。
/// </summary>
public sealed class WrongBook
{
    private readonly List<WrongItem> _items = [];

    private WrongBook(Guid id, string name, string subject, RosterLink? rosterLink, long revision)
    {
        Id = id;
        _name = string.IsNullOrWhiteSpace(name) ? "我的错题本" : name.Trim();
        _subject = (subject ?? string.Empty).Trim();
        RosterLink = rosterLink;
        Revision = revision;
    }

    public static WrongBook Create(string name, string subject = "") =>
        new(Guid.NewGuid(), string.IsNullOrWhiteSpace(name) ? "我的错题本" : name.Trim(), (subject ?? string.Empty).Trim(), null, 0);

    public Guid Id { get; }

    private string _name;
    public string Name
    {
        get => _name;
        private set => _name = string.IsNullOrWhiteSpace(value) ? _name : value.Trim();
    }

    private string _subject;
    public string Subject
    {
        get => _subject;
        private set => _subject = (value ?? string.Empty).Trim();
    }

    public RosterLink? RosterLink { get; private set; }

    /// <summary>本实例所基于的磁盘归档版本号（0 = 还没落过盘）。存储层只接受「磁盘版本 + 1」的写入。</summary>
    public long Revision { get; private set; }

    public IReadOnlyList<WrongItem> Items => _items;

    public void MarkSaved(long revision)
    {
        if (revision > Revision) Revision = revision;
    }

    public void Rename(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new RetryBookException("错题本名称不能为空。");
        Name = name.Trim();
    }

    public void SetSubject(string subject) => Subject = (subject ?? string.Empty).Trim();

    public void SetRosterLink(RosterLink? link) => RosterLink = link;

    /// <summary>
    /// 加入一条错题。与已有条目完全同源同页同选区同学生时拒绝（<see cref="WrongItemDedup"/>），
    /// 由界面如实提示「已在错题本里」，不悄悄重复入库。
    /// </summary>
    public WrongItem AddItem(WrongItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!item.Rect.IsUsable)
            throw new RetryBookException("选区太小，请重新框选后再加入错题本。");
        if (_items.Any(existing => WrongItemDedup.IsSame(existing, item)))
            throw new RetryBookException("这条错题已经在错题本里了。");

        var normalized = item with
        {
            Subject = (item.Subject ?? string.Empty).Trim(),
            KnowledgePoint = (item.KnowledgePoint ?? string.Empty).Trim(),
            Note = (item.Note ?? string.Empty).Trim(),
            Tags = (item.Tags ?? Array.Empty<string>()).Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToArray(),
            StudentIds = (item.StudentIds ?? Array.Empty<Guid>()).Distinct().OrderBy(id => id).ToArray(),
            Rect = item.Rect.Clamp(),
        };
        _items.Add(normalized);
        return normalized;
    }

    /// <summary>按 Id 整条替换（编辑知识点 / 标签 / 学生 / 备注 / 已掌握）。Id 不变。</summary>
    public void UpdateItem(WrongItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var index = IndexOf(item.Id);
        if (index < 0) throw new RetryBookException("找不到要修改的错题。");
        _items[index] = item with
        {
            Subject = (item.Subject ?? string.Empty).Trim(),
            KnowledgePoint = (item.KnowledgePoint ?? string.Empty).Trim(),
            Note = (item.Note ?? string.Empty).Trim(),
            Tags = (item.Tags ?? Array.Empty<string>()).Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToArray(),
            StudentIds = (item.StudentIds ?? Array.Empty<Guid>()).Distinct().OrderBy(id => id).ToArray(),
        };
    }

    public bool RemoveItem(Guid id)
    {
        var index = IndexOf(id);
        if (index < 0) return false;
        _items.RemoveAt(index);
        return true;
    }

    public void SetMastered(Guid id, bool mastered)
    {
        var index = IndexOf(id);
        if (index < 0) throw new RetryBookException("找不到要标记的错题。");
        _items[index] = _items[index] with { Mastered = mastered };
    }

    private int IndexOf(Guid id)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Id == id) return i;
        }
        return -1;
    }

    public WrongBookSnapshot Capture() => new(Name, Subject, _items.ToArray());

    public void Restore(WrongBookSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Name = snapshot.Name;
        Subject = snapshot.Subject;
        _items.Clear();
        _items.AddRange(snapshot.Items);
    }

    /// <summary>从磁盘归档恢复（保留 Id 与版本号）。</summary>
    public static WrongBook FromArchive(Persistence.WrongBookFile archive)
    {
        ArgumentNullException.ThrowIfNull(archive);
        var book = new WrongBook(archive.Id, archive.Name, archive.Subject, archive.RosterLink, archive.Revision);
        foreach (var item in archive.Items) book._items.Add(item);
        return book;
    }

    /// <summary>写盘用的不可变归档；Revision 取当前版本 + 1（由调用方在保存成功后 <see cref="MarkSaved"/>）。</summary>
    public Persistence.WrongBookFile ToArchive(DateTimeOffset updatedAt) =>
        new(Persistence.WrongBookFile.CurrentFormatVersion, Id, Name, Subject, RosterLink, Revision + 1, updatedAt,
            _items.ToArray());
}
