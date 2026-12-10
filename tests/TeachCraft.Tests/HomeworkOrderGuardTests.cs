using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// 操作顺序守卫 Core 层单测（Wave 1 / Todo 1）：
/// BatchEditSnapshot 纳管 ExpectedPagesPerStudent、HomeworkBatch.Rematch 专用改匹配入口、
/// 以及填涂区域 / 单页覆盖 / 清除全部区域 / 填涂列数变更清识别。
/// 全部使用合成姓名与临时文件，测试结束即清理。
/// </summary>
public sealed class HomeworkOrderGuardTests : IDisposable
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

    private static (HomeworkBatch Batch, HomeworkClass Cls, HomeworkStudent A, HomeworkStudent B) BatchWithTwoStudents()
    {
        var batch = HomeworkBatch.Create("语文作业");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
        var b = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");
        batch.LoadRoster([cls], [a, b]);
        return (batch, cls, a, b);
    }

    private static PageRecognition Recognition(string digits, string? failureReason = null) =>
        new(RecognitionMethod.FillIn, digits, failureReason is null ? 0.92d : 0d, failureReason, DateTimeOffset.UtcNow);

    private static IReadOnlyDictionary<string, GradingResult> SampleGrading(string note = "已批改") =>
        new Dictionary<string, GradingResult>
        {
            ["q1"] = GradingResult.Manual(
                GradingVerdict.Correct, 5d, new NormalizedRect(0.1d, 0.1d, 0.2d, 0.2d), note, showScore: true),
        };

    // ----------------------------- Rematch -----------------------------

    [Fact]
    public void Rematch_ToDifferentStudent_ClearsRecognitionAndSuggestion_KeepsGrading()
    {
        var (batch, _, a, b) = BatchWithTwoStudents();
        var page = Add(batch, NewSource());
        var grading = SampleGrading("老师已改判");
        batch.SetRecognition(page.Id, Recognition("001"));
        batch.Match(page.Id, a.Id);
        batch.SetMatchSuggestion(page.Id, new PageMatchSuggestion(true, "AI 建议：苏晚晴"));
        batch.SetGrading(page.Id, grading);

        var wasMatched = batch.Rematch(page.Id, b.Id);

        Assert.True(wasMatched);
        Assert.Equal(b.Id, page.StudentId);
        Assert.Null(page.Recognition);
        Assert.Null(page.MatchSuggestion);
        Assert.Same(grading, page.Grading);
    }

    [Fact]
    public void Rematch_ToSameStudent_ClearsPendingSuggestion_AndReturnsFalse()
    {
        var (batch, _, a, _) = BatchWithTwoStudents();
        var page = Add(batch, NewSource());
        var recognition = Recognition("001");
        var grading = SampleGrading();
        batch.SetRecognition(page.Id, recognition);
        batch.Match(page.Id, a.Id);
        batch.SetMatchSuggestion(page.Id, new PageMatchSuggestion(true, "AI 建议待确认"));
        batch.SetGrading(page.Id, grading);

        var wasMatched = batch.Rematch(page.Id, a.Id);

        Assert.False(wasMatched);
        Assert.Equal(a.Id, page.StudentId);
        Assert.Null(page.MatchSuggestion);
        Assert.Equal(recognition, page.Recognition);
        Assert.Same(grading, page.Grading);
    }

    [Fact]
    public void Rematch_FromUnmatched_ClearsStaleRecognitionAndSuggestion()
    {
        var (batch, _, a, b) = BatchWithTwoStudents();
        var page = Add(batch, NewSource());
        var grading = SampleGrading();
        batch.SetRecognition(page.Id, Recognition("001"));
        batch.Match(page.Id, a.Id);
        batch.SetGrading(page.Id, grading);
        batch.Unmatch(page.Id);
        batch.SetMatchSuggestion(page.Id, new PageMatchSuggestion(true, "过时建议"));

        Assert.Null(page.StudentId);
        Assert.NotNull(page.Recognition);

        var wasMatched = batch.Rematch(page.Id, b.Id);

        Assert.False(wasMatched);
        Assert.Equal(b.Id, page.StudentId);
        Assert.Null(page.Recognition);
        Assert.Null(page.MatchSuggestion);
        Assert.Same(grading, page.Grading);
    }

    [Fact]
    public void Rematch_RejectsUnknownPageUnknownStudentAndNonEditing()
    {
        var (batch, _, a, b) = BatchWithTwoStudents();
        var page = Add(batch, NewSource());

        var missingPageEx = Assert.Throws<HomeworkException>(() => batch.Rematch(Guid.NewGuid(), a.Id));
        Assert.Equal("找不到这一页，无法改匹配。", missingPageEx.Message);

        var missingStudentEx = Assert.Throws<HomeworkException>(() => batch.Rematch(page.Id, Guid.NewGuid()));
        Assert.Equal("找不到该学生，无法匹配。", missingStudentEx.Message);

        batch.Match(page.Id, a.Id);
        batch.Commit();
        Assert.Throws<HomeworkException>(() => batch.Rematch(page.Id, b.Id));
    }

    // ----------------------------- 填涂区域 / 单页覆盖 / 列数清识别 -----------------------------

    [Fact]
    public void SetFillInRegion_Changed_ClearsOnlyNonOverriddenPages()
    {
        var (batch, _, _, _) = BatchWithTwoStudents();
        var plainPage = Add(batch, NewSource());
        var overriddenPage = Add(batch, NewSource());
        var initialBatchRegion = new NormalizedRect(0.1d, 0.1d, 0.4d, 0.2d);
        var overrideRegion = new NormalizedRect(0.2d, 0.2d, 0.5d, 0.2d);
        batch.SetFillInRegion(initialBatchRegion);
        batch.SetPageFillInRegionOverride(overriddenPage.Id, overrideRegion);

        var r1 = Recognition("001");
        var r2 = Recognition("002");
        batch.SetRecognition(plainPage.Id, r1);
        batch.SetRecognition(overriddenPage.Id, r2);

        batch.SetFillInRegion(new NormalizedRect(0.15d, 0.1d, 0.4d, 0.2d));

        Assert.Null(plainPage.Recognition);
        Assert.Equal(r2, overriddenPage.Recognition);
    }

    [Fact]
    public void SetFillInRegion_SameValue_KeepsRecognition()
    {
        var (batch, _, _, _) = BatchWithTwoStudents();
        var page = Add(batch, NewSource());
        var region = new NormalizedRect(0.1d, 0.1d, 0.4d, 0.2d);
        batch.SetFillInRegion(region);
        var recognition = Recognition("001");
        batch.SetRecognition(page.Id, recognition);

        // 值相等的不同实例不应清空识别结果。
        batch.SetFillInRegion(new NormalizedRect(0.1d, 0.1d, 0.4d, 0.2d));

        Assert.Equal(recognition, page.Recognition);
    }

    [Fact]
    public void SetPageFillInRegionOverride_Changed_ClearsOnlyThatPage()
    {
        var (batch, _, _, _) = BatchWithTwoStudents();
        var p1 = Add(batch, NewSource());
        var p2 = Add(batch, NewSource());
        var r1 = Recognition("001");
        var r2 = Recognition("002");
        batch.SetRecognition(p1.Id, r1);
        batch.SetRecognition(p2.Id, r2);

        var overrideRect = new NormalizedRect(0.2d, 0.3d, 0.4d, 0.25d);
        var changed = batch.SetPageFillInRegionOverride(p1.Id, overrideRect);

        Assert.True(changed);
        Assert.Equal(overrideRect, p1.FillInRegionOverride);
        Assert.Null(p1.Recognition);
        Assert.Equal(r2, p2.Recognition);

        // 再写回同样的值：无变化，返回 false 且保留识别。
        var newR1 = Recognition("001");
        batch.SetRecognition(p1.Id, newR1);
        var changedAgain = batch.SetPageFillInRegionOverride(p1.Id, new NormalizedRect(0.2d, 0.3d, 0.4d, 0.25d));
        Assert.False(changedAgain);
        Assert.Equal(newR1, p1.Recognition);

        // 未知页与非编辑态拒绝。
        var missingEx = Assert.Throws<HomeworkException>(
            () => batch.SetPageFillInRegionOverride(Guid.NewGuid(), overrideRect));
        Assert.Equal("找不到这一页，无法设置单页识别区域。", missingEx.Message);

        batch.Abandon();
        Assert.Throws<HomeworkException>(() => batch.SetPageFillInRegionOverride(p1.Id, null));
    }

    [Fact]
    public void ClearAllFillInRegions_WithOnlyPageOverride_ClearsRecognition()
    {
        var (batch, _, _, _) = BatchWithTwoStudents();
        var p1 = Add(batch, NewSource());
        var p2 = Add(batch, NewSource());
        Assert.Null(batch.FillInRegion);
        Assert.True(batch.SetPageFillInRegionOverride(p1.Id, new NormalizedRect(0.2d, 0.2d, 0.3d, 0.3d)));
        var r1 = Recognition("001");
        var r2 = Recognition("002");
        batch.SetRecognition(p1.Id, r1);
        batch.SetRecognition(p2.Id, r2);

        var cleared = batch.ClearAllFillInRegions();

        Assert.True(cleared);
        Assert.Null(batch.FillInRegion);
        Assert.Null(p1.FillInRegionOverride);
        Assert.Null(p1.Recognition);
        // p2 既无覆盖、批次原本也无区域，不受影响。
        Assert.Equal(r2, p2.Recognition);

        // 全为空时再清除返回 false 且不误清识别。
        Assert.False(batch.ClearAllFillInRegions());
        Assert.Equal(r2, p2.Recognition);
    }

    [Fact]
    public void ClearAllFillInRegions_WithBatchRegion_ClearsAllAffectedPages()
    {
        var (batch, _, _, _) = BatchWithTwoStudents();
        var p1 = Add(batch, NewSource());
        var p2 = Add(batch, NewSource());
        batch.SetFillInRegion(new NormalizedRect(0.1d, 0.1d, 0.5d, 0.2d));
        batch.SetPageFillInRegionOverride(p1.Id, new NormalizedRect(0.2d, 0.2d, 0.3d, 0.3d));
        batch.SetRecognition(p1.Id, Recognition("001"));
        batch.SetRecognition(p2.Id, Recognition("002"));

        var cleared = batch.ClearAllFillInRegions();

        Assert.True(cleared);
        Assert.Null(batch.FillInRegion);
        Assert.Null(p1.FillInRegionOverride);
        Assert.Null(p1.Recognition);
        Assert.Null(p2.Recognition);

        batch.Abandon();
        Assert.Throws<HomeworkException>(() => batch.ClearAllFillInRegions());
    }

    [Fact]
    public void SetFillInColumns_Changed_ClearsRecognition()
    {
        var (batch, _, _, _) = BatchWithTwoStudents();
        var p1 = Add(batch, NewSource());
        var p2 = Add(batch, NewSource());
        batch.SetPageFillInRegionOverride(p2.Id, new NormalizedRect(0.2d, 0.2d, 0.3d, 0.3d));
        var r1 = Recognition("001");
        var r2 = Recognition("002");
        batch.SetRecognition(p1.Id, r1);
        batch.SetRecognition(p2.Id, r2);

        // 设为相同值（当前为 null）不清空识别。
        batch.SetFillInColumns(null);
        Assert.Equal(r1, p1.Recognition);
        Assert.Equal(r2, p2.Recognition);

        // 改为 4 列：清空全部页（含单页覆盖页）的识别。
        batch.SetFillInColumns(4);
        Assert.Equal(4, batch.FillInColumns);
        Assert.Null(p1.Recognition);
        Assert.Null(p2.Recognition);

        // 再设为相同的 4 列：保留识别。
        var r3 = Recognition("0001");
        batch.SetRecognition(p1.Id, r3);
        batch.SetFillInColumns(4);
        Assert.Equal(r3, p1.Recognition);
    }

    // ----------------------------- BatchEditSnapshot 应交页数 -----------------------------

    [Fact]
    public void BatchEditSnapshot_CaptureAndRestore_RoundTripsExpectedPagesPerStudent()
    {
        var (batch, _, _, _) = BatchWithTwoStudents();
        var page = Add(batch, NewSource());
        Assert.Equal(1, batch.ExpectedPagesPerStudent);

        var before = batch.Capture();
        Assert.Equal(1, before.ExpectedPagesPerStudent);

        batch.SetExpectedPages(3);
        var after = batch.Capture();
        Assert.Equal(3, after.ExpectedPagesPerStudent);
        Assert.NotEqual(before, after);

        batch.Restore(before);
        Assert.Equal(1, batch.ExpectedPagesPerStudent);

        batch.Restore(after);
        Assert.Equal(3, batch.ExpectedPagesPerStudent);

        // 旧 2/3/4/5 参快照默认 ExpectedPagesPerStudent == null，恢复时不覆盖当前应交页数。
        var matches = new Dictionary<Guid, Guid?> { [page.Id] = null };
        var legacyTwoArg = new BatchEditSnapshot([page.Id], matches);
        Assert.Null(legacyTwoArg.ExpectedPagesPerStudent);
        batch.Restore(legacyTwoArg);
        Assert.Equal(3, batch.ExpectedPagesPerStudent);

        var legacyFiveArg = new BatchEditSnapshot(
            [page.Id],
            matches,
            new Dictionary<Guid, PageRecognition?>(),
            new Dictionary<Guid, IReadOnlyDictionary<string, GradingResult>?>(),
            new Dictionary<Guid, PageMatchSuggestion?>());
        Assert.Null(legacyFiveArg.ExpectedPagesPerStudent);
        batch.Restore(legacyFiveArg);
        Assert.Equal(3, batch.ExpectedPagesPerStudent);

        // 非法范围值也不覆盖。
        var outOfRange = new BatchEditSnapshot(
            [page.Id],
            matches,
            new Dictionary<Guid, PageRecognition?>(),
            new Dictionary<Guid, IReadOnlyDictionary<string, GradingResult>?>(),
            new Dictionary<Guid, PageMatchSuggestion?>(),
            ExpectedPagesPerStudent: 0);
        batch.Restore(outOfRange);
        Assert.Equal(3, batch.ExpectedPagesPerStudent);
    }

    [Fact]
    public void BatchEditSnapshot_EqualityAndHashCode_IncludesExpectedPagesPerStudent()
    {
        var page = Guid.NewGuid();
        var matches = new Dictionary<Guid, Guid?> { [page] = null };
        var recognitions = new Dictionary<Guid, PageRecognition?>();
        var gradings = new Dictionary<Guid, IReadOnlyDictionary<string, GradingResult>?>();
        var suggestions = new Dictionary<Guid, PageMatchSuggestion?>();

        var exp1 = new BatchEditSnapshot([page], matches, recognitions, gradings, suggestions, 1);
        var exp1Again = new BatchEditSnapshot([page], matches, recognitions, gradings, suggestions, 1);
        var exp2 = new BatchEditSnapshot([page], matches, recognitions, gradings, suggestions, 2);
        var expNull = new BatchEditSnapshot([page], matches, recognitions, gradings, suggestions);

        Assert.Equal(exp1, exp1Again);
        Assert.Equal(exp1.GetHashCode(), exp1Again.GetHashCode());
        Assert.NotEqual(exp1, exp2);
        Assert.NotEqual(exp1, expNull);
    }
}
