using Homework.Core.Recognition;

namespace RetryBook.Core.Models;

/// <summary>错题来自哪里。辑册批次只读引用；本机图片 / PDF 由老师直接导入。</summary>
public enum WrongSourceKind
{
    HomeworkBatch,
    LocalImage,
    LocalPdf,
}

/// <summary>
/// 一条错题。Id 生成后不变；编辑只替换整条 record。
/// Rect 是归一化选区（复用辑册的 <see cref="NormalizedRect"/>），裁图另存在本机错题本目录里。
/// StudentIds 是关联学生（可空 = 全班共性错题）；错题本只存 Id，不存姓名。
/// </summary>
public sealed record WrongItem(
    Guid Id,
    WrongSourceKind SourceKind,
    string SourcePath,
    Guid? SourceBatchId,
    int SourcePageNumber,
    NormalizedRect Rect,
    string Subject,
    string KnowledgePoint,
    IReadOnlyList<string> Tags,
    IReadOnlyList<Guid> StudentIds,
    string Note,
    DateTimeOffset CreatedAt,
    bool Mastered = false)
{
    public bool IsClassCommon => StudentIds.Count == 0;

    /// <summary>归一化坐标去重键：四位小数足以区分框选，又不会因浮点抖动重复入库。</summary>
    public string RectKey => FormattableString.Invariant(
        $"{Math.Round(Rect.X, 4):0.####},{Math.Round(Rect.Y, 4):0.####},{Math.Round(Rect.Width, 4):0.####},{Math.Round(Rect.Height, 4):0.####}");
}

/// <summary>
/// 去重判定：同一来源页上的同一块选区、同一组学生，视为同一条错题。
/// 不靠内容哈希猜——同页同一区域重复圈选才是明确的重复。
/// </summary>
public static class WrongItemDedup
{
    public static bool IsSame(WrongItem left, WrongItem right)
    {
        if (left.SourceKind != right.SourceKind) return false;
        if (!string.Equals(left.SourcePath.Trim(), right.SourcePath.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (left.SourcePageNumber != right.SourcePageNumber) return false;
        if (!string.Equals(left.RectKey, right.RectKey, StringComparison.Ordinal)) return false;

        var a = left.StudentIds.Distinct().OrderBy(id => id).ToArray();
        var b = right.StudentIds.Distinct().OrderBy(id => id).ToArray();
        return a.SequenceEqual(b);
    }
}

/// <summary>错题本快照（撤销栈用）。Items 与 Name 都拷成新列表，避免外部改动串进快照。</summary>
public sealed record WrongBookSnapshot(
    string Name,
    string Subject,
    IReadOnlyList<WrongItem> Items)
{
    public bool ContentEquals(WrongBookSnapshot other)
    {
        if (!string.Equals(Name, other.Name, StringComparison.Ordinal)) return false;
        if (!string.Equals(Subject, other.Subject, StringComparison.Ordinal)) return false;
        if (Items.Count != other.Items.Count) return false;
        for (var i = 0; i < Items.Count; i++)
        {
            if (!ItemsEqual(Items[i], other.Items[i])) return false;
        }
        return true;
    }

    private static bool ItemsEqual(WrongItem a, WrongItem b) =>
        a.Id == b.Id
        && a.SourceKind == b.SourceKind
        && string.Equals(a.SourcePath, b.SourcePath, StringComparison.Ordinal)
        && a.SourceBatchId == b.SourceBatchId
        && a.SourcePageNumber == b.SourcePageNumber
        && string.Equals(a.RectKey, b.RectKey, StringComparison.Ordinal)
        && string.Equals(a.Subject, b.Subject, StringComparison.Ordinal)
        && string.Equals(a.KnowledgePoint, b.KnowledgePoint, StringComparison.Ordinal)
        && a.Tags.SequenceEqual(b.Tags)
        && a.StudentIds.SequenceEqual(b.StudentIds)
        && string.Equals(a.Note, b.Note, StringComparison.Ordinal)
        && a.Mastered == b.Mastered;
}
