using System.Text.Json.Nodes;
using Homework.App;
using Homework.App.Grading;
using Homework.Core.Export;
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

    [Theory]
    [InlineData(GradingSummaryDisplayMode.Score)]
    [InlineData(GradingSummaryDisplayMode.Rate)]
    [InlineData(GradingSummaryDisplayMode.Grade)]
    public void SummaryBadge_UsesUnifiedAnchorAcrossModes_AndIsHiddenOnBackPage(GradingSummaryDisplayMode mode)
    {
        var style = GradingMarkStyle.Default with
        {
            SummaryDisplayMode = mode,
            ShowGradedDate = true,
        };
        var positioned = style.WithSummaryAnchor(0.22d, 0.14d);
        Assert.True(positioned.HasCustomSummaryAnchor);
        Assert.Equal(0.22d, positioned.SummaryAnchorX!.Value, 4);
        Assert.Equal(0.14d, positioned.SummaryAnchorY!.Value, 4);

        // 钳制越界坐标并拒绝 NaN/Infinity
        var clamped = style.WithSummaryAnchor(-0.5d, 1.8d);
        Assert.Equal(0d, clamped.SummaryAnchorX!.Value, 4);
        Assert.Equal(1d, clamped.SummaryAnchorY!.Value, 4);
        var cleared = positioned.WithSummaryAnchor(double.NaN, 0.5d);
        Assert.False(cleared.HasCustomSummaryAnchor);

        var sampleDate = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var marks = new Dictionary<string, GradingResult>
        {
            // 题目放在下半部，避免与左上角移动后的汇总角标像素重叠
            ["1"] = new(GradingVerdict.Correct, "A", "A", "A", 0.98, null, "demo", sampleDate,
                new(0.20, 0.65, 0.40, 0.15), Score: 75, ShowScore: false, MaxScore: 100),
        };

        var layout = GradingMarkRenderer.MeasurePageSummaryBadge(marks.Values, 900, 1200, positioned, sampleDate);
        Assert.NotNull(layout);
        var centerX = layout!.Value.Bounds.MidX / 900f;
        var centerY = layout.Value.Bounds.MidY / 1200f;
        Assert.InRange(centerX, 0.15f, 0.30f);
        Assert.InRange(centerY, 0.08f, 0.22f);

        // 正面（showSummaryBadge: true）应在目标位置画出红色汇总像素
        using var frontBmp = GradingMarkPreviewRenderer.Render(900, 1200, marks.Values.ToList(), positioned, sampleDate, showSummaryBadge: true);
        Assert.True(CountRedPixelsInRect(frontBmp, layout.Value.Bounds) > 20, $"正面应在拖动位置画出 {mode} 角标");

        // 背面（showSummaryBadge: false）必须完全不画汇总角标（也不画日期）
        using var backBmp = GradingMarkPreviewRenderer.Render(900, 1200, marks.Values.ToList(), positioned, sampleDate, showSummaryBadge: false);
        Assert.Equal(0, CountRedPixelsInRect(backBmp, layout.Value.Bounds));
    }

    [Fact]
    public void SummaryAnchor_RoundTrips_PreservesAcrossPreset_AndExporterHidesBackPageSummary()
    {
        var positioned = GradingMarkStyle.Default with
        {
            SummaryDisplayMode = GradingSummaryDisplayMode.Rate,
            ShowGradedDate = true,
            SummaryAnchorX = 0.25,
            SummaryAnchorY = 0.16,
        };

        // 序列化往返
        var settingsStore = new FileHomeworkGradingSettingsStore(_root);
        Assert.True(settingsStore.TrySave(HomeworkGradingSettings.Default with { DefaultMarkStyle = positioned }));
        var loaded = settingsStore.Load();
        Assert.Equal(0.25, loaded.DefaultMarkStyle?.SummaryAnchorX);
        Assert.Equal(0.16, loaded.DefaultMarkStyle?.SummaryAnchorY);

        // 留痕设置 VM：切换传统红笔预设保留位置，恢复默认复位到右上角
        using var vm = new GradingMarkSettingsViewModel(initialStyle: positioned, renderPreviewBitmap: false);
        vm.ApplyClassicRedPreset();
        Assert.Equal(0.25, vm.MarkStyle.SummaryAnchorX);
        Assert.Equal(0.16, vm.MarkStyle.SummaryAnchorY);
        vm.ResetToDefault();
        Assert.False(vm.MarkStyle.HasCustomSummaryAnchor);

        // 构造一名 2 页学生（正面 + 背面），验证工作区预览开关与导出层一致
        var page1Path = Path.Combine(_root, "front.png");
        var page2Path = Path.Combine(_root, "back.png");
        foreach (var path in new[] { page1Path, page2Path })
        {
            using var white = new SKBitmap(800, 1000);
            using (var c = new SKCanvas(white)) c.Clear(SKColors.White);
            using var data = SKImage.FromBitmap(white).Encode(SKEncodedImageFormat.Png, 80);
            File.WriteAllBytes(path, data.ToArray());
        }

        var batch = HomeworkBatch.Create("正反面测试");
        var cls = new HomeworkClass(Guid.NewGuid(), "九年级1班");
        var stu = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "林一");
        batch.LoadRoster([cls], [stu]);
        batch.SetExpectedPages(2);
        Assert.True(batch.TryAddPage(page1Path, HomeworkPageKind.Image, 1, "h1", 800, 1000, out var front, out _));
        Assert.True(batch.TryAddPage(page2Path, HomeworkPageKind.Image, 1, "h2", 800, 1000, out var back, out _));
        batch.Match(front!.Id, stu.Id);
        batch.Match(back!.Id, stu.Id);

        var date = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var qBottom = new NormalizedRect(0.20, 0.70, 0.40, 0.12);
        batch.SetGrading(front.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = new(GradingVerdict.Correct, "A", "A", "A", 0.99, null, "demo", date, qBottom, Score: 80, MaxScore: 100),
        });
        batch.SetGrading(back.Id, new Dictionary<string, GradingResult>
        {
            ["2"] = new(GradingVerdict.Correct, "B", "B", "B", 0.99, null, "demo", date, qBottom, Score: 20, MaxScore: 20),
        });

        Assert.False(GradingTemplate.IsBackSidePage(batch.Pages, front, batch.ExpectedPagesPerStudent));
        Assert.True(GradingTemplate.IsBackSidePage(batch.Pages, back, batch.ExpectedPagesPerStudent));

        // BatchWorkspaceViewModel 正面显示角标、背面隐藏，且 ConfigureGrading 会刷新已选模板样式
        var tpl = GradingTemplate.CreateDefault(
            Guid.NewGuid(), "测试模板", 800, 1000,
            [new GradingQuestion("1", "题1", qBottom, "A", 100)]) with { MarkStyle = GradingMarkStyle.Default };
        var ws = new BatchWorkspaceViewModel(batch);
        ws.ConfigureGrading(HomeworkGradingSettings.Default, [tpl]);
        ws.SelectedGradingTemplate = tpl;
        ws.SelectPage(ws.MatchedPages.Single(p => p.Id == front.Id));
        Assert.True(ws.ShowPreviewSummaryBadge);
        ws.SelectPage(ws.MatchedPages.Single(p => p.Id == back.Id));
        Assert.False(ws.ShowPreviewSummaryBadge);

        ws.ConfigureGrading(HomeworkGradingSettings.Default, [tpl with { MarkStyle = positioned }]);
        Assert.Equal(0.25, ws.EffectiveMarkStyle?.SummaryAnchorX);
        Assert.Equal(0.16, ws.EffectiveMarkStyle?.SummaryAnchorY);

        // 导出 MarksOnly：正面第 1 页在 (0.25, 0.16) 有红色得分率角标，背面第 2 页无角标
        var outDir = Path.Combine(_root, "out-marks");
        var options = new HomeworkExportOptions(outDir, HomeworkExportMode.MarksOnly, OverwriteExisting: true, MarkStyle: positioned);
        var plan = HomeworkExportPlanner.Build(batch, options, new FakeProbe());
        HomeworkExporter.Execute(batch, options, plan);

        var exported = Directory.GetFiles(outDir, "*.png", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Assert.Equal(2, exported.Count);

        var sampleBounds = GradingMarkRenderer.MeasurePageSummaryBadge(front.Grading!.Values, 800, 1000, positioned, date)!.Value.Bounds;
        using var frontExported = SKBitmap.Decode(exported[0]);
        using var backExported = SKBitmap.Decode(exported[1]);
        Assert.True(CountRedPixelsInRect(frontExported, sampleBounds) > 20, "导出正面应包含统一自定义位置的汇总角标");
        Assert.Equal(0, CountRedPixelsInRect(backExported, sampleBounds));
    }

    [Fact]
    public void StudentInfo_MultiSelectSummary_GradeThresholds_ProcessFrame_AndSubQuestionScore_WorkEndToEnd()
    {
        var thresholds = new List<GradingGradeThreshold>
        {
            new("A+", 95),
            new("A", 85),
            new("B", 70),
            new("C", 60),
            new("D", 0),
        };
        var style = GradingMarkStyle.Default with
        {
            ShowStudentName = true,
            ShowStudentNumber = true,
            ShowGradedDate = true,
            StudentInfoAnchorX = 0.24,
            StudentInfoAnchorY = 0.08,
            ShowSummaryScore = true,
            ShowSummaryGrade = true,
            ShowSummaryWrongCount = true,
            ShowSummaryAccuracyRate = true,
            ShowSummaryScoreRate = true,
            SummaryAnchorX = 0.72,
            SummaryAnchorY = 0.12,
            ShowProcessGradingFrame = true,
            ShowMainQuestionScore = true,
            ShowSubQuestionScore = true,
            GradeThresholds = thresholds,
        };

        // 1. 等级阈值映射
        Assert.Equal("A+", style.ResolveGradeLabel(0.96));
        Assert.Equal("A", style.ResolveGradeLabel(0.88));
        Assert.Equal("B", style.ResolveGradeLabel(0.75));
        Assert.Equal("D", style.ResolveGradeLabel(0.40));

        // 2. JSON 序列化往返
        var settingsStore = new FileHomeworkGradingSettingsStore(_root);
        Assert.True(settingsStore.TrySave(HomeworkGradingSettings.Default with { DefaultMarkStyle = style }));
        var reloaded = settingsStore.Load().DefaultMarkStyle!;
        Assert.True(reloaded.ShowStudentName);
        Assert.True(reloaded.ShowStudentNumber);
        Assert.True(reloaded.ShowSummaryWrongCount);
        Assert.True(reloaded.ShowSummaryAccuracyRate);
        Assert.True(reloaded.ShowProcessGradingFrame);
        Assert.True(reloaded.ShowMainQuestionScore);
        Assert.True(reloaded.ShowSubQuestionScore);
        Assert.Equal(0.24, reloaded.StudentInfoAnchorX);
        Assert.Equal(0.08, reloaded.StudentInfoAnchorY);
        Assert.Equal("A+", reloaded.EffectiveGradeThresholds[0].Label);

        // 3. 多选渲染（正面有学生基础信息与汇总框，背面二者均完全隐藏）
        var date = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var studentInfo = new GradingStudentStampInfo("林知微", "20240101");
        var marks = new List<GradingResult>
        {
            new(GradingVerdict.Correct, "A", "A", "A", 0.99, null, "demo", date,
                new(0.10, 0.45, 0.35, 0.20), Score: 10, ShowScore: true, MaxScore: 10,
                SubMarks:
                [
                    new("(1)", GradingVerdict.Correct, new(0.12, 0.50, 0.12, 0.05)),
                    new("(2)", GradingVerdict.Correct, new(0.28, 0.50, 0.12, 0.05)),
                ]),
            new(GradingVerdict.Incorrect, "B", "C", "C", 0.95, "公式误用", "demo", date,
                new(0.55, 0.45, 0.35, 0.20), Score: 0, ShowScore: true, MaxScore: 10),
        };

        var stuLayout = GradingMarkRenderer.MeasureStudentInfoBadge(studentInfo, 900, 1200, reloaded, date);
        var sumLayout = GradingMarkRenderer.MeasurePageSummaryBadge(marks, 900, 1200, reloaded, date);
        Assert.NotNull(stuLayout);
        Assert.NotNull(sumLayout);
        Assert.Contains("林知微", stuLayout!.Value.PrimaryLine);
        Assert.Contains("20240101", stuLayout.Value.PrimaryLine);
        Assert.True(sumLayout!.Value.UseChipBox);
        Assert.Contains(sumLayout.Value.DetailChips!, c => c.Contains("错误作答:1个"));
        Assert.Contains(sumLayout.Value.DetailChips!, c => c.Contains("正确率:50%"));
        Assert.Contains(sumLayout.Value.DetailChips!, c => c.Contains("得分率:50%"));

        using var front = GradingMarkPreviewRenderer.Render(900, 1200, marks, reloaded, date, showSummaryBadge: true, studentInfo: studentInfo);
        using var back = GradingMarkPreviewRenderer.Render(900, 1200, marks, reloaded, date, showSummaryBadge: false, studentInfo: studentInfo);

        Assert.True(CountRedPixelsInRect(front, sumLayout.Value.Bounds) > 20);
        Assert.Equal(0, CountRedPixelsInRect(back, sumLayout.Value.Bounds));
        Assert.Equal(0, CountNonTransparentPixelsInRect(back, stuLayout.Value.Bounds));
        Assert.True(CountNonTransparentPixelsInRect(front, stuLayout.Value.Bounds) > 20);

        // 4. VM 多选切换联动
        using var vm = new GradingMarkSettingsViewModel(initialStyle: GradingMarkStyle.Default, renderPreviewBitmap: false);
        vm.ToggleStudentName();
        vm.ToggleSummaryWrongCount();
        vm.ToggleSummaryAccuracyRate();
        vm.ToggleProcessGradingFrame();
        vm.ToggleMainQuestionScore();
        vm.ToggleSubQuestionScore();
        vm.ApplyLetterGradesPreset();
        Assert.True(vm.ShowStudentName);
        Assert.True(vm.ShowSummaryWrongCount);
        Assert.True(vm.ShowSummaryAccuracyRate);
        Assert.True(vm.ShowProcessGradingFrame);
        Assert.True(vm.ShowMainQuestionScore);
        Assert.True(vm.ShowSubQuestionScore);
        Assert.Equal("A", vm.GradeLabel0);
    }

    [Fact]
    public void PrintAuditFixes_ResolveScores_MultiPageAggregation_MergePdfMarks_AndNullStyleFallback()
    {
        var date = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

        // 1. ResolveScores：真实 AI 回填把满分写进 Score 时，错题 / 空白 / 超时必须记 0 分，半对不得记满分。
        var qCorrect = new GradingResult(GradingVerdict.Correct, "A", "A", "A", 0.99, null, "ai", date,
            new(0.1, 0.4, 0.3, 0.1), Score: 10, ShowScore: true, MaxScore: 10);
        var qWrong = new GradingResult(GradingVerdict.Incorrect, "B", "A", "A", 0.95, "概念错", "ai", date,
            new(0.5, 0.4, 0.3, 0.1), Score: 10, ShowScore: true, MaxScore: 10);
        var qBlank = new GradingResult(GradingVerdict.Blank, null, "C", "C", 0.99, null, "ai", date,
            new(0.1, 0.55, 0.3, 0.1), Score: 10, ShowScore: true, MaxScore: 10);
        var qTimeout = GradingResult.Unreadable("批改服务请求超时") with { Rect = new(0.5, 0.55, 0.3, 0.1), Score = 10, MaxScore = 10 };
        var qPartialFullScore = new GradingResult(GradingVerdict.Partial, "部分对", "标准", "标准", 0.9, "漏单位", "ai", date,
            new(0.1, 0.7, 0.3, 0.1), Score: 10, ShowScore: true, MaxScore: 10,
            SubMarks: [new("(1)", GradingVerdict.Correct), new("(2)", GradingVerdict.Incorrect)]);

        Assert.Equal((10d, 10d), GradingMarkRenderer.ResolveScores(qCorrect));
        Assert.Equal((0d, 10d), GradingMarkRenderer.ResolveScores(qWrong));
        Assert.Equal((0d, 10d), GradingMarkRenderer.ResolveScores(qBlank));
        Assert.Equal((0d, 10d), GradingMarkRenderer.ResolveScores(qTimeout));
        Assert.Equal((5d, 10d), GradingMarkRenderer.ResolveScores(qPartialFullScore));

        var sumLayout = GradingMarkRenderer.MeasurePageSummaryBadge(
            [qCorrect, qWrong, qBlank, qTimeout, qPartialFullScore], 900, 1200, GradingMarkStyle.Default, date);
        Assert.NotNull(sumLayout);
        Assert.Equal("15", sumLayout!.Value.SummaryText); // 10 + 0 + 0 + 0 + 5 = 15（绝不是 50！）

        // 2. 多页汇总：正面 40/40 + 背面 30/30 对、0/30 错 → 正面汇总显示 70（含背面），背面不画汇总角标。
        var frontPath = Path.Combine(_root, "audit-front.png");
        var backPath = Path.Combine(_root, "audit-back.png");
        foreach (var path in new[] { frontPath, backPath })
        {
            using var white = new SKBitmap(800, 1000);
            using (var c = new SKCanvas(white)) c.Clear(SKColors.White);
            using var data = SKImage.FromBitmap(white).Encode(SKEncodedImageFormat.Png, 80);
            File.WriteAllBytes(path, data.ToArray());
        }

        var batch = HomeworkBatch.Create("打印留痕核查");
        var cls = new HomeworkClass(Guid.NewGuid(), "九年级2班");
        var stu = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "周明远");
        batch.LoadRoster([cls], [stu]);
        batch.SetExpectedPages(2);
        Assert.True(batch.TryAddPage(frontPath, HomeworkPageKind.Image, 1, "af1", 800, 1000, out var front, out _));
        Assert.True(batch.TryAddPage(backPath, HomeworkPageKind.Image, 1, "af2", 800, 1000, out var back, out _));
        batch.Match(front!.Id, stu.Id);
        batch.Match(back!.Id, stu.Id);
        batch.SetGrading(front.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = new(GradingVerdict.Correct, "A", "A", "A", 0.98, null, "ai", date, new(0.1, 0.65, 0.3, 0.1), Score: 40, MaxScore: 40),
        });
        batch.SetGrading(back.Id, new Dictionary<string, GradingResult>
        {
            ["2"] = new(GradingVerdict.Correct, "B", "B", "B", 0.98, null, "ai", date, new(0.1, 0.65, 0.3, 0.1), Score: 30, MaxScore: 30),
            ["3"] = new(GradingVerdict.Incorrect, "C", "D", "D", 0.96, "符号错误", "ai", date, new(0.5, 0.65, 0.3, 0.1), Score: 30, MaxScore: 30),
        });

        var collected = GradingTemplate.CollectStudentGradingResults(batch.Pages, front);
        Assert.Equal(3, collected.Count);
        var multiLayout = GradingMarkRenderer.MeasurePageSummaryBadge(collected, 800, 1000, GradingMarkStyle.Default, date);
        Assert.Equal("70", multiLayout!.Value.SummaryText);

        // 3. MarkStyle: null 导出 MarksOnly 仍使用默认样式画出正面汇总角标（背面不画）
        var nullStyleOut = Path.Combine(_root, "out-null-style");
        var nullOpts = new HomeworkExportOptions(nullStyleOut, HomeworkExportMode.MarksOnly, OverwriteExisting: true, MarkStyle: null);
        HomeworkExporter.Execute(batch, nullOpts, HomeworkExportPlanner.Build(batch, nullOpts, new FakeProbe()));
        var exportedPngs = Directory.GetFiles(nullStyleOut, "*.png", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Assert.Equal(2, exportedPngs.Count);
        using (var frontBmp = SKBitmap.Decode(exportedPngs[0]))
        using (var backBmp = SKBitmap.Decode(exportedPngs[1]))
        {
            Assert.True(CountRedPixelsInRect(frontBmp, multiLayout.Value.Bounds) > 20);
            Assert.Equal(0, CountRedPixelsInRect(backBmp, multiLayout.Value.Bounds));
        }

        // 4. MergePdf：开启叠印（默认 true）生成的 PDF 字节长度明显不同于关闭叠印的原图 PDF
        var pdfWithMarksDir = Path.Combine(_root, "out-pdf-marks");
        var pdfRawDir = Path.Combine(_root, "out-pdf-raw");
        var pdfWithOpts = new HomeworkExportOptions(pdfWithMarksDir, HomeworkExportMode.MergePdf, OverwriteExisting: true, IncludeMarksInPdf: true);
        var pdfRawOpts = new HomeworkExportOptions(pdfRawDir, HomeworkExportMode.MergePdf, OverwriteExisting: true, IncludeMarksInPdf: false);
        HomeworkExporter.Execute(batch, pdfWithOpts, HomeworkExportPlanner.Build(batch, pdfWithOpts, new FakeProbe()));
        HomeworkExporter.Execute(batch, pdfRawOpts, HomeworkExportPlanner.Build(batch, pdfRawOpts, new FakeProbe()));
        var markedPdf = Assert.Single(Directory.GetFiles(pdfWithMarksDir, "*.pdf", SearchOption.AllDirectories));
        var rawPdf = Assert.Single(Directory.GetFiles(pdfRawDir, "*.pdf", SearchOption.AllDirectories));
        Assert.NotEqual(new FileInfo(rawPdf).Length, new FileInfo(markedPdf).Length);

        // 5. IsObjective == null 回退：较高客观题框与较矮主观题框都能正常画出批注像素（与关闭批注的基线像素对比）
        var tallUnknown = new GradingResult(GradingVerdict.Incorrect, "A", "B", "B", 0.9, "概念混淆", "ai", date,
            new(0.10, 0.20, 0.50, 0.25), Score: 5, MaxScore: 5, IsObjective: null);
        var shortUnknown = new GradingResult(GradingVerdict.Incorrect, "1", "2", "2", 0.9, "漏写单位", "ai", date,
            new(0.10, 0.65, 0.50, 0.05), Score: 5, MaxScore: 5, IsObjective: null);
        var plainStyle = GradingMarkStyle.Default with { ShowObjectiveCorrectAnswer = false, ShowSubjectiveErrorReason = false };
        var noteStyle = GradingMarkStyle.Default with { ShowObjectiveCorrectAnswer = true, ShowSubjectiveErrorReason = true };
        using var plainBmp = GradingMarkPreviewRenderer.Render(900, 1200, [tallUnknown, shortUnknown], plainStyle, date, showSummaryBadge: false);
        using var annotBmp = GradingMarkPreviewRenderer.Render(900, 1200, [tallUnknown, shortUnknown], noteStyle, date, showSummaryBadge: false);
        var tallBand = new SKRect(0, 220, 900, 620);
        var shortBand = new SKRect(0, 740, 900, 960);
        Assert.True(CountRedPixelsInRect(annotBmp, tallBand) > CountRedPixelsInRect(plainBmp, tallBand) + 30);
        Assert.True(CountRedPixelsInRect(annotBmp, shortBand) > CountRedPixelsInRect(plainBmp, shortBand) + 30);

        // 6. ExportOptionsViewModel 有批改结果时默认切换到 GradedArchive
        var exportVm = new ExportOptionsViewModel();
        exportVm.ConfigureAnnotation("分数制 · 绿勾 · 按步骤批", hasAnyGrading: true);
        Assert.Equal(HomeworkExportMode.GradedArchive, exportVm.Mode);
        Assert.True(exportVm.HasAnnotationSummary);
        Assert.True(exportVm.BuildOptions().IncludeMarksInPdf);
    }

    [Fact]
    public void DrawPage_UsesNaturalQuestionOrder_AndStrictThreeLayerZOrder()
    {
        var date = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        const int width = 900;
        const int height = 1200;
        var minimalStyle = GradingMarkStyle.Default with
        {
            ShowProcessGradingFrame = false,
            ShowObjectiveCorrectAnswer = false,
            ShowSubjectiveErrorReason = false,
            ShowStepScores = false,
            ShowMainQuestionScore = false,
            ShowSubQuestionScore = false,
            ShowStudentName = false,
            ShowStudentNumber = false,
            ShowGradedDate = false,
            ShowSummaryWrongCount = false,
            ShowSummaryAccuracyRate = false,
            SummaryDisplayMode = GradingSummaryDisplayMode.None,
            ScoreCalloutMode = GradingScoreCalloutMode.None,
        };

        // 1. 自然题号顺序：题 2（绿勾）与题 10（红叉）共用同一作答锚点，
        //    按字典序 "10" < "2" 时绿勾会盖住红叉；按自然序 2 < 10 时红叉最后落笔并盖住绿勾。
        var sharedAnswer = new NormalizedRect(0.30, 0.30, 0.14, 0.08);
        var q1 = new GradingResult(GradingVerdict.Correct, "A", "A", "A", 0.99, null, "ai", date,
            new(0.10, 0.12, 0.40, 0.08), Score: 5, MaxScore: 5, AnswerRect: new(0.30, 0.13, 0.14, 0.06), ShowScore: false);
        var q2 = new GradingResult(GradingVerdict.Correct, "B", "B", "B", 0.99, null, "ai", date,
            new(0.10, 0.28, 0.40, 0.12), Score: 5, MaxScore: 5, AnswerRect: sharedAnswer, ShowScore: false);
        var q10 = new GradingResult(GradingVerdict.Incorrect, "C", "D", "D", 0.99, null, "ai", date,
            new(0.10, 0.28, 0.40, 0.12), Score: 0, MaxScore: 5, AnswerRect: sharedAnswer, ShowScore: false);

        using (var onlyQ2 = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul))
        using (var onlyQ10 = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul))
        using (var combined = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul))
        {
            using (var c = new SKCanvas(onlyQ2))
                GradingMarkRenderer.DrawPage(c, new Dictionary<string, GradingResult> { ["2"] = q2 }, width, height, minimalStyle, date, showSummaryBadge: false);
            using (var c = new SKCanvas(onlyQ10))
                GradingMarkRenderer.DrawPage(c, new Dictionary<string, GradingResult> { ["10"] = q10 }, width, height, minimalStyle, date, showSummaryBadge: false);
            using (var c = new SKCanvas(combined))
                GradingMarkRenderer.DrawPage(c, new Dictionary<string, GradingResult> { ["10"] = q10, ["2"] = q2, ["1"] = q1 }, width, height, minimalStyle, date, showSummaryBadge: false);

            var overlapRect = sharedAnswer.ToPixelRect(width, height);
            var overlapHits = 0;
            var redWins = 0;
            for (var y = Math.Max(0, overlapRect.Top - 20); y < Math.Min(height, overlapRect.Bottom + 20); y++)
            for (var x = Math.Max(0, overlapRect.Left - 20); x < Math.Min(width, overlapRect.Right + 20); x++)
            {
                var p2 = onlyQ2.GetPixel(x, y);
                var p10 = onlyQ10.GetPixel(x, y);
                if (p2.Alpha > 200 && p2.Green > 130 && p2.Red < 90 && p10.Alpha > 200 && p10.Red > 160 && p10.Green < 90)
                {
                    overlapHits++;
                    var pc = combined.GetPixel(x, y);
                    if (pc.Red > pc.Green + 40) redWins++;
                }
            }
            Assert.True(overlapHits > 0, "测试夹具需让题 2 绿勾与题 10 红叉产生像素重叠");
            Assert.Equal(overlapHits, redWins);
        }

        // 2. 预览渲染器合成键同样使用自然序（索引 9 的 "10" 覆盖索引 1 的 "2"）
        var tenMarks = Enumerable.Range(0, 10)
            .Select(i => i switch
            {
                1 => q2,
                9 => q10,
                _ => new GradingResult(GradingVerdict.Correct, "A", "A", "A", 0.99, null, "ai", date,
                    new(0.10, 0.55 + i * 0.03, 0.20, 0.02), Score: 1, MaxScore: 1, ShowScore: false),
            })
            .ToList();
        using (var onlyQ2 = GradingMarkPreviewRenderer.Render(width, height, [q2], minimalStyle, date, showSummaryBadge: false))
        using (var onlyQ10 = GradingMarkPreviewRenderer.Render(width, height, [q10], minimalStyle, date, showSummaryBadge: false))
        using (var previewTen = GradingMarkPreviewRenderer.Render(width, height, tenMarks, minimalStyle, date, showSummaryBadge: false))
        {
            var overlapRect = sharedAnswer.ToPixelRect(width, height);
            var checkedPx = 0;
            for (var y = Math.Max(0, overlapRect.Top - 20); y < Math.Min(height, overlapRect.Bottom + 20); y++)
            for (var x = Math.Max(0, overlapRect.Left - 20); x < Math.Min(width, overlapRect.Right + 20); x++)
            {
                var p2 = onlyQ2.GetPixel(x, y);
                var p10 = onlyQ10.GetPixel(x, y);
                if (p2.Alpha > 200 && p2.Green > 130 && p2.Red < 90 && p10.Alpha > 200 && p10.Red > 160 && p10.Green < 90)
                {
                    checkedPx++;
                    var pc = previewTen.GetPixel(x, y);
                    Assert.True(pc.Red > pc.Green + 40, $"预览层第 10 题应覆盖第 2 题，实际像素=({pc.Red},{pc.Green},{pc.Blue})");
                }
            }
            Assert.True(checkedPx > 0);
        }

        // 3. 严格三层 Z-order：后题（题 2）的过程批改框不得压住前题（题 1）的绿勾
        var frameStyle = minimalStyle with { ShowProcessGradingFrame = true };
        var q1MarkBox = q1.AnswerRect!.ToPixelRect(width, height);
        var (q1X, q1Y, _) = GradingMarkRenderer.ResolveAnchor(q1.Rect.ToPixelRect(width, height), q1MarkBox, width, height);
        var frameCrossingQ1 = new GradingResult(GradingVerdict.Incorrect, "X", "Y", "Y", 0.99, null, "ai", date,
            // 题 2 的上边框正好横向穿过题 1 的绿勾锚点，而题 2 自身红叉远在右侧避免干扰
            new(0.10, q1Y / (double)height, 0.75, 0.14), Score: 0, MaxScore: 5,
            AnswerRect: new(0.70, q1Y / (double)height + 0.04, 0.12, 0.06), ShowScore: false);

        using (var onlyMark = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul))
        using (var onlyFrame = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul))
        using (var layered = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul))
        {
            using (var c = new SKCanvas(onlyMark))
                GradingMarkRenderer.DrawPage(c, new Dictionary<string, GradingResult> { ["1"] = q1 }, width, height, minimalStyle, date, showSummaryBadge: false);
            using (var c = new SKCanvas(onlyFrame))
                GradingMarkRenderer.DrawPage(c, new Dictionary<string, GradingResult> { ["2"] = frameCrossingQ1 }, width, height, frameStyle, date, showSummaryBadge: false);
            using (var c = new SKCanvas(layered))
                GradingMarkRenderer.DrawPage(c, new Dictionary<string, GradingResult> { ["1"] = q1, ["2"] = frameCrossingQ1 }, width, height, frameStyle, date, showSummaryBadge: false);

            var crossingHits = 0;
            for (var y = Math.Max(0, q1Y - 25); y < Math.Min(height, q1Y + 25); y++)
            for (var x = Math.Max(0, q1X - 25); x < Math.Min(width, q1X + 25); x++)
            {
                var pm = onlyMark.GetPixel(x, y);
                var pf = onlyFrame.GetPixel(x, y);
                if (pm.Alpha > 200 && pm.Green > 130 && pm.Red < 90 && pf.Alpha > 80 && pf.Red > 150 && pf.Green < 90)
                {
                    crossingHits++;
                    var pl = layered.GetPixel(x, y);
                    Assert.True(pl.Red <= pm.Red + 3, $"Layer 1 过程批改框不得覆盖 Layer 2 绿勾（基线 R={pm.Red}，实际 R={pl.Red}）");
                }
            }
            Assert.True(crossingHits > 0, "测试夹具需让题 2 的过程批改框横穿题 1 的绿勾");
        }
    }

    [Fact]
    public void BadgeScale_RoundTrips_ResizesLayouts_AndHandwrittenScoreRendersCrisply()
    {
        // 1. 缩放倍率钳制与非有限值复位
        var scaled = GradingMarkStyle.Default
            .WithSummaryPlacement(0.80d, 0.15d, 1.5d)
            .WithStudentInfoPlacement(0.20d, 0.12d, 1.4d);
        Assert.Equal(1.5d, scaled.EffectiveSummaryScale, 3);
        Assert.Equal(1.4d, scaled.EffectiveStudentInfoScale, 3);
        Assert.Equal(GradingMarkStyle.MinBadgeScale, scaled.WithSummaryScale(0.1d).EffectiveSummaryScale, 3);
        Assert.Equal(GradingMarkStyle.MaxBadgeScale, scaled.WithSummaryScale(9.0d).EffectiveSummaryScale, 3);
        Assert.Equal(1.0d, scaled.WithSummaryScale(double.NaN).EffectiveSummaryScale, 3);
        Assert.Equal(GradingMarkStyle.MinBadgeScale, scaled.WithStudentInfoScale(0.05d).EffectiveStudentInfoScale, 3);
        Assert.Equal(GradingMarkStyle.MaxBadgeScale, scaled.WithStudentInfoScale(5.0d).EffectiveStudentInfoScale, 3);

        // 2. 序列化往返 + 传统红笔预设保留位置与缩放 + 恢复默认清空
        var settingsStore = new FileHomeworkGradingSettingsStore(_root);
        Assert.True(settingsStore.TrySave(HomeworkGradingSettings.Default with { DefaultMarkStyle = scaled }));
        var loaded = settingsStore.Load().DefaultMarkStyle!;
        Assert.Equal(1.5d, loaded.SummaryScale);
        Assert.Equal(1.4d, loaded.StudentInfoScale);

        using var vm = new GradingMarkSettingsViewModel(initialStyle: loaded, renderPreviewBitmap: false);
        vm.ApplyClassicRedPreset();
        Assert.Equal(1.5d, vm.MarkStyle.SummaryScale);
        Assert.Equal(1.4d, vm.MarkStyle.StudentInfoScale);
        Assert.Equal(0.80d, vm.MarkStyle.SummaryAnchorX);
        vm.ResetSummaryAnchor();
        Assert.False(vm.MarkStyle.HasCustomSummaryAnchor);
        Assert.Equal(1.0d, vm.MarkStyle.EffectiveSummaryScale, 3);
        vm.ResetToDefault();
        Assert.Equal(1.0d, vm.MarkStyle.EffectiveStudentInfoScale, 3);

        // 3. 几何测量随倍率缩放且始终钳制在纸面范围内
        var date = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var marks = new[]
        {
            new GradingResult(GradingVerdict.Correct, "A", "A", "A", 0.99, null, "demo", date,
                new(0.20, 0.70, 0.40, 0.12), Score: 89, MaxScore: 100, ShowScore: false),
        };
        var baseStyle = GradingMarkStyle.Default with { ShowStudentName = true, ShowStudentNumber = true, ShowGradedDate = true };
        var smallStyle = baseStyle.WithSummaryScale(0.7d).WithStudentInfoScale(0.7d);
        var largeStyle = baseStyle.WithSummaryScale(1.6d).WithStudentInfoScale(1.6d);

        var sumSmall = GradingMarkRenderer.MeasurePageSummaryBadge(marks, 900, 1200, smallStyle, date)!.Value;
        var sumBase = GradingMarkRenderer.MeasurePageSummaryBadge(marks, 900, 1200, baseStyle, date)!.Value;
        var sumLarge = GradingMarkRenderer.MeasurePageSummaryBadge(marks, 900, 1200, largeStyle, date)!.Value;
        Assert.True(sumSmall.IsHandwritten);
        Assert.True(sumBase.Bounds.Width > sumSmall.Bounds.Width * 1.25f);
        Assert.True(sumLarge.Bounds.Width > sumBase.Bounds.Width * 1.35f);
        Assert.True(sumLarge.Bounds.Height > sumBase.Bounds.Height * 1.35f);
        Assert.InRange(sumLarge.Bounds.Left, 0f, 900f);
        Assert.InRange(sumLarge.Bounds.Right, 0f, 900f);

        var stuInfo = new GradingStudentStampInfo("林知微", "20240101");
        var stuSmall = GradingMarkRenderer.MeasureStudentInfoBadge(stuInfo, 900, 1200, smallStyle, date)!.Value;
        var stuLarge = GradingMarkRenderer.MeasureStudentInfoBadge(stuInfo, 900, 1200, largeStyle, date)!.Value;
        Assert.True(stuLarge.Bounds.Width > stuSmall.Bounds.Width * 1.8f);
        Assert.True(stuLarge.Bounds.Height > stuSmall.Bounds.Height * 1.8f);

        // 4. 手写渲染：覆盖数字、小数、百分号、字母等级与中文等级，且背面仍为 0 红像素
        Assert.True(HandwrittenScoreRenderer.CanRenderPureVector("0123456789.%/+-ABCDE"));
        Assert.False(HandwrittenScoreRenderer.CanRenderPureVector("良好"));
        foreach (var text in new[] { "98", "85.5", "100%", "A", "良好" })
        {
            using var bmp = new SKBitmap(420, 220, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var c = new SKCanvas(bmp))
            {
                c.Clear(SKColors.Transparent);
                HandwrittenScoreRenderer.Draw(c, text, 24f, 130f, 78f,
                    GradingMarkRenderer.IncorrectColor, new SKColor(250, 249, 245, 170));
            }
            Assert.True(CountRedPixelsInRect(bmp, new SKRect(0, 0, bmp.Width, bmp.Height)) > 120,
                $"手写渲染 '{text}' 应输出清晰红笔像素");
        }

        // 5. 紧凑位图预览 RenderSummaryBadgeOnly + 导出背面隐藏
        using (var badgeBmp = GradingMarkRenderer.RenderSummaryBadgeOnly(marks, 900, 1200, largeStyle, date))
        {
            Assert.NotNull(badgeBmp);
            Assert.True(CountRedPixelsInRect(badgeBmp!, new SKRect(0, 0, badgeBmp!.Width, badgeBmp.Height)) > 180);
        }
        using (var backBmp = GradingMarkPreviewRenderer.Render(900, 1200, marks, largeStyle, date, showSummaryBadge: false))
        {
            Assert.Equal(0, CountRedPixelsInRect(backBmp, sumLarge.Bounds));
        }

        // 6. 四角等比例缩放：对角固定点不漂移
        var (nwL, nwT, nwW, nwH, nwScale) = GradingMarkSettingsWindow.ComputeCornerResize(
            "NW", new Avalonia.Point(100, 80), new Avalonia.Size(120, 80),
            new Avalonia.Point(100, 80), new Avalonia.Point(40, 40),
            1.0d, 600d, 800d);
        Assert.True(nwScale > 1.3d);
        Assert.Equal(220d, nwL + nwW, 1);
        Assert.Equal(160d, nwT + nwH, 1);

        var (seL, seT, _, _, seScale) = GradingMarkSettingsWindow.ComputeCornerResize(
            "SE", new Avalonia.Point(100, 80), new Avalonia.Size(120, 80),
            new Avalonia.Point(220, 160), new Avalonia.Point(160, 120),
            1.0d, 600d, 800d);
        Assert.True(seScale < 0.8d);
        Assert.Equal(100d, seL, 1);
        Assert.Equal(80d, seT, 1);
    }

    private static int CountNonTransparentPixelsInRect(SKBitmap bmp, SKRect rect)
    {
        var left = Math.Clamp((int)Math.Floor(rect.Left) - 2, 0, bmp.Width - 1);
        var top = Math.Clamp((int)Math.Floor(rect.Top) - 2, 0, bmp.Height - 1);
        var right = Math.Clamp((int)Math.Ceiling(rect.Right) + 2, 0, bmp.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(rect.Bottom) + 2, 0, bmp.Height);
        var count = 0;
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            if (bmp.GetPixel(x, y).Alpha > 40) count++;
        }
        return count;
    }

    private static int CountRedPixelsInRect(SKBitmap bmp, SKRect rect)
    {
        var left = Math.Clamp((int)Math.Floor(rect.Left) - 4, 0, bmp.Width - 1);
        var top = Math.Clamp((int)Math.Floor(rect.Top) - 4, 0, bmp.Height - 1);
        var right = Math.Clamp((int)Math.Ceiling(rect.Right) + 4, 0, bmp.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(rect.Bottom) + 4, 0, bmp.Height);
        var count = 0;
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            var px = bmp.GetPixel(x, y);
            if (px.Alpha > 80 && px.Red > 150 && px.Green < 110 && px.Blue < 110)
                count++;
        }
        return count;
    }

    private sealed class FakeProbe : IFileProbe
    {
        public bool FileExists(string path) => File.Exists(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
    }

    private sealed class NullLiveClient : IHomeworkLiveClient
    {
        public Task<HomeworkLiveResponse?> TrySendAsync(HomeworkLiveRequest request, CancellationToken token) =>
            Task.FromResult<HomeworkLiveResponse?>(null);
    }
}
