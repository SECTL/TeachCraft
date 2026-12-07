using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;
using TeachCraft.Mcp;

namespace TeachCraft.Tests;

/// <summary>
/// WorkBuddy / MCP 与辑册实时同步与匹配可视化回归测试：
/// 1) homework_get_batch_details 与 homework_prepare_page_crops 准确输出名单 ID、区域与 PNG 裁剪图（含 PDF）；
/// 2) homework_apply_ai_matches 严格走领域模型写入 MatchSuggestion（待确认橙标 / 未命中原因）、容量拦截与背面顺延；
/// 3) homework_apply_ai_gradings 继承模板题框坐标与分值、保留人工结论；
/// 4) 已打开的 HomeworkViewModel / BatchWorkspaceViewModel 接收磁盘信号与外部快照实时刷新可视化，不触发误脏覆写。
/// 全部使用合成姓名与临时目录。
/// </summary>
public sealed class HomeworkExternalSyncAndMcpWritebackTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "ExtSyncTests", Guid.NewGuid().ToString("N"));
    private readonly string _batchesDir;
    private readonly string _templatesDir;
    private readonly string _scanPrefsPath;
    private readonly string _cropsDir;

    public HomeworkExternalSyncAndMcpWritebackTests()
    {
        Directory.CreateDirectory(_root);
        _batchesDir = Path.Combine(_root, "batches");
        _templatesDir = Path.Combine(_root, "grading");
        _scanPrefsPath = Path.Combine(_root, "scan-task.json");
        _cropsDir = Path.Combine(_root, "crops");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { }
    }

    private TeachCraftMcpEnvironment Env() => new(_batchesDir, _templatesDir, _scanPrefsPath);

    private string NewPng(string name, int width = 800, int height = 1000)
    {
        var path = Path.Combine(_root, name + ".png");
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black };
            canvas.DrawRect(80, 60, 260, 70, paint);
        }
        using var stream = File.Create(path);
        Assert.True(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private string NewPdf(string name, int pages = 2)
    {
        var path = Path.Combine(_root, name + ".pdf");
        using var doc = new PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            var page = doc.AddPage();
            page.Size = PageSize.A4;
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawRectangle(XBrushes.Black, 60, 60, 180, 40);
        }
        doc.Save(path);
        return path;
    }

    private static async Task<JsonObject> CallToolAsync(
        TeachCraftMcpEnvironment env, string name, object arguments)
    {
        var server = new McpStdioServer(TeachCraftMcpTools.BuildAll(env));
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = JsonSerializer.SerializeToNode(arguments),
            },
        }.ToJsonString();

        var input = new StringReader(req + "\n");
        var output = new StringWriter();
        await server.RunAsync(input, output);
        var line = output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Single();
        return JsonNode.Parse(line)!.AsObject();
    }

    private (HomeworkBatch Batch, HomeworkStudent S1, HomeworkStudent S2, GradingTemplate Template, List<HomeworkPage> Pages) SeedFixture()
    {
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");

        var batch = HomeworkBatch.Create("物理周测");
        batch.LoadRoster([cls], [s1, s2]);
        batch.SetExpectedPages(2);
        batch.SetMatchRegion(new NormalizedRect(0.05d, 0.04d, 0.35d, 0.12d));

        var png1 = NewPng("s1_front");
        var pdfPath = NewPdf("mixed", pages: 2);
        var png2 = NewPng("s2_front");
        var png3 = NewPng("blank_or_unclear");

        Assert.True(batch.TryAddPage(png1, HomeworkPageKind.Image, 1, "p1", 800, 1000, out var p1, out _));
        Assert.True(batch.TryAddPage(pdfPath, HomeworkPageKind.PdfPage, 1, "p2", 595, 842, out var p2, out _));
        Assert.True(batch.TryAddPage(png2, HomeworkPageKind.Image, 1, "p3", 800, 1000, out var p3, out _));
        Assert.True(batch.TryAddPage(png3, HomeworkPageKind.Image, 1, "p4", 800, 1000, out var p4, out _));
        Assert.True(batch.TryAddPage(pdfPath, HomeworkPageKind.PdfPage, 2, "p5", 595, 842, out var p5, out _));

        var qRect1 = new NormalizedRect(0.1d, 0.25d, 0.7d, 0.2d);
        var qRect2 = new NormalizedRect(0.1d, 0.5d, 0.7d, 0.25d);
        var template = new GradingTemplate(
            Guid.NewGuid(),
            "物理周测模板",
            800, 1000,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points,
            [
                new GradingQuestion("1", "第1题", qRect1, "A", 4d),
                new GradingQuestion("2", "第2题", qRect2, "v=s/t", 6d),
            ]);

        new FileHomeworkBatchStore(_batchesDir).Save(batch.Snapshot(DateTimeOffset.UtcNow));
        new FileGradingTemplateStore(_templatesDir).Save(template);

        return (batch, s1, s2, template, [p1!, p2!, p3!, p4!, p5!]);
    }

    [Fact]
    public async Task Mcp_BatchDetailsAndPreparePageCrops_WorkForImagesAndPdf()
    {
        var (batch, s1, s2, template, pages) = SeedFixture();
        var env = Env();

        var detailsResp = await CallToolAsync(env, "homework_get_batch_details", new
        {
            batchId = batch.Id.ToString(),
            onlyUnmatched = false,
            includeGradingDetails = false,
        });
        Assert.False(detailsResp["result"]!["isError"]!.GetValue<bool>());
        var details = JsonNode.Parse(detailsResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal("物理周测", details["batch"]!["name"]!.GetValue<string>());
        Assert.Equal(2, details["batch"]!["expectedPagesPerStudent"]!.GetValue<int>());
        Assert.Equal(2, details["roster"]!.AsArray().Count);
        Assert.Equal(5, details["pages"]!.AsArray().Count);
        Assert.Equal(template.Id.ToString(), details["templates"]![0]!["templateId"]!.GetValue<string>());
        _ = (s1, s2);

        // MatchRegion 裁图（涵盖图片页和 PDF 页）
        var matchCropResp = await CallToolAsync(env, "homework_prepare_page_crops", new
        {
            batchId = batch.Id.ToString(),
            mode = "matchRegion",
            maxEdge = 600,
            outputDirectory = Path.Combine(_cropsDir, "match"),
        });
        Assert.False(matchCropResp["result"]!["isError"]!.GetValue<bool>());
        var matchCrops = JsonNode.Parse(matchCropResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(5, matchCrops["preparedCount"]!.GetValue<int>());
        foreach (var item in matchCrops["items"]!.AsArray())
        {
            var imgPath = item!["imagePath"]!.GetValue<string>();
            Assert.True(File.Exists(imgPath), $"未找到裁图：{imgPath}");
        }

        // TemplateQuestions 裁图（仅指定第 1 页 -> 2 道题 2 张图）
        var qCropResp = await CallToolAsync(env, "homework_prepare_page_crops", new
        {
            batchId = batch.Id.ToString(),
            pageIds = new[] { pages[0].Id.ToString() },
            mode = "templateQuestions",
            templateId = template.Id.ToString(),
            outputDirectory = Path.Combine(_cropsDir, "questions"),
        });
        var qCrops = JsonNode.Parse(qCropResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(2, qCrops["preparedCount"]!.GetValue<int>());
        Assert.Equal("1", qCrops["items"]![0]!["questionId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Mcp_ApplyAiMatchesAndGradings_WritesDomainReasonsCoordinatesAndLiveSignal()
    {
        var (batch, s1, s2, template, pages) = SeedFixture();
        var env = Env();

        // 先推送一次并行进度
        var progResp = await CallToolAsync(env, "homework_report_external_progress", new
        {
            batchId = batch.Id.ToString(),
            action = "match-progress",
            completedCount = 2,
            totalCount = 5,
            summaryText = "WorkBuddy 8 子代理并行匹配中 2/5",
        });
        Assert.False(progResp["result"]!["isError"]!.GetValue<bool>());
        var progSig = new ExternalBatchSyncSignalStore(_batchesDir).TryRead();
        Assert.NotNull(progSig);
        Assert.Equal("match-progress", progSig!.Action);

        // 写入匹配结论（pages[0] 与 pages[1] 均归 s1，达到 s1 上限 2 页；
        // pages[2] 设为 s2 的待确认 AI 建议；pages[3] 标为未匹配原因；
        // pages[4] 尝试再给已满 2 页的 s1，验证容量上限守卫写入保护原因！）：
        var applyMatchResp = await CallToolAsync(env, "homework_apply_ai_matches", new
        {
            batchId = batch.Id.ToString(),
            autoPairContinuation = false,
            matches = new object[]
            {
                new { pageId = pages[0].Id.ToString(), studentId = s1.Id.ToString(), status = "Matched", reason = "姓名框清楚写出「苏晚晴」" },
                new { pageId = pages[1].Id.ToString(), studentId = s1.Id.ToString(), status = "Matched", reason = "背面顺延归属「苏晚晴」" },
                new { pageId = pages[2].Id.ToString(), studentId = s2.Id.ToString(), status = "Suggested", needsConfirmation = true, reason = "字迹较淡，疑似『陈屿』，请老师确认" },
                new { pageId = pages[3].Id.ToString(), status = "Unmatched", reason = "背面空白无姓名学号" },
                new { pageId = pages[4].Id.ToString(), studentId = s1.Id.ToString(), status = "Matched", reason = "尝试误超页数上限" },
            },
        });
        Assert.False(applyMatchResp["result"]!["isError"]!.GetValue<bool>());
        var matchPayload = JsonNode.Parse(applyMatchResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.True(matchPayload["saved"]!.GetValue<bool>());
        Assert.Equal(2, matchPayload["matchedCount"]!.GetValue<int>());
        Assert.Equal(1, matchPayload["suggestedCount"]!.GetValue<int>());
        Assert.Equal(0, matchPayload["autoPairedCount"]!.GetValue<int>());

        var store = new FileHomeworkBatchStore(_batchesDir);
        var restoredAfterMatch = HomeworkBatch.Restore(store.Load(batch.Id)!);
        Assert.Equal(s1.Id, restoredAfterMatch.Pages[0].StudentId);
        Assert.Null(restoredAfterMatch.Pages[0].MatchSuggestion);
        Assert.Equal(s1.Id, restoredAfterMatch.Pages[1].StudentId);
        Assert.Equal(s2.Id, restoredAfterMatch.Pages[2].StudentId);
        Assert.True(restoredAfterMatch.Pages[2].MatchSuggestion!.NeedsConfirmation);
        Assert.Contains("陈屿", restoredAfterMatch.Pages[2].MatchSuggestion!.Reason);
        Assert.Null(restoredAfterMatch.Pages[3].StudentId);
        Assert.False(restoredAfterMatch.Pages[3].MatchSuggestion!.NeedsConfirmation);
        Assert.Contains("空白", restoredAfterMatch.Pages[3].MatchSuggestion!.Reason);
        Assert.Null(restoredAfterMatch.Pages[4].StudentId); // 容量拦截，未超上限
        Assert.Contains("应交页数上限", restoredAfterMatch.Pages[4].MatchSuggestion!.Reason);

        var sigAfterMatch = new ExternalBatchSyncSignalStore(_batchesDir).TryRead();
        Assert.NotNull(sigAfterMatch);
        Assert.Equal("match", sigAfterMatch!.Action);
        Assert.Equal(pages[2].Id, sigAfterMatch.HighlightPageId);

        // 再测试开启 autoPairContinuation=true：紧跟在 s2 (pages[2]) 后面的未匹配背面 pages[3] 自动顺延给 s2！
        var pairResp = await CallToolAsync(env, "homework_apply_ai_matches", new
        {
            batchId = batch.Id.ToString(),
            autoPairContinuation = true,
            matches = Array.Empty<object>(),
        });
        var pairPayload = JsonNode.Parse(pairResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(1, pairPayload["autoPairedCount"]!.GetValue<int>());
        var restoredAfterPair = HomeworkBatch.Restore(store.Load(batch.Id)!);
        Assert.Equal(s2.Id, restoredAfterPair.Pages[3].StudentId);

        // 在第 1 页第 1 题先预设一个老师人工确认结果，确保批改写回不覆盖人工判定
        restoredAfterPair.SetGrading(pages[0].Id, new Dictionary<string, GradingResult>
        {
            ["1"] = new(GradingVerdict.Incorrect, "B", "A", null, 1.0, "老师手动改判", "Teacher",
                DateTimeOffset.UtcNow, template.Questions[0].Rect, 0d, IsManual: true),
        });
        Assert.True(store.Save(restoredAfterPair.Snapshot(DateTimeOffset.UtcNow)));

        var gradeResp = await CallToolAsync(env, "homework_apply_ai_gradings", new
        {
            batchId = batch.Id.ToString(),
            templateId = template.Id.ToString(),
            modelName = "WorkBuddy-Subagent",
            gradings = new object[]
            {
                new
                {
                    pageId = pages[0].Id.ToString(),
                    results = new object[]
                    {
                        new { questionId = "1", verdict = "Correct", readAnswer = "A", confidence = 0.99 },
                        new
                        {
                            questionId = "2",
                            verdict = "Partial",
                            readAnswer = "v=s",
                            errorReason = "漏写除以时间 t",
                            confidence = 0.72,
                            needsManualReview = true,
                            cropAnswerRect = new { x = 0.25, y = 0.50, width = 0.30, height = 0.20 },
                            subMarks = new object[]
                            {
                                new { label = "(1)", verdict = "Correct", cropAnswerRect = new { x = 0.15, y = 0.30, width = 0.20, height = 0.18 } },
                                new { label = "(2)", verdict = "Incorrect", answerRect = new { x = 0.52, y = 0.58, width = 0.14, height = 0.08 } },
                            },
                        },
                    },
                },
            },
        });
        Assert.False(gradeResp["result"]!["isError"]!.GetValue<bool>());

        var restoredAfterGrade = HomeworkBatch.Restore(store.Load(batch.Id)!);
        var p0Grading = restoredAfterGrade.Pages[0].Grading!;
        Assert.True(p0Grading["1"].IsManual); // 保留老师手动结论
        Assert.Equal(GradingVerdict.Incorrect, p0Grading["1"].Verdict);
        Assert.Equal(GradingVerdict.Partial, p0Grading["2"].Verdict);
        Assert.Equal(template.Questions[1].Rect, p0Grading["2"].Rect); // 自动继承模板坐标框以供画布渲染！
        Assert.NotNull(p0Grading["2"].AnswerRect);
        Assert.NotNull(p0Grading["2"].SubMarks);
        Assert.Equal(2, p0Grading["2"].SubMarks!.Count);
        Assert.Equal("(1)", p0Grading["2"].SubMarks![0].Label);
        Assert.Equal(GradingVerdict.Correct, p0Grading["2"].SubMarks![0].Verdict);
        Assert.NotNull(p0Grading["2"].SubMarks![0].AnswerRect);
        Assert.InRange(p0Grading["2"].SubMarks![0].AnswerRect!.X, template.Questions[1].Rect.X, template.Questions[1].Rect.X + template.Questions[1].Rect.Width);
        Assert.Equal(GradingVerdict.Incorrect, p0Grading["2"].SubMarks![1].Verdict);
        Assert.Equal(0.52d, p0Grading["2"].SubMarks![1].AnswerRect!.X, 4);
        Assert.True(p0Grading["2"].NeedsManualReview);
    }

    [Fact]
    public async Task OpenWorkspace_ExternalMcpWriteback_LiveSyncsWithoutReopenAndClearsDirtyFlag()
    {
        var (batch, s1, s2, template, pages) = SeedFixture();
        var env = Env();
        var store = new FileHomeworkBatchStore(_batchesDir);

        var vm = new HomeworkViewModel();
        vm.AttachStore(store);
        vm.OpenBatch(Assert.Single(vm.Batches));
        var ws = vm.Workspace!;
        ws.SelectPage(ws.VisiblePages[0]);

        // 模拟用户此前在窗口刚触发过局部改动（处于 2s 防抖未保存期）
        ws.SelectedPage!.Page.MatchSuggestion = null;

        // WorkBuddy 通过 MCP 写入结果并发布实时同步信号
        var applyResp = await CallToolAsync(env, "homework_apply_ai_matches", new
        {
            batchId = batch.Id.ToString(),
            matches = new object[]
            {
                new { pageId = pages[0].Id.ToString(), studentId = s1.Id.ToString(), status = "Matched", reason = "准确匹配" },
                new { pageId = pages[2].Id.ToString(), studentId = s2.Id.ToString(), status = "Suggested", needsConfirmation = true, reason = "AI 读到『陈?』，建议核对" },
                new { pageId = pages[3].Id.ToString(), status = "Unmatched", reason = "姓名处空白" },
            },
        });
        Assert.False(applyResp["result"]!["isError"]!.GetValue<bool>());

        // 模拟桌面 FileSystemWatcher 防抖后触发的 UI 同步
        Assert.True(vm.TrySyncExternalChanges());

        Assert.True(ws.ShowExternalSyncBanner);
        Assert.Contains("WorkBuddy AI 匹配已实时同步", ws.ExternalSyncTitle);
        Assert.Equal(1, ws.PendingAiMatchSuggestionCount);
        Assert.True(ws.HasAnyAiMatchNotes);
        Assert.Equal(pages[2].Id, ws.SelectedPage?.Id); // 自动定位到高亮的 AI 待确认建议页
        Assert.True(ws.HasSelectedPageAiMatchSuggestion);
        Assert.True(ws.HasSelectedPageAiMatchNote);
        Assert.Contains("陈?", ws.SelectedPageAiMatchSuggestionReason);
        Assert.Equal("AI 匹配建议", ws.SelectedPageAiMatchBannerTitle);

        // 跳转到下一条 AI 说明页（pages[3] 未匹配原因页）
        ws.JumpToNextAiSuggestion();
        Assert.Equal(pages[3].Id, ws.SelectedPage?.Id);
        Assert.False(ws.HasSelectedPageAiMatchSuggestion);
        Assert.True(ws.HasSelectedPageAiMatchNote);
        Assert.Equal("AI 匹配说明", ws.SelectedPageAiMatchBannerTitle);
        Assert.Contains("空白", ws.SelectedPageAiMatchSuggestionReason);

        // 勾选「只看 AI 建议 / 说明」过滤，只留有建议/说明的 2 页
        ws.ShowOnlyAiMatchNotes = true;
        Assert.Equal(2, ws.VisiblePages.Count);

        // 即使之后自动保存计时器 FlushAutosave 触发，也绝不覆写 WorkBuddy 的写入内容！
        vm.FlushAutosave();
        var reloaded = HomeworkBatch.Restore(store.Load(batch.Id)!);
        Assert.Equal(s2.Id, reloaded.Pages[2].StudentId);
        Assert.True(reloaded.Pages[2].MatchSuggestion!.NeedsConfirmation);

        vm.BackToHome();
        await ws.WaitForBackgroundWorkAsync();
        vm.DisposeCaches();
        _ = template;
    }

    [Fact]
    public async Task LiveTelemetry_McpActivityTracker_DrivesActivePageHighlightsFocusFollowingAndTimeline()
    {
        var (batch, s1, s2, _, pages) = SeedFixture();
        var env = Env();
        var store = new FileHomeworkBatchStore(_batchesDir);
        var signalStore = new ExternalBatchSyncSignalStore(_batchesDir);

        var vm = new HomeworkViewModel();
        vm.AttachStore(store);
        vm.OpenBatch(Assert.Single(vm.Batches));
        var ws = vm.Workspace!;
        ws.SelectPage(ws.VisiblePages[0]);
        Assert.Equal(pages[0].Id, ws.SelectedPage?.Id);
        Assert.True(ws.FollowExternalAgentFocus);

        var server = new McpStdioServer(TeachCraftMcpTools.BuildAll(env));
        async Task<JsonObject> SendAsync(string toolName, object arguments)
        {
            var req = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = toolName,
                    ["arguments"] = JsonSerializer.SerializeToNode(arguments),
                },
            }.ToJsonString();
            var output = new StringWriter();
            await server.RunAsync(new StringReader(req + "\n"), output);
            var line = output.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Single();
            return JsonNode.Parse(line)!.AsObject();
        }

        // 1) 调用读取与裁图工具，验证 McpActivityTracker 自动记录滚动活动并刷新信号文件
        var detailsResp = await SendAsync("homework_get_batch_details", new { batchId = batch.Id.ToString() });
        Assert.False(detailsResp["result"]!["isError"]!.GetValue<bool>());

        var cropsResp = await SendAsync("homework_prepare_page_crops", new
        {
            batchId = batch.Id.ToString(),
            mode = "matchRegion",
            outputDirectory = _cropsDir,
        });
        Assert.False(cropsResp["result"]!["isError"]!.GetValue<bool>());

        // 2) 子代理并行匹配阶段推送结构化遥测：活跃页集合、当前焦点页、并行子代理数、逐条流水
        var progResp = await SendAsync("homework_report_external_progress", new
        {
            batchId = batch.Id.ToString(),
            action = "match-progress",
            phase = "matching",
            completedCount = 2,
            totalCount = pages.Count,
            matchedCount = 1,
            suggestedCount = 1,
            unmatchedCount = 3,
            parallelAgents = 8,
            highlightPageId = pages[2].Id.ToString(),
            activePageIds = new[] { pages[1].Id.ToString(), pages[2].Id.ToString() },
            summaryText = "8 个子代理正在并行识别第 2、3 页姓名区",
            entries = new object[]
            {
                new
                {
                    tag = "AI建议",
                    targetLabel = "第3页 → 陈屿",
                    outcomeText = "笔迹略淡，疑似陈屿",
                    tone = "warning",
                    pageId = pages[2].Id.ToString(),
                },
            },
        });
        Assert.False(progResp["result"]!["isError"]!.GetValue<bool>());

        vm.TrySyncExternalChanges();
        Assert.True(ws.ShowExternalSyncBanner);
        Assert.True(ws.IsExternalSyncRunning);
        Assert.Equal("WorkBuddy 8 个子代理并行匹配中", ws.ExternalSyncTitle);
        Assert.Equal("8 路子代理并行", ws.ExternalSyncParallelBadge);
        Assert.Equal("物理周测 · 第 3 页", ws.ExternalSyncFocusText);
        Assert.Equal("2 / 5", ws.ExternalSyncCountText);
        Assert.Contains("直接匹配 1 · 待确认 1 · 未匹配 3", ws.ExternalSyncBreakdownText);
        Assert.Equal(pages[2].Id, ws.SelectedPage?.Id); // FollowExternalAgentFocus=true 自动切到焦点页
        Assert.Contains(ws.ExternalSyncEntries, e => e.Tag == "AI建议" && e.PageId == pages[2].Id);
        Assert.Contains(ws.ExternalSyncEntries, e => e.Tag == "裁图");
        Assert.True(ws.HasExternalSyncStages);
        Assert.Equal(4, ws.ExternalSyncStages.Count);
        Assert.True(ws.HasExternalSyncWorkers);
        Assert.Equal(2, ws.ExternalSyncWorkers.Count);
        Assert.True(ws.HasExternalBreakdownBar);
        Assert.Equal(1, ws.ExternalBarCorrectCount);
        Assert.Equal(1, ws.ExternalBarPartialCount);
        Assert.True(ws.IsSelectedPageExternalAgentActive);
        Assert.Contains("WorkBuddy", ws.SelectedPageExternalWorkerText);
        Assert.True(Assert.Single(vm.Batches).IsAgentActive);

        Assert.False(ws.VisiblePages.Single(p => p.Id == pages[0].Id).IsExternalAgentActive);
        Assert.True(ws.VisiblePages.Single(p => p.Id == pages[1].Id).IsExternalAgentActive);
        Assert.True(ws.VisiblePages.Single(p => p.Id == pages[2].Id).IsExternalAgentActive);
        Assert.Equal("Agent", ws.VisiblePages.Single(p => p.Id == pages[2].Id).ThumbnailBadgeText);
        Assert.False(ws.VisiblePages.Single(p => p.Id == pages[3].Id).IsExternalAgentActive);

        // 3) 关闭跟随焦点后，下一批进度不得强行抢占老师正在看的页面；点击流水/工位项与收起按钮均可用
        ws.FollowExternalAgentFocus = false;
        await SendAsync("homework_report_external_progress", new
        {
            batchId = batch.Id.ToString(),
            action = "match-progress",
            phase = "matching",
            completedCount = 3,
            totalCount = pages.Count,
            highlightPageId = pages[1].Id.ToString(),
            activePageIds = new[] { pages[1].Id.ToString() },
            summaryText = "正在核对第 2 页",
            workers = new object[]
            {
                new { workerId = "W-A", targetLabel = "第2页", statusText = "重名消歧中", state = "warning", pageId = pages[1].Id.ToString() },
            },
        });
        vm.TrySyncExternalChanges();
        Assert.Equal(pages[2].Id, ws.SelectedPage?.Id);
        Assert.Contains(ws.ExternalSyncWorkers, w => w.WorkerId == "W-A" && w.StatusText == "重名消歧中");

        ws.SelectExternalWorkerPage(pages[1].Id);
        Assert.Equal(pages[1].Id, ws.SelectedPage?.Id);

        ws.SelectExternalLogPage(pages[0].Id);
        Assert.Equal(pages[0].Id, ws.SelectedPage?.Id);

        Assert.True(ws.ShowExternalSyncLogPanel);
        ws.ToggleExternalSyncLogExpanded();
        Assert.False(ws.ShowExternalSyncLogPanel);

        // 4) 最终写回完成后，所有「Agent 处理中」页徽标自动清除，并且待确认页生成「AI 读取原区」局部裁剪预览
        var applyResp = await SendAsync("homework_apply_ai_matches", new
        {
            batchId = batch.Id.ToString(),
            matches = new object[]
            {
                new { pageId = pages[0].Id.ToString(), studentId = s1.Id.ToString(), status = "Matched", reason = "清晰写有苏晚晴" },
                new { pageId = pages[2].Id.ToString(), studentId = s2.Id.ToString(), status = "Suggested", needsConfirmation = true, reason = "疑似陈屿" },
            },
        });
        Assert.False(applyResp["result"]!["isError"]!.GetValue<bool>());

        vm.TrySyncExternalChanges();
        await ws.WaitForBackgroundWorkAsync();
        Assert.False(ws.IsExternalSyncRunning);
        Assert.All(ws.VisiblePages, p => Assert.False(p.IsExternalAgentActive));
        Assert.False(Assert.Single(vm.Batches).IsAgentActive);
        Assert.Equal(pages[2].Id, ws.SelectedPage?.Id);
        Assert.Equal("陈屿", ws.SelectedPage!.ThumbnailCaption);
        Assert.Equal("待确认", ws.SelectedPage!.ThumbnailBadgeText);
        Assert.True(ws.HasSelectedPageMatchCrop);
        Assert.True(File.Exists(ws.SelectedPageMatchCropPath));
        Assert.Equal("✓", ws.VisiblePages.Single(p => p.Id == pages[0].Id).ThumbnailBadgeText);
        Assert.Equal("苏晚晴", ws.VisiblePages.Single(p => p.Id == pages[0].Id).ThumbnailCaption);
        var diskSignal = signalStore.TryRead();
        Assert.NotNull(diskSignal);
        Assert.False(diskSignal!.IsRunning);

        vm.BackToHome();
        await ws.WaitForBackgroundWorkAsync();
        vm.DisposeCaches();
    }

    private sealed class FakeBuiltinMatchReader(string name, string number) : IRosterMatchReader
    {
        public Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token) =>
            Task.FromResult(new RosterMatchReading(name, number, 0.96, false, "清楚读出", "fake-builtin", DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task NamedPipeLiveIpc_VisualInspectAndStreamingCommit_NoTempFilesAndSupportsUndo()
    {
        var (batch, s1, s2, _, pages) = SeedFixture();
        var store = new FileHomeworkBatchStore(_batchesDir);
        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        var pipeName = "teachcraft-live-test-" + Guid.NewGuid().ToString("N");
        var uiGate = new SemaphoreSlim(1, 1);

        await using var server = new NamedPipeHomeworkLiveServer(async (req, _) =>
        {
            await uiGate.WaitAsync();
            try
            {
                if (req.Action == HomeworkLiveActions.OpenBatch)
                {
                    var opened = vm.OpenBatchByIdOrName(req.BatchId, req.BatchName);
                    return new HomeworkLiveResponse(opened is not null, "ok", "已打开", new JsonObject
                    {
                        ["isHomeworkOpen"] = true,
                        ["hasAiMatchConfigured"] = false,
                        ["matchRegionSet"] = opened?.Batch.MatchRegion is { IsUsable: true },
                    });
                }

                var ws = vm.OpenBatchByIdOrName(req.BatchId, req.BatchName)!;
                if (req.Action == HomeworkLiveActions.FocusPage && req.PageId is { } pid)
                {
                    ws.FocusPageAndQuestion(pid, req.QuestionId);
                    var sig = req.Payload?["signal"]?.Deserialize<ExternalBatchSyncSignal>(HomeworkLiveIpc.WireOptions);
                    if (sig is not null) ws.ApplyExternalProgressSignal(sig);
                    return new HomeworkLiveResponse(true, "ok", "focused");
                }

                if (req.Action == HomeworkLiveActions.ApplyLiveMatches && req.Payload is { } payload)
                {
                    HomeworkExternalMatchApplyResult? res = null;
                    ws.ApplyExternalMutation("WorkBuddy 实时匹配", b =>
                    {
                        res = HomeworkExternalSyncApplicator.ApplyAiMatches(b, payload, req.AutoPairContinuation);
                    });
                    if (res?.HighlightPageId is { } hid) ws.FocusPageAndQuestion(hid);
                    vm.SaveBatchSnapshotImmediate(ws.Batch);
                    return new HomeworkLiveResponse(true, "applied_live", "已实时入栈", new JsonObject
                    {
                        ["saved"] = true,
                        ["appliedInLiveWindow"] = true,
                        ["recordedInUndoStack"] = true,
                        ["appliedCount"] = res!.AppliedCount,
                        ["matchedCount"] = res.MatchedCount,
                        ["suggestedCount"] = res.SuggestedCount,
                        ["remainingUnmatchedPages"] = ws.Batch.UnmatchedCount,
                    });
                }

                return new HomeworkLiveResponse(false, "unsupported", "unsupported");
            }
            finally
            {
                uiGate.Release();
            }
        }, pipeName);
        server.Start();

        var liveEnv = new TeachCraftMcpEnvironment(
            _batchesDir,
            _templatesDir,
            _scanPrefsPath,
            new NamedPipeHomeworkLiveClient(pipeName, allowAutoLaunch: false));

        // 1) 调用视觉调度入口：打开软件并进入目标批次，同时提示无需临时目录、改用内存看页 + 流式写回
        var startResp = await CallToolAsync(liveEnv, "homework_visual_ai_match", new
        {
            batchId = batch.Id.ToString(),
        });
        Assert.False(startResp["result"]!["isError"]!.GetValue<bool>());
        var startPayload = JsonNode.Parse(startResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.False(startPayload["executedInApp"]!.GetValue<bool>());
        Assert.Equal("workbuddy_live_visual", startPayload["mode"]!.GetValue<string>());
        Assert.True(startPayload["liveUiConnected"]!.GetValue<bool>());
        Assert.True(startPayload["workflow"]!["doNotCopyFilesToTempDir"]!.GetValue<bool>());
        Assert.NotNull(vm.Workspace);
        Assert.Equal(batch.Id, vm.Workspace!.Batch.Id);

        // 2) SubAgent 通过 homework_inspect_live_page 看第 2 页：内存返回 PNG 块、磁盘零临时文件、画布实时选中第 2 页
        var inspectResp = await CallToolAsync(liveEnv, "homework_inspect_live_page", new
        {
            batchId = batch.Id.ToString(),
            pageId = pages[1].Id.ToString(),
            mode = "matchRegion",
            workerId = "W1",
            statusText = "正在软件画布核对第2页",
        });
        Assert.False(inspectResp["result"]!["isError"]!.GetValue<bool>());
        var contentArr = inspectResp["result"]!["content"]!.AsArray();
        Assert.Equal(2, contentArr.Count);
        var inspectMeta = JsonNode.Parse(contentArr[0]!["text"]!.GetValue<string>())!;
        Assert.True(inspectMeta["liveUiFocused"]!.GetValue<bool>());
        Assert.Equal(0, inspectMeta["tempFilesCreated"]!.GetValue<int>());
        Assert.Equal("image", contentArr[1]!["type"]!.GetValue<string>());
        Assert.Equal("image/png", contentArr[1]!["mimeType"]!.GetValue<string>());
        var pngBytes = Convert.FromBase64String(contentArr[1]!["data"]!.GetValue<string>());
        Assert.True(pngBytes.Length > 100);
        Assert.Equal(pages[1].Id, vm.Workspace.SelectedPage?.Id);
        Assert.Contains(vm.Workspace.ExternalSyncWorkers, w => w.WorkerId == "W1");

        // 3) 流式逐页写入：直接通过 NamedPipe 注入运行中工作区并进入撤销栈！
        var applyResp = await CallToolAsync(liveEnv, "homework_apply_ai_matches", new
        {
            batchId = batch.Id.ToString(),
            keepRunning = false,
            matches = new object[]
            {
                new { pageId = pages[1].Id.ToString(), studentId = s1.Id.ToString(), status = "Matched", reason = "实时识别苏晚晴" },
            },
        });
        Assert.False(applyResp["result"]!["isError"]!.GetValue<bool>());
        var applyPayload = JsonNode.Parse(applyResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.True(applyPayload["appliedInLiveWindow"]!.GetValue<bool>());
        Assert.True(applyPayload["recordedInUndoStack"]!.GetValue<bool>());
        Assert.Equal(s1.Id, vm.Workspace.Batch.Pages.Single(p => p.Id == pages[1].Id).StudentId);
        Assert.True(vm.Workspace.CanUndo);

        // 4) 老师按一键撤销可完整回退刚才 SubAgent 写入的那页！
        vm.Workspace.Undo();
        Assert.Null(vm.Workspace.Batch.Pages.Single(p => p.Id == pages[1].Id).StudentId);

        _ = s2;
        vm.BackToHome();
        vm.DisposeCaches();
    }

    [Fact]
    public async Task VisualAiMatch_WhenBuiltinConfigured_TriggersBuiltinEngineDirectlyInsideApp()
    {
        var (batch, s1, _, _, _) = SeedFixture();
        var store = new FileHomeworkBatchStore(_batchesDir);
        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        var pipeName = "teachcraft-builtin-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeHomeworkLiveServer(async (req, ct) =>
        {
            var ws = vm.OpenBatchByIdOrName(req.BatchId, req.BatchName)!;
            if (req.Action == HomeworkLiveActions.OpenBatch)
            {
                return new HomeworkLiveResponse(true, "ok", "已打开", new JsonObject
                {
                    ["isHomeworkOpen"] = true,
                    ["hasAiMatchConfigured"] = true,
                    ["matchRegionSet"] = ws.Batch.MatchRegion is { IsUsable: true },
                });
            }

            if (req.Action == HomeworkLiveActions.TriggerBuiltinMatching)
            {
                var reader = new FakeBuiltinMatchReader(s1.Name, s1.Number);
                var settings = new HomeworkGradingSettings(
                    Enabled: false, AiMatchingEnabled: true,
                    BaseUrl: "https://builtin.example.test/v1", Model: "builtin-v1", ApiKey: "sk-test", MaxParallelism: 2);
                await ws.RunAiMatchingAsync(reader, settings, null, ct);
                vm.SaveBatchSnapshotImmediate(ws.Batch);
                return new HomeworkLiveResponse(true, "builtin_completed", "已在软件内置引擎完成匹配", new JsonObject
                {
                    ["executedInApp"] = true,
                    ["matchedCount"] = ws.Batch.Pages.Count(p => p.StudentId is not null),
                    ["suggestedCount"] = ws.PendingAiMatchSuggestionCount,
                    ["unmatchedCount"] = ws.Batch.UnmatchedCount,
                });
            }

            return new HomeworkLiveResponse(false, "unsupported", "unsupported");
        }, pipeName);
        server.Start();

        var liveEnv = new TeachCraftMcpEnvironment(
            _batchesDir,
            _templatesDir,
            _scanPrefsPath,
            new NamedPipeHomeworkLiveClient(pipeName, allowAutoLaunch: false));

        var resp = await CallToolAsync(liveEnv, "homework_visual_ai_match", new
        {
            batchId = batch.Id.ToString(),
        });
        Assert.False(resp["result"]!["isError"]!.GetValue<bool>());
        var json = JsonNode.Parse(resp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.True(json["executedInApp"]!.GetValue<bool>());
        Assert.Equal("software_builtin", json["mode"]!.GetValue<string>());
        Assert.Equal(2, json["result"]!["matchedCount"]!.GetValue<int>()); // s1 应交 2 页上限

        vm.BackToHome();
        vm.DisposeCaches();
    }
}
