using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using SkiaSharp;
using TeachCraft.Shared;

namespace TeachCraft.Mcp;

/// <summary>
/// WorkBuddy / MCP 与「辑册 · WorkFolio」深度协同处理器：
/// 1) 优先通过本地 Live NamedPipe IPC 拉起并操控运行中的「辑册」窗口（<c>homework_visual_ai_match</c> / <c>homework_visual_ai_grade</c>）；
/// 2) 需 WorkBuddy 子代理视觉识读时，使用 <c>homework_inspect_live_page</c> 同步切页画布并纯内存内联返回 PNG 图像块（零临时目录落盘）；
/// 3) 通过 <c>homework_apply_ai_matches</c> / <c>homework_apply_ai_gradings</c> 直接实时写入在屏工作区（进撤销栈）或在离线时持久化快照与进度信号。
/// </summary>
internal static class TeachCraftMcpHomeworkSync
{
    public static McpToolCallResult RunGetBatchDetails(TeachCraftMcpEnvironment env, JsonObject args)
    {
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        HomeworkBatch? batch;
        try
        {
            batch = TeachCraftMcpTools.ResolveBatch(
                batchStore,
                TeachCraftMcpTools.GetString(args, "batchId"),
                TeachCraftMcpTools.GetString(args, "batchName"));
        }
        catch (HomeworkException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }

        if (batch is null)
            return McpToolCallResult.Fail("找不到指定的作业批次（请先确认批次名称或编号，或确认本机已有保存的作业归档）。");

        var onlyUnmatched = TeachCraftMcpTools.GetBool(args, "onlyUnmatched") ?? false;
        var includeGradingDetails = TeachCraftMcpTools.GetBool(args, "includeGradingDetails") ?? false;
        return McpToolCallResult.Json(BuildBatchDetailsObject(batch, env, onlyUnmatched, includeGradingDetails));
    }

    public static async Task<McpToolCallResult> RunVisualAiMatchAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token, McpActivityTracker? tracker = null)
    {
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        HomeworkBatch? batch;
        try
        {
            batch = TeachCraftMcpTools.ResolveBatch(
                batchStore,
                TeachCraftMcpTools.GetString(args, "batchId"),
                TeachCraftMcpTools.GetString(args, "batchName"));
        }
        catch (HomeworkException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }

        if (batch is null)
            return McpToolCallResult.Fail("找不到指定的作业批次。");

        var useBuiltin = TeachCraftMcpTools.GetBool(args, "useBuiltinWhenAvailable") ?? true;
        var autoPair = TeachCraftMcpTools.GetBool(args, "autoPairContinuation") ?? false;
        var bringToFront = TeachCraftMcpTools.GetBool(args, "bringToFront") ?? true;
        var liveClient = env.ResolveLiveClient();

        var openResp = await liveClient.TrySendAsync(
            new HomeworkLiveRequest(
                Action: HomeworkLiveActions.OpenBatch,
                BatchId: batch.Id,
                BatchName: batch.Name,
                BringToFront: bringToFront),
            token).ConfigureAwait(false);

        var liveUiConnected = openResp is { Ok: true };
        var builtinAvailable = liveUiConnected
            && (openResp!.Data?["hasAiMatchConfigured"]?.GetValue<bool>() ?? false)
            && (openResp.Data?["matchRegionSet"]?.GetValue<bool>() ?? false);

        if (useBuiltin && builtinAvailable)
        {
            tracker?.PublishCustom(
                batchId: batch.Id,
                action: "match-progress",
                phase: "matching",
                stepTitle: "已切入软件原生可视化 AI 匹配",
                summaryText: $"正在知微「辑册」窗口内直接执行「{batch.Name}」AI 匹配…",
                focusLabel: batch.Name,
                toolName: "homework_visual_ai_match",
                isRunning: true,
                completedCount: 0,
                totalCount: Math.Max(1, batch.UnmatchedCount));

            var builtinResp = await liveClient.TrySendAsync(
                new HomeworkLiveRequest(
                    Action: HomeworkLiveActions.TriggerBuiltinMatching,
                    BatchId: batch.Id,
                    BatchName: batch.Name,
                    BringToFront: bringToFront,
                    AutoPairContinuation: autoPair),
                token).ConfigureAwait(false);

            if (builtinResp is { Ok: true })
            {
                tracker?.PublishCustom(
                    batchId: batch.Id,
                    action: "match",
                    phase: "done",
                    stepTitle: "软件内置 AI 匹配已完成",
                    summaryText: builtinResp.Message ?? $"「{batch.Name}」已在辑册窗口完成匹配。",
                    focusLabel: batch.Name,
                    toolName: "homework_visual_ai_match",
                    isRunning: false,
                    matchedCount: builtinResp.Data?["matchedCount"]?.GetValue<int>() ?? 0,
                    suggestedCount: builtinResp.Data?["suggestedCount"]?.GetValue<int>() ?? 0,
                    unmatchedCount: builtinResp.Data?["unmatchedCount"]?.GetValue<int>() ?? 0);

                return McpToolCallResult.Json(new
                {
                    executedInApp = true,
                    mode = "software_builtin",
                    liveUiConnected = true,
                    code = builtinResp.Code,
                    message = builtinResp.Message,
                    result = builtinResp.Data,
                });
            }
        }

        // 若当前无法直接运行软件内置引擎（如软件尚未配置 API 或尚未框选姓名区），切换到 WorkBuddy 实时联动视觉模式：
        // 禁止复制任何 PNG 到临时目录，子代理必须通过 homework_inspect_live_page 在内存里取图并同步定位软件页面。
        var details = BuildBatchDetailsObject(batch, env, onlyUnmatched: true, includeGradingDetails: false);
        var builtinReason = !liveUiConnected
            ? "未检测到正在运行的知微桌面端窗口，已保留本机实时同步。"
            : !(openResp!.Data?["hasAiMatchConfigured"]?.GetValue<bool>() ?? false)
                ? "软件「批改设置」未配置或未开启 AI 匹配接口，将由 WorkBuddy 并行子代理通过软件画布联动完成。"
                : !(openResp.Data?["matchRegionSet"]?.GetValue<bool>() ?? false)
                    ? "当前批次尚未框选姓名匹配区域，将由 WorkBuddy 子代理通过软件实时联动模式整页识读并自动补充 MatchRegion。"
                    : "已切换为 WorkBuddy 实时视觉联动模式。";

        return McpToolCallResult.Json(new
        {
            executedInApp = false,
            mode = "workbuddy_live_visual",
            liveUiConnected,
            builtinNotUsedReason = builtinReason,
            workflow = new
            {
                doNotCopyFilesToTempDir = true,
                inspectTool = "homework_inspect_live_page",
                commitTool = "homework_apply_ai_matches",
                instruction = "请按最多子代理并行拆分页 GUID；每个子代理禁止复制图片到临时目录，必须直接调用 homework_inspect_live_page（每次 1–3 页）同步切换软件窗口当前页并在内存获得 PNG，识别姓名/学号后立即调用 homework_apply_ai_matches（流式阶段传 keepRunning:true，最后一批传 keepRunning:false）实时写入软件撤销栈。",
            },
            details,
        });
    }

    public static async Task<McpToolCallResult> RunVisualAiGradeAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token, McpActivityTracker? tracker = null)
    {
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        HomeworkBatch? batch;
        try
        {
            batch = TeachCraftMcpTools.ResolveBatch(
                batchStore,
                TeachCraftMcpTools.GetString(args, "batchId"),
                TeachCraftMcpTools.GetString(args, "batchName"));
        }
        catch (HomeworkException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }

        if (batch is null)
            return McpToolCallResult.Fail("找不到指定的作业批次。");

        var useBuiltin = TeachCraftMcpTools.GetBool(args, "useBuiltinWhenAvailable") ?? true;
        var bringToFront = TeachCraftMcpTools.GetBool(args, "bringToFront") ?? true;
        var templateIdRaw = TeachCraftMcpTools.GetString(args, "templateId");
        Guid? templateId = Guid.TryParse(templateIdRaw, out var tid) ? tid : null;
        var liveClient = env.ResolveLiveClient();

        var openResp = await liveClient.TrySendAsync(
            new HomeworkLiveRequest(
                Action: HomeworkLiveActions.OpenBatch,
                BatchId: batch.Id,
                BatchName: batch.Name,
                TemplateId: templateId,
                BringToFront: bringToFront),
            token).ConfigureAwait(false);

        var liveUiConnected = openResp is { Ok: true };
        var builtinAvailable = liveUiConnected
            && (openResp!.Data?["hasAiGradeConfigured"]?.GetValue<bool>() ?? false);

        var templateStore = new FileGradingTemplateStore(env.TemplatesDirectory);
        var template = TeachCraftMcpTools.ResolveTemplate(templateStore, batch, templateIdRaw);
        var settingsStore = new FileHomeworkGradingSettingsStore(Path.GetDirectoryName(env.BatchesDirectory));
        var currentSettings = settingsStore.Load();
        var (effectivePolicy, effectiveStyle, hasPrefOverride) = MergeAnnotationOverrides(
            args,
            template?.Policy ?? currentSettings.DefaultPolicy ?? GradingPolicy.Default,
            template?.MarkStyle ?? currentSettings.DefaultMarkStyle ?? GradingMarkStyle.Default);

        if (hasPrefOverride)
        {
            if (template is not null)
            {
                templateStore.Save(template with { Policy = effectivePolicy, MarkStyle = effectiveStyle });
            }
            if (TeachCraftMcpTools.GetBool(args, "savePreferencesAsDefault") == true || template is null)
            {
                settingsStore.TrySave(currentSettings with { DefaultPolicy = effectivePolicy, DefaultMarkStyle = effectiveStyle });
            }
        }

        if (useBuiltin && builtinAvailable)
        {
            tracker?.PublishCustom(
                batchId: batch.Id,
                action: "grade-progress",
                phase: "grading",
                stepTitle: "已切入软件原生可视化 AI 批改",
                summaryText: $"正在知微「辑册」窗口内直接执行「{batch.Name}」AI 批改…",
                focusLabel: batch.Name,
                toolName: "homework_visual_ai_grade",
                isRunning: true,
                completedCount: 0,
                totalCount: Math.Max(1, batch.Pages.Count));

            var builtinResp = await liveClient.TrySendAsync(
                new HomeworkLiveRequest(
                    Action: HomeworkLiveActions.TriggerBuiltinGrading,
                    BatchId: batch.Id,
                    BatchName: batch.Name,
                    TemplateId: templateId,
                    BringToFront: bringToFront),
                token).ConfigureAwait(false);

            if (builtinResp is { Ok: true })
            {
                tracker?.PublishCustom(
                    batchId: batch.Id,
                    action: "grade",
                    phase: "done",
                    stepTitle: "软件内置 AI 批改已完成",
                    summaryText: builtinResp.Message ?? $"「{batch.Name}」已在辑册窗口完成批改。",
                    focusLabel: batch.Name,
                    toolName: "homework_visual_ai_grade",
                    isRunning: false,
                    gradedCount: batch.Pages.Count);

                return McpToolCallResult.Json(new
                {
                    executedInApp = true,
                    mode = "software_builtin",
                    liveUiConnected = true,
                    code = builtinResp.Code,
                    message = builtinResp.Message,
                    result = builtinResp.Data,
                });
            }
        }

        var details = BuildBatchDetailsObject(batch, env, onlyUnmatched: false, includeGradingDetails: true);
        return McpToolCallResult.Json(new
        {
            executedInApp = false,
            mode = "workbuddy_live_visual",
            liveUiConnected,
            currentGradingPreferences = new
            {
                policy = effectivePolicy,
                policySummary = effectivePolicy.Summary(),
                markStyle = effectiveStyle,
                markStyleSummary = effectiveStyle.Summary(),
            },
            askUserBeforeGrading = new
            {
                requiredIfUnspecified = true,
                questions = new[]
                {
                    "解答题批改方式：按步骤批（ByStep）还是按答案批（ByAnswer）？",
                    "客观题错题标记：仅批对错（VerdictOnly）还是标正确答案（ShowCorrectAnswer）？",
                    "解答题错题标记：仅批对错 / 标错因分析 / 标步骤得分明细 / 标正确答案？",
                    "留痕给分：不标分数（None）、强调得分如 +5（EarnedPoints）还是强调扣分如 -5（DeductedPoints）？",
                    "结果展示制式：分数制（Score）、得分率（Rate）、等级制（Grade）还是不展示（None）？",
                    "对错样式与日期：保持默认（绿/橙/红）、传统全红笔（ClassicRed）或其他配色？是否标注批改日期？",
                },
                hint = "若用户尚未指定以上留痕与批改配置，请先简短询问用户（用户说「按默认 / 常用设置」即可直接沿用 currentGradingPreferences）；确认后再在 homework_apply_ai_gradings 中一并传入。",
            },
            workflow = new
            {
                doNotCopyFilesToTempDir = true,
                inspectTool = "homework_inspect_live_page",
                commitTool = "homework_apply_ai_gradings",
                instruction = "禁止复制图片到临时目录！请并行子代理直接调用 homework_inspect_live_page(mode:\"templateQuestions\" 或 \"fullPage\") 在内存获图并实时切换软件当前页。若作业为答题卡模式（workMode:\"AnswerCard\"），务必同时核对返回的 referencePaperImages（原卷参考图：看懂题干/选项/几何图/电路图/图像/表格，绝不当作学生作答）以及 paperContext / questionLabel / standardAnswer / rubric，再对照学生答题卡截图判定。识别后立即调用 homework_apply_ai_gradings 写入当前软件画布与撤销栈（同时尽量传入 cropAnswerRect 或 answerRect 定位学生答案，并按所选批改策略填写 errorReason / stepBreakdown / expectedAnswer / maxScore）。",
            },
            details,
        });
    }

    public static async Task<McpToolCallResult> RunInspectLivePageAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token, McpActivityTracker? tracker = null)
    {
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        HomeworkBatch? batch;
        try
        {
            batch = TeachCraftMcpTools.ResolveBatch(
                batchStore,
                TeachCraftMcpTools.GetString(args, "batchId"),
                TeachCraftMcpTools.GetString(args, "batchName"));
        }
        catch (HomeworkException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }

        if (batch is null)
            return McpToolCallResult.Fail("找不到指定的作业批次。");

        var requestedMode = (TeachCraftMcpTools.GetString(args, "mode") ?? "matchRegion").Trim();
        if (!string.Equals(requestedMode, "matchRegion", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(requestedMode, "fullPage", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(requestedMode, "templateQuestions", StringComparison.OrdinalIgnoreCase))
        {
            return McpToolCallResult.Fail("mode 仅支持 matchRegion、fullPage 或 templateQuestions。");
        }

        var effectiveMode = requestedMode;
        string? modeFallbackNote = null;
        if (string.Equals(requestedMode, "matchRegion", StringComparison.OrdinalIgnoreCase) &&
            (batch.MatchRegion is not { } || !batch.MatchRegion.IsUsable))
        {
            effectiveMode = "fullPage";
            modeFallbackNote = "尚未框选 MatchRegion，已自动转为整页视图以便辨认姓名并返回建议 matchRegion。";
        }

        GradingTemplate? template = null;
        if (string.Equals(effectiveMode, "templateQuestions", StringComparison.OrdinalIgnoreCase))
        {
            var templateStore = new FileGradingTemplateStore(env.TemplatesDirectory);
            template = TeachCraftMcpTools.ResolveTemplate(
                templateStore, batch, TeachCraftMcpTools.GetString(args, "templateId"))
                ?? TeachCraftMcpTools.SafeListTemplates(templateStore).FirstOrDefault();
            if (template is null || template.Questions.Count == 0)
            {
                effectiveMode = "fullPage";
                modeFallbackNote = "未找到包含题框的布置作业信息，已自动返回整页视图。";
            }
        }

        var wantedIds = new List<Guid>();
        var singleIdRaw = TeachCraftMcpTools.GetString(args, "pageId");
        if (!string.IsNullOrWhiteSpace(singleIdRaw))
        {
            if (!Guid.TryParse(singleIdRaw.Trim(), out var pid))
                return McpToolCallResult.Fail($"pageId 无效：{singleIdRaw}");
            wantedIds.Add(pid);
        }
        foreach (var raw in TeachCraftMcpTools.GetStringArray(args, "pageIds"))
        {
            if (!Guid.TryParse(raw.Trim(), out var pid))
                return McpToolCallResult.Fail($"pageIds 中存在无效 GUID：{raw}");
            if (!wantedIds.Contains(pid))
                wantedIds.Add(pid);
        }

        List<HomeworkPage> targets;
        if (wantedIds.Count > 0)
        {
            var idSet = wantedIds.Take(4).ToHashSet();
            targets = batch.Pages.OrderBy(p => p.Index).Where(p => idSet.Contains(p.Id)).ToList();
        }
        else
        {
            var nextUnmatched = batch.Pages.OrderBy(p => p.Index).FirstOrDefault(p => p.StudentId is null)
                ?? batch.Pages.OrderBy(p => p.Index).FirstOrDefault();
            targets = nextUnmatched is not null ? [nextUnmatched] : [];
        }

        if (targets.Count == 0)
            return McpToolCallResult.Fail("当前批次中没有可查看的作业页。");

        var firstPage = targets[0];
        var workerId = TeachCraftMcpTools.GetString(args, "workerId")?.Trim();
        if (string.IsNullOrEmpty(workerId)) workerId = "W1";
        var statusText = TeachCraftMcpTools.GetString(args, "statusText")?.Trim();
        if (string.IsNullOrEmpty(statusText))
            statusText = string.Equals(effectiveMode, "templateQuestions", StringComparison.OrdinalIgnoreCase)
                ? $"正在软件画布查看第 {firstPage.Index + 1} 页题目"
                : $"正在软件画布查看第 {firstPage.Index + 1} 页姓名框";
        var parallelAgents = Math.Clamp(TeachCraftMcpTools.GetInt(args, "parallelAgents") ?? 1, 1, 64);
        var completedCount = Math.Max(0, TeachCraftMcpTools.GetInt(args, "completedCount") ?? batch.Pages.Count(p => p.StudentId is not null));
        var totalCount = Math.Max(completedCount, TeachCraftMcpTools.GetInt(args, "totalCount") ?? batch.Pages.Count);
        var bringToFront = TeachCraftMcpTools.GetBool(args, "bringToFront") ?? false;

        var workerBadge = new ExternalSubagentWorker(workerId, firstPage.UnknownLabel, statusText, "running", firstPage.Id);
        var actionKind = string.Equals(effectiveMode, "templateQuestions", StringComparison.OrdinalIgnoreCase)
            ? "grade-progress"
            : "match-progress";
        var phaseKind = string.Equals(effectiveMode, "templateQuestions", StringComparison.OrdinalIgnoreCase)
            ? "grading"
            : "matching";
        var stepTitle = $"WorkBuddy {workerId} 正在软件画布实时看页";
        var summaryText = $"{workerId} 正在软件内检查「{firstPage.UnknownLabel}」：{statusText}";

        var signal = new ExternalBatchSyncSignal(
            BatchId: batch.Id,
            Source: "workbuddy-mcp",
            Action: actionKind,
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            SummaryText: summaryText,
            CompletedCount: completedCount,
            TotalCount: totalCount,
            MatchedCount: batch.Pages.Count(p => p.StudentId is not null && p.MatchSuggestion is not { NeedsConfirmation: true }),
            SuggestedCount: batch.Pages.Count(p => p.MatchSuggestion is { NeedsConfirmation: true }),
            UnmatchedCount: batch.UnmatchedCount,
            HighlightPageId: firstPage.Id,
            Phase: phaseKind,
            ParallelAgentCount: parallelAgents,
            CurrentStepTitle: stepTitle,
            CurrentFocusLabel: $"{batch.Name} · 第 {firstPage.Index + 1} 页",
            ToolName: "homework_inspect_live_page",
            IsRunning: true,
            ActivePageIds: targets.Select(t => t.Id).ToArray(),
            RecentEntries:
            [
                new ExternalActivityEntry(DateTimeOffset.Now.ToString("HH:mm:ss"), workerId, firstPage.UnknownLabel, statusText, "neutral", firstPage.Id),
            ],
            Workers: [workerBadge]);

        tracker?.PublishCustom(
            batchId: batch.Id,
            action: signal.Action,
            phase: signal.Phase,
            stepTitle: signal.CurrentStepTitle,
            summaryText: signal.SummaryText,
            focusLabel: signal.CurrentFocusLabel,
            toolName: signal.ToolName,
            isRunning: true,
            completedCount: signal.CompletedCount,
            totalCount: signal.TotalCount,
            matchedCount: signal.MatchedCount,
            suggestedCount: signal.SuggestedCount,
            unmatchedCount: signal.UnmatchedCount,
            parallelAgentCount: parallelAgents,
            highlightPageId: firstPage.Id,
            activePageIds: signal.ActivePageIds,
            prependEntries: signal.RecentEntries,
            workers: signal.Workers);

        var signalPayload = JsonSerializer.SerializeToNode(signal, HomeworkLiveIpc.WireOptions) as JsonObject;
        var focusResp = await env.ResolveLiveClient().TrySendAsync(
            new HomeworkLiveRequest(
                Action: HomeworkLiveActions.FocusPage,
                BatchId: batch.Id,
                BatchName: batch.Name,
                PageId: firstPage.Id,
                BringToFront: bringToFront,
                Payload: signalPayload is null ? null : new JsonObject { ["signal"] = signalPayload }),
            token).ConfigureAwait(false);

        var maxEdge = Math.Clamp(TeachCraftMcpTools.GetInt(args, "maxEdge") ?? 1200, 200, 2200);
        var images = new List<McpImageContent>();
        var items = new List<object>();
        var skipped = new List<object>();
        var inspectedQuestions = new List<GradingQuestion>();
        var referencePaperImagesMeta = new List<object>();

        foreach (var page in targets)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(page.SourcePath) || !File.Exists(page.SourcePath))
            {
                skipped.Add(new { pageId = page.Id, index = page.Index + 1, reason = "找不到源文件。" });
                continue;
            }

            try
            {
                var decodeEdge = string.Equals(effectiveMode, "fullPage", StringComparison.OrdinalIgnoreCase)
                    ? maxEdge
                    : Math.Max(maxEdge, RosterMatchOptions.MaxEdge);
                using var decoded = PageImageDecoder.DecodePage(page, decodeEdge, RosterMatchOptions.PdfDpi);

                if (string.Equals(effectiveMode, "matchRegion", StringComparison.OrdinalIgnoreCase))
                {
                    using var crop = GradingRegionCropper.Crop(
                        decoded.Bitmap, batch.MatchRegion!, RosterMatchOptions.MarginRatio, maxEdge);
                    images.Add(new McpImageContent("image/png", EncodePngBase64(crop)));
                    items.Add(new
                    {
                        imageIndex = images.Count - 1,
                        pageId = page.Id,
                        index = page.Index + 1,
                        label = page.UnknownLabel,
                        mode = effectiveMode,
                        pixelWidth = crop.Width,
                        pixelHeight = crop.Height,
                    });
                }
                else if (string.Equals(effectiveMode, "templateQuestions", StringComparison.OrdinalIgnoreCase) && template is not null)
                {
                    var studentPageNo = 1;
                    if (template.HasMultiPageQuestions && page.StudentId is Guid sid)
                    {
                        var siblings = batch.Pages
                            .Where(p => p.StudentId == sid)
                            .OrderBy(p => p.Index)
                            .Select(p => p.Id)
                            .ToList();
                        var idx = siblings.IndexOf(page.Id);
                        if (idx >= 0) studentPageNo = idx + 1;
                    }
                    var pageQuestions = template.QuestionsForPage(studentPageNo);
                    foreach (var question in pageQuestions)
                    {
                        if (!question.Rect.IsUsable)
                        {
                            skipped.Add(new
                            {
                                pageId = page.Id,
                                index = page.Index + 1,
                                questionId = question.Id,
                                reason = "题目区域尺寸不可用，已跳过裁图。",
                            });
                            continue;
                        }
                        using var crop = GradingRegionCropper.Crop(
                            decoded.Bitmap, question.Rect, RosterMatchOptions.MarginRatio, maxEdge);
                        images.Add(new McpImageContent("image/png", EncodePngBase64(crop)));
                        inspectedQuestions.Add(question);
                        items.Add(new
                        {
                            imageIndex = images.Count - 1,
                            pageId = page.Id,
                            index = page.Index + 1,
                            label = page.UnknownLabel,
                            questionId = question.Id,
                            questionLabel = question.Label,
                            pageNumber = question.PageNumber,
                            referencePageNumber = question.ReferencePageNumber,
                            referencePageEnd = question.ReferencePageEnd,
                            standardAnswer = question.Answer,
                            rubric = question.Rubric,
                            workMode = template.WorkMode.ToString(),
                            paperContext = template.PaperContext,
                            questionRect = question.Rect,
                            cropPageRect = GradingRegionCropper.ExpandedRect(question.Rect, RosterMatchOptions.MarginRatio),
                            pixelWidth = crop.Width,
                            pixelHeight = crop.Height,
                        });
                    }
                }
                else
                {
                    images.Add(new McpImageContent("image/png", EncodePngBase64(decoded.Bitmap)));
                    items.Add(new
                    {
                        imageIndex = images.Count - 1,
                        pageId = page.Id,
                        index = page.Index + 1,
                        label = page.UnknownLabel,
                        mode = effectiveMode,
                        pixelWidth = decoded.Width,
                        pixelHeight = decoded.Height,
                    });
                }
            }
            catch (Exception ex)
            {
                skipped.Add(new
                {
                    pageId = page.Id,
                    index = page.Index + 1,
                    reason = ex is HomeworkException ? ex.Message : ErrorText.Describe(ex, "读取页面图像"),
                });
            }
        }

        if (string.Equals(effectiveMode, "templateQuestions", StringComparison.OrdinalIgnoreCase)
            && template is { WorkMode: GradingWorkMode.AnswerCard }
            && inspectedQuestions.Count > 0)
        {
            var refStore = new FileGradingTemplateStore(env.TemplatesDirectory);
            var savedRefImages = refStore.LoadReferencePageImages(template);
            var selectedRefImages = GradingReferencePaperImporter.SelectPagesForQuestions(savedRefImages, inspectedQuestions);
            foreach (var refPage in selectedRefImages)
            {
                images.Add(new McpImageContent("image/jpeg", Convert.ToBase64String(refPage.JpegBytes)));
                referencePaperImagesMeta.Add(new
                {
                    imageIndex = images.Count - 1,
                    pageNumber = refPage.PageNumber,
                    role = "original_exam_paper",
                    note = "原卷参考图：仅用于看懂原卷题干、选项、几何图、电路图、图像与表格条件；不是学生作答。",
                });
            }
        }

        var metaPayload = new
        {
            batchId = batch.Id,
            batchName = batch.Name,
            effectiveMode,
            modeFallbackNote,
            liveUiFocused = focusResp is { Ok: true },
            inMemoryImageCount = images.Count,
            hasReferencePaperImages = referencePaperImagesMeta.Count > 0,
            referencePaperPageCount = template?.ReferencePaperPages?.Count ?? 0,
            referencePaperImages = referencePaperImagesMeta,
            tempFilesCreated = 0,
            items,
            skipped,
        };

        return images.Count > 0
            ? McpToolCallResult.JsonWithImages(metaPayload, images)
            : McpToolCallResult.Json(metaPayload);
    }

    private static object BuildBatchDetailsObject(
        HomeworkBatch batch, TeachCraftMcpEnvironment env, bool onlyUnmatched, bool includeGradingDetails)
    {
        var classById = batch.Classes.ToDictionary(c => c.Id, c => c.Name);
        var studentById = batch.Students.ToDictionary(s => s.Id);
        var pageCountByStudent = batch.Pages
            .Where(p => p.StudentId.HasValue)
            .GroupBy(p => p.StudentId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());

        var roster = batch.Students
            .Select(s =>
            {
                var matchedCount = pageCountByStudent.GetValueOrDefault(s.Id);
                return new
                {
                    studentId = s.Id,
                    classId = s.ClassId,
                    className = classById.GetValueOrDefault(s.ClassId) ?? string.Empty,
                    number = s.Number,
                    name = s.Name,
                    matchedPageCount = matchedCount,
                    remainingCapacity = Math.Max(0, batch.ExpectedPagesPerStudent - matchedCount),
                };
            })
            .ToArray();

        var pages = batch.Pages
            .OrderBy(p => p.Index)
            .Where(p => !onlyUnmatched || p.StudentId is null)
            .Select(p =>
            {
                var student = p.StudentId is { } sid ? studentById.GetValueOrDefault(sid) : null;
                return new
                {
                    pageId = p.Id,
                    index = p.Index + 1,
                    label = student is not null ? student.Name : p.UnknownLabel,
                    unknownLabel = p.UnknownLabel,
                    sourcePath = p.SourcePath,
                    sourceExists = File.Exists(p.SourcePath),
                    kind = p.Kind.ToString(),
                    sourcePageNumber = p.SourcePageNumber,
                    pixelWidth = p.PixelWidth,
                    pixelHeight = p.PixelHeight,
                    matchedStudentId = p.StudentId,
                    matchedStudentName = student?.Name,
                    matchedStudentNumber = student?.Number,
                    matchSuggestion = p.MatchSuggestion is { } sug
                        ? new
                        {
                            needsConfirmation = sug.NeedsConfirmation,
                            reason = sug.Reason ?? string.Empty,
                        }
                        : null,
                    gradedCount = p.Grading?.Count ?? 0,
                    gradingDetails = includeGradingDetails && p.Grading is { Count: > 0 }
                        ? p.Grading.OrderBy(kv => kv.Key, GradingStatistics.QuestionIdComparer)
                            .ToDictionary(
                                kv => kv.Key,
                                kv => (object)new
                                {
                                    verdict = kv.Value.Verdict.ToString(),
                                    studentAnswer = kv.Value.StudentAnswer,
                                    correctAnswer = kv.Value.CorrectAnswer,
                                    confidence = kv.Value.Confidence,
                                    reason = kv.Value.Reason,
                                    score = kv.Value.Score,
                                    needsManualReview = kv.Value.NeedsManualReview,
                                    reviewReason = kv.Value.ReviewReason,
                                    isManual = kv.Value.IsManual,
                                    subMarks = kv.Value.SubMarks?.Select(s => new
                                    {
                                        s.Label,
                                        verdict = s.Verdict.ToString(),
                                        s.AnswerRect,
                                    }),
                                })
                        : null,
                };
            })
            .ToArray();

        var templateStore = new FileGradingTemplateStore(env.TemplatesDirectory);
        var templates = TeachCraftMcpTools.SafeListTemplates(templateStore)
            .Select(t => new
            {
                templateId = t.Id,
                name = t.Name,
                workMode = t.WorkMode.ToString(),
                paperContext = t.PaperContext,
                referencePaperName = t.ReferencePaperName,
                referencePaperPageCount = t.ReferencePaperPages?.Count ?? 0,
                essayConfig = t.EssayConfig,
                dictationConfig = t.DictationConfig,
                answerSource = t.AnswerSource.ToString(),
                scoreMode = t.ScoreMode.ToString(),
                questionCount = t.Questions.Count,
                questions = t.Questions.Select(q => new
                {
                    id = q.Id,
                    label = q.Label,
                    standardAnswer = q.Answer,
                    rubric = q.Rubric,
                    maxScore = q.Score,
                    pageNumber = q.PageNumber,
                    referencePageNumber = q.ReferencePageNumber,
                    referencePageEnd = q.ReferencePageEnd,
                    region = SerializeRect(q.Rect),
                }).ToArray(),
            })
            .ToArray();

        return new
        {
            batch = new
            {
                id = batch.Id,
                name = batch.Name,
                state = batch.State.ToString(),
                updatedAt = batch.UpdatedAt,
                expectedPagesPerStudent = batch.ExpectedPagesPerStudent,
                matchRegion = batch.MatchRegion is { } mr ? SerializeRect(mr) : null,
                fillInRegion = batch.FillInRegion is { } fr ? SerializeRect(fr) : null,
                pageCount = batch.Pages.Count,
                matchedPageCount = batch.Pages.Count(p => p.StudentId is not null),
                unmatchedPageCount = batch.UnmatchedCount,
                pendingAiSuggestionCount = batch.Pages.Count(p => p.MatchSuggestion is { NeedsConfirmation: true }),
            },
            roster,
            pages,
            templates,
        };
    }

    public static McpToolCallResult RunPreparePageCrops(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token, McpActivityTracker? tracker = null)
    {
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        HomeworkBatch? batch;
        try
        {
            batch = TeachCraftMcpTools.ResolveBatch(
                batchStore,
                TeachCraftMcpTools.GetString(args, "batchId"),
                TeachCraftMcpTools.GetString(args, "batchName"));
        }
        catch (HomeworkException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }

        if (batch is null)
            return McpToolCallResult.Fail("找不到指定的作业批次。");

        var mode = (TeachCraftMcpTools.GetString(args, "mode") ?? "matchRegion").Trim();
        if (!string.Equals(mode, "matchRegion", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(mode, "fullPage", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(mode, "templateQuestions", StringComparison.OrdinalIgnoreCase))
        {
            return McpToolCallResult.Fail("mode 仅支持 matchRegion、fullPage 或 templateQuestions。");
        }

        if (string.Equals(mode, "matchRegion", StringComparison.OrdinalIgnoreCase) &&
            (batch.MatchRegion is not { } matchRegion || !matchRegion.IsUsable))
        {
            return McpToolCallResult.Fail(
                "当前批次尚未设置有效的姓名/学号匹配区域（MatchRegion）；请改用 mode: \"fullPage\" 导出整页图，或让老师在辑册中先点「框选匹配区域」。");
        }

        GradingTemplate? template = null;
        if (string.Equals(mode, "templateQuestions", StringComparison.OrdinalIgnoreCase))
        {
            var templateStore = new FileGradingTemplateStore(env.TemplatesDirectory);
            try
            {
                template = TeachCraftMcpTools.ResolveTemplate(
                    templateStore, batch, TeachCraftMcpTools.GetString(args, "templateId"))
                    ?? TeachCraftMcpTools.SafeListTemplates(templateStore).FirstOrDefault();
            }
            catch (HomeworkException ex)
            {
                return McpToolCallResult.Fail(ex.Message);
            }

            if (template is null || template.Questions.Count == 0)
                return McpToolCallResult.Fail("mode 为 templateQuestions 时需要已保存且包含题目的布置作业信息（请传 templateId 或先在「布置作业…」保存）。");
        }

        var pageIdsRaw = TeachCraftMcpTools.GetStringArray(args, "pageIds");
        HashSet<Guid>? filterIds = null;
        if (pageIdsRaw.Count > 0)
        {
            filterIds = new HashSet<Guid>();
            foreach (var raw in pageIdsRaw)
            {
                if (!Guid.TryParse(raw.Trim(), out var pid))
                    return McpToolCallResult.Fail($"pageIds 中存在无效 GUID：{raw}");
                filterIds.Add(pid);
            }
        }

        var targets = batch.Pages
            .OrderBy(p => p.Index)
            .Where(p => filterIds is not null
                ? filterIds.Contains(p.Id)
                : !string.Equals(mode, "matchRegion", StringComparison.OrdinalIgnoreCase) || p.StudentId is null)
            .ToList();

        var maxEdge = Math.Clamp(TeachCraftMcpTools.GetInt(args, "maxEdge") ?? 1400, 200, 3000);
        var rawOut = TeachCraftMcpTools.GetString(args, "outputDirectory");
        var outDir = Path.GetFullPath(string.IsNullOrWhiteSpace(rawOut)
            ? Path.Combine(Path.GetTempPath(), "TeachCraft", "WorkBuddyCrops", batch.Id.ToString("N"))
            : rawOut);
        Directory.CreateDirectory(outDir);

        var items = new List<object>();
        var skipped = new List<object>();
        var lastTick = DateTimeOffset.MinValue;

        for (var i = 0; i < targets.Count; i++)
        {
            var page = targets[i];
            token.ThrowIfCancellationRequested();
            if (tracker is not null && (i == 0 || targets.Count <= 12 || DateTimeOffset.UtcNow - lastTick >= TimeSpan.FromMilliseconds(150)))
            {
                lastTick = DateTimeOffset.UtcNow;
                tracker.PublishCustom(
                    batchId: batch.Id,
                    action: "match-progress",
                    phase: "cropping",
                    stepTitle: $"WorkBuddy 正在裁剪区域图（{mode}）",
                    summaryText: $"正在裁剪第 {i + 1}/{targets.Count} 页：{page.UnknownLabel}",
                    focusLabel: $"{batch.Name} · 第 {page.Index + 1} 页",
                    toolName: "homework_prepare_page_crops",
                    isRunning: true,
                    completedCount: i,
                    totalCount: targets.Count,
                    highlightPageId: page.Id,
                    activePageIds: [page.Id],
                    workers:
                    [
                        new ExternalSubagentWorker(
                            WorkerId: "裁剪",
                            TargetLabel: page.UnknownLabel,
                            StatusText: $"提取 {mode} 高清图 ({i + 1}/{targets.Count})",
                            State: "running",
                            PageId: page.Id),
                    ]);
            }

            if (string.IsNullOrWhiteSpace(page.SourcePath) || !File.Exists(page.SourcePath))
            {
                skipped.Add(new { pageId = page.Id, index = page.Index + 1, reason = "找不到源文件。" });
                continue;
            }

            try
            {
                var decodeEdge = string.Equals(mode, "fullPage", StringComparison.OrdinalIgnoreCase)
                    ? maxEdge
                    : Math.Max(maxEdge, RosterMatchOptions.MaxEdge);
                using var decoded = PageImageDecoder.DecodePage(page, decodeEdge, RosterMatchOptions.PdfDpi);

                if (string.Equals(mode, "matchRegion", StringComparison.OrdinalIgnoreCase))
                {
                    using var crop = GradingRegionCropper.Crop(
                        decoded.Bitmap, batch.MatchRegion!, RosterMatchOptions.MarginRatio, maxEdge);
                    var dest = Path.Combine(outDir, $"{page.Index + 1:000}_{page.Id:N}_match.png");
                    SavePng(crop, dest);
                    items.Add(new
                    {
                        pageId = page.Id,
                        index = page.Index + 1,
                        label = page.UnknownLabel,
                        imagePath = dest,
                        pixelWidth = crop.Width,
                        pixelHeight = crop.Height,
                    });
                }
                else if (string.Equals(mode, "templateQuestions", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var question in template!.Questions)
                    {
                        if (!question.Rect.IsUsable) continue;
                        using var crop = GradingRegionCropper.Crop(
                            decoded.Bitmap, question.Rect, RosterMatchOptions.MarginRatio, maxEdge);
                        var safeQid = question.Id.Replace('.', '_');
                        var dest = Path.Combine(outDir, $"{page.Index + 1:000}_{page.Id:N}_q{safeQid}.png");
                        SavePng(crop, dest);
                        items.Add(new
                        {
                            pageId = page.Id,
                            index = page.Index + 1,
                            label = page.UnknownLabel,
                            questionId = question.Id,
                            questionLabel = question.Label,
                            pageNumber = question.PageNumber,
                            referencePageNumber = question.ReferencePageNumber,
                            referencePageEnd = question.ReferencePageEnd,
                            standardAnswer = question.Answer,
                            rubric = question.Rubric,
                            workMode = template.WorkMode.ToString(),
                            paperContext = template.PaperContext,
                            imagePath = dest,
                            pixelWidth = crop.Width,
                            pixelHeight = crop.Height,
                        });
                    }
                }
                else
                {
                    var dest = Path.Combine(outDir, $"{page.Index + 1:000}_{page.Id:N}_full.png");
                    SavePng(decoded.Bitmap, dest);
                    items.Add(new
                    {
                        pageId = page.Id,
                        index = page.Index + 1,
                        label = page.UnknownLabel,
                        imagePath = dest,
                        pixelWidth = decoded.Width,
                        pixelHeight = decoded.Height,
                    });
                }
            }
            catch (Exception ex)
            {
                skipped.Add(new
                {
                    pageId = page.Id,
                    index = page.Index + 1,
                    reason = ex is HomeworkException ? ex.Message : ErrorText.Describe(ex, "生成页面裁剪图"),
                });
            }
        }

        tracker?.PublishCustom(
            batchId: batch.Id,
            action: "tool-done",
            phase: "done",
            stepTitle: "区域裁剪图已就绪",
            summaryText: $"已准备 {items.Count} 张区域裁剪图（待处理 {targets.Count} 页）",
            focusLabel: batch.Name,
            toolName: "homework_prepare_page_crops",
            isRunning: false,
            completedCount: targets.Count,
            totalCount: targets.Count,
            prependEntries:
            [
                new ExternalActivityEntry(
                    DateTimeOffset.Now.ToString("HH:mm:ss"),
                    "裁图",
                    $"{batch.Name} ({mode})",
                    $"完成 {items.Count} 张裁剪图",
                    "success"),
            ]);

        IReadOnlyList<string> referencePaperImagePaths = [];
        if (string.Equals(mode, "templateQuestions", StringComparison.OrdinalIgnoreCase)
            && template is { WorkMode: GradingWorkMode.AnswerCard })
        {
            var refStore = new FileGradingTemplateStore(env.TemplatesDirectory);
            referencePaperImagePaths = refStore.ResolveReferencePagePaths(template);
        }

        return McpToolCallResult.Json(new
        {
            batchId = batch.Id,
            batchName = batch.Name,
            mode,
            outputDirectory = outDir,
            preparedCount = items.Count,
            skippedCount = skipped.Count,
            referencePaperPageCount = template?.ReferencePaperPages?.Count ?? 0,
            referencePaperImagePaths,
            items,
            skipped,
        });
    }

    public static async Task<McpToolCallResult> RunReportExternalProgressAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token, McpActivityTracker? tracker = null)
    {
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        HomeworkBatch? batch;
        try
        {
            batch = TeachCraftMcpTools.ResolveBatch(
                batchStore,
                TeachCraftMcpTools.GetString(args, "batchId"),
                TeachCraftMcpTools.GetString(args, "batchName"));
        }
        catch (HomeworkException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }

        if (batch is null)
            return McpToolCallResult.Fail("找不到指定的作业批次。");

        var action = (TeachCraftMcpTools.GetString(args, "action") ?? "match-progress").Trim();
        var phase = TeachCraftMcpTools.GetString(args, "phase")?.Trim();
        if (string.IsNullOrEmpty(phase))
            phase = action == "grade-progress" ? "grading" : "matching";

        var parallelAgents = Math.Clamp(TeachCraftMcpTools.GetInt(args, "parallelAgents") ?? 0, 0, 64);
        var completed = Math.Max(0, TeachCraftMcpTools.GetInt(args, "completedCount") ?? 0);
        var total = Math.Max(completed, TeachCraftMcpTools.GetInt(args, "totalCount") ?? batch.Pages.Count);
        var summaryText = TeachCraftMcpTools.GetString(args, "summaryText")
            ?? $"WorkBuddy 协同处理中：{completed}/{total}";
        var matched = Math.Max(0, TeachCraftMcpTools.GetInt(args, "matchedCount") ?? 0);
        var suggested = Math.Max(0, TeachCraftMcpTools.GetInt(args, "suggestedCount") ?? 0);
        var unmatched = Math.Max(0, TeachCraftMcpTools.GetInt(args, "unmatchedCount") ?? 0);
        var graded = Math.Max(0, TeachCraftMcpTools.GetInt(args, "gradedCount") ?? 0);
        Guid? highlightPageId = Guid.TryParse(TeachCraftMcpTools.GetString(args, "highlightPageId"), out var hp) ? hp : null;

        var activePageIds = new List<Guid>();
        foreach (var rawId in TeachCraftMcpTools.GetStringArray(args, "activePageIds"))
        {
            if (Guid.TryParse(rawId.Trim(), out var pid))
                activePageIds.Add(pid);
        }
        if (highlightPageId.HasValue && !activePageIds.Contains(highlightPageId.Value))
            activePageIds.Add(highlightPageId.Value);

        var customEntries = new List<ExternalActivityEntry>();
        if (args.TryGetPropertyValue("entries", out var entriesNode) && entriesNode is JsonArray entriesArr)
        {
            var nowLabel = DateTimeOffset.Now.ToString("HH:mm:ss");
            foreach (var item in entriesArr.Take(8))
            {
                if (item is not JsonObject obj) continue;
                var target = TeachCraftMcpTools.GetString(obj, "targetLabel") ?? batch.Name;
                var outcome = TeachCraftMcpTools.GetString(obj, "outcomeText") ?? summaryText;
                var tag = TeachCraftMcpTools.GetString(obj, "tag") ?? (action == "grade-progress" ? "批改" : "匹配");
                var tone = TeachCraftMcpTools.GetString(obj, "tone") ?? "neutral";
                Guid? entryPageId = Guid.TryParse(TeachCraftMcpTools.GetString(obj, "pageId"), out var ep) ? ep : null;
                customEntries.Add(new ExternalActivityEntry(nowLabel, tag, target, outcome, tone, entryPageId));
            }
        }

        var customWorkers = new List<ExternalSubagentWorker>();
        if (args.TryGetPropertyValue("workers", out var workersNode) && workersNode is JsonArray workersArr)
        {
            var idx = 0;
            foreach (var item in workersArr.Take(12))
            {
                if (item is not JsonObject obj) continue;
                idx++;
                var wid = TeachCraftMcpTools.GetString(obj, "workerId")?.Trim();
                if (string.IsNullOrEmpty(wid)) wid = $"W{idx}";
                var target = TeachCraftMcpTools.GetString(obj, "targetLabel") ?? batch.Name;
                var status = TeachCraftMcpTools.GetString(obj, "statusText") ?? "处理中…";
                var state = TeachCraftMcpTools.GetString(obj, "state") ?? (phase == "done" ? "done" : "running");
                Guid? workerPageId = Guid.TryParse(TeachCraftMcpTools.GetString(obj, "pageId"), out var wp) ? wp : null;
                customWorkers.Add(new ExternalSubagentWorker(wid, target, status, state, workerPageId));
            }
        }
        else if (phase != "done")
        {
            if (activePageIds.Count > 0)
            {
                var defaultStatus = action == "grade-progress" ? "并发看图批改中…" : "并发识别姓名中…";
                for (var i = 0; i < Math.Min(8, activePageIds.Count); i++)
                {
                    var pid = activePageIds[i];
                    var page = batch.Pages.FirstOrDefault(p => p.Id == pid);
                    customWorkers.Add(new ExternalSubagentWorker(
                        $"W{i + 1}",
                        page?.UnknownLabel ?? $"第 {i + 1} 页",
                        defaultStatus,
                        "running",
                        pid));
                }
            }
            else if (parallelAgents > 0)
            {
                var defaultStatus = action == "grade-progress" ? "并行批改分片中…" : "并行识别分片中…";
                for (var i = 0; i < Math.Min(8, parallelAgents); i++)
                    customWorkers.Add(new ExternalSubagentWorker($"W{i + 1}", batch.Name, defaultStatus, "running"));
            }
        }

        var stepTitle = parallelAgents > 0
            ? (action == "grade-progress"
                ? $"WorkBuddy {parallelAgents} 个子代理并行批改中"
                : $"WorkBuddy {parallelAgents} 个子代理并行匹配中")
            : (action == "grade-progress" ? "WorkBuddy 正在 AI 批改" : "WorkBuddy 正在智能匹配");

        var focusPage = highlightPageId is { } hId ? batch.Pages.FirstOrDefault(p => p.Id == hId) : null;
        var focusLabel = focusPage is not null
            ? $"{batch.Name} · 第 {focusPage.Index + 1} 页"
            : batch.Name;

        var signal = new ExternalBatchSyncSignal(
            BatchId: batch.Id,
            Source: "workbuddy-mcp",
            Action: action,
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            SummaryText: summaryText,
            CompletedCount: completed,
            TotalCount: total,
            MatchedCount: matched,
            SuggestedCount: suggested,
            UnmatchedCount: unmatched,
            GradedCount: graded,
            HighlightPageId: highlightPageId,
            Phase: phase,
            ParallelAgentCount: parallelAgents,
            CurrentStepTitle: stepTitle,
            CurrentFocusLabel: focusLabel,
            ToolName: "homework_report_external_progress",
            IsRunning: phase != "done",
            ActivePageIds: activePageIds,
            RecentEntries: customEntries,
            Workers: customWorkers);

        if (tracker is not null)
        {
            tracker.PublishCustom(
                batchId: batch.Id,
                action: action,
                phase: phase,
                stepTitle: stepTitle,
                summaryText: summaryText,
                focusLabel: focusLabel,
                toolName: "homework_report_external_progress",
                isRunning: phase != "done",
                completedCount: completed,
                totalCount: total,
                matchedCount: matched,
                suggestedCount: suggested,
                unmatchedCount: unmatched,
                gradedCount: graded,
                parallelAgentCount: parallelAgents,
                highlightPageId: highlightPageId,
                activePageIds: activePageIds,
                prependEntries: customEntries,
                workers: customWorkers);
        }
        else
        {
            new ExternalBatchSyncSignalStore(batchStore.RootDirectory).TryWrite(signal);
        }

        var signalNode = JsonSerializer.SerializeToNode(signal, HomeworkLiveIpc.WireOptions) as JsonObject;
        var liveResp = await env.ResolveLiveClient().TrySendAsync(
            new HomeworkLiveRequest(
                Action: HomeworkLiveActions.ReportLiveProgress,
                BatchId: batch.Id,
                BatchName: batch.Name,
                PageId: highlightPageId,
                BringToFront: false,
                Payload: signalNode is null ? null : new JsonObject { ["signal"] = signalNode }),
            token).ConfigureAwait(false);

        return McpToolCallResult.Json(new
        {
            reported = true,
            liveUiPushed = liveResp is { Ok: true },
            batchId = batch.Id,
            action,
            phase,
            parallelAgents,
            completedCount = completed,
            totalCount = total,
            summaryText,
        });
    }

    public static async Task<McpToolCallResult> RunApplyAiMatchesAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token, McpActivityTracker? tracker = null)
    {
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        HomeworkBatch? batch;
        try
        {
            batch = TeachCraftMcpTools.ResolveBatch(
                batchStore,
                TeachCraftMcpTools.GetString(args, "batchId"),
                TeachCraftMcpTools.GetString(args, "batchName"));
        }
        catch (HomeworkException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }

        if (batch is null)
            return McpToolCallResult.Fail("找不到指定的作业批次。");
        if (batch.State != HomeworkBatchState.Editing)
            return McpToolCallResult.Fail("当前批次已结束编辑，不能写入匹配结果。");

        if (args["matchRegion"] is JsonObject regionObj &&
            !HomeworkExternalSyncApplicator.TryParseNormalizedRect(regionObj, out _))
        {
            return McpToolCallResult.Fail("matchRegion 无效，请传入可用的归一化坐标 x, y, width, height。");
        }

        if (!args.TryGetPropertyValue("matches", out var matchesNode) || matchesNode is not JsonArray)
            return McpToolCallResult.Fail("请传入 matches 数组。");

        var autoPairContinuation = TeachCraftMcpTools.GetBool(args, "autoPairContinuation") ?? false;
        var liveResp = await env.ResolveLiveClient().TrySendAsync(
            new HomeworkLiveRequest(
                Action: HomeworkLiveActions.ApplyLiveMatches,
                BatchId: batch.Id,
                BatchName: batch.Name,
                BringToFront: false,
                AutoPairContinuation: autoPairContinuation,
                Payload: args.DeepClone() as JsonObject),
            token).ConfigureAwait(false);

        if (liveResp is { Ok: true, Data: not null })
        {
            var keepRunning = TeachCraftMcpTools.GetBool(args, "keepRunning") ?? false;
            tracker?.PublishCustom(
                batchId: batch.Id,
                action: keepRunning ? "match-progress" : "match",
                phase: keepRunning ? "matching" : "done",
                stepTitle: keepRunning ? "WorkBuddy 正在软件内逐页实时匹配" : "WorkBuddy AI 匹配已实时入栈同步",
                summaryText: liveResp.Message ?? "已完成实时匹配写入。",
                focusLabel: batch.Name,
                toolName: "homework_apply_ai_matches",
                isRunning: keepRunning,
                completedCount: liveResp.Data["appliedCount"]?.GetValue<int>() ?? 0,
                totalCount: batch.Pages.Count,
                matchedCount: liveResp.Data["matchedCount"]?.GetValue<int>() ?? 0,
                suggestedCount: liveResp.Data["suggestedCount"]?.GetValue<int>() ?? 0,
                unmatchedCount: liveResp.Data["remainingUnmatchedPages"]?.GetValue<int>() ?? 0);

            return McpToolCallResult.Json(liveResp.Data);
        }

        var applyResult = HomeworkExternalSyncApplicator.ApplyAiMatches(batch, args, autoPairContinuation);

        var now = DateTimeOffset.Now;
        if (!batchStore.Save(batch.Snapshot(now)))
            return McpToolCallResult.Fail(batchStore.LastError ?? "保存作业批次失败，请检查存储权限。");

        var pairSuffix = applyResult.AutoPairedCount > 0 ? $" · 顺延 {applyResult.AutoPairedCount} 页" : string.Empty;
        var customSummary = TeachCraftMcpTools.GetString(args, "summaryText");
        var summaryText = !string.IsNullOrWhiteSpace(customSummary)
            ? customSummary.Trim()
            : $"WorkBuddy AI 匹配已实时同步：直接匹配 {applyResult.MatchedCount} 页 · 待确认 {applyResult.SuggestedCount} 页{pairSuffix} · 未匹配/说明 {applyResult.UnmatchedNoteCount} 页。";

        var finalHighlightId = applyResult.FirstSuggestedPageId ?? applyResult.HighlightPageId;
        var offlineKeepRunning = TeachCraftMcpTools.GetBool(args, "keepRunning") ?? false;
        if (tracker is not null)
        {
            tracker.PublishCustom(
                batchId: batch.Id,
                action: offlineKeepRunning ? "match-progress" : "match",
                phase: offlineKeepRunning ? "matching" : "done",
                stepTitle: offlineKeepRunning ? "WorkBuddy 正在逐页匹配" : "WorkBuddy AI 匹配已实时同步",
                summaryText: summaryText,
                focusLabel: batch.Name,
                toolName: "homework_apply_ai_matches",
                isRunning: offlineKeepRunning,
                completedCount: applyResult.AppliedCount,
                totalCount: batch.Pages.Count,
                matchedCount: applyResult.MatchedCount + applyResult.AutoPairedCount,
                suggestedCount: applyResult.SuggestedCount,
                unmatchedCount: batch.UnmatchedCount,
                highlightPageId: finalHighlightId,
                prependEntries: applyResult.LogEntries);
        }
        else
        {
            new ExternalBatchSyncSignalStore(batchStore.RootDirectory).TryWrite(new ExternalBatchSyncSignal(
                BatchId: batch.Id,
                Source: "workbuddy-mcp",
                Action: offlineKeepRunning ? "match-progress" : "match",
                UpdatedAtUtc: DateTimeOffset.UtcNow,
                SummaryText: summaryText,
                CompletedCount: applyResult.AppliedCount,
                TotalCount: batch.Pages.Count,
                MatchedCount: applyResult.MatchedCount + applyResult.AutoPairedCount,
                SuggestedCount: applyResult.SuggestedCount,
                UnmatchedCount: batch.UnmatchedCount,
                HighlightPageId: finalHighlightId,
                Phase: offlineKeepRunning ? "matching" : "done",
                CurrentStepTitle: offlineKeepRunning ? "WorkBuddy 正在逐页匹配" : "WorkBuddy AI 匹配已实时同步",
                CurrentFocusLabel: batch.Name,
                ToolName: "homework_apply_ai_matches",
                IsRunning: offlineKeepRunning,
                RecentEntries: applyResult.LogEntries));
        }

        return McpToolCallResult.Json(new
        {
            saved = true,
            liveSyncSignaled = true,
            appliedInLiveWindow = false,
            batchId = batch.Id,
            batchName = batch.Name,
            appliedCount = applyResult.AppliedCount,
            matchedCount = applyResult.MatchedCount,
            suggestedCount = applyResult.SuggestedCount,
            autoPairedCount = applyResult.AutoPairedCount,
            unmatchedNoteCount = applyResult.UnmatchedNoteCount,
            remainingUnmatchedPages = batch.UnmatchedCount,
            pendingAiSuggestionCount = batch.Pages.Count(p => p.MatchSuggestion is { NeedsConfirmation: true }),
            skipped = applyResult.Skipped,
            summaryText,
        });
    }

    public static async Task<McpToolCallResult> RunApplyAiGradingsAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token, McpActivityTracker? tracker = null)
    {
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        HomeworkBatch? batch;
        try
        {
            batch = TeachCraftMcpTools.ResolveBatch(
                batchStore,
                TeachCraftMcpTools.GetString(args, "batchId"),
                TeachCraftMcpTools.GetString(args, "batchName"));
        }
        catch (HomeworkException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }

        if (batch is null)
            return McpToolCallResult.Fail("找不到指定的作业批次。");
        if (batch.State != HomeworkBatchState.Editing)
            return McpToolCallResult.Fail("当前批次已结束编辑，不能写入批改结果。");

        if (!args.TryGetPropertyValue("gradings", out var gradingsNode) || gradingsNode is not JsonArray)
            return McpToolCallResult.Fail("请传入 gradings 数组。");

        var templateIdRaw = TeachCraftMcpTools.GetString(args, "templateId");
        Guid? templateId = Guid.TryParse(templateIdRaw, out var parsedTid) ? parsedTid : null;

        var applyTemplateStore = new FileGradingTemplateStore(env.TemplatesDirectory);
        var applySettingsStore = new FileHomeworkGradingSettingsStore(Path.GetDirectoryName(env.BatchesDirectory));
        var applyTemplate = TeachCraftMcpTools.ResolveTemplate(applyTemplateStore, batch, templateIdRaw)
            ?? TeachCraftMcpTools.SafeListTemplates(applyTemplateStore).FirstOrDefault();
        var applySettings = applySettingsStore.Load();
        var (mergedPolicy, mergedStyle, applyHasPrefOverride) = MergeAnnotationOverrides(
            args,
            applyTemplate?.Policy ?? applySettings.DefaultPolicy ?? GradingPolicy.Default,
            applyTemplate?.MarkStyle ?? applySettings.DefaultMarkStyle ?? GradingMarkStyle.Default);
        if (applyHasPrefOverride)
        {
            if (applyTemplate is not null)
                applyTemplateStore.Save(applyTemplate with { Policy = mergedPolicy, MarkStyle = mergedStyle });
            else
                applySettingsStore.TrySave(applySettings with { DefaultPolicy = mergedPolicy, DefaultMarkStyle = mergedStyle });
        }

        var liveResp = await env.ResolveLiveClient().TrySendAsync(
            new HomeworkLiveRequest(
                Action: HomeworkLiveActions.ApplyLiveGradings,
                BatchId: batch.Id,
                BatchName: batch.Name,
                TemplateId: templateId,
                BringToFront: false,
                Payload: args.DeepClone() as JsonObject),
            token).ConfigureAwait(false);

        if (liveResp is { Ok: true, Data: not null })
        {
            var keepRunning = TeachCraftMcpTools.GetBool(args, "keepRunning") ?? false;
            tracker?.PublishCustom(
                batchId: batch.Id,
                action: keepRunning ? "grade-progress" : "grade",
                phase: keepRunning ? "grading" : "done",
                stepTitle: keepRunning ? "WorkBuddy 正在软件内逐页实时批改" : "WorkBuddy AI 批改已实时入栈同步",
                summaryText: liveResp.Message ?? "已完成实时批改写入。",
                focusLabel: batch.Name,
                toolName: "homework_apply_ai_gradings",
                isRunning: keepRunning,
                completedCount: liveResp.Data["gradedPagesCount"]?.GetValue<int>() ?? 0,
                totalCount: batch.Pages.Count,
                gradedCount: liveResp.Data["gradedPagesCount"]?.GetValue<int>() ?? 0);

            return McpToolCallResult.Json(liveResp.Data);
        }

        var templateStore = new FileGradingTemplateStore(env.TemplatesDirectory);
        GradingTemplate? template;
        try
        {
            template = TeachCraftMcpTools.ResolveTemplate(templateStore, batch, templateIdRaw)
                ?? TeachCraftMcpTools.SafeListTemplates(templateStore).FirstOrDefault();
        }
        catch (HomeworkException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }

        var applyResult = HomeworkExternalSyncApplicator.ApplyAiGradings(batch, args, template);

        var now = DateTimeOffset.Now;
        if (!batchStore.Save(batch.Snapshot(now)))
            return McpToolCallResult.Fail(batchStore.LastError ?? "保存作业批次失败，请检查存储权限。");

        var customSummary = TeachCraftMcpTools.GetString(args, "summaryText");
        var summaryText = !string.IsNullOrWhiteSpace(customSummary)
            ? customSummary.Trim()
            : $"WorkBuddy AI 批改已实时同步：共写入 {applyResult.GradedPagesCount} 页（{applyResult.GradedQuestionCount} 题），待人工复核 {applyResult.ManualReviewQuestionsCount} 题。";

        var offlineKeepRunning = TeachCraftMcpTools.GetBool(args, "keepRunning") ?? false;
        if (tracker is not null)
        {
            tracker.PublishCustom(
                batchId: batch.Id,
                action: offlineKeepRunning ? "grade-progress" : "grade",
                phase: offlineKeepRunning ? "grading" : "done",
                stepTitle: offlineKeepRunning ? "WorkBuddy 正在逐页批改" : "WorkBuddy AI 批改已实时同步",
                summaryText: summaryText,
                focusLabel: batch.Name,
                toolName: "homework_apply_ai_gradings",
                isRunning: offlineKeepRunning,
                completedCount: applyResult.GradedPagesCount,
                totalCount: batch.Pages.Count,
                gradedCount: applyResult.GradedPagesCount,
                highlightPageId: applyResult.FirstPageId,
                prependEntries: applyResult.LogEntries);
        }
        else
        {
            new ExternalBatchSyncSignalStore(batchStore.RootDirectory).TryWrite(new ExternalBatchSyncSignal(
                BatchId: batch.Id,
                Source: "workbuddy-mcp",
                Action: offlineKeepRunning ? "grade-progress" : "grade",
                UpdatedAtUtc: DateTimeOffset.UtcNow,
                SummaryText: summaryText,
                CompletedCount: applyResult.GradedPagesCount,
                TotalCount: batch.Pages.Count,
                GradedCount: applyResult.GradedPagesCount,
                HighlightPageId: applyResult.FirstPageId,
                Phase: offlineKeepRunning ? "grading" : "done",
                CurrentStepTitle: offlineKeepRunning ? "WorkBuddy 正在逐页批改" : "WorkBuddy AI 批改已实时同步",
                CurrentFocusLabel: batch.Name,
                ToolName: "homework_apply_ai_gradings",
                IsRunning: offlineKeepRunning,
                RecentEntries: applyResult.LogEntries));
        }

        return McpToolCallResult.Json(new
        {
            saved = true,
            liveSyncSignaled = true,
            appliedInLiveWindow = false,
            batchId = batch.Id,
            batchName = batch.Name,
            gradedPagesCount = applyResult.GradedPagesCount,
            gradedQuestionCount = applyResult.GradedQuestionCount,
            manualReviewQuestionsCount = applyResult.ManualReviewQuestionsCount,
            skipped = applyResult.Skipped,
            summaryText,
        });
    }

    private static (GradingPolicy Policy, GradingMarkStyle Style, bool HasOverride) MergeAnnotationOverrides(
        JsonObject args,
        GradingPolicy basePolicy,
        GradingMarkStyle baseStyle)
    {
        var policy = basePolicy;
        var style = baseStyle;
        var changed = false;

        if (TryParseEnum<GradingSubjectiveStrategy>(TeachCraftMcpTools.GetString(args, "subjectiveStrategy"), out var strategy))
        {
            policy = policy with { SubjectiveStrategy = strategy };
            changed = true;
        }
        if (TryParseEnum<GradingObjectiveWrongMark>(TeachCraftMcpTools.GetString(args, "objectiveWrongMark"), out var objWrong))
        {
            policy = policy with { ObjectiveWrongMark = objWrong };
            style = style with { ShowObjectiveCorrectAnswer = objWrong == GradingObjectiveWrongMark.ShowCorrectAnswer };
            changed = true;
        }
        if (TryParseEnum<GradingSubjectiveWrongMark>(TeachCraftMcpTools.GetString(args, "subjectiveWrongMark"), out var subjWrong))
        {
            policy = policy with { SubjectiveWrongMark = subjWrong };
            style = style with
            {
                ShowSubjectiveErrorReason = subjWrong == GradingSubjectiveWrongMark.ShowErrorReason,
                ShowStepScores = subjWrong == GradingSubjectiveWrongMark.ShowStepScoreBreakdown,
                ShowSubjectiveCorrectAnswer = subjWrong == GradingSubjectiveWrongMark.ShowCorrectAnswer,
            };
            changed = true;
        }
        if (TryParseEnum<GradingScoreCalloutMode>(TeachCraftMcpTools.GetString(args, "scoreCalloutMode"), out var callout))
        {
            policy = policy with { ScoreCalloutMode = callout };
            style = style with { ScoreCalloutMode = callout };
            changed = true;
        }
        if (TryParseEnum<GradingSummaryDisplayMode>(TeachCraftMcpTools.GetString(args, "summaryDisplayMode"), out var summaryMode))
        {
            style = style with { SummaryDisplayMode = summaryMode };
            changed = true;
        }
        var palette = TeachCraftMcpTools.GetString(args, "markPalette");
        if (!string.IsNullOrWhiteSpace(palette))
        {
            style = style.WithPalette(palette);
            changed = true;
        }
        if (TryParseEnum<CorrectMarkStroke>(TeachCraftMcpTools.GetString(args, "correctStroke"), out var cs))
        {
            style = style with { CorrectStroke = cs };
            changed = true;
        }
        if (TryParseEnum<PartialMarkStroke>(TeachCraftMcpTools.GetString(args, "partialStroke"), out var ps))
        {
            style = style with { PartialStroke = ps };
            changed = true;
        }
        if (TryParseEnum<IncorrectMarkStroke>(TeachCraftMcpTools.GetString(args, "incorrectStroke"), out var ic))
        {
            style = style with { IncorrectStroke = ic };
            changed = true;
        }
        if (TeachCraftMcpTools.GetBool(args, "showGradedDate") is bool showDate)
        {
            style = style with { ShowGradedDate = showDate };
            changed = true;
        }

        return (policy, style, changed);
    }

    private static bool TryParseEnum<TEnum>(string? raw, out TEnum value) where TEnum : struct, Enum
    {
        if (!string.IsNullOrWhiteSpace(raw) && Enum.TryParse(raw.Trim(), ignoreCase: true, out value) && Enum.IsDefined(value))
            return true;
        value = default;
        return false;
    }

    private static string EncodePngBase64(SKBitmap bitmap)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 92)
            ?? throw new InvalidOperationException("PNG 编码失败。");
        return Convert.ToBase64String(data.AsSpan());
    }

    private static bool TryParseRect(JsonObject obj, [NotNullWhen(true)] out NormalizedRect? rect)
    {
        rect = null;
        var x = TeachCraftMcpTools.GetDouble(obj, "x");
        var y = TeachCraftMcpTools.GetDouble(obj, "y");
        var w = TeachCraftMcpTools.GetDouble(obj, "width");
        var h = TeachCraftMcpTools.GetDouble(obj, "height");
        if (!x.HasValue || !y.HasValue || !w.HasValue || !h.HasValue) return false;
        var candidate = new NormalizedRect(x.Value, y.Value, w.Value, h.Value).Clamp();
        if (!candidate.IsUsable) return false;
        rect = candidate;
        return true;
    }

    private static object SerializeRect(NormalizedRect r) => new
    {
        x = Math.Round(r.X, 4),
        y = Math.Round(r.Y, 4),
        width = Math.Round(r.Width, 4),
        height = Math.Round(r.Height, 4),
    };

    private static void SavePng(SKBitmap bitmap, string destinationPath)
    {
        var temp = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var data = bitmap.Encode(SKEncodedImageFormat.Png, 95)
                ?? throw new InvalidOperationException("PNG 编码失败。"))
            using (var stream = File.Create(temp))
            {
                data.SaveTo(stream);
            }
            File.Move(temp, destinationPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception) { }
        }
    }
}
