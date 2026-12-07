using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using Homework.Core.Scanning;
using SkiaSharp;
using TeachCraft.Core.Tools;
using TeachCraft.Mcp;

namespace TeachCraft.Tests;

/// <summary>
/// WorkBuddy / MCP 本地接入测试：
/// 1) Stdio JSON-RPC 2.0 协议生命周期（initialize / notifications/initialized 无回包 / ping / tools/list / tools/call / 错误码）；
/// 2) 全部 8 个工具端到端功能、脱敏开关（includeStudentNames=false）、扫描收件原子投递与 14 件工具调度；
/// 3) 真实启动编译出的 TeachCraft.exe --mcp 子进程验证 WinExe 在重定向管道上可用且不触发单实例冲突。
/// </summary>
public sealed class TeachCraftMcpTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "McpTests", Guid.NewGuid().ToString("N"));
    private readonly string _batchesDir;
    private readonly string _templatesDir;
    private readonly string _scanPrefsPath;
    private readonly string _inboxDir;

    public TeachCraftMcpTests()
    {
        Directory.CreateDirectory(_root);
        _batchesDir = Path.Combine(_root, "batches");
        _templatesDir = Path.Combine(_root, "grading");
        _scanPrefsPath = Path.Combine(_root, "scan-task.json");
        _inboxDir = Path.Combine(_root, "inbox");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private TeachCraftMcpEnvironment Env() => new(_batchesDir, _templatesDir, _scanPrefsPath);

    private string NewPng(string name, int width = 240, int height = 320)
    {
        var path = Path.Combine(_root, name + ".png");
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.White);
        using var stream = File.Create(path);
        Assert.True(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private void SeedSampleBatchAndTemplate(out HomeworkBatch batch, out GradingTemplate template)
    {
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        var s3 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "03", "许砚");

        batch = HomeworkBatch.Create("周测一");
        batch.LoadRoster([cls], [s1, s2, s3]);
        batch.SetExpectedPages(2);

        Assert.True(batch.TryAddPage(NewPng("p1"), HomeworkPageKind.Image, 1, "h1", 240, 320, out var p1, out _));
        Assert.True(batch.TryAddPage(NewPng("p2"), HomeworkPageKind.Image, 1, "h2", 240, 320, out var p2, out _));
        Assert.True(batch.TryAddPage(NewPng("p3"), HomeworkPageKind.Image, 1, "h3", 240, 320, out var p3, out _));
        Assert.True(batch.TryAddPage(NewPng("p4"), HomeworkPageKind.Image, 1, "h4", 240, 320, out var p4, out _));

        // 苏晚晴交齐 2 页，陈屿少 1 页且其中 1 页是待确认 AI 匹配建议，许砚缺交，p4 未匹配。
        batch.Match(p1!.Id, s1.Id);
        batch.Match(p2!.Id, s1.Id);
        batch.Match(p3!.Id, s2.Id);
        batch.SetMatchSuggestion(p3.Id, new PageMatchSuggestion(true, "AI 读到『陈?』，请确认。"));
        _ = p4;

        var rect = new NormalizedRect(0.1d, 0.1d, 0.4d, 0.2d);
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = new(GradingVerdict.Correct, "A", "A", null, 0.98, "正确", "fake", DateTimeOffset.UtcNow, rect, 5d, ShowScore: true),
            ["2"] = new(GradingVerdict.Incorrect, "C", "B", null, 0.90, "符号错", "fake", DateTimeOffset.UtcNow, rect, 5d, ShowScore: true),
        });
        batch.SetGrading(p3.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = new(GradingVerdict.Correct, "A", "A", null, 0.95, "正确", "fake", DateTimeOffset.UtcNow, rect, 5d, ShowScore: true),
            ["2"] = new(GradingVerdict.Partial, "过程缺步", "完整推导", "漏关键步骤", 0.68, "部分对", "fake", DateTimeOffset.UtcNow, rect, 5d, Unstable: true, NeedsManualReview: true, ShowScore: true),
        });

        template = new GradingTemplate(
            Guid.NewGuid(),
            "周测一模板",
            240, 320,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points,
            [
                new GradingQuestion("1", "选择题1", rect, "A", 5d),
                new GradingQuestion("2", "填空题2", rect, "B", 5d),
            ]);

        new FileHomeworkBatchStore(_batchesDir).Save(batch.Snapshot(DateTimeOffset.Now));
        new FileGradingTemplateStore(_templatesDir).Save(template);
    }

    private static async Task<List<JsonObject>> RunSessionAsync(
        TeachCraftMcpEnvironment env, params string[] lines)
    {
        var server = new McpStdioServer(TeachCraftMcpTools.BuildAll(env));
        var input = new StringReader(string.Join('\n', lines) + '\n');
        var output = new StringWriter();
        await server.RunAsync(input, output);

        return output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .ToList();
    }

    // ----------------------------- 协议与工具列表 -----------------------------

    [Fact]
    public async Task Protocol_InitializeNotificationsPingAndErrorCodes()
    {
        var responses = await RunSessionAsync(
            Env(),
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","clientInfo":{"name":"workbuddy","version":"1.0"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":4,"method":"unknown/method"}""",
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"missing_tool","arguments":{}}}""",
            "{not valid json");

        // notifications/initialized 无 id，绝对不能输出响应 -> 共 6 条响应。
        Assert.Equal(6, responses.Count);

        var init = responses[0]["result"]!.AsObject();
        Assert.Equal("2025-03-26", init["protocolVersion"]!.GetValue<string>());
        Assert.Equal("teachcraft-workbuddy", init["serverInfo"]!["name"]!.GetValue<string>());
        var instructions = init["instructions"]!.GetValue<string>();
        Assert.Contains("姓名匹配", instructions, StringComparison.Ordinal);
        Assert.Contains("AI 批改", instructions, StringComparison.Ordinal);
        Assert.Contains("最多子代理", instructions, StringComparison.Ordinal);
        Assert.Contains("确认是否继续", instructions, StringComparison.Ordinal);
        Assert.Contains("WorkBuddy 设置 > 智能体", instructions, StringComparison.Ordinal);
        Assert.Contains("智能体团队管理", instructions, StringComparison.Ordinal);
        Assert.Contains("homework_apply_ai_matches", instructions, StringComparison.Ordinal);

        Assert.NotNull(responses[1]["result"]); // ping
        var toolArray = responses[2]["result"]!["tools"]!.AsArray();
        var tools = toolArray
            .Select(t => t!["name"]!.GetValue<string>())
            .ToList();
        var reportTool = toolArray.First(t => t!["name"]!.GetValue<string>() == "homework_get_batch_report")!;
        Assert.Contains("智能体团队管理", reportTool["description"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("teachcraft_overview", tools);
        Assert.Contains("homework_list_batches", tools);
        Assert.Contains("homework_get_batch_report", tools);
        Assert.Contains("homework_visual_ai_match", tools);
        Assert.Contains("homework_visual_ai_grade", tools);
        Assert.Contains("homework_inspect_live_page", tools);
        Assert.Contains("homework_get_batch_details", tools);
        Assert.Contains("homework_prepare_page_crops", tools);
        Assert.Contains("homework_report_external_progress", tools);
        Assert.Contains("homework_apply_ai_matches", tools);
        Assert.Contains("homework_apply_ai_gradings", tools);
        Assert.Contains("homework_scan_inbox_status", tools);
        Assert.Contains("homework_deliver_to_scan_inbox", tools);
        Assert.Contains("homework_create_fillin_sheet", tools);
        Assert.Contains("homework_export_batch", tools);
        Assert.Contains("teachcraft_run_tool", tools);

        Assert.Equal(-32601, responses[3]["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32602, responses[4]["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32700, responses[5]["error"]!["code"]!.GetValue<int>());
    }

    // ----------------------------- 业务工具端到端 -----------------------------

    private static string ToolCall(int id, string name, object arguments) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = System.Text.Json.JsonSerializer.SerializeToNode(arguments),
            },
        }.ToJsonString();

    [Fact]
    public async Task Tools_OverviewListAndBatchReport_ReturnAccurateAnalyticsAndRespectRedaction()
    {
        SeedSampleBatchAndTemplate(out var batch, out _);
        Assert.True(new ScanTaskPreferencesStore(_scanPrefsPath).TrySave(
            new ScanTaskPreferences { InboxFolder = _inboxDir }));

        var responses = await RunSessionAsync(
            Env(),
            ToolCall(1, "teachcraft_overview", new { }),
            ToolCall(2, "homework_list_batches", new { }),
            ToolCall(3, "homework_get_batch_report", new { batchId = batch.Id.ToString(), includeStudentNames = true }),
            ToolCall(4, "homework_get_batch_report", new { batchName = "周测一", includeStudentNames = false }));

        // Overview
        Assert.False(responses[0]["result"]!["isError"]!.GetValue<bool>());
        var overview = JsonNode.Parse(responses[0]["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(1, overview["savedBatchCount"]!.GetValue<int>());
        Assert.Equal(1, overview["gradingTemplateCount"]!.GetValue<int>());

        // ListBatches：不含个人姓名
        var listText = responses[1]["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.DoesNotContain("苏晚晴", listText, StringComparison.Ordinal);
        var listJson = JsonNode.Parse(listText)!;
        var b0 = listJson["batches"]![0]!;
        Assert.Equal("周测一", b0["name"]!.GetValue<string>());
        Assert.Equal(4, b0["pageCount"]!.GetValue<int>());
        Assert.Equal(3, b0["matchedPageCount"]!.GetValue<int>());
        Assert.Equal(1, b0["unmatchedPageCount"]!.GetValue<int>());
        Assert.Equal(1, b0["pendingAiSuggestionCount"]!.GetValue<int>());

        // Full Report
        var fullReport = JsonNode.Parse(responses[2]["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal("周测一模板", fullReport["batch"]!["templateName"]!.GetValue<string>());
        Assert.Equal(1, fullReport["submissionSummary"]!["completeStudentCount"]!.GetValue<int>());
        Assert.Equal(1, fullReport["submissionSummary"]!["incompleteStudentCount"]!.GetValue<int>());
        Assert.Equal(1, fullReport["submissionSummary"]!["missingStudentCount"]!.GetValue<int>());
        Assert.Equal("许砚", fullReport["submissionSummary"]!["missingStudents"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("陈屿", fullReport["submissionSummary"]!["incompleteStudents"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("填空题2", fullReport["questionBreakdown"]![1]!["label"]!.GetValue<string>());
        Assert.Equal(1, fullReport["questionBreakdown"]![1]!["manualReviewCount"]!.GetValue<int>());

        // Redacted Report：不得泄露学生姓名
        var redactedText = responses[3]["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.DoesNotContain("苏晚晴", redactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("陈屿", redactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("许砚", redactedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tools_ScanInboxDelivery_CopiesSafelyPreservesOriginalsAndHandlesCollisions()
    {
        Assert.True(new ScanTaskPreferencesStore(_scanPrefsPath).TrySave(
            new ScanTaskPreferences { InboxFolder = _inboxDir }));
        var srcPng = NewPng("homework-scan");
        var unsupportedTxt = Path.Combine(_root, "notes.txt");
        File.WriteAllText(unsupportedTxt, "ignore");

        var responses = await RunSessionAsync(
            Env(),
            ToolCall(1, "homework_deliver_to_scan_inbox", new { filePaths = new[] { srcPng, unsupportedTxt } }),
            ToolCall(2, "homework_deliver_to_scan_inbox", new { filePaths = new[] { srcPng } }),
            ToolCall(3, "homework_scan_inbox_status", new { }));

        var r1 = JsonNode.Parse(responses[0]["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(1, r1["deliveredCount"]!.GetValue<int>());
        Assert.Equal(1, r1["skippedCount"]!.GetValue<int>());
        Assert.True(File.Exists(srcPng)); // 源文件绝不被删除或移动

        var r2 = JsonNode.Parse(responses[1]["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(1, r2["deliveredCount"]!.GetValue<int>());
        var dest2 = r2["delivered"]![0]!["destination"]!.GetValue<string>();
        Assert.EndsWith("homework-scan_2.png", dest2, StringComparison.OrdinalIgnoreCase);

        var status = JsonNode.Parse(responses[2]["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(2, status["waitingFileCount"]!.GetValue<int>());
    }

    [Fact]
    public async Task Tools_CreateFillInSheetExportBatchAndRunTool_ExecuteCleanly()
    {
        SeedSampleBatchAndTemplate(out var batch, out _);
        var sheetPath = Path.Combine(_root, "sheets", "card.png");
        var exportDir = Path.Combine(_root, "exported");
        var resizedPath = Path.Combine(_root, "resized.jpg");
        var sampleInput = NewPng("source-tool", 400, 300);

        var r = await RunSessionAsync(
            Env(),
            ToolCall(1, "homework_create_fillin_sheet", new { outputPath = sheetPath, columns = 4, title = "八年级周测", format = "png" }),
            ToolCall(2, "homework_create_fillin_sheet", new { outputPath = sheetPath, columns = 4, format = "png", overwrite = false }),
            ToolCall(3, "homework_export_batch", new { batchId = batch.Id.ToString(), outputDirectory = exportDir, mode = "ArchiveWithIndex" }),
            ToolCall(4, "teachcraft_run_tool", new { kind = "ImageResize", inputs = new[] { sampleInput }, output = resizedPath, width = 200, keepAspect = true }));

        // 1) A4 填涂卡
        Assert.False(r[0]["result"]!["isError"]!.GetValue<bool>());
        Assert.True(File.Exists(sheetPath));
        var sheetRes = JsonNode.Parse(r[0]["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(2480, sheetRes["pixelWidth"]!.GetValue<int>());
        Assert.Equal(3508, sheetRes["pixelHeight"]!.GetValue<int>());

        // 2) 默认不覆盖已存在文件
        Assert.True(r[1]["result"]!["isError"]!.GetValue<bool>());

        // 3) 导出批次（ArchiveWithIndex）
        Assert.False(r[2]["result"]!["isError"]!.GetValue<bool>());
        var expRes = JsonNode.Parse(r[2]["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(4, expRes["filesWritten"]!.GetValue<int>()); // 3 张已匹配页 + 1 份索引表
        Assert.Equal(2, expRes["studentsWritten"]!.GetValue<int>());
        Assert.True(File.Exists(expRes["indexPath"]!.GetValue<string>()));

        // 4) 14 件工具调用
        Assert.False(r[3]["result"]!["isError"]!.GetValue<bool>());
        Assert.True(File.Exists(resizedPath));
    }

    // ----------------------------- 真实子进程 Stdio 验证 -----------------------------

    [Fact]
    public async Task RealSubprocess_TeachCraftMcpFlag_ServesStdioCleanlyWithoutOpeningWindow()
    {
        Directory.CreateDirectory(_batchesDir);
        Directory.CreateDirectory(_templatesDir);
        Assert.True(new ScanTaskPreferencesStore(_scanPrefsPath).TrySave(
            new ScanTaskPreferences { InboxFolder = _inboxDir }));

        var exePath = Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "TeachCraft.exe" : "TeachCraft");
        Assert.True(File.Exists(exePath), $"找不到可执行文件：{exePath}");

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        psi.ArgumentList.Add("--mcp");
        psi.ArgumentList.Add("--batches-dir");
        psi.ArgumentList.Add(_batchesDir);
        psi.ArgumentList.Add("--templates-dir");
        psi.ArgumentList.Add(_templatesDir);
        psi.ArgumentList.Add("--scan-prefs");
        psi.ArgumentList.Add(_scanPrefsPath);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 TeachCraft --mcp 子进程。");

        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""");
        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"teachcraft_overview","arguments":{}}}""");
        await process.StandardInput.FlushAsync();
        process.StandardInput.Close();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
        await process.WaitForExitAsync(cts.Token);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.Equal(0, process.ExitCode);
        Assert.True(string.IsNullOrEmpty(stderr), $"Stdio MCP 模式 stderr 不应输出杂音：{stderr}");

        var outLines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, outLines.Length);
        Assert.False(outLines[0].StartsWith('\uFEFF'), "stdout 首行不能带 UTF-8 BOM");

        var init = JsonNode.Parse(outLines[0])!;
        Assert.Equal("teachcraft-workbuddy", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        var overview = JsonNode.Parse(JsonNode.Parse(outLines[1])!["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal("知微 · TeachCraft", overview["product"]!.GetValue<string>());
    }

    // ----------------------------- WorkBuddy 集成包完整性 -----------------------------

    [Fact]
    public void WorkBuddyIntegrationAssets_ExistWithSkillAndConfig()
    {
        var skill = RepoRoot.Read(Path.Combine("integrations", "workbuddy", "teachcraft-assistant", "SKILL.md"));
        var config = RepoRoot.Read(Path.Combine("integrations", "workbuddy", "mcp-config.example.json"));
        var readme = RepoRoot.Read(Path.Combine("integrations", "workbuddy", "README.md"));

        Assert.Contains("teachcraft-assistant", skill, StringComparison.Ordinal);
        Assert.Contains("--mcp", config, StringComparison.Ordinal);
        Assert.Contains("--mcp", readme, StringComparison.Ordinal);
        foreach (var tool in TeachCraftMcpTools.BuildAll(Env()))
            Assert.Contains(tool.Name, readme, StringComparison.Ordinal);
    }
}
