using System.Text.Json.Nodes;
using Homework.App.Grading;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using SkiaSharp;
using TeachCraft.Core.Integrations;
using TeachCraft.Mcp;

namespace TeachCraft.Tests;

public sealed class HomeworkAnnotationAndPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "hw-annotation-" + Guid.NewGuid().ToString("N"));

    public HomeworkAnnotationAndPolicyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void TemplateAndSettings_RoundTripPolicyAndMarkStyle_AndLoadLegacyJson()
    {
        var policy = new GradingPolicy(
            GradingSubjectiveStrategy.ByAnswer,
            GradingObjectiveWrongMark.ShowCorrectAnswer,
            GradingSubjectiveWrongMark.ShowStepScoreBreakdown,
            GradingScoreCalloutMode.DeductedPoints);
        var style = new GradingMarkStyle(
            SummaryDisplayMode: GradingSummaryDisplayMode.Grade,
            CorrectStroke: CorrectMarkStroke.SoftCheck,
            CorrectColor: GradingMarkColor.Red,
            PartialStroke: PartialMarkStroke.HalfCheck,
            PartialColor: GradingMarkColor.Blue,
            IncorrectStroke: IncorrectMarkStroke.Circle,
            IncorrectColor: GradingMarkColor.Red,
            ShowObjectiveCorrectAnswer: true,
            ShowSubjectiveErrorReason: false,
            ShowStepScores: true,
            ShowSubjectiveCorrectAnswer: false,
            ScoreCalloutMode: GradingScoreCalloutMode.DeductedPoints,
            ShowGradedDate: true);

        var settingsStore = new FileHomeworkGradingSettingsStore(_root);
        var settings = HomeworkGradingSettings.Default with { DefaultPolicy = policy, DefaultMarkStyle = style };
        Assert.True(settingsStore.TrySave(settings));
        var loadedSettings = settingsStore.Load();
        Assert.Equal(policy, loadedSettings.DefaultPolicy);
        Assert.Equal(style, loadedSettings.DefaultMarkStyle);

        var template = GradingTemplate.CreateDefault(
            Guid.NewGuid(),
            "物理测验",
            1000,
            1400,
            [new GradingQuestion("1", "题1", new NormalizedRect(0.1, 0.1, 0.3, 0.1), "B", 5)])
            with { Policy = policy, MarkStyle = style };
        var templateJson = GradingTemplate.ToJson(template);
        var loadedTemplate = GradingTemplate.FromJson(templateJson);
        Assert.Equal(policy, loadedTemplate.Policy);
        Assert.Equal(style, loadedTemplate.MarkStyle);

        Assert.Equal("优秀", GradingMarkStyle.GradeLabel(0.95));
        Assert.Equal("良好", GradingMarkStyle.GradeLabel(0.85));
        Assert.Equal("85%", (style with { SummaryDisplayMode = GradingSummaryDisplayMode.Rate }).FormatSummaryText(85, 100));
        Assert.Equal(string.Empty, (style with { SummaryDisplayMode = GradingSummaryDisplayMode.None }).FormatSummaryText(85, 100));
    }

    [Fact]
    public void Prompts_IncludeGradingPolicyInstructionsOnlyWhenProvided()
    {
        var q = new GradingQuestion("7", "化简求值", new NormalizedRect(0.1, 0.1, 0.5, 0.2), "x+4y", 10);
        var policy = new GradingPolicy(
            GradingSubjectiveStrategy.ByStep,
            GradingObjectiveWrongMark.ShowCorrectAnswer,
            GradingSubjectiveWrongMark.ShowStepScoreBreakdown,
            GradingScoreCalloutMode.DeductedPoints);

        var withoutPolicy = GradingPrompt.BuildUser(q, GradingAnswerSource.TeacherAnswerSheet, new GradingRunContext());
        Assert.DoesNotContain("批改策略要求", withoutPolicy);

        var withPolicy = GradingPrompt.BuildUser(q, GradingAnswerSource.TeacherAnswerSheet, new GradingRunContext(Policy: policy));
        Assert.Contains("按步骤批", withPolicy);
        Assert.Contains("step_breakdown", withPolicy);
        Assert.Contains("强调扣分", withPolicy);
        Assert.Contains("客观题做错时", withPolicy);

        var batchText = GradingBatchPrompt.BuildUser(
            [new GradingBatchItem(Guid.NewGuid(), 1, q, new SKBitmap(10, 10))],
            GradingAnswerSource.TeacherAnswerSheet,
            new GradingRunContext(Policy: policy));
        Assert.Contains("按步骤批", batchText);
    }

    [Fact]
    public void MarkRenderer_DrawsCustomStylesAndDemoSheet()
    {
        var style = GradingMarkStyle.ClassicRed with
        {
            SummaryDisplayMode = GradingSummaryDisplayMode.Rate,
            IncorrectStroke = IncorrectMarkStroke.Circle,
            CorrectStroke = CorrectMarkStroke.CrispCheck,
            ShowStepScores = true,
            ShowGradedDate = true,
        };

        using var demo = GradingMarkDemoRenderer.RenderDemoSheet(style, new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero), 760, 980);
        Assert.Equal(760, demo.Width);
        Assert.Equal(980, demo.Height);

        // 右上角汇总徽章（得分率 + 日期）区域应包含红色笔迹像素
        var red = GradingMarkStyle.ResolveColor(GradingMarkColor.Red);
        var hasRedHeader = false;
        for (var y = 30; y < 180 && !hasRedHeader; y++)
        for (var x = demo.Width - 220; x < demo.Width - 10; x++)
        {
            var px = demo.GetPixel(x, y);
            if (px.Red > 160 && px.Green < 110 && px.Blue < 110)
            {
                hasRedHeader = true;
                break;
            }
        }
        Assert.True(hasRedHeader, "演示卷右上角应绘制红色汇总徽章与批改日期");
        Assert.True(red.Red > 180);
    }

    [Fact]
    public void MarkSettingsViewModel_SyncsPolicyAndMarkStyleBidirectionally()
    {
        using var vm = new GradingMarkSettingsViewModel(renderPreviewBitmap: false);

        vm.SetObjectiveWrongMark(GradingObjectiveWrongMark.ShowCorrectAnswer);
        Assert.True(vm.ShowObjectiveCorrectAnswer);

        vm.ShowObjectiveCorrectAnswer = false;
        Assert.Equal(GradingObjectiveWrongMark.VerdictOnly, vm.Policy.ObjectiveWrongMark);

        vm.SetSubjectiveWrongMark(GradingSubjectiveWrongMark.ShowStepScoreBreakdown);
        Assert.True(vm.ShowStepScores);
        Assert.False(vm.ShowSubjectiveErrorReason);

        vm.SetScoreCalloutMode(GradingScoreCalloutMode.EarnedPoints);
        Assert.Equal(GradingScoreCalloutMode.EarnedPoints, vm.MarkStyle.ScoreCalloutMode);
        Assert.Equal(GradingScoreCalloutMode.EarnedPoints, vm.Policy.ScoreCalloutMode);

        vm.SetSummaryDisplayMode(GradingSummaryDisplayMode.Grade);
        Assert.True(vm.IsSummaryGrade);

        vm.ApplyClassicRedPreset();
        Assert.Equal(GradingMarkColor.Red, vm.CorrectColor);
        Assert.True(vm.ShowGradedDate);
        Assert.Equal(GradingScoreCalloutMode.DeductedPoints, vm.Policy.ScoreCalloutMode);
    }

    [Fact]
    public async Task WorkBuddyMcpAndSkill_IncludeAnnotationQuestionsAndPersistOverrides()
    {
        // 验证 SKILL.md 提醒询问全部核心设置
        var skill = WorkBuddyIntegrator.ReadEmbeddedSkillMarkdown();
        Assert.Contains("批改前先询问用户的留痕与批改设置", skill);
        Assert.Contains("按步骤批", skill);
        Assert.Contains("按答案批", skill);
        Assert.Contains("标步骤得分明细", skill);
        Assert.Contains("强调得分", skill);
        Assert.Contains("强调扣分", skill);
        Assert.Contains("得分率", skill);
        Assert.Contains("等级制", skill);
        Assert.Contains("showGradedDate", skill);

        // 验证 MCP homework_visual_ai_grade 返回 askUserBeforeGrading 并可持久化覆盖设置
        var batchesDir = Path.Combine(_root, "batches");
        var templatesDir = Path.Combine(_root, "grading");
        Directory.CreateDirectory(batchesDir);
        Directory.CreateDirectory(templatesDir);

        var dummyPage = Path.Combine(_root, "p1.png");
        using (var bmp = new SKBitmap(800, 1000))
        using (var data = SKImage.FromBitmap(bmp).Encode(SKEncodedImageFormat.Png, 80))
            File.WriteAllBytes(dummyPage, data.ToArray());

        var batch = HomeworkBatch.Create("测试批次");
        Assert.True(batch.TryAddPage(dummyPage, HomeworkPageKind.Image, 1, "h1", 800, 1000, out _, out _));
        new FileHomeworkBatchStore(batchesDir).Save(batch.Snapshot(DateTimeOffset.Now));

        var env = new TeachCraftMcpEnvironment(
            BatchesDirectory: batchesDir,
            TemplatesDirectory: templatesDir,
            LiveClient: new NullLiveClient());

        var result = await TeachCraftMcpHomeworkSync.RunVisualAiGradeAsync(
            env,
            new JsonObject
            {
                ["batchId"] = batch.Id.ToString(),
                ["subjectiveStrategy"] = "ByAnswer",
                ["objectiveWrongMark"] = "ShowCorrectAnswer",
                ["subjectiveWrongMark"] = "ShowStepScoreBreakdown",
                ["scoreCalloutMode"] = "DeductedPoints",
                ["summaryDisplayMode"] = "Rate",
                ["markPalette"] = "ClassicRed",
                ["showGradedDate"] = true,
                ["savePreferencesAsDefault"] = true,
            },
            CancellationToken.None);

        Assert.False(result.IsError);
        var payload = JsonNode.Parse(result.Text)!.AsObject();
        Assert.NotNull(payload["askUserBeforeGrading"]);
        var questions = payload["askUserBeforeGrading"]!["questions"]!.AsArray()
            .Select(n => n!.GetValue<string>())
            .ToList();
        Assert.Contains(questions, q => q.Contains("按步骤批", StringComparison.Ordinal));
        Assert.Contains(questions, q => q.Contains("得分率", StringComparison.Ordinal));
        Assert.Contains(questions, q => q.Contains("强调扣分", StringComparison.Ordinal));

        var saved = new FileHomeworkGradingSettingsStore(_root).Load();
        Assert.Equal(GradingSubjectiveStrategy.ByAnswer, saved.DefaultPolicy?.SubjectiveStrategy);
        Assert.Equal(GradingSubjectiveWrongMark.ShowStepScoreBreakdown, saved.DefaultPolicy?.SubjectiveWrongMark);
        Assert.Equal(GradingSummaryDisplayMode.Rate, saved.DefaultMarkStyle?.SummaryDisplayMode);
        Assert.Equal(GradingMarkColor.Red, saved.DefaultMarkStyle?.CorrectColor);
        Assert.True(saved.DefaultMarkStyle?.ShowGradedDate);
    }

    private sealed class NullLiveClient : IHomeworkLiveClient
    {
        public Task<HomeworkLiveResponse?> TrySendAsync(HomeworkLiveRequest request, CancellationToken token) =>
            Task.FromResult<HomeworkLiveResponse?>(null);
    }
}
