using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// 辑册批次批改读写助手：SetGrading / GradingsOf / ClearGradings 的编辑态守卫与整份替换语义。
/// 全部使用合成数据，页来源用临时文件，测试结束即删除。
/// </summary>
public sealed class HomeworkBatchGradingAccessorTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var file in _tempFiles)
            if (File.Exists(file)) File.Delete(file);
    }

    private string NewSource()
    {
        var path = Path.GetTempFileName();
        _tempFiles.Add(path);
        return path;
    }

    private static HomeworkPage Add(HomeworkBatch batch, string path)
    {
        Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, "h" + Guid.NewGuid().ToString("N"),
            100, 200, out var page, out var error), error);
        return page!;
    }

    private static IReadOnlyDictionary<string, GradingResult> TwoResults() =>
        new Dictionary<string, GradingResult>
        {
            ["q1"] = GradingResult.Manual(GradingVerdict.Correct, 5d,
                new NormalizedRect(0.1d, 0.1d, 0.2d, 0.2d), "第一题", true),
            ["q2"] = GradingResult.Manual(GradingVerdict.Incorrect, 0d,
                new NormalizedRect(0.4d, 0.1d, 0.2d, 0.2d), "第二题", true),
        };

    private (HomeworkBatch Batch, HomeworkPage Page) Committed()
    {
        var batch = HomeworkBatch.Create("作业");
        var page = Add(batch, NewSource());
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var student = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        batch.LoadRoster([cls], [student]);
        batch.Match(page.Id, student.Id);
        batch.Commit();
        return (batch, page);
    }

    // ----------------------------- 读写与整份替换 -----------------------------

    [Fact]
    public void SetGrading_ThenGradingsOf_ReturnsBothQuestionResults()
    {
        var batch = HomeworkBatch.Create("作业");
        var page = Add(batch, NewSource());

        batch.SetGrading(page.Id, TwoResults());

        var read = batch.GradingsOf(page.Id);
        Assert.NotNull(read);
        Assert.Equal(2, read.Count);
        Assert.Equal("第一题", read["q1"].TeacherNote);
        Assert.Equal(5d, read["q1"].Score);
        Assert.Equal("第二题", read["q2"].TeacherNote);
        Assert.Equal(GradingVerdict.Incorrect, read["q2"].Verdict);
    }

    [Fact]
    public void GradingsOf_ReturnsExactWrittenDictionaryReference()
    {
        var batch = HomeworkBatch.Create("作业");
        var page = Add(batch, NewSource());
        var results = TwoResults();

        batch.SetGrading(page.Id, results);

        Assert.Same(results, batch.GradingsOf(page.Id));
    }

    [Fact]
    public void GradingsOf_UngradedPage_ReturnsNull()
    {
        var batch = HomeworkBatch.Create("作业");
        var page = Add(batch, NewSource());

        Assert.Null(batch.GradingsOf(page.Id));
    }

    [Fact]
    public void SetGrading_ReplacesWholeDictionary()
    {
        var batch = HomeworkBatch.Create("作业");
        var page = Add(batch, NewSource());
        batch.SetGrading(page.Id, TwoResults());
        var replacement = new Dictionary<string, GradingResult>
        {
            ["q3"] = GradingResult.Manual(GradingVerdict.Partial, 2.5d,
                new NormalizedRect(0d, 0d, 0.1d, 0.1d), "第三题", true),
        };

        batch.SetGrading(page.Id, replacement);

        var read = batch.GradingsOf(page.Id);
        Assert.NotNull(read);
        Assert.Same(replacement, read);
        Assert.Single(read);
        Assert.False(read.ContainsKey("q1"));
    }

    // ----------------------------- 未知页 -----------------------------

    [Fact]
    public void SetGrading_UnknownPage_ThrowsHomeworkException()
    {
        var batch = HomeworkBatch.Create("作业");
        Add(batch, NewSource());

        var ex = Assert.Throws<HomeworkException>(() => batch.SetGrading(Guid.NewGuid(), TwoResults()));
        Assert.Contains("找不到这一页", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GradingsOf_UnknownPage_ThrowsHomeworkException()
    {
        var batch = HomeworkBatch.Create("作业");
        Add(batch, NewSource());

        var ex = Assert.Throws<HomeworkException>(() => batch.GradingsOf(Guid.NewGuid()));
        Assert.Contains("找不到这一页", ex.Message, StringComparison.Ordinal);
    }

    // ----------------------------- 编辑态守卫 -----------------------------

    [Fact]
    public void SetGrading_CommittedBatch_ThrowsHomeworkException()
    {
        var (batch, page) = Committed();

        var ex = Assert.Throws<HomeworkException>(() => batch.SetGrading(page.Id, TwoResults()));
        Assert.Contains("已结束编辑", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GradingsOf_CommittedBatch_ThrowsHomeworkException()
    {
        var (batch, page) = Committed();

        var ex = Assert.Throws<HomeworkException>(() => batch.GradingsOf(page.Id));
        Assert.Contains("已结束编辑", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ClearGradings_CommittedBatch_ThrowsHomeworkException()
    {
        var (batch, _) = Committed();

        var ex = Assert.Throws<HomeworkException>(() => batch.ClearGradings());
        Assert.Contains("已结束编辑", ex.Message, StringComparison.Ordinal);
    }

    // ----------------------------- 清空 -----------------------------

    [Fact]
    public void ClearGradings_ClearsEveryPage()
    {
        var batch = HomeworkBatch.Create("作业");
        var p1 = Add(batch, NewSource());
        var p2 = Add(batch, NewSource());
        batch.SetGrading(p1.Id, TwoResults());
        batch.SetGrading(p2.Id, TwoResults());

        batch.ClearGradings();

        Assert.Null(batch.GradingsOf(p1.Id));
        Assert.Null(batch.GradingsOf(p2.Id));
    }
}
