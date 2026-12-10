using Homework.Core.Grading;
using Homework.Core.Recognition;

namespace Homework.Core.Models;

/// <summary>
/// 一次编辑前后的整份快照：页顺序 + 每页匹配的学生 + 每页的识别结果 + 每页的批改结果 + AI 匹配建议 + 每人应交页数。
/// <para>
/// 这是 record，但默认的引用相等对 IReadOnlyList / IReadOnlyDictionary 不成立，
/// 因此显式实现「序列相等 + 字典相等」，撤销栈的去重与内容比较都依赖它。
/// 识别结果纳入快照后，只改识别元数据也能撤销 / 重做，且相同识别内容不会重复入栈。
/// 批改结果同理：内层字典按引用比较，写入路径必须整份替换，Capture 只复制外层。
/// AI 匹配建议同理：只改建议标记也能撤销 / 重做。
/// 每人应交页数默认为 null，兼容历史 2/3/4/5 参构造；非空且在 1..99 时由 Restore 恢复。
/// </para>
/// </summary>
public sealed record BatchEditSnapshot(
    IReadOnlyList<Guid> PageOrder,
    IReadOnlyDictionary<Guid, Guid?> Matches,
    IReadOnlyDictionary<Guid, PageRecognition?> Recognitions,
    IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, GradingResult>?> Gradings,
    IReadOnlyDictionary<Guid, PageMatchSuggestion?> MatchSuggestions,
    int? ExpectedPagesPerStudent = null)
{
    /// <summary>兼容只关心页序与匹配的调用方：识别与批改结果为空。</summary>
    private static readonly IReadOnlyDictionary<Guid, PageRecognition?> EmptyRecognitions =
        new Dictionary<Guid, PageRecognition?>();

    private static readonly IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, GradingResult>?> EmptyGradings =
        new Dictionary<Guid, IReadOnlyDictionary<string, GradingResult>?>();

    private static readonly IReadOnlyDictionary<Guid, PageMatchSuggestion?> EmptyMatchSuggestions =
        new Dictionary<Guid, PageMatchSuggestion?>();

    public BatchEditSnapshot(IReadOnlyList<Guid> pageOrder, IReadOnlyDictionary<Guid, Guid?> matches)
        : this(pageOrder, matches, EmptyRecognitions, EmptyGradings, EmptyMatchSuggestions, null)
    {
    }

    public BatchEditSnapshot(
        IReadOnlyList<Guid> pageOrder,
        IReadOnlyDictionary<Guid, Guid?> matches,
        IReadOnlyDictionary<Guid, PageRecognition?> recognitions)
        : this(pageOrder, matches, recognitions, EmptyGradings, EmptyMatchSuggestions, null)
    {
    }

    public BatchEditSnapshot(
        IReadOnlyList<Guid> pageOrder,
        IReadOnlyDictionary<Guid, Guid?> matches,
        IReadOnlyDictionary<Guid, PageRecognition?> recognitions,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, GradingResult>?> gradings)
        : this(pageOrder, matches, recognitions, gradings, EmptyMatchSuggestions, null)
    {
    }

    public BatchEditSnapshot(
        IReadOnlyList<Guid> pageOrder,
        IReadOnlyDictionary<Guid, Guid?> matches,
        IReadOnlyDictionary<Guid, PageRecognition?> recognitions,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, GradingResult>?> gradings,
        IReadOnlyDictionary<Guid, PageMatchSuggestion?> matchSuggestions)
        : this(pageOrder, matches, recognitions, gradings, matchSuggestions, null)
    {
    }

    public bool Equals(BatchEditSnapshot? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (ExpectedPagesPerStudent != other.ExpectedPagesPerStudent) return false;
        if (!PageOrder.SequenceEqual(other.PageOrder)) return false;
        if (!DictionaryEquals(Matches, other.Matches)) return false;
        if (!DictionaryEquals(Recognitions, other.Recognitions)) return false;
        if (!DictionaryEquals(Gradings, other.Gradings)) return false;
        if (!DictionaryEquals(MatchSuggestions, other.MatchSuggestions)) return false;
        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var pageId in PageOrder) hash.Add(pageId);
        hash.Add(DictionaryHash(Matches));
        hash.Add(DictionaryHash(Recognitions));
        hash.Add(DictionaryHash(Gradings));
        hash.Add(DictionaryHash(MatchSuggestions));
        hash.Add(ExpectedPagesPerStudent);
        return hash.ToHashCode();
    }

    /// <summary>
    /// 字典相等与插入顺序无关：逐键比对，值用默认相等比较器（PageRecognition 是 record，按值相等；
    /// 批改内层是接口类型，按引用相等，故 Capture 复用内层引用、写入路径整份替换）。
    /// </summary>
    private static bool DictionaryEquals<TValue>(
        IReadOnlyDictionary<Guid, TValue> left, IReadOnlyDictionary<Guid, TValue> right)
    {
        if (left.Count != right.Count) return false;
        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var otherValue)) return false;
            if (!EqualityComparer<TValue>.Default.Equals(value, otherValue)) return false;
        }
        return true;
    }

    /// <summary>与 DictionaryEquals 对应：逐项异或，保证哈希与插入顺序无关。</summary>
    private static int DictionaryHash<TValue>(IReadOnlyDictionary<Guid, TValue> dict)
    {
        var result = 0;
        foreach (var (key, value) in dict)
            result ^= HashCode.Combine(key, value);
        return result;
    }
}
