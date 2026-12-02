using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// todo 26 · 按题横向批改的纯索引 <see cref="QuestionMajorIndex"/>：
/// 只取 StudentId != null 的页、每页一张卡、缺 Grading[questionId] 给「未批改」占位、
/// 多页学生每页各一张卡（同一模板逐页批改）、Progress 统计「已批 N / 共 M」。
/// 全部内存构造 + 临时占位文件，无文件解码、无引擎、无联网。
/// </summary>
public sealed class QuestionMajorIndexTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "question-major", Guid.NewGuid().ToString("N"));

    public QuestionMajorIndexTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private static readonly NormalizedRect Rect = new(0.1d, 0.1d, 0.2d, 0.2d);

    private static GradingTemplate Template() =>
        new(Guid.NewGuid(), "按题批模板", 120, 160, GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper, GradingScoreMode.Correctness,
            [
                new GradingQuestion("1", "第一题", Rect, "3", 2d),
                new GradingQuestion("2", "第二题", Rect, "4", 3d),
            ]);

    private static GradingResult Result(GradingVerdict verdict = GradingVerdict.Correct, bool isManual = false) =>
        new(verdict, "作答", "3", null, 0.9d, "模型理由", "fake", DateTimeOffset.UtcNow, Rect, 2d,
            IsManual: isManual);

    private string NewSource(string name)
    {
        var path = Path.Combine(_root, name + ".png");
        File.WriteAllText(path, "x");
        return path;
    }

    private static HomeworkPage Add(HomeworkBatch batch, string path)
    {
        Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, "h" + Guid.NewGuid().ToString("N"),
            120, 160, out var page, out var error), error);
        return page!;
    }

    private static Dictionary<string, GradingResult> Grading(params (string Id, GradingResult Result)[] items)
    {
        var dict = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
        foreach (var (id, result) in items) dict[id] = result;
        return dict;
    }

    /// <summary>名单（每人两班可混）+ 若干页；返回批次、学生与页，方便逐条断言。</summary>
    private (HomeworkBatch Batch, HomeworkStudent[] Students, List<HomeworkPage> Pages) NewBatch(
        int studentCount, int[] pageCounts)
    {
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var students = Enumerable.Range(1, studentCount)
            .Select(i => new HomeworkStudent(Guid.NewGuid(), cls.Id, $"0{i}", $"学生{i}"))
            .ToArray();
        batch.LoadRoster([cls], students);

        var pages = new List<HomeworkPage>();
        for (var s = 0; s < pageCounts.Length; s++)
            for (var p = 0; p < pageCounts[s]; p++)
            {
                var page = Add(batch, NewSource($"s{s + 1}p{p + 1}"));
                batch.Match(page.Id, students[s].Id);
                pages.Add(page);
            }
        return (batch, students, pages);
    }

    // ----------------------------- Build：卡片集合 -----------------------------

    [Fact]
    public void Build_ExcludesUnmatchedPages_AndKeepsPageOrder()
    {
        var (batch, students, pages) = NewBatch(2, [1, 1]);
        var unmatched = Add(batch, NewSource("pending")); // 第 3 页不匹配，必须被排除
        var template = Template();

        var cards = QuestionMajorIndex.Build(batch, template, "1");

        Assert.Equal(2, cards.Count);
        Assert.Equal([pages[0].Id, pages[1].Id], cards.Select(c => c.PageId));
        Assert.Equal([students[0].Id, students[1].Id], cards.Select(c => c.StudentId));
        Assert.Equal(["学生1", "学生2"], cards.Select(c => c.StudentName));
        Assert.All(cards, c => Assert.True(c.HasResult == false && c.Result is null));
        Assert.DoesNotContain(cards, c => c.PageId == unmatched.Id);
    }

    [Fact]
    public void Build_MissingGradingEntry_GivesUngradedPlaceholder()
    {
        var (batch, _, pages) = NewBatch(1, [2]);
        var (p1, p2) = (pages[0], pages[1]);
        // p1 批了第 1 题；p2 批了第 2 题（第 1 题缺失）；两页都保留卡片。
        batch.SetGrading(p1.Id, Grading(("1", Result(GradingVerdict.Incorrect))));
        batch.SetGrading(p2.Id, Grading(("2", Result())));

        var cards = QuestionMajorIndex.Build(batch, Template(), "1");

        Assert.Equal(2, cards.Count);
        Assert.True(cards[0].HasResult);
        Assert.Equal(GradingVerdict.Incorrect, cards[0].Result!.Verdict);
        Assert.False(cards[1].HasResult);                 // 缺 Grading["1"] → 「未批改」占位
        Assert.Null(cards[1].Result);
    }

    [Fact]
    public void Build_EmptyGradingDictionary_IsPlaceholderToo()
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        batch.SetGrading(pages[0].Id, new Dictionary<string, GradingResult>());

        var cards = QuestionMajorIndex.Build(batch, Template(), "1");

        var card = Assert.Single(cards);
        Assert.False(card.HasResult);
        Assert.Null(card.Result);
    }

    [Fact]
    public void Build_MultiPageStudent_OneCardPerPage_WithPageHint()
    {
        var (batch, students, pages) = NewBatch(2, [2, 1]);
        var template = Template();

        var cards = QuestionMajorIndex.Build(batch, template, "1");

        Assert.Equal(3, cards.Count);
        // 学生 1 有两页 → 每页各一张卡，提示第 1 / 第 2 页。
        Assert.Equal("第 1 页", cards[0].PageHint);
        Assert.Equal("第 2 页", cards[1].PageHint);
        Assert.Equal(students[0].Id, cards[1].StudentId);
        // 学生 2 只有一页 → 不加页码提示。
        Assert.Equal(string.Empty, cards[2].PageHint);
    }

    [Fact]
    public void Build_UnknownOrBlankQuestionId_ReturnsEmpty()
    {
        var (batch, _, _) = NewBatch(1, [1]);
        var template = Template();

        Assert.Empty(QuestionMajorIndex.Build(batch, template, "99"));
        Assert.Empty(QuestionMajorIndex.Build(batch, template, ""));
        Assert.Empty(QuestionMajorIndex.Build(batch, template, "  "));
    }

    [Fact]
    public void Build_IsPure_RereadGivesSameResult_AndDoesNotMutateBatch()
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        var old = Grading(("1", Result()));
        batch.SetGrading(pages[0].Id, old);
        var template = Template();

        var first = QuestionMajorIndex.Build(batch, template, "1");
        var second = QuestionMajorIndex.Build(batch, template, "1");

        Assert.Equal(first, second);                      // 同一状态两次读取结果一致
        Assert.Same(old, batch.GradingsOf(pages[0].Id));  // 纯索引绝不改批次状态
        Assert.Equal(old["1"], first[0].Result);
    }

    // ----------------------------- Progress：已批 N / 共 M -----------------------------

    [Fact]
    public void Progress_CountsOnlyMatchedPages_AndEmptyDictionaryIsNotGraded()
    {
        var (batch, _, pages) = NewBatch(3, [1, 1, 1]);
        batch.SetGrading(pages[0].Id, Grading(("1", Result())));
        batch.SetGrading(pages[1].Id, new Dictionary<string, GradingResult>()); // 空字典 = 未批
        Add(batch, NewSource("pending"));                                       // 未匹配页不计入共 M

        Assert.Equal((1, 3), QuestionMajorIndex.Progress(batch, "1"));
        Assert.Equal((0, 3), QuestionMajorIndex.Progress(batch, "99"));
    }

    [Fact]
    public void Progress_EmptyBatchOrBlankQuestion_IsZeroOverZero()
    {
        var batch = HomeworkBatch.Create("空批次");
        batch.LoadRoster([], []);

        Assert.Equal((0, 0), QuestionMajorIndex.Progress(batch, "1"));
        Assert.Equal((0, 0), QuestionMajorIndex.Progress(HomeworkBatch.Create("无页"), ""));
    }
}
