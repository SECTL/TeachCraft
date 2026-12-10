using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using Homework.Core.Roster;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 名单重导后的状态提示。全部使用合成姓名（苏晚晴 / 陈屿 / 许砚），
/// 页来源用临时文件，测试结束即删除。清空 Recognition 已由 HomeworkRecognitionTests 覆盖。
/// </summary>
public sealed class HomeworkRosterReloadTests : IDisposable
{
    private readonly string _root;

    public HomeworkRosterReloadTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hw-reload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string NewSource(string name)
    {
        var path = Path.Combine(_root, name + ".png");
        File.WriteAllText(path, "x");
        return path;
    }

    private static (HomeworkBatch Batch, HomeworkClass Cls) NewBatchWithPage(string sourcePath)
    {
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
        batch.LoadRoster([cls], [a]);
        Assert.True(batch.TryAddPage(sourcePath, HomeworkPageKind.Image, 1, "h" + Guid.NewGuid().ToString("N"),
            100, 200, out _, out var error), error);
        return (batch, cls);
    }

    private static RosterImportResult ImportResult(HomeworkClass cls, params HomeworkStudent[] students) =>
        new([cls], students, [], 0);

    private static RosterPasteResult PasteResult(HomeworkClass cls, params HomeworkStudent[] students) =>
        new([cls], students, []);

    [Fact]
    public void ApplyRoster_SetsReRecognitionStatus()
    {
        var (batch, cls) = NewBatchWithPage(NewSource("a"));
        var vm = new BatchWorkspaceViewModel(batch);
        var next = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");

        vm.ApplyRoster(ImportResult(cls, next));

        Assert.Contains("名单已更换，请重新识别", vm.StatusText);
    }

    [Fact]
    public void ApplyPaste_SetsReRecognitionStatus()
    {
        var (batch, cls) = NewBatchWithPage(NewSource("a"));
        var vm = new BatchWorkspaceViewModel(batch);
        var next = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");

        vm.ApplyPaste(PasteResult(cls, next));

        Assert.Contains("名单已更换，请重新识别", vm.StatusText);
    }

    [Fact]
    public void ApplyRoster_ExplicitColumnsDifferFromAuto_AppendsWarning()
    {
        var (batch, cls) = NewBatchWithPage(NewSource("a"));
        batch.SetFillInColumns(4); // 显式 4 列
        var vm = new BatchWorkspaceViewModel(batch);
        // 新名单最长学号 3 位（"003"），AutoColumns()==3，与显式 4 不同
        var next = new HomeworkStudent(Guid.NewGuid(), cls.Id, "003", "许砚");

        vm.ApplyRoster(ImportResult(cls, next));

        Assert.Contains("名单已更换，请重新识别", vm.StatusText);
        Assert.Contains("当前列数 4 与名单最长学号 3 位不同，请确认模板列数。", vm.StatusText);
    }

    private sealed class ConstantGradingEngine : IGradingEngine
    {
        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token) =>
            Task.FromResult(new GradingResult(
                GradingVerdict.Correct, "答", question.Answer, null, 0.95d, null, "fake",
                DateTimeOffset.UtcNow, question.Rect, question.Score));
    }

    private string NewRealPng(string name)
    {
        var path = Path.Combine(_root, name + ".png");
        using var bitmap = new SKBitmap(120, 160);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.White);
        using var stream = File.Create(path);
        Assert.True(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private static GradingTemplate SingleQuestionTemplate() =>
        new(Guid.NewGuid(), "单题模板", 120, 160,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness,
            [new GradingQuestion("1", "第 1 题", new NormalizedRect(0.1d, 0.1d, 0.4d, 0.3d), "A", 5d)]);

    private static GradingResult SampleGrading(bool isManual = false) =>
        new(GradingVerdict.Correct, "A", "A", null, 0.95d, null, "fake",
            DateTimeOffset.UtcNow, new NormalizedRect(0.1d, 0.1d, 0.4d, 0.3d), 5d, IsManual: isManual);

    [Fact]
    public async Task ApplyRoster_WithGrading_NoticeMentionsGradingCleared()
    {
        var batch = HomeworkBatch.Create("重导批改提示");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");
        batch.LoadRoster([cls], [s1, s2]);

        Assert.True(batch.TryAddPage(NewRealPng("p1"), HomeworkPageKind.Image, 1, "h1", 120, 160, out var p1, out _));
        Assert.True(batch.TryAddPage(NewRealPng("p2"), HomeworkPageKind.Image, 1, "h2", 120, 160, out var p2, out _));
        Assert.True(batch.TryAddPage(NewRealPng("p3"), HomeworkPageKind.Image, 1, "h3", 120, 160, out var p3, out _));
        batch.Match(p1!.Id, s1.Id);
        batch.Match(p2!.Id, s2.Id);

        var template = SingleQuestionTemplate();
        var settings = HomeworkGradingSettings.Default with { Enabled = true, MaxParallelism = 1 };
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ConfigureGrading(settings, [template]);
        await vm.RunGradingAsync(template, new ConstantGradingEngine(), settings, null, CancellationToken.None);

        // 模拟「清除本页批改」留下的空字典，不能被误计入已清空批改页数。
        batch.SetGrading(p3!.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal));

        Assert.NotNull(vm.LastGradingSummary);
        Assert.True(vm.HasGradingCompletionSummary);

        var next = new HomeworkStudent(Guid.NewGuid(), cls.Id, "003", "许砚");
        vm.ApplyRoster(ImportResult(cls, next));

        Assert.Contains("名单已更换，请重新识别", vm.StatusText);
        Assert.Contains("已一并清空 2 页批改结果，请重新批改。", vm.StatusText);
        Assert.Null(vm.LastGradingSummary);
        Assert.False(vm.HasGradingCompletionSummary);
        Assert.All(batch.Pages, p => Assert.Null(p.Grading));
    }

    [Fact]
    public async Task ApplyPaste_WithGrading_NoticeMentionsGradingCleared_AndClearsSummary()
    {
        var batch = HomeworkBatch.Create("粘贴重导批改提示");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
        batch.LoadRoster([cls], [s1]);
        batch.SetFillInColumns(4);

        Assert.True(batch.TryAddPage(NewRealPng("p1"), HomeworkPageKind.Image, 1, "h1", 120, 160, out var p1, out _));
        batch.Match(p1!.Id, s1.Id);

        var template = SingleQuestionTemplate();
        var settings = HomeworkGradingSettings.Default with { Enabled = true, MaxParallelism = 1 };
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ConfigureGrading(settings, [template]);
        await vm.RunGradingAsync(template, new ConstantGradingEngine(), settings, null, CancellationToken.None);

        Assert.NotNull(vm.LastGradingSummary);

        var next = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");
        vm.ApplyPaste(PasteResult(cls, next));

        Assert.Contains("名单已更换，请重新识别", vm.StatusText);
        Assert.Contains("当前列数 4 与名单最长学号 3 位不同，请确认模板列数。", vm.StatusText);
        Assert.Contains("已一并清空 1 页批改结果，请重新批改。", vm.StatusText);
        Assert.Null(vm.LastGradingSummary);
        Assert.False(vm.HasGradingCompletionSummary);
    }

    [Fact]
    public void ApplyRoster_WithoutEffectiveGrading_DoesNotMentionGradingCleared()
    {
        var (batch, cls) = NewBatchWithPage(NewSource("a"));
        Assert.True(batch.TryAddPage(NewSource("b"), HomeworkPageKind.Image, 1, "hb", 100, 200, out var p2, out _));
        // 空字典不视为有效批改结果。
        batch.SetGrading(p2!.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal));

        var vm = new BatchWorkspaceViewModel(batch);
        var next = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");

        vm.ApplyRoster(ImportResult(cls, next));

        Assert.Contains("名单已更换，请重新识别", vm.StatusText);
        Assert.DoesNotContain("批改结果", vm.StatusText);
    }

    [Fact]
    public void InspectRosterReplaceImpact_CountsMatchedGradedAndManualOverrides()
    {
        var batch = HomeworkBatch.Create("影响统计");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");
        batch.LoadRoster([cls], [s1, s2]);

        Assert.True(batch.TryAddPage(NewSource("p1"), HomeworkPageKind.Image, 1, "h1", 100, 100, out var p1, out _));
        Assert.True(batch.TryAddPage(NewSource("p2"), HomeworkPageKind.Image, 1, "h2", 100, 100, out var p2, out _));
        Assert.True(batch.TryAddPage(NewSource("p3"), HomeworkPageKind.Image, 1, "h3", 100, 100, out var p3, out _));
        Assert.True(batch.TryAddPage(NewSource("p4"), HomeworkPageKind.Image, 1, "h4", 100, 100, out _, out _));

        // p1: 已匹配 + 2 题批改（1 题 AI + 1 题人工改判）
        batch.Match(p1!.Id, s1.Id);
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(isManual: false),
            ["2"] = SampleGrading(isManual: true),
        });

        // p2: 已匹配 + 空批改字典（模拟清除本页批改），不得误计入 GradedPages
        batch.Match(p2!.Id, s2.Id);
        batch.SetGrading(p2.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal));

        // p3: 未匹配 + 2 题人工改判
        batch.SetGrading(p3!.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(isManual: true),
            ["2"] = SampleGrading(isManual: true),
        });

        var vm = new BatchWorkspaceViewModel(batch);
        var impact = vm.InspectRosterReplaceImpact();

        Assert.Equal(2, impact.MatchedPages);
        Assert.Equal(2, impact.GradedPages);
        Assert.Equal(3, impact.ManualOverrides);
    }

    [Fact]
    public void BuildRosterReplaceConfirmMessage_FormatsImpactAndSkipsEmptyBatch()
    {
        Assert.Null(HomeworkWindow.BuildRosterReplaceConfirmMessage(0, 0, 0, 0));

        var rosterOnly = HomeworkWindow.BuildRosterReplaceConfirmMessage(3, 0, 0, 0);
        Assert.NotNull(rosterOnly);
        Assert.Contains("3 名学生", rosterOnly);
        Assert.Contains("此操作不可撤销", rosterOnly);
        Assert.DoesNotContain("已匹配", rosterOnly);
        Assert.DoesNotContain("已有批改结果", rosterOnly);

        var matchedOnly = HomeworkWindow.BuildRosterReplaceConfirmMessage(3, 2, 0, 0);
        Assert.NotNull(matchedOnly);
        Assert.Contains("已匹配 2 页", matchedOnly);
        Assert.Contains("此操作不可撤销", matchedOnly);
        Assert.DoesNotContain("已有批改结果", matchedOnly);

        var gradedNoManual = HomeworkWindow.BuildRosterReplaceConfirmMessage(3, 2, 1, 0);
        Assert.NotNull(gradedNoManual);
        Assert.Contains("已匹配 2 页", gradedNoManual);
        Assert.Contains("已有批改结果 1 页", gradedNoManual);
        Assert.DoesNotContain("人工改判", gradedNoManual);
        Assert.Contains("此操作不可撤销", gradedNoManual);

        var full = HomeworkWindow.BuildRosterReplaceConfirmMessage(3, 2, 2, 4);
        Assert.NotNull(full);
        Assert.Contains("已匹配 2 页", full);
        Assert.Contains("已有批改结果 2 页", full);
        Assert.Contains("人工改判 4 处", full);
        Assert.Contains("此操作不可撤销", full);
    }
}
