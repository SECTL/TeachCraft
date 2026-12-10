using System.Text.Json.Nodes;
using Homework.Core.Grading;
using Homework.Core.Persistence;
using PaperCraft.Core;
using SkiaSharp;
using TeachCraft.Shared;

namespace TeachCraft.Mcp;

/// <summary>
/// WorkBuddy / MCP 与「成卷 · PaperCraft」可视化实时联动处理器：
/// 1) 优先通过本机 NamedPipe Live IPC 拉起并操控运行中的「成卷」窗口（所有修改直接进软件撤销栈并即时刷新预览）；
/// 2) 支持纯内存内联 PNG 预览回传（<c>papercraft_inspect_preview</c>），零临时文件落盘；
/// 3) 当提供 <c>filePath</c> 且桌面窗口离线时，支持只读解析、内存预览与一键离线导出/同步到辑册。
/// </summary>
internal static class TeachCraftMcpPaperCraftSync
{
    public static async Task<McpToolCallResult> RunGetPaperAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token)
    {
        var filePath = TeachCraftMcpTools.GetString(args, "filePath")?.Trim();
        var includeQuestions = TeachCraftMcpTools.GetBool(args, "includeQuestions") ?? true;
        var includeFullStem = TeachCraftMcpTools.GetBool(args, "includeFullStem") ?? false;
        var bringToFront = TeachCraftMcpTools.GetBool(args, "bringToFront") ?? false;

        var liveClient = env.ResolveLiveClient();
        if (string.IsNullOrWhiteSpace(filePath))
        {
            var payload = new JsonObject
            {
                ["includeQuestions"] = includeQuestions,
                ["includeFullStem"] = includeFullStem,
            };
            CopyIfPresent(args, payload, "sectionFilter");
            CopyIfPresent(args, payload, "kindFilter");
            CopyIfPresent(args, payload, "missingAnswerOnly");
            CopyIfPresent(args, payload, "questionIds");

            var resp = await liveClient.TrySendAsync(
                new HomeworkLiveRequest(
                    Action: HomeworkLiveActions.PaperCraftGetState,
                    BringToFront: bringToFront,
                    Payload: payload),
                token).ConfigureAwait(false);

            if (resp is { Ok: true, Data: { } data })
                return McpToolCallResult.Json(data);

            return McpToolCallResult.Fail(resp?.Message
                ?? "当前未连接到运行中的知微「成卷」窗口。请先打开知微软件，或传入 filePath（.docx / .pdf）进行离线解析。");
        }

        // 若传入 filePath：优先直接离线解析，不强行覆盖老师当前打开的窗口（导入窗口请用 papercraft_import_paper）
        try
        {
            var cleanWm = TeachCraftMcpTools.GetBool(args, "cleanWatermarkAndFooters") ?? true;
            var paper = ZxxkPaperParser.ParseFile(filePath, cleanWm);
            return McpToolCallResult.Json(BuildOfflinePaperOverview(paper, args, includeQuestions, includeFullStem));
        }
        catch (PaperCraftException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }
        catch (Exception ex)
        {
            return McpToolCallResult.Fail(ErrorText.Describe(ex, "解析试卷文件"));
        }
    }

    public static async Task<McpToolCallResult> RunImportPaperAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token)
    {
        var filePath = TeachCraftMcpTools.GetString(args, "filePath")?.Trim();
        var loadDemo = TeachCraftMcpTools.GetBool(args, "loadDemo") ?? false;
        var bringToFront = TeachCraftMcpTools.GetBool(args, "bringToFront") ?? true;

        if (!loadDemo && string.IsNullOrWhiteSpace(filePath))
            return McpToolCallResult.Fail("请提供本机 .docx / .pdf 文件路径 filePath，或设置 loadDemo=true 载入演示卷。");

        var toolArgs = new JsonObject { ["loadDemo"] = loadDemo };
        if (!string.IsNullOrWhiteSpace(filePath))
            toolArgs["filePath"] = Path.GetFullPath(filePath);

        return await ForwardLiveToolAsync(env, "import_or_load_paper", toolArgs, bringToFront, token).ConfigureAwait(false);
    }

    public static async Task<McpToolCallResult> RunEditQuestionsAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token)
    {
        var operation = (TeachCraftMcpTools.GetString(args, "operation") ?? "update").Trim().ToLowerInvariant();
        var bringToFront = TeachCraftMcpTools.GetBool(args, "bringToFront") ?? true;

        var toolName = operation switch
        {
            "update" => "update_questions",
            "rename_section" => "rename_section",
            "add" => "add_question",
            "remove" => "remove_questions",
            "reorder" or "renumber" or "reorder_or_renumber" => "reorder_or_renumber_questions",
            _ => null,
        };
        if (toolName is null)
            return McpToolCallResult.Fail($"不支持的 operation：{operation}（可选：update / rename_section / add / remove / reorder）。");

        var forwarded = args.DeepClone().AsObject();
        forwarded.Remove("operation");
        forwarded.Remove("bringToFront");
        return await ForwardLiveToolAsync(env, toolName, forwarded, bringToFront, token).ConfigureAwait(false);
    }

    public static async Task<McpToolCallResult> RunUpdateSettingsAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token)
    {
        var bringToFront = TeachCraftMcpTools.GetBool(args, "bringToFront") ?? true;
        var forwarded = args.DeepClone().AsObject();
        forwarded.Remove("bringToFront");
        return await ForwardLiveToolAsync(env, "update_settings", forwarded, bringToFront, token).ConfigureAwait(false);
    }

    public static async Task<McpToolCallResult> RunInspectPreviewAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token)
    {
        var filePath = TeachCraftMcpTools.GetString(args, "filePath")?.Trim();
        var previewKindStr = TeachCraftMcpTools.GetString(args, "previewKind")?.Trim();
        var cardStyleStr = TeachCraftMcpTools.GetString(args, "answerCardStyle")?.Trim();
        var pageNumber = TeachCraftMcpTools.GetInt(args, "pageNumber");
        var maxEdge = Math.Clamp(TeachCraftMcpTools.GetInt(args, "maxEdge") ?? 1600, 300, 2800);
        var bringToFront = TeachCraftMcpTools.GetBool(args, "bringToFront") ?? false;

        if (string.IsNullOrWhiteSpace(filePath))
        {
            var payload = new JsonObject { ["maxEdge"] = maxEdge };
            if (!string.IsNullOrWhiteSpace(previewKindStr)) payload["previewKind"] = previewKindStr;
            if (!string.IsNullOrWhiteSpace(cardStyleStr)) payload["answerCardStyle"] = cardStyleStr;
            if (pageNumber.HasValue) payload["pageNumber"] = pageNumber.Value;

            var resp = await env.ResolveLiveClient().TrySendAsync(
                new HomeworkLiveRequest(
                    Action: HomeworkLiveActions.PaperCraftInspectPreview,
                    BringToFront: bringToFront,
                    Payload: payload),
                token).ConfigureAwait(false);

            if (resp is not { Ok: true, Data: { } data })
            {
                return McpToolCallResult.Fail(resp?.Message
                    ?? "无法连接运行中的知微「成卷」窗口；请先打开知微软件，或传入 filePath 直接离线渲染预览。");
            }

            var b64 = data["imageBase64"]?.GetValue<string>();
            var meta = data.DeepClone().AsObject();
            meta.Remove("imageBase64");
            meta["mode"] = "live_in_memory";
            if (string.IsNullOrWhiteSpace(b64))
                return McpToolCallResult.Fail("成卷窗口未返回预览图像数据。");

            return McpToolCallResult.JsonWithImages(meta, [new McpImageContent("image/png", b64)]);
        }

        // 离线单页预览（纯内存编码 PNG，零临时文件）
        try
        {
            var paper = ZxxkPaperParser.ParseFile(filePath, cleanBoilerplate: true);
            var settings = BuildOfflineSettings(paper, args);
            IReadOnlyList<SKBitmap> pages = (previewKindStr ?? "AnswerCard").Trim().ToLowerInvariant() switch
            {
                "studentpaper" or "student" => ExamPaperPdfRenderer.RenderPages(paper, settings, teacherAnswerEdition: false, dpi: 144f),
                "teacheranswers" or "teacher" => ExamPaperPdfRenderer.RenderPages(paper, settings, teacherAnswerEdition: true, dpi: 144f),
                _ => ExamAnswerCardGenerator.RenderAnswerCard(
                    paper, settings.EffectiveHeader, settings.AnswerCardStyle,
                    dpi: 144f, preventOrphanLastPage: settings.PreventOrphanLastPage,
                    zhixueConfig: settings.EffectiveZhixueCard).Pages,
            };
            try
            {
                if (pages.Count == 0)
                    return McpToolCallResult.Fail("未能渲染出任何预览页。");

                var idx = Math.Clamp((pageNumber ?? 1) - 1, 0, pages.Count - 1);
                var bmp = pages[idx];
                var (pngBytes, w, h) = EncodeScaledPng(bmp, maxEdge);
                var meta = new JsonObject
                {
                    ["ok"] = true,
                    ["mode"] = "offline_in_memory",
                    ["mainTitle"] = paper.MainTitle,
                    ["questionCount"] = paper.Questions.Count,
                    ["previewKind"] = previewKindStr ?? "AnswerCard",
                    ["answerCardStyle"] = settings.AnswerCardStyle.ToString(),
                    ["pageNumber"] = idx + 1,
                    ["totalPages"] = pages.Count,
                    ["width"] = w,
                    ["height"] = h,
                };
                return McpToolCallResult.JsonWithImages(meta, [new McpImageContent("image/png", Convert.ToBase64String(pngBytes))]);
            }
            finally
            {
                foreach (var p in pages) p.Dispose();
            }
        }
        catch (PaperCraftException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }
        catch (Exception ex)
        {
            return McpToolCallResult.Fail(ErrorText.Describe(ex, "渲染试卷预览"));
        }
    }

    public static async Task<McpToolCallResult> RunExportOrSyncAsync(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken token)
    {
        var action = (TeachCraftMcpTools.GetString(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
        var filePath = TeachCraftMcpTools.GetString(args, "filePath")?.Trim();
        var bringToFront = TeachCraftMcpTools.GetBool(args, "bringToFront") ?? true;

        if (action == "undo")
            return await ForwardLiveToolAsync(env, "undo_last_change", new JsonObject(), bringToFront, token).ConfigureAwait(false);

        if (action is not ("export" or "sync_homework"))
            return McpToolCallResult.Fail($"不支持的 action：{action}（可选：export / sync_homework / undo）。");

        if (string.IsNullOrWhiteSpace(filePath))
        {
            var toolArgs = new JsonObject { ["action"] = action };
            CopyIfPresent(args, toolArgs, "outputDirectory");
            CopyIfPresent(args, toolArgs, "asAnswerCardMode");
            return await ForwardLiveToolAsync(env, "export_or_sync_paper", toolArgs, bringToFront, token).ConfigureAwait(false);
        }

        // 离线导出 / 同步到辑册（不依赖打开的 GUI 窗口）
        try
        {
            var paper = ZxxkPaperParser.ParseFile(filePath, cleanBoilerplate: true);
            var settings = BuildOfflineSettings(paper, args);
            if (action == "export")
            {
                var outDir = TeachCraftMcpTools.GetString(args, "outputDirectory")?.Trim();
                if (string.IsNullOrWhiteSpace(outDir))
                    return McpToolCallResult.Fail("导出时必须提供 outputDirectory。");

                var fullDir = Path.GetFullPath(outDir);
                var res = PaperCraftExportService.ExportAll(paper, settings, fullDir);
                return McpToolCallResult.Json(new
                {
                    ok = true,
                    mode = "offline",
                    outputDirectory = fullDir,
                    questionCount = paper.Questions.Count,
                    studentPdfPath = res.StudentPdfPath,
                    studentDocxPath = res.StudentDocxPath,
                    teacherAnswerPdfPath = res.TeacherAnswerPdfPath,
                    teacherAnswerDocxPath = res.TeacherAnswerDocxPath,
                    answerCardPdfPath = res.AnswerCardPdfPath,
                    postLayoutPdfPath = res.PostLayoutPdfPath,
                });
            }

            var asCard = TeachCraftMcpTools.GetBool(args, "asAnswerCardMode") ?? true;
            var store = new FileGradingTemplateStore(env.TemplatesDirectory);
            var tpl = PaperCraftExportService.SyncToHomeworkAssignment(paper, settings, store, asCard);
            return McpToolCallResult.Json(new
            {
                ok = true,
                mode = "offline",
                templateId = tpl.Id.ToString(),
                name = tpl.Name,
                workMode = tpl.WorkMode.ToString(),
                questionCount = tpl.Questions.Count,
                pageWidth = tpl.PageWidth,
                pageHeight = tpl.PageHeight,
            });
        }
        catch (PaperCraftException ex)
        {
            return McpToolCallResult.Fail(ex.Message);
        }
        catch (Exception ex)
        {
            return McpToolCallResult.Fail(ErrorText.Describe(ex, action == "export" ? "离线导出试卷" : "离线同步到辑册"));
        }
    }

    private static async Task<McpToolCallResult> ForwardLiveToolAsync(
        TeachCraftMcpEnvironment env,
        string toolName,
        JsonObject toolArgs,
        bool bringToFront,
        CancellationToken token)
    {
        var resp = await env.ResolveLiveClient().TrySendAsync(
            new HomeworkLiveRequest(
                Action: HomeworkLiveActions.PaperCraftExecuteTool,
                BringToFront: bringToFront,
                Payload: new JsonObject
                {
                    ["toolName"] = toolName,
                    ["arguments"] = toolArgs,
                }),
            token).ConfigureAwait(false);

        if (resp is null)
            return McpToolCallResult.Fail("无法连接到运行中的知微桌面端「成卷」窗口（请先启动知微软件后重试）。");

        if (!resp.Ok)
            return McpToolCallResult.Fail(resp.Message ?? resp.Data?["error"]?.GetValue<string>() ?? "成卷工具执行失败。");

        return resp.Data is not null
            ? McpToolCallResult.Json(resp.Data)
            : McpToolCallResult.Ok(resp.Message ?? "已完成。");
    }

    private static JsonObject BuildOfflinePaperOverview(
        ParsedExamPaper paper, JsonObject args, bool includeQuestions, bool includeFullStem)
    {
        var secFilter = TeachCraftMcpTools.GetString(args, "sectionFilter");
        var missingOnly = TeachCraftMcpTools.GetBool(args, "missingAnswerOnly") ?? false;
        var kindStr = TeachCraftMcpTools.GetString(args, "kindFilter");
        ParsedQuestionKind? kindFilter = !string.IsNullOrWhiteSpace(kindStr) && Enum.TryParse<ParsedQuestionKind>(kindStr, true, out var pk)
            ? pk : null;

        var sections = new JsonArray();
        foreach (var g in paper.Questions.GroupBy(q => q.SectionTitle, StringComparer.Ordinal))
        {
            sections.Add(new JsonObject
            {
                ["sectionTitle"] = g.Key,
                ["cardHeading"] = ExamQuestionFormatHelper.NormalizeCardSectionHeading(g.Key, "解答题"),
                ["count"] = g.Count(),
                ["scoreSum"] = Math.Round(g.Sum(q => Math.Max(0, q.Score)), 2),
                ["firstId"] = g.First().Id,
                ["lastId"] = g.Last().Id,
            });
        }

        var missingIds = new JsonArray();
        foreach (var q in paper.Questions.Where(q => string.IsNullOrWhiteSpace(q.Answer))) missingIds.Add(q.Id);
        var diagramIds = new JsonArray();
        foreach (var q in paper.Questions.Where(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard)) diagramIds.Add(q.Id);

        var obj = new JsonObject
        {
            ["ok"] = true,
            ["mode"] = "offline_parse",
            ["sourcePath"] = paper.SourcePath,
            ["mainTitle"] = paper.MainTitle,
            ["questionCount"] = paper.Questions.Count,
            ["totalScore"] = Math.Round(paper.TotalScore, 2),
            ["sections"] = sections,
            ["diagnostics"] = new JsonObject
            {
                ["missingAnswerCount"] = missingIds.Count,
                ["missingAnswerIds"] = missingIds,
                ["answerCardDiagramIds"] = diagramIds,
            },
        };

        if (includeQuestions)
        {
            var arr = new JsonArray();
            for (var i = 0; i < paper.Questions.Count; i++)
            {
                var q = paper.Questions[i];
                if (!string.IsNullOrWhiteSpace(secFilter) && !q.SectionTitle.Contains(secFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (kindFilter.HasValue && q.Kind != kindFilter.Value) continue;
                if (missingOnly && !string.IsNullOrWhiteSpace(q.Answer)) continue;
                var stem = (q.Stem ?? string.Empty).Replace("\r\n", "\n");
                arr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["id"] = q.Id,
                    ["sectionTitle"] = q.SectionTitle,
                    ["kind"] = q.Kind.ToString(),
                    ["score"] = q.Score,
                    ["stem"] = includeFullStem ? stem : (stem.Length > 120 ? stem[..120] + "…" : stem),
                    ["answer"] = q.Answer,
                    ["imageCount"] = q.EffectiveImages.Count,
                    ["blankCount"] = ExamQuestionFormatHelper.CountBlankSlots(q),
                    ["showsImageOnAnswerCard"] = ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(q),
                });
            }
            obj["questions"] = arr;
        }
        return obj;
    }

    private static ExamTypesetSettings BuildOfflineSettings(ParsedExamPaper paper, JsonObject args)
    {
        var paperSize = ExamPaperSize.B4TwoColumn;
        if (TeachCraftMcpTools.GetString(args, "paperSize") is { } ps && Enum.TryParse<ExamPaperSize>(ps, true, out var parsedSize))
            paperSize = parsedSize;

        var cardStyle = ExamAnswerCardStyle.Zhixuewang;
        if (TeachCraftMcpTools.GetString(args, "answerCardStyle") is { } cs && Enum.TryParse<ExamAnswerCardStyle>(cs, true, out var parsedStyle))
            cardStyle = parsedStyle;

        var dpi = Math.Clamp(TeachCraftMcpTools.GetInt(args, "pdfDpi") ?? 600, 150, 1200);
        var zxLayout = ZhixueCardLayout.TwoColumnB4;
        if (TeachCraftMcpTools.GetString(args, "zhixueLayout") is { } zl && Enum.TryParse<ZhixueCardLayout>(zl, true, out var parsedZl))
            zxLayout = parsedZl;

        var zxDigits = Math.Clamp(TeachCraftMcpTools.GetInt(args, "zhixueExamIdDigits") ?? 8, 4, 12);
        var title = TeachCraftMcpTools.GetString(args, "mainTitle")?.Trim();
        var header = new ExamHeaderConfig { MainTitle = string.IsNullOrWhiteSpace(title) ? paper.MainTitle : title };

        return new ExamTypesetSettings(
            PaperSize: paperSize,
            Header: header,
            PostLayoutDpi: dpi,
            AnswerCardStyle: cardStyle,
            PdfDpi: dpi,
            ZhixueCard: new ZhixueAnswerCardConfig(Layout: zxLayout, ExamIdDigits: zxDigits));
    }

    private static (byte[] Bytes, int Width, int Height) EncodeScaledPng(SKBitmap bmp, int maxEdge)
    {
        var longest = Math.Max(bmp.Width, bmp.Height);
        if (longest <= maxEdge)
        {
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 92);
            return (data.ToArray(), bmp.Width, bmp.Height);
        }
        var scale = maxEdge / (double)longest;
        var tw = Math.Max(1, (int)Math.Round(bmp.Width * scale));
        var th = Math.Max(1, (int)Math.Round(bmp.Height * scale));
        using var resized = bmp.Resize(new SKImageInfo(tw, th, bmp.ColorType, bmp.AlphaType), new SKSamplingOptions(SKCubicResampler.Mitchell));
        var target = resized ?? bmp;
        using var rImg = SKImage.FromBitmap(target);
        using var rData = rImg.Encode(SKEncodedImageFormat.Png, 90);
        return (rData.ToArray(), target.Width, target.Height);
    }

    private static void CopyIfPresent(JsonObject src, JsonObject dst, string key)
    {
        if (src.TryGetPropertyValue(key, out var node) && node is not null)
            dst[key] = node.DeepClone();
    }
}
