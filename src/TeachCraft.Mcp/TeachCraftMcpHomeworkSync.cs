using System.Diagnostics.CodeAnalysis;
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
/// 1) 读取批次完整页面/名单/区域/模板详情（<c>homework_get_batch_details</c>）；
/// 2) 解码并按框选区域裁剪高清 PNG 供智能体视觉识别（<c>homework_prepare_page_crops</c>）；
/// 3) 上报实时子代理进度（<c>homework_report_external_progress</c>）；
/// 4) 通过领域模型写回 AI 匹配/待确认建议/原因/背面顺延（<c>homework_apply_ai_matches</c>）与 AI 逐题批改结果（<c>homework_apply_ai_gradings</c>），并原子写入同步信号通知已打开的辑册窗口实时刷新可视化。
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
                answerSource = t.AnswerSource.ToString(),
                scoreMode = t.ScoreMode.ToString(),
                questionCount = t.Questions.Count,
                questions = t.Questions.Select(q => new
                {
                    id = q.Id,
                    label = q.Label,
                    standardAnswer = q.Answer,
                    maxScore = q.Score,
                    region = SerializeRect(q.Rect),
                }).ToArray(),
            })
            .ToArray();

        return McpToolCallResult.Json(new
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
        });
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
                return McpToolCallResult.Fail("mode 为 templateQuestions 时需要已保存且包含题目的批改模板（请传 templateId 或先保存模板）。");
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
                    activePageIds: [page.Id]);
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

        return McpToolCallResult.Json(new
        {
            batchId = batch.Id,
            batchName = batch.Name,
            mode,
            outputDirectory = outDir,
            preparedCount = items.Count,
            skippedCount = skipped.Count,
            items,
            skipped,
        });
    }

    public static McpToolCallResult RunReportExternalProgress(
        TeachCraftMcpEnvironment env, JsonObject args, McpActivityTracker? tracker = null)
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

        var stepTitle = parallelAgents > 0
            ? (action == "grade-progress"
                ? $"WorkBuddy {parallelAgents} 个子代理并行批改中"
                : $"WorkBuddy {parallelAgents} 个子代理并行匹配中")
            : (action == "grade-progress" ? "WorkBuddy 正在 AI 批改" : "WorkBuddy 正在智能匹配");

        var focusPage = highlightPageId is { } hId ? batch.Pages.FirstOrDefault(p => p.Id == hId) : null;
        var focusLabel = focusPage is not null
            ? $"{batch.Name} · 第 {focusPage.Index + 1} 页"
            : batch.Name;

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
                prependEntries: customEntries);
        }
        else
        {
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
                RecentEntries: customEntries);

            new ExternalBatchSyncSignalStore(batchStore.RootDirectory).TryWrite(signal);
        }

        return McpToolCallResult.Json(new
        {
            reported = true,
            batchId = batch.Id,
            action,
            phase,
            parallelAgents,
            completedCount = completed,
            totalCount = total,
            summaryText,
        });
    }

    public static McpToolCallResult RunApplyAiMatches(
        TeachCraftMcpEnvironment env, JsonObject args, McpActivityTracker? tracker = null)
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

        if (args["matchRegion"] is JsonObject regionObj)
        {
            if (!TryParseRect(regionObj, out var parsedRegion))
                return McpToolCallResult.Fail("matchRegion 无效，请传入可用的归一化坐标 x, y, width, height。");
            batch.SetMatchRegion(parsedRegion);
        }

        if (!args.TryGetPropertyValue("matches", out var matchesNode) || matchesNode is not JsonArray matchesArr)
            return McpToolCallResult.Fail("请传入 matches 数组。");

        var pageById = batch.Pages.ToDictionary(p => p.Id);
        var studentById = batch.Students.ToDictionary(s => s.Id);
        var autoPairContinuation = TeachCraftMcpTools.GetBool(args, "autoPairContinuation") ?? false;

        var applied = 0;
        var matchedCount = 0;
        var suggestedCount = 0;
        var unmatchedNoteCount = 0;
        var autoPairedCount = 0;
        var skipped = new List<object>();
        var logEntries = new List<ExternalActivityEntry>();
        var nowLabel = DateTimeOffset.Now.ToString("HH:mm:ss");
        Guid? firstHighlightPageId = null;
        Guid? firstSuggestedPageId = null;

        foreach (var entryNode in matchesArr)
        {
            if (entryNode is not JsonObject entry)
            {
                skipped.Add(new { reason = "存在非 JSON 对象条目。" });
                continue;
            }

            var pageIdText = TeachCraftMcpTools.GetString(entry, "pageId");
            if (!Guid.TryParse(pageIdText, out var pageId) || !pageById.TryGetValue(pageId, out var page))
            {
                skipped.Add(new { pageId = pageIdText, reason = "找不到对应的作业页（pageId 无效）。" });
                continue;
            }

            var overwrite = TeachCraftMcpTools.GetBool(entry, "overwriteExisting") ?? false;
            var statusRaw = (TeachCraftMcpTools.GetString(entry, "status") ?? string.Empty).Trim();
            var reason = TeachCraftMcpTools.GetString(entry, "reason")?.Trim();
            var studentIdText = TeachCraftMcpTools.GetString(entry, "studentId");
            Guid? studentId = null;
            if (!string.IsNullOrWhiteSpace(studentIdText))
            {
                if (!Guid.TryParse(studentIdText, out var parsedSid) || !studentById.ContainsKey(parsedSid))
                {
                    skipped.Add(new { pageId, reason = $"找不到对应学生（studentId 无效：{studentIdText}）。" });
                    continue;
                }
                studentId = parsedSid;
            }

            if (string.IsNullOrEmpty(statusRaw))
            {
                var needsConf = TeachCraftMcpTools.GetBool(entry, "needsConfirmation") ?? false;
                statusRaw = studentId is null ? "Unmatched" : (needsConf ? "Suggested" : "Matched");
            }

            if (page.StudentId is not null && !overwrite && page.StudentId != studentId)
            {
                skipped.Add(new { pageId, reason = "该页已匹配其他学生，未启用 overwriteExisting。" });
                continue;
            }

            if (string.Equals(statusRaw, "Unmatched", StringComparison.OrdinalIgnoreCase) || studentId is null)
            {
                var unmatchedReason = string.IsNullOrWhiteSpace(reason) ? "WorkBuddy 未能识别出明确归属。" : reason;
                batch.SetMatchSuggestion(pageId, new PageMatchSuggestion(false, unmatchedReason));
                unmatchedNoteCount++;
                applied++;
                firstHighlightPageId ??= pageId;
                if (logEntries.Count < 8)
                    logEntries.Add(new ExternalActivityEntry(nowLabel, "未匹配", $"第{page.Index + 1}页", unmatchedReason, "warning", pageId));
                continue;
            }

            var sid = studentId.Value;
            var studentName = studentById[sid].Name;
            var currentForStudent = batch.PagesOf(sid).Count(p => p.Id != pageId);
            if (currentForStudent >= batch.ExpectedPagesPerStudent)
            {
                batch.SetMatchSuggestion(pageId, new PageMatchSuggestion(
                    false, "AI 读到的学生已达应交页数上限，请人工匹配。"));
                unmatchedNoteCount++;
                applied++;
                firstHighlightPageId ??= pageId;
                if (logEntries.Count < 8)
                    logEntries.Add(new ExternalActivityEntry(nowLabel, "超限", $"第{page.Index + 1}页 · {studentName}", "已达应交页数上限，请人工确认", "warning", pageId));
                continue;
            }

            if (page.StudentId != sid)
                batch.Match(pageId, sid);

            var isSuggested = string.Equals(statusRaw, "Suggested", StringComparison.OrdinalIgnoreCase)
                || (TeachCraftMcpTools.GetBool(entry, "needsConfirmation") ?? false);

            if (isSuggested)
            {
                var sugReason = string.IsNullOrWhiteSpace(reason) ? "WorkBuddy 建议匹配，请老师复核姓名。" : reason;
                batch.SetMatchSuggestion(pageId, new PageMatchSuggestion(true, sugReason));
                suggestedCount++;
                firstSuggestedPageId ??= pageId;
                if (logEntries.Count < 8)
                    logEntries.Add(new ExternalActivityEntry(nowLabel, "AI建议", $"第{page.Index + 1}页 → {studentName}", sugReason, "warning", pageId));
            }
            else
            {
                batch.SetMatchSuggestion(pageId, null);
                matchedCount++;
                if (logEntries.Count < 8)
                    logEntries.Add(new ExternalActivityEntry(nowLabel, "匹配", $"第{page.Index + 1}页 → {studentName}", string.IsNullOrWhiteSpace(reason) ? "直接匹配" : reason, "success", pageId));
            }

            applied++;
            firstHighlightPageId ??= pageId;
        }

        if (autoPairContinuation && batch.ExpectedPagesPerStudent >= 2)
        {
            var plan = SequentialContinuationPlanner.Plan(batch, batch.ExpectedPagesPerStudent);
            foreach (var item in plan.Assignments)
            {
                batch.Match(item.PageId, item.StudentId);
                autoPairedCount++;
            }
        }

        var now = DateTimeOffset.Now;
        if (!batchStore.Save(batch.Snapshot(now)))
            return McpToolCallResult.Fail(batchStore.LastError ?? "保存作业批次失败，请检查存储权限。");

        var pairSuffix = autoPairedCount > 0 ? $" · 顺延 {autoPairedCount} 页" : string.Empty;
        var customSummary = TeachCraftMcpTools.GetString(args, "summaryText");
        var summaryText = !string.IsNullOrWhiteSpace(customSummary)
            ? customSummary.Trim()
            : $"WorkBuddy AI 匹配已实时同步：直接匹配 {matchedCount} 页 · 待确认 {suggestedCount} 页{pairSuffix} · 未匹配/说明 {unmatchedNoteCount} 页。";

        var finalHighlightId = firstSuggestedPageId ?? firstHighlightPageId;
        if (tracker is not null)
        {
            tracker.PublishCustom(
                batchId: batch.Id,
                action: "match",
                phase: "done",
                stepTitle: "WorkBuddy AI 匹配已实时同步",
                summaryText: summaryText,
                focusLabel: batch.Name,
                toolName: "homework_apply_ai_matches",
                isRunning: false,
                completedCount: applied,
                totalCount: batch.Pages.Count,
                matchedCount: matchedCount + autoPairedCount,
                suggestedCount: suggestedCount,
                unmatchedCount: batch.UnmatchedCount,
                highlightPageId: finalHighlightId,
                prependEntries: logEntries);
        }
        else
        {
            new ExternalBatchSyncSignalStore(batchStore.RootDirectory).TryWrite(new ExternalBatchSyncSignal(
                BatchId: batch.Id,
                Source: "workbuddy-mcp",
                Action: "match",
                UpdatedAtUtc: DateTimeOffset.UtcNow,
                SummaryText: summaryText,
                CompletedCount: applied,
                TotalCount: batch.Pages.Count,
                MatchedCount: matchedCount + autoPairedCount,
                SuggestedCount: suggestedCount,
                UnmatchedCount: batch.UnmatchedCount,
                HighlightPageId: finalHighlightId,
                Phase: "done",
                CurrentStepTitle: "WorkBuddy AI 匹配已实时同步",
                CurrentFocusLabel: batch.Name,
                ToolName: "homework_apply_ai_matches",
                IsRunning: false,
                RecentEntries: logEntries));
        }

        return McpToolCallResult.Json(new
        {
            saved = true,
            liveSyncSignaled = true,
            batchId = batch.Id,
            batchName = batch.Name,
            appliedCount = applied,
            matchedCount,
            suggestedCount,
            autoPairedCount,
            unmatchedNoteCount,
            remainingUnmatchedPages = batch.UnmatchedCount,
            pendingAiSuggestionCount = batch.Pages.Count(p => p.MatchSuggestion is { NeedsConfirmation: true }),
            skipped,
            summaryText,
        });
    }

    public static McpToolCallResult RunApplyAiGradings(
        TeachCraftMcpEnvironment env, JsonObject args, McpActivityTracker? tracker = null)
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

        if (!args.TryGetPropertyValue("gradings", out var gradingsNode) || gradingsNode is not JsonArray gradingsArr)
            return McpToolCallResult.Fail("请传入 gradings 数组。");

        var templateStore = new FileGradingTemplateStore(env.TemplatesDirectory);
        GradingTemplate? template;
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

        var questionById = template?.Questions.ToDictionary(q => q.Id, StringComparer.Ordinal)
            ?? new Dictionary<string, GradingQuestion>(StringComparer.Ordinal);
        var defaultShowScore = template?.ScoreMode == GradingScoreMode.Points;
        var modelName = TeachCraftMcpTools.GetString(args, "modelName")?.Trim();
        if (string.IsNullOrWhiteSpace(modelName)) modelName = "WorkBuddy";
        var preserveManualGrades = TeachCraftMcpTools.GetBool(args, "preserveManualGrades") ?? true;

        var pageById = batch.Pages.ToDictionary(p => p.Id);
        var gradedPagesCount = 0;
        var gradedQuestionCount = 0;
        var manualReviewQuestionsCount = 0;
        var skipped = new List<object>();
        var logEntries = new List<ExternalActivityEntry>();
        var nowLabel = DateTimeOffset.Now.ToString("HH:mm:ss");
        Guid? firstPageId = null;

        foreach (var pageEntryNode in gradingsArr)
        {
            if (pageEntryNode is not JsonObject pageEntry)
            {
                skipped.Add(new { reason = "存在非 JSON 对象条目。" });
                continue;
            }

            var pageIdText = TeachCraftMcpTools.GetString(pageEntry, "pageId");
            if (!Guid.TryParse(pageIdText, out var pageId) || !pageById.TryGetValue(pageId, out var page))
            {
                skipped.Add(new { pageId = pageIdText, reason = "找不到对应的作业页（pageId 无效）。" });
                continue;
            }

            if (!pageEntry.TryGetPropertyValue("results", out var resNode) || resNode is not JsonArray resArr || resArr.Count == 0)
            {
                skipped.Add(new { pageId, reason = "results 不能为空。" });
                continue;
            }

            var nextDict = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
            if (page.Grading is not null)
            {
                foreach (var (existingKey, existingResult) in page.Grading)
                    nextDict[existingKey] = existingResult;
            }

            foreach (var rNode in resArr)
            {
                if (rNode is not JsonObject rObj) continue;
                var qid = TeachCraftMcpTools.GetString(rObj, "questionId")?.Trim();
                if (string.IsNullOrWhiteSpace(qid)) continue;

                if (preserveManualGrades && nextDict.TryGetValue(qid, out var existing) && existing.IsManual)
                    continue;

                var verdictText = TeachCraftMcpTools.GetString(rObj, "verdict") ?? "Unreadable";
                if (!Enum.TryParse<GradingVerdict>(verdictText.Trim(), ignoreCase: true, out var verdict))
                    verdict = GradingVerdict.Unreadable;

                questionById.TryGetValue(qid, out var templateQ);
                var rect = new NormalizedRect(0.05d, 0.05d, 0.9d, 0.2d);
                if (rObj["region"] is JsonObject customReg && TryParseRect(customReg, out var parsedRect))
                    rect = parsedRect;
                else if (templateQ is not null && templateQ.Rect.IsUsable)
                    rect = templateQ.Rect;
                else if (nextDict.TryGetValue(qid, out var oldQ) && oldQ.Rect.IsUsable)
                    rect = oldQ.Rect;

                var defaultMax = templateQ?.Score ?? (verdict == GradingVerdict.Correct ? 5d : 0d);
                var score = TeachCraftMcpTools.GetDouble(rObj, "score")
                    ?? (verdict == GradingVerdict.Correct
                        ? defaultMax
                        : verdict is GradingVerdict.Incorrect or GradingVerdict.Blank ? 0d : defaultMax * 0.5d);
                var showScore = TeachCraftMcpTools.GetBool(rObj, "showScore") ?? defaultShowScore;
                var needsManualReview = TeachCraftMcpTools.GetBool(rObj, "needsManualReview")
                    ?? (verdict is GradingVerdict.Partial or GradingVerdict.Unreadable);
                var confidence = TeachCraftMcpTools.GetDouble(rObj, "confidence");
                if (confidence.HasValue) confidence = Math.Clamp(confidence.Value, 0d, 1d);

                var result = new GradingResult(
                    Verdict: verdict,
                    StudentAnswer: TeachCraftMcpTools.GetString(rObj, "readAnswer")
                        ?? TeachCraftMcpTools.GetString(rObj, "studentAnswer"),
                    CorrectAnswer: TeachCraftMcpTools.GetString(rObj, "expectedAnswer")
                        ?? TeachCraftMcpTools.GetString(rObj, "correctAnswer")
                        ?? templateQ?.Answer,
                    ModelSolvedAnswer: TeachCraftMcpTools.GetString(rObj, "modelSolvedAnswer"),
                    Confidence: confidence,
                    Reason: TeachCraftMcpTools.GetString(rObj, "errorReason")
                        ?? TeachCraftMcpTools.GetString(rObj, "summary")
                        ?? TeachCraftMcpTools.GetString(rObj, "reason"),
                    Model: modelName,
                    GradedAt: DateTimeOffset.UtcNow,
                    Rect: rect,
                    Score: Math.Max(0d, score),
                    Unstable: false,
                    NeedsManualReview: needsManualReview,
                    ReviewReason: TeachCraftMcpTools.GetString(rObj, "reviewReason")
                        ?? (needsManualReview ? (verdict == GradingVerdict.Unreadable ? "无法可靠识读，请老师复核" : "存在疑点，请老师复核") : null),
                    TeacherNote: null,
                    ShowScore: showScore,
                    IsManual: false);

                nextDict[qid] = result;
                gradedQuestionCount++;
                if (needsManualReview) manualReviewQuestionsCount++;
            }

            if (nextDict.Count > 0)
            {
                batch.SetGrading(pageId, nextDict);
                gradedPagesCount++;
                firstPageId ??= pageId;
                if (logEntries.Count < 8)
                {
                    var pageReview = nextDict.Values.Count(v => v.NeedsManualReview);
                    var tone = pageReview > 0 ? "warning" : "success";
                    var student = page.StudentId is { } sid
                        ? batch.Students.FirstOrDefault(s => s.Id == sid)?.Name
                        : null;
                    var targetLabel = string.IsNullOrEmpty(student)
                        ? $"第{page.Index + 1}页"
                        : $"第{page.Index + 1}页 · {student}";
                    var outcome = pageReview > 0
                        ? $"写入 {nextDict.Count} 题 · 待复核 {pageReview} 题"
                        : $"写入 {nextDict.Count} 题";
                    logEntries.Add(new ExternalActivityEntry(nowLabel, "批改", targetLabel, outcome, tone, pageId));
                }
            }
        }

        var now = DateTimeOffset.Now;
        if (!batchStore.Save(batch.Snapshot(now)))
            return McpToolCallResult.Fail(batchStore.LastError ?? "保存作业批次失败，请检查存储权限。");

        var customSummary = TeachCraftMcpTools.GetString(args, "summaryText");
        var summaryText = !string.IsNullOrWhiteSpace(customSummary)
            ? customSummary.Trim()
            : $"WorkBuddy AI 批改已实时同步：共写入 {gradedPagesCount} 页（{gradedQuestionCount} 题），待人工复核 {manualReviewQuestionsCount} 题。";

        if (tracker is not null)
        {
            tracker.PublishCustom(
                batchId: batch.Id,
                action: "grade",
                phase: "done",
                stepTitle: "WorkBuddy AI 批改已实时同步",
                summaryText: summaryText,
                focusLabel: batch.Name,
                toolName: "homework_apply_ai_gradings",
                isRunning: false,
                completedCount: gradedPagesCount,
                totalCount: batch.Pages.Count,
                gradedCount: gradedPagesCount,
                highlightPageId: firstPageId,
                prependEntries: logEntries);
        }
        else
        {
            new ExternalBatchSyncSignalStore(batchStore.RootDirectory).TryWrite(new ExternalBatchSyncSignal(
                BatchId: batch.Id,
                Source: "workbuddy-mcp",
                Action: "grade",
                UpdatedAtUtc: DateTimeOffset.UtcNow,
                SummaryText: summaryText,
                CompletedCount: gradedPagesCount,
                TotalCount: batch.Pages.Count,
                GradedCount: gradedPagesCount,
                HighlightPageId: firstPageId,
                Phase: "done",
                CurrentStepTitle: "WorkBuddy AI 批改已实时同步",
                CurrentFocusLabel: batch.Name,
                ToolName: "homework_apply_ai_gradings",
                IsRunning: false,
                RecentEntries: logEntries));
        }

        return McpToolCallResult.Json(new
        {
            saved = true,
            liveSyncSignaled = true,
            batchId = batch.Id,
            batchName = batch.Name,
            gradedPagesCount,
            gradedQuestionCount,
            manualReviewQuestionsCount,
            skipped,
            summaryText,
        });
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
