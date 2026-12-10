using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.Core.Grading;
using PaperCraft.Core;
using TeachCraft.Shared;

namespace PaperCraft.App.Agent;

/// <summary>单次成卷 Agent 工具执行的结构化回执（同时服务软件内 Agent 与 WorkBuddy Live IPC）。</summary>
public sealed record PaperCraftToolResult(
    bool Success,
    string JsonPayload,
    string BadgeTitle,
    string BadgeDetail,
    string Tone = "neutral",
    bool IsUndoableMutation = false,
    string? FocusQuestionId = null,
    PaperPreviewKind? FocusPreviewKind = null,
    int? FocusPageNumber = null);

/// <summary>
/// 「成卷 · PaperCraft」统一工具执行器：
/// 1) 供内置 ReAct Agent 与 WorkBuddy MCP Live IPC 共用同一套工具逻辑与校验；
/// 2) 所有变更类工具先压入 <see cref="PaperCraftViewModel.PushUndoSnapshot"/> 撤销栈，
///    并通过 <see cref="PaperCraftViewModel.RunBatchUpdate"/> 合并为单次预览重绘；
/// 3) 全程在本地内存与用户指定路径运行，零额外联网。
/// </summary>
public sealed class PaperCraftAgentToolExecutor
{
    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly HashSet<string> MutationToolNames = new(StringComparer.Ordinal)
    {
        "update_questions",
        "rename_section",
        "add_question",
        "remove_questions",
        "reorder_or_renumber_questions",
        "update_settings",
        "import_or_load_paper",
        "export_or_sync_paper",
        "undo_last_change",
    };

    private readonly PaperCraftViewModel _vm;
    private readonly Func<Action, Task> _runOnUiAsync;

    public PaperCraftAgentToolExecutor(
        PaperCraftViewModel viewModel,
        Func<Action, Task>? runOnUiAsync = null)
    {
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _runOnUiAsync = runOnUiAsync ?? (action =>
        {
            action();
            return Task.CompletedTask;
        });
    }

    public static bool IsMutationTool(string name) => MutationToolNames.Contains(name);

    public static string DescribeToolVerb(string name) => name switch
    {
        "get_paper_overview" => "查看试卷概况与排版设置",
        "list_questions" => "列出试题清单",
        "get_question" => "读取试题全文详情",
        "update_questions" => "批量修改试题",
        "rename_section" => "重命名/归并大题",
        "add_question" => "新增试题",
        "remove_questions" => "删除试题",
        "reorder_or_renumber_questions" => "调整题序 / 顺排题号",
        "update_settings" => "调整版面与答题卡设置",
        "set_preview" => "切换预览视图/页码",
        "import_or_load_paper" => "导入试卷或载入演示卷",
        "export_or_sync_paper" => "导出成品或同步到辑册",
        "undo_last_change" => "撤销上一步修改",
        _ => name,
    };

    public IReadOnlyList<MasterAgentToolSpec> BuildToolSpecs() =>
    [
        new(
            "get_paper_overview",
            "读取当前成卷窗口的试卷总览：标题、来源、总题数、总分、各大题分组统计、当前预览视图与页码、全部版面/卷头/答题卡/智学网 8 项设置，以及体检诊断（缺答案题号、答题卡会印出附图的题号、重复题号）。",
            Schema([], [])),

        new(
            "list_questions",
            "按可选条件列出试题清单（支持按大题名、题型、题号列表或仅缺答案筛选）。默认返回题干摘要以节省上下文；需要完整题干时设 includeFullStem=true。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["sectionFilter"] = Str("按大题名称包含筛选（如 作图、实验、填空）"),
                ["kindFilter"] = StrEnum("按题型筛选", Enum.GetNames<ParsedQuestionKind>()),
                ["questionIds"] = StrArr("仅返回指定题号列表"),
                ["missingAnswerOnly"] = Bool("仅返回缺少标准答案的题目（默认 false）"),
                ["includeFullStem"] = Bool("是否返回完整题干与解析（默认 false 返回摘要）"),
            }, [])),

        new(
            "get_question",
            "读取一道或多道指定题号的完整信息（含完整题干、选项、标准答案、解析、大题名、分值、题型、图片数、填空数、是否在答题卡印附图）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["questionId"] = Str("单道题号（与 questionIds 二选一）"),
                ["questionIds"] = StrArr("多道题号列表"),
            }, [])),

        new(
            "update_questions",
            "批量修改一道或多道试题的题号、大题名、题干、选项、标准答案、解析、分值或题型（整批合并为 1 步撤销，保留原有插图；仅在题干文本实际变化时重建图文块）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["updates"] = ObjArr("待修改条目数组", new Dictionary<string, JsonObject>
                {
                    ["questionId"] = Str("原题号（必填）"),
                    ["newId"] = Str("新题号（可选）"),
                    ["sectionTitle"] = Str("新大题标题（如 四、作图题、五、实验探究题）"),
                    ["stem"] = Str("新题干内容（保留原图）"),
                    ["optionsText"] = Str("新选项文本（选择题用，如 A. ... B. ...）"),
                    ["answer"] = Str("新标准答案"),
                    ["explanation"] = Str("新解析文本"),
                    ["score"] = Num("新分值（>= 0）"),
                    ["kind"] = StrEnum("新题型", Enum.GetNames<ParsedQuestionKind>()),
                }, ["questionId"]),
                ["reason"] = Str("本次修改的简短说明（用于撤销栈记录）"),
            }, ["updates"])),

        new(
            "rename_section",
            "批量重命名或归并大题标题（按原大题名包含匹配，或直接按 questionIds 指定），可选同步统一这批题目的题型（kind）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["fromSection"] = Str("原大题名称（精确或包含匹配；与 questionIds 二选一）"),
                ["questionIds"] = StrArr("要归入目标大题的题号列表"),
                ["toSection"] = Str("目标大题标题（如 五、实验探究题）"),
                ["setKind"] = StrEnum("可选，同时把命中题目的题型统一设为该值", Enum.GetNames<ParsedQuestionKind>()),
            }, ["toSection"])),

        new(
            "add_question",
            "新增一道试题（可指定插入到某题之后 afterQuestionId 或 0 基位置 insertIndex，默认追加到末尾；可撤销）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["id"] = Str("题号（留空则自动递增）"),
                ["sectionTitle"] = Str("所属大题名（留空沿用相邻题大题）"),
                ["kind"] = StrEnum("题型（默认 ShortAnswer）", Enum.GetNames<ParsedQuestionKind>()),
                ["score"] = Num("分值（默认 5）"),
                ["stem"] = Str("题干正文（必填）"),
                ["optionsText"] = Str("选择题选项（可选）"),
                ["answer"] = Str("标准答案（可选）"),
                ["explanation"] = Str("解析（可选）"),
                ["afterQuestionId"] = Str("可选，插入到该题号之后"),
                ["insertIndex"] = Int("可选，0 基插入位置", 0, 500),
            }, ["stem"])),

        new(
            "remove_questions",
            "删除指定的一道或多道试题，可选顺排剩余题号（可撤销）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["questionIds"] = StrArr("待删除题号列表"),
                ["renumber"] = Bool("删除后是否从 1 起重新顺排题号（默认 false）"),
            }, ["questionIds"])),

        new(
            "reorder_or_renumber_questions",
            "调整试题顺序或从指定数字重新顺排全部题号（支持单题移动 moveQuestionId + afterQuestionId/targetIndex、整表指定 orderedIds，以及 renumberFrom=1）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["moveQuestionId"] = Str("要移动的单道题号"),
                ["afterQuestionId"] = Str("移动到该题号之后（传空串移到最前）"),
                ["targetIndex"] = Int("目标 0 基下标（与 afterQuestionId 二选一）", 0, 500),
                ["orderedIds"] = StrArr("完整或前置的新题号顺序数组"),
                ["renumberFrom"] = Int("可选，按当前顺序从该数字起重新顺排全部题号（通常传 1）", 1, 999),
            }, [])),

        new(
            "update_settings",
            "一次性调整试卷纸张、分栏、字号、行距、PDF DPI、选择题括号、卷头字段/开关、教师卷版式、印前拼版、导出开关、答题卡样式（按题序/按题型/智学网）以及智学网 8 项专属参数（全部字段可选，单步可撤销）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["mainTitle"] = Str("主标题"),
                ["subtitle"] = Str("副标题 / 学科年级"),
                ["metaLine"] = Str("考试时长与满分说明"),
                ["noticeLine"] = Str("考生注意事项"),
                ["bindingFieldsText"] = Str("每页密封线考生信息栏文字"),
                ["headerAlignment"] = StrEnum("卷头对齐", Enum.GetNames<ExamHeaderAlignment>()),
                ["showMainTitle"] = Bool("显示主标题"),
                ["showSubtitle"] = Bool("显示副标题"),
                ["showMetaLine"] = Bool("显示时长满分"),
                ["showNoticeLine"] = Bool("显示注意事项"),
                ["showCandidateFields"] = Bool("显示密封线考生填写栏"),
                ["showBindingLine"] = Bool("每张纸均印装订密封线"),
                ["showScoreTable"] = Bool("显示卷首评分栏"),
                ["cleanWatermarkAndFooters"] = Bool("导入时自动清洗水印与页眉页脚"),
                ["paperSize"] = StrEnum("纸张与分栏", Enum.GetNames<ExamPaperSize>()),
                ["answerMode"] = StrEnum("题干与答案分离模式", Enum.GetNames<AnswerOutputMode>()),
                ["postLayout"] = StrEnum("印前拼版方式", Enum.GetNames<PrintPostLayout>()),
                ["blankPlacement"] = StrEnum("印前补白页位置", Enum.GetNames<PostLayoutBlankPlacement>()),
                ["imageSizePreset"] = StrEnum("题目插图尺寸密度", Enum.GetNames<ExamImageSizePreset>()),
                ["choiceParenthesisStyle"] = StrEnum("选择题括号大小统一", Enum.GetNames<ChoiceParenthesisStyle>()),
                ["keepAnswerSpaceOnStudentPaper"] = Bool("启用答题卡时仍在学生卷保留大段作答空白"),
                ["preventOrphanLastPage"] = Bool("自动收拢末页孤行/孤框"),
                ["teacherPaperMode"] = StrEnum("教师答案卷纸张模式", Enum.GetNames<TeacherEditionPaperMode>()),
                ["titleFontSizePt"] = Num("标题字号 pt（12–28）"),
                ["bodyFontSizePt"] = Num("正文字号 pt（8–16）"),
                ["lineSpacing"] = Num("行距倍率（1.1–2.2）"),
                ["pdfDpi"] = Int("PDF 输出 DPI（150–1200，推荐 600）", 150, 1200),
                ["answerCardStyle"] = StrEnum("答题卡样式", Enum.GetNames<ExamAnswerCardStyle>()),
                ["generateAnswerCard"] = Bool("同时生成配套答题卡"),
                ["exportDocx"] = Bool("导出 Word (.docx)"),
                ["exportPdf"] = Bool("导出 PDF"),
                ["syncAsAnswerCardMode"] = Bool("同步到辑册时默认采用答题卡判卡模式"),
                ["zhixueLayout"] = StrEnum("智学网答题卡栏数版面", Enum.GetNames<ZhixueCardLayout>()),
                ["zhixueExamIdMode"] = StrEnum("智学网考号版式", Enum.GetNames<ZhixueExamIdMode>()),
                ["zhixueExamIdDigits"] = Int("智学网准考证号位数（4–12）", 4, 12),
                ["zhixueEnableForbiddenZone"] = Bool("智学网启用禁止作答区"),
                ["zhixueShowTopReportBannerAndQr"] = Bool("智学网显示顶部报告查询栏与二维码"),
                ["zhixueShowPageFooter"] = Bool("智学网显示底部页码与识别方块"),
                ["zhixueSplitSingleAndMultipleChoice"] = Bool("智学网拆分单选题与多选题区块"),
                ["zhixueSyncExamIdGridToHomework"] = Bool("同步到辑册时记录准考证号填涂区"),
            }, [])),

        new(
            "set_preview",
            "切换中间实时预览的视图（学生考卷 / 教师答案 / 答题卡）、可选答题卡样式、页码（1 基）或左侧选中的题号。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["previewKind"] = StrEnum("预览视图", Enum.GetNames<PaperPreviewKind>()),
                ["answerCardStyle"] = StrEnum("可选，同时切换答题卡样式", Enum.GetNames<ExamAnswerCardStyle>()),
                ["pageNumber"] = Int("可选，跳转至第几页（1 基）", 1, 200),
                ["selectQuestionId"] = Str("可选，在左侧试题表高亮选中该题号"),
                ["zoomToFit"] = Bool("可选，是否适应画布缩放"),
            }, [])),

        new(
            "import_or_load_paper",
            "导入本机 Word (.docx) / PDF 试卷文件，或载入内置演示卷（可撤销）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["filePath"] = Str("本机 .docx 或 .pdf 文件完整路径"),
                ["loadDemo"] = Bool("是否载入内置示例演示卷（默认 false）"),
            }, [])),

        new(
            "export_or_sync_paper",
            "一键导出全部排版成品（学生卷 PDF/Word、教师答案卷、配套答题卡、印前拼版）到指定目录，或把当前试卷同步到「辑册 · 布置作业」。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["action"] = StrEnum("执行动作", ["export", "sync_homework"]),
                ["outputDirectory"] = Str("当 action=export 时的目标输出目录完整路径"),
                ["asAnswerCardMode"] = Bool("当 action=sync_homework 时可选覆盖是否采用答题卡模式"),
            }, ["action"])),

        new(
            "undo_last_change",
            "撤销成卷窗口最近一步变更（恢复试题与全部排版设置并刷新预览）。",
            Schema([], [])),
    ];

    public Task<PaperCraftToolResult> ExecuteAsync(string name, string argumentsJson, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        JsonObject args;
        try
        {
            args = string.IsNullOrWhiteSpace(argumentsJson)
                ? new JsonObject()
                : (JsonNode.Parse(argumentsJson) as JsonObject ?? new JsonObject());
        }
        catch (JsonException)
        {
            return Task.FromResult(FailResult(name, "工具参数 JSON 格式无效，请检查后重试。"));
        }

        return ExecuteAsync(name, args, token);
    }

    public async Task<PaperCraftToolResult> ExecuteAsync(string name, JsonObject args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        PaperCraftToolResult? result = null;
        await _runOnUiAsync(() =>
        {
            try
            {
                result = name switch
                {
                    "get_paper_overview" => RunGetOverview(),
                    "list_questions" => RunListQuestions(args),
                    "get_question" => RunGetQuestion(args),
                    "update_questions" => RunUpdateQuestions(args),
                    "rename_section" => RunRenameSection(args),
                    "add_question" => RunAddQuestion(args),
                    "remove_questions" => RunRemoveQuestions(args),
                    "reorder_or_renumber_questions" => RunReorderOrRenumber(args),
                    "update_settings" => RunUpdateSettings(args),
                    "set_preview" => RunSetPreview(args),
                    "import_or_load_paper" => RunImportOrLoad(args),
                    "export_or_sync_paper" => RunExportOrSync(args),
                    "undo_last_change" => RunUndo(),
                    _ => FailResult(name, $"未知工具：{name}"),
                };
            }
            catch (PaperCraftException ex)
            {
                result = FailResult(name, ex.Message);
            }
            catch (Exception ex)
            {
                result = FailResult(name, ErrorText.Describe(ex, DescribeToolVerb(name)));
            }
        }).ConfigureAwait(false);

        return result ?? FailResult(name, "工具未返回执行结果。");
    }

    public JsonObject BuildOverviewJson()
    {
        var snap = _vm.BuildPaperSnapshot();
        var s = _vm.BuildSettings();
        var h = s.EffectiveHeader;
        var zx = s.EffectiveZhixueCard;

        var sections = new JsonArray();
        var secOrder = new List<(string Title, List<ParsedExamQuestion> Items)>();
        var secMap = new Dictionary<string, List<ParsedExamQuestion>>(StringComparer.Ordinal);
        foreach (var q in snap.Questions)
        {
            if (!secMap.TryGetValue(q.SectionTitle, out var list))
            {
                list = [];
                secMap[q.SectionTitle] = list;
                secOrder.Add((q.SectionTitle, list));
            }
            list.Add(q);
        }
        foreach (var (title, items) in secOrder)
        {
            sections.Add(new JsonObject
            {
                ["sectionTitle"] = title,
                ["cardHeading"] = ExamQuestionFormatHelper.NormalizeCardSectionHeading(title, "解答题"),
                ["count"] = items.Count,
                ["scoreSum"] = Math.Round(items.Sum(i => Math.Max(0, i.Score)), 2),
                ["firstId"] = items[0].Id,
                ["lastId"] = items[^1].Id,
                ["kinds"] = new JsonArray(items.Select(i => i.Kind.ToString()).Distinct().Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()),
            });
        }

        var missingAnswers = snap.Questions.Where(q => string.IsNullOrWhiteSpace(q.Answer)).Select(q => q.Id).ToArray();
        var cardDiagrams = snap.Questions.Where(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard).Select(q => q.Id).ToArray();
        var duplicateIds = snap.Questions.GroupBy(q => q.Id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();

        return new JsonObject
        {
            ["ok"] = true,
            ["sourceLabel"] = _vm.SourceLabel,
            ["sourcePath"] = _vm.SourcePath,
            ["mainTitle"] = h.MainTitle,
            ["subtitle"] = h.Subtitle,
            ["questionCount"] = snap.Questions.Count,
            ["totalScore"] = Math.Round(snap.TotalScore, 2),
            ["selectedQuestionId"] = _vm.SelectedQuestion?.Id,
            ["undoCount"] = _vm.UndoCount,
            ["preview"] = new JsonObject
            {
                ["kind"] = _vm.PreviewKind.ToString(),
                ["pageNumber"] = _vm.CurrentPreviewPageNumber,
                ["totalPages"] = _vm.PreviewPageCount,
                ["zoomPercent"] = Math.Round(_vm.ZoomPercent, 1),
            },
            ["sections"] = sections,
            ["diagnostics"] = new JsonObject
            {
                ["missingAnswerCount"] = missingAnswers.Length,
                ["missingAnswerIds"] = ToJsonArray(missingAnswers),
                ["answerCardDiagramIds"] = ToJsonArray(cardDiagrams),
                ["duplicateIds"] = ToJsonArray(duplicateIds),
            },
            ["settings"] = new JsonObject
            {
                ["paperSize"] = s.PaperSize.ToString(),
                ["answerMode"] = s.AnswerMode.ToString(),
                ["postLayout"] = s.PostLayout.ToString(),
                ["blankPlacement"] = s.BlankPlacement.ToString(),
                ["imageSizePreset"] = s.ImageSizePreset.ToString(),
                ["choiceParenthesisStyle"] = s.ChoiceParenthesisStyle.ToString(),
                ["keepAnswerSpaceOnStudentPaper"] = s.KeepAnswerSpaceOnStudentPaper,
                ["preventOrphanLastPage"] = s.PreventOrphanLastPage,
                ["teacherPaperMode"] = s.TeacherPaperMode.ToString(),
                ["titleFontSizePt"] = s.TitleFontSizePt,
                ["bodyFontSizePt"] = s.BodyFontSizePt,
                ["lineSpacing"] = s.LineSpacing,
                ["pdfDpi"] = s.PdfDpi,
                ["cleanWatermarkAndFooters"] = s.CleanWatermarkAndFooters,
                ["answerCardStyle"] = s.AnswerCardStyle.ToString(),
                ["generateAnswerCard"] = s.GenerateAnswerCard,
                ["exportDocx"] = s.ExportDocx,
                ["exportPdf"] = s.ExportPdf,
                ["syncAsAnswerCardMode"] = _vm.SyncAsAnswerCardMode,
                ["header"] = new JsonObject
                {
                    ["mainTitle"] = h.MainTitle,
                    ["subtitle"] = h.Subtitle,
                    ["metaLine"] = h.MetaLine,
                    ["noticeLine"] = h.NoticeLine,
                    ["bindingFieldsText"] = h.BindingFieldsText,
                    ["headerAlignment"] = h.HeaderAlignment.ToString(),
                    ["showBindingLine"] = h.ShowBindingLine,
                    ["showScoreTable"] = h.ShowScoreTable,
                    ["showMainTitle"] = h.ShowMainTitle,
                    ["showSubtitle"] = h.ShowSubtitle,
                    ["showMetaLine"] = h.ShowMetaLine,
                    ["showNoticeLine"] = h.ShowNoticeLine,
                    ["showCandidateFields"] = h.ShowCandidateFields,
                },
                ["zhixue"] = new JsonObject
                {
                    ["layout"] = zx.Layout.ToString(),
                    ["examIdMode"] = zx.ExamIdMode.ToString(),
                    ["examIdDigits"] = zx.ExamIdDigits,
                    ["enableForbiddenZone"] = zx.EnableForbiddenZone,
                    ["showTopReportBannerAndQr"] = zx.ShowTopReportBannerAndQr,
                    ["showPageFooter"] = zx.ShowPageFooter,
                    ["splitSingleAndMultipleChoice"] = zx.SplitSingleAndMultipleChoice,
                    ["syncExamIdGridToHomework"] = zx.SyncExamIdGridToHomework,
                },
            },
        };
    }

    private PaperCraftToolResult RunGetOverview()
    {
        var obj = BuildOverviewJson();
        var count = _vm.Questions.Count;
        var total = _vm.Questions.Sum(q => Math.Max(0, q.Score));
        return new PaperCraftToolResult(
            true,
            obj.ToJsonString(WireJson),
            "概况",
            $"{count} 题 · 共 {total:0.##} 分 · {_vm.AnswerCardStyle}",
            Tone: "neutral");
    }

    private PaperCraftToolResult RunListQuestions(JsonObject args)
    {
        var secFilter = GetString(args, "sectionFilter");
        var kindFilterStr = GetString(args, "kindFilter");
        ParsedQuestionKind? kindFilter = null;
        if (!string.IsNullOrWhiteSpace(kindFilterStr))
        {
            if (!Enum.TryParse<ParsedQuestionKind>(kindFilterStr, ignoreCase: true, out var pk))
                return FailResult("list_questions", $"无效的题型过滤值：{kindFilterStr}");
            kindFilter = pk;
        }
        var idSet = GetStringSet(args, "questionIds");
        var missingOnly = GetBool(args, "missingAnswerOnly") ?? false;
        var fullStem = GetBool(args, "includeFullStem") ?? false;

        var items = new JsonArray();
        for (var i = 0; i < _vm.Questions.Count; i++)
        {
            var q = _vm.Questions[i].ToQuestion();
            if (!string.IsNullOrWhiteSpace(secFilter) && !q.SectionTitle.Contains(secFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (kindFilter.HasValue && q.Kind != kindFilter.Value)
                continue;
            if (idSet is not null && !idSet.Contains(q.Id))
                continue;
            if (missingOnly && !string.IsNullOrWhiteSpace(q.Answer))
                continue;

            items.Add(SerializeQuestion(q, i, fullStem));
        }

        var obj = new JsonObject
        {
            ["ok"] = true,
            ["totalPaperQuestions"] = _vm.Questions.Count,
            ["returnedCount"] = items.Count,
            ["questions"] = items,
        };
        return new PaperCraftToolResult(true, obj.ToJsonString(WireJson), "试题清单", $"返回 {items.Count} / {_vm.Questions.Count} 题");
    }

    private PaperCraftToolResult RunGetQuestion(JsonObject args)
    {
        var ids = new List<string>();
        var single = GetString(args, "questionId");
        if (!string.IsNullOrWhiteSpace(single)) ids.Add(single.Trim());
        if (args["questionIds"] is JsonArray arr)
        {
            foreach (var n in arr)
            {
                var s = n?.GetValue<string>()?.Trim();
                if (!string.IsNullOrWhiteSpace(s)) ids.Add(s);
            }
        }
        if (ids.Count == 0)
            return FailResult("get_question", "请提供 questionId 或 questionIds。");

        var found = new JsonArray();
        var missing = new List<string>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            var idx = FindQuestionIndex(id);
            if (idx < 0)
            {
                missing.Add(id);
                continue;
            }
            found.Add(SerializeQuestion(_vm.Questions[idx].ToQuestion(), idx, includeFull: true));
        }

        var obj = new JsonObject
        {
            ["ok"] = found.Count > 0,
            ["questions"] = found,
            ["notFoundIds"] = ToJsonArray(missing),
        };
        var firstId = found.Count > 0 ? found[0]?["id"]?.GetValue<string>() : null;
        return new PaperCraftToolResult(
            found.Count > 0,
            obj.ToJsonString(WireJson),
            "读题详情",
            found.Count > 0 ? $"已读取 {found.Count} 题" : $"未找到题号：{string.Join("、", missing)}",
            Tone: found.Count > 0 ? "neutral" : "warning",
            FocusQuestionId: firstId);
    }

    private PaperCraftToolResult RunUpdateQuestions(JsonObject args)
    {
        if (args["updates"] is not JsonArray updates || updates.Count == 0)
            return FailResult("update_questions", "updates 不能为空。");

        var reason = GetString(args, "reason");
        var planned = new List<(int Index, JsonObject Patch, string OrigId)>();
        var notFound = new List<string>();

        foreach (var node in updates)
        {
            if (node is not JsonObject patch) continue;
            var qid = GetString(patch, "questionId")?.Trim();
            if (string.IsNullOrWhiteSpace(qid))
                return FailResult("update_questions", "每条 update 必须包含 questionId。");
            var idx = FindQuestionIndex(qid);
            if (idx < 0)
            {
                notFound.Add(qid);
                continue;
            }
            planned.Add((idx, patch, qid));
        }

        if (planned.Count == 0)
            return FailResult("update_questions", $"未找到可修改的题号：{string.Join("、", notFound)}");

        var undoDesc = !string.IsNullOrWhiteSpace(reason)
            ? reason!.Trim()
            : $"修改 {planned.Count} 道试题（{string.Join("、", planned.Select(p => p.OrigId).Take(4))}{(planned.Count > 4 ? "…" : "")}）";
        _vm.PushUndoSnapshot(undoDesc);

        var modifiedIds = new List<string>();
        _vm.RunBatchUpdate(() =>
        {
            foreach (var (idx, patch, origId) in planned)
            {
                var row = _vm.Questions[idx];
                if (TryGetString(patch, "newId", out var newId) && !string.IsNullOrWhiteSpace(newId))
                    row.Id = newId.Trim();
                if (TryGetString(patch, "sectionTitle", out var sec) && !string.IsNullOrWhiteSpace(sec))
                    row.SectionTitle = sec.Trim();
                if (TryGetString(patch, "stem", out var stem) && stem is not null)
                    row.Stem = stem.Trim();
                if (TryGetString(patch, "optionsText", out var opts) && opts is not null)
                    row.OptionsText = opts.Trim();
                if (TryGetString(patch, "answer", out var ans) && ans is not null)
                    row.Answer = ans.Trim();
                if (TryGetString(patch, "explanation", out var exp) && exp is not null)
                    row.Explanation = exp.Trim();
                if (GetDouble(patch, "score") is { } sc && sc >= 0 && sc <= 200)
                    row.Score = Math.Round(sc, 2);
                if (TryGetString(patch, "kind", out var kindStr) && !string.IsNullOrWhiteSpace(kindStr) &&
                    Enum.TryParse<ParsedQuestionKind>(kindStr.Trim(), ignoreCase: true, out var parsedKind))
                {
                    row.Kind = parsedKind;
                }
                modifiedIds.Add(row.Id);
            }
            _vm.SelectedQuestion = _vm.Questions[planned[0].Index];
            _vm.RefreshPreview();
        });

        _vm.StatusText = $"Agent 已更新 {modifiedIds.Count} 道试题（总分 {_vm.Questions.Sum(q => Math.Max(0, q.Score)):0.##} 分）。";
        var resp = new JsonObject
        {
            ["ok"] = true,
            ["updatedCount"] = modifiedIds.Count,
            ["updatedIds"] = ToJsonArray(modifiedIds),
            ["notFoundIds"] = ToJsonArray(notFound),
            ["totalScore"] = Math.Round(_vm.Questions.Sum(q => Math.Max(0, q.Score)), 2),
            ["undoCount"] = _vm.UndoCount,
        };
        return new PaperCraftToolResult(
            true,
            resp.ToJsonString(WireJson),
            "已改题",
            $"更新 {modifiedIds.Count} 题：{string.Join("、", modifiedIds.Take(5))}{(modifiedIds.Count > 5 ? "…" : "")}",
            Tone: "success",
            IsUndoableMutation: true,
            FocusQuestionId: modifiedIds[0]);
    }

    private PaperCraftToolResult RunRenameSection(JsonObject args)
    {
        var toSection = GetString(args, "toSection")?.Trim();
        if (string.IsNullOrWhiteSpace(toSection))
            return FailResult("rename_section", "toSection 不能为空。");

        var fromSection = GetString(args, "fromSection")?.Trim();
        var idSet = GetStringSet(args, "questionIds");
        if (string.IsNullOrWhiteSpace(fromSection) && idSet is null)
            return FailResult("rename_section", "请指定 fromSection 或 questionIds。");

        ParsedQuestionKind? newKind = null;
        var kindStr = GetString(args, "setKind");
        if (!string.IsNullOrWhiteSpace(kindStr))
        {
            if (!Enum.TryParse<ParsedQuestionKind>(kindStr.Trim(), ignoreCase: true, out var pk))
                return FailResult("rename_section", $"无效的题型：{kindStr}");
            newKind = pk;
        }

        var targets = _vm.Questions
            .Where(r =>
                (idSet is not null && idSet.Contains(r.Id)) ||
                (!string.IsNullOrWhiteSpace(fromSection) && r.SectionTitle.Contains(fromSection, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (targets.Count == 0)
            return FailResult("rename_section", "没有匹配到任何试题。");

        _vm.PushUndoSnapshot($"将 {targets.Count} 题归入「{toSection}」");
        _vm.RunBatchUpdate(() =>
        {
            foreach (var r in targets)
            {
                r.SectionTitle = toSection;
                if (newKind.HasValue)
                    r.Kind = newKind.Value;
            }
            _vm.RefreshPreview();
        });

        _vm.StatusText = $"Agent 已将 {targets.Count} 题归入「{toSection}」。";
        var obj = new JsonObject
        {
            ["ok"] = true,
            ["updatedCount"] = targets.Count,
            ["toSection"] = toSection,
            ["updatedIds"] = ToJsonArray(targets.Select(t => t.Id)),
            ["undoCount"] = _vm.UndoCount,
        };
        return new PaperCraftToolResult(
            true,
            obj.ToJsonString(WireJson),
            "改大题",
            $"{targets.Count} 题 → {toSection}",
            Tone: "success",
            IsUndoableMutation: true,
            FocusQuestionId: targets[0].Id);
    }

    private PaperCraftToolResult RunAddQuestion(JsonObject args)
    {
        var stem = GetString(args, "stem")?.Trim();
        if (string.IsNullOrWhiteSpace(stem))
            return FailResult("add_question", "stem 不能为空。");

        var kind = ParsedQuestionKind.ShortAnswer;
        var kindStr = GetString(args, "kind");
        if (!string.IsNullOrWhiteSpace(kindStr) &&
            !Enum.TryParse(kindStr.Trim(), ignoreCase: true, out kind))
        {
            return FailResult("add_question", $"无效题型：{kindStr}");
        }

        var insertAt = _vm.Questions.Count;
        var afterId = GetString(args, "afterQuestionId")?.Trim();
        if (!string.IsNullOrWhiteSpace(afterId))
        {
            var foundIdx = FindQuestionIndex(afterId);
            if (foundIdx >= 0) insertAt = foundIdx + 1;
        }
        else if (GetInt(args, "insertIndex") is { } idxVal)
        {
            insertAt = Math.Clamp(idxVal, 0, _vm.Questions.Count);
        }

        var id = GetString(args, "id")?.Trim();
        if (string.IsNullOrWhiteSpace(id))
            id = (_vm.Questions.Count + 1).ToString(CultureInfo.InvariantCulture);

        var neighborSec = insertAt > 0 && insertAt - 1 < _vm.Questions.Count
            ? _vm.Questions[insertAt - 1].SectionTitle
            : _vm.Questions.FirstOrDefault()?.SectionTitle;
        var section = GetString(args, "sectionTitle")?.Trim();
        if (string.IsNullOrWhiteSpace(section))
            section = string.IsNullOrWhiteSpace(neighborSec) ? "一、综合试题" : neighborSec;

        var score = Math.Clamp(GetDouble(args, "score") ?? 5d, 0d, 200d);
        var opts = GetString(args, "optionsText")?.Trim();
        var ans = GetString(args, "answer")?.Trim();
        var exp = GetString(args, "explanation")?.Trim();

        _vm.PushUndoSnapshot($"新增第 {id} 题（{section}）");
        var list = _vm.Questions.Select(r => r.ToQuestion()).ToList();
        var created = new ParsedExamQuestion(
            id, section, stem,
            string.IsNullOrWhiteSpace(opts) ? null : opts,
            string.IsNullOrWhiteSpace(ans) ? null : ans,
            string.IsNullOrWhiteSpace(exp) ? null : exp,
            Math.Round(score, 2),
            kind);
        list.Insert(insertAt, created);
        _vm.ApplyQuestionsAndRefresh(list, selectId: id);
        _vm.StatusText = $"Agent 已新增第 {id} 题（{section}，{score:0.##} 分）。";

        var obj = new JsonObject
        {
            ["ok"] = true,
            ["id"] = id,
            ["insertedIndex"] = insertAt,
            ["questionCount"] = _vm.Questions.Count,
            ["totalScore"] = Math.Round(_vm.Questions.Sum(q => Math.Max(0, q.Score)), 2),
            ["undoCount"] = _vm.UndoCount,
        };
        return new PaperCraftToolResult(
            true,
            obj.ToJsonString(WireJson),
            "新增题",
            $"第 {id} 题 · {section} · {score:0.##}分",
            Tone: "success",
            IsUndoableMutation: true,
            FocusQuestionId: id);
    }

    private PaperCraftToolResult RunRemoveQuestions(JsonObject args)
    {
        var idSet = GetStringSet(args, "questionIds");
        if (idSet is null || idSet.Count == 0)
            return FailResult("remove_questions", "请提供要删除的 questionIds。");

        var renumber = GetBool(args, "renumber") ?? false;
        var kept = new List<ParsedExamQuestion>();
        var removed = new List<string>();
        foreach (var r in _vm.Questions)
        {
            if (idSet.Contains(r.Id))
                removed.Add(r.Id);
            else
                kept.Add(r.ToQuestion());
        }

        if (removed.Count == 0)
            return FailResult("remove_questions", $"未找到题号：{string.Join("、", idSet)}");

        if (renumber)
        {
            for (var i = 0; i < kept.Count; i++)
                kept[i] = kept[i] with { Id = (i + 1).ToString(CultureInfo.InvariantCulture) };
        }

        _vm.PushUndoSnapshot($"删除 {removed.Count} 题（{string.Join("、", removed.Take(4))}）");
        _vm.ApplyQuestionsAndRefresh(kept);
        _vm.StatusText = $"Agent 已删除 {removed.Count} 题，剩余 {kept.Count} 题。";

        var obj = new JsonObject
        {
            ["ok"] = true,
            ["removedIds"] = ToJsonArray(removed),
            ["remainingCount"] = kept.Count,
            ["renumbered"] = renumber,
            ["totalScore"] = Math.Round(kept.Sum(q => Math.Max(0, q.Score)), 2),
            ["undoCount"] = _vm.UndoCount,
        };
        return new PaperCraftToolResult(
            true,
            obj.ToJsonString(WireJson),
            "已删题",
            $"删除 {removed.Count} 题（剩 {kept.Count} 题）",
            Tone: "warning",
            IsUndoableMutation: true);
    }

    private PaperCraftToolResult RunReorderOrRenumber(JsonObject args)
    {
        if (_vm.Questions.Count == 0)
            return FailResult("reorder_or_renumber_questions", "当前尚未载入试题。");

        var list = _vm.Questions.Select(r => r.ToQuestion()).ToList();
        var changed = false;
        var notes = new List<string>();

        if (args["orderedIds"] is JsonArray orderedArr && orderedArr.Count > 0)
        {
            var wanted = orderedArr.Select(n => n?.GetValue<string>()?.Trim()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            var reordered = new List<ParsedExamQuestion>(list.Count);
            var used = new bool[list.Count];
            foreach (var wid in wanted)
            {
                var idx = list.FindIndex(q => string.Equals(q.Id, wid, StringComparison.Ordinal));
                if (idx >= 0 && !used[idx])
                {
                    used[idx] = true;
                    reordered.Add(list[idx]);
                }
            }
            for (var i = 0; i < list.Count; i++)
            {
                if (!used[i]) reordered.Add(list[i]);
            }
            list = reordered;
            changed = true;
            notes.Add("按指定顺序重排");
        }
        else if (GetString(args, "moveQuestionId")?.Trim() is { Length: > 0 } moveId)
        {
            var fromIdx = list.FindIndex(q => string.Equals(q.Id, moveId, StringComparison.Ordinal));
            if (fromIdx < 0)
                return FailResult("reorder_or_renumber_questions", $"未找到题号：{moveId}");

            var item = list[fromIdx];
            list.RemoveAt(fromIdx);
            var targetIdx = list.Count;
            if (TryGetString(args, "afterQuestionId", out var afterId))
            {
                if (string.IsNullOrWhiteSpace(afterId))
                {
                    targetIdx = 0;
                }
                else
                {
                    var aIdx = list.FindIndex(q => string.Equals(q.Id, afterId.Trim(), StringComparison.Ordinal));
                    if (aIdx < 0)
                        return FailResult("reorder_or_renumber_questions", $"未找到锚点题号：{afterId}");
                    targetIdx = aIdx + 1;
                }
            }
            else if (GetInt(args, "targetIndex") is { } ti)
            {
                targetIdx = Math.Clamp(ti, 0, list.Count);
            }
            list.Insert(targetIdx, item);
            changed = true;
            notes.Add($"移动第 {moveId} 题至第 {targetIdx + 1} 位");
        }

        if (GetInt(args, "renumberFrom") is { } startNum)
        {
            var n = Math.Clamp(startNum, 1, 999);
            for (var i = 0; i < list.Count; i++)
                list[i] = list[i] with { Id = (n + i).ToString(CultureInfo.InvariantCulture) };
            changed = true;
            notes.Add($"从 {n} 起顺排题号");
        }

        if (!changed)
            return FailResult("reorder_or_renumber_questions", "请提供 moveQuestionId、orderedIds 或 renumberFrom 参数。");

        var summary = string.Join("、", notes);
        _vm.PushUndoSnapshot(summary);
        _vm.ApplyQuestionsAndRefresh(list);
        _vm.StatusText = $"Agent 已完成：{summary}。";

        var obj = new JsonObject
        {
            ["ok"] = true,
            ["summary"] = summary,
            ["questionCount"] = list.Count,
            ["ids"] = ToJsonArray(list.Select(q => q.Id)),
            ["undoCount"] = _vm.UndoCount,
        };
        return new PaperCraftToolResult(
            true,
            obj.ToJsonString(WireJson),
            "调序/顺排",
            summary,
            Tone: "success",
            IsUndoableMutation: true);
    }

    private PaperCraftToolResult RunUpdateSettings(JsonObject args)
    {
        if (args.Count == 0)
            return FailResult("update_settings", "未传入任何要修改的设置字段。");

        var changes = new List<string>();
        var cur = _vm.BuildSettings();
        var h = cur.EffectiveHeader;
        var zx = cur.EffectiveZhixueCard;

        // 预先校验枚举
        var paperSize = cur.PaperSize;
        if (TryParseEnum(args, "paperSize", ref paperSize, out var err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"纸张={paperSize}"); }
        var answerMode = cur.AnswerMode;
        if (TryParseEnum(args, "answerMode", ref answerMode, out err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"答案模式={answerMode}"); }
        var postLayout = cur.PostLayout;
        if (TryParseEnum(args, "postLayout", ref postLayout, out err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"拼版={postLayout}"); }
        var blankPlacement = cur.BlankPlacement;
        if (TryParseEnum(args, "blankPlacement", ref blankPlacement, out err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"补白={blankPlacement}"); }
        var imagePreset = cur.ImageSizePreset;
        if (TryParseEnum(args, "imageSizePreset", ref imagePreset, out err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"插图={imagePreset}"); }
        var parenStyle = cur.ChoiceParenthesisStyle;
        if (TryParseEnum(args, "choiceParenthesisStyle", ref parenStyle, out err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"括号={parenStyle}"); }
        var teacherMode = cur.TeacherPaperMode;
        if (TryParseEnum(args, "teacherPaperMode", ref teacherMode, out err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"教师卷={teacherMode}"); }
        var cardStyle = cur.AnswerCardStyle;
        if (TryParseEnum(args, "answerCardStyle", ref cardStyle, out err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"答题卡样式={cardStyle}"); }
        var hdrAlign = h.HeaderAlignment;
        if (TryParseEnum(args, "headerAlignment", ref hdrAlign, out err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"卷头对齐={hdrAlign}"); }
        var zxLayout = zx.Layout;
        if (TryParseEnum(args, "zhixueLayout", ref zxLayout, out err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"智学网栏数={zxLayout}"); }
        var zxIdMode = zx.ExamIdMode;
        if (TryParseEnum(args, "zhixueExamIdMode", ref zxIdMode, out err)) { if (err is not null) return FailResult("update_settings", err); changes.Add($"考号版式={zxIdMode}"); }

        var newMainTitle = h.MainTitle;
        if (TryGetString(args, "mainTitle", out var mt) && mt is not null) { newMainTitle = mt.Trim(); changes.Add("主标题"); }
        var newSub = h.Subtitle;
        if (TryGetString(args, "subtitle", out var st) && st is not null) { newSub = st.Trim(); changes.Add("副标题"); }
        var newMeta = h.MetaLine;
        if (TryGetString(args, "metaLine", out var ml) && ml is not null) { newMeta = ml.Trim(); changes.Add("时长满分"); }
        var newNotice = h.NoticeLine;
        var noticeExplicit = false;
        if (TryGetString(args, "noticeLine", out var nl) && nl is not null) { newNotice = nl.Trim(); noticeExplicit = true; changes.Add("注意事项"); }
        var newBind = h.BindingFieldsText;
        if (TryGetString(args, "bindingFieldsText", out var bf) && bf is not null) { newBind = bf.Trim(); changes.Add("密封线文案"); }

        bool ApplyBool(string key, bool current, string label)
        {
            if (GetBool(args, key) is { } b)
            {
                changes.Add($"{label}={(b ? "开" : "关")}");
                return b;
            }
            return current;
        }

        var showBinding = ApplyBool("showBindingLine", h.ShowBindingLine, "密封线");
        var showScoreTable = ApplyBool("showScoreTable", h.ShowScoreTable, "评分栏");
        var showMainTitle = ApplyBool("showMainTitle", h.ShowMainTitle, "显示主标题");
        var showSubtitle = ApplyBool("showSubtitle", h.ShowSubtitle, "显示副标题");
        var showMeta = ApplyBool("showMetaLine", h.ShowMetaLine, "显示时长满分");
        var showNotice = ApplyBool("showNoticeLine", h.ShowNoticeLine, "显示注意事项");
        var showCand = ApplyBool("showCandidateFields", h.ShowCandidateFields, "显示考生栏");
        var cleanWm = ApplyBool("cleanWatermarkAndFooters", cur.CleanWatermarkAndFooters, "去水印");
        var keepGap = ApplyBool("keepAnswerSpaceOnStudentPaper", cur.KeepAnswerSpaceOnStudentPaper, "学生卷留白");
        var preventOrphan = ApplyBool("preventOrphanLastPage", cur.PreventOrphanLastPage, "收拢末页孤行");
        var genCard = ApplyBool("generateAnswerCard", cur.GenerateAnswerCard, "生成答题卡");
        var expDocx = ApplyBool("exportDocx", cur.ExportDocx, "导出Word");
        var expPdf = ApplyBool("exportPdf", cur.ExportPdf, "导出PDF");
        var syncCardMode = ApplyBool("syncAsAnswerCardMode", _vm.SyncAsAnswerCardMode, "答题卡判卡模式");

        var zxForbid = ApplyBool("zhixueEnableForbiddenZone", zx.EnableForbiddenZone, "禁答区");
        var zxQr = ApplyBool("zhixueShowTopReportBannerAndQr", zx.ShowTopReportBannerAndQr, "顶部查询栏/二维码");
        var zxFooter = ApplyBool("zhixueShowPageFooter", zx.ShowPageFooter, "页码方块");
        var zxSplit = ApplyBool("zhixueSplitSingleAndMultipleChoice", zx.SplitSingleAndMultipleChoice, "拆分单多选");
        var zxSyncId = ApplyBool("zhixueSyncExamIdGridToHomework", zx.SyncExamIdGridToHomework, "同步考号格");

        var titlePt = cur.TitleFontSizePt;
        if (GetDouble(args, "titleFontSizePt") is { } tp) { titlePt = Math.Clamp(tp, 12d, 28d); changes.Add($"标题字号={titlePt:0.#}pt"); }
        var bodyPt = cur.BodyFontSizePt;
        if (GetDouble(args, "bodyFontSizePt") is { } bp) { bodyPt = Math.Clamp(bp, 8d, 16d); changes.Add($"正文字号={bodyPt:0.#}pt"); }
        var lineSp = cur.LineSpacing;
        if (GetDouble(args, "lineSpacing") is { } ls) { lineSp = Math.Clamp(ls, 1.1d, 2.2d); changes.Add($"行距={lineSp:0.##}"); }
        var pdfDpi = cur.PdfDpi;
        if (GetInt(args, "pdfDpi") is { } dpi) { pdfDpi = Math.Clamp(dpi, 150, 1200); changes.Add($"DPI={pdfDpi}"); }
        var zxDigits = zx.ExamIdDigits;
        if (GetInt(args, "zhixueExamIdDigits") is { } dg) { zxDigits = Math.Clamp(dg, 4, 12); changes.Add($"考号位数={zxDigits}"); }

        if (changes.Count == 0)
            return FailResult("update_settings", "未识别到有效的设置字段。");

        var updated = new ExamTypesetSettings(
            paperSize,
            new ExamHeaderConfig(
                newMainTitle, newSub, newMeta, newNotice,
                showBinding, showScoreTable, newBind, hdrAlign,
                showMainTitle, showSubtitle, showMeta, showNotice, showCand),
            titlePt, bodyPt, lineSp, cleanWm,
            answerMode, postLayout, pdfDpi, genCard, expDocx, expPdf,
            imagePreset, cardStyle, pdfDpi, parenStyle, keepGap, preventOrphan, teacherMode, blankPlacement,
            new ZhixueAnswerCardConfig(zxLayout, zxIdMode, zxDigits, zxForbid, zxQr, zxFooter, zxSplit, zxSyncId));

        var summary = string.Join("、", changes.Take(5)) + (changes.Count > 5 ? $" 等 {changes.Count} 项" : "");
        _vm.PushUndoSnapshot($"调整设置：{summary}");
        _vm.RunBatchUpdate(() =>
        {
            _vm.ApplySettings(updated);
            if (!noticeExplicit && genCard != cur.GenerateAnswerCard)
                _vm.GenerateAnswerCard = genCard;
            _vm.SyncAsAnswerCardMode = syncCardMode;
            // 若用户改动了答题卡样式或智学网专属项且未在答题卡视图，自动切过去方便老师当场查看
            var touchedCard = args.ContainsKey("answerCardStyle")
                || args.Any(kv => kv.Key.StartsWith("zhixue", StringComparison.Ordinal));
            if (touchedCard && _vm.HasQuestions)
                _vm.PreviewKind = PaperPreviewKind.AnswerCard;
        });

        _vm.StatusText = $"Agent 已调整设置：{summary}。";
        var resp = new JsonObject
        {
            ["ok"] = true,
            ["changedCount"] = changes.Count,
            ["changes"] = ToJsonArray(changes),
            ["previewKind"] = _vm.PreviewKind.ToString(),
            ["previewTotalPages"] = _vm.PreviewPageCount,
            ["undoCount"] = _vm.UndoCount,
        };
        return new PaperCraftToolResult(
            true,
            resp.ToJsonString(WireJson),
            "已调设置",
            summary,
            Tone: "success",
            IsUndoableMutation: true,
            FocusPreviewKind: _vm.PreviewKind,
            FocusPageNumber: _vm.CurrentPreviewPageNumber);
    }

    private PaperCraftToolResult RunSetPreview(JsonObject args)
    {
        var notes = new List<string>();
        _vm.RunBatchUpdate(() =>
        {
            var styleStr = GetString(args, "answerCardStyle");
            if (!string.IsNullOrWhiteSpace(styleStr) &&
                Enum.TryParse<ExamAnswerCardStyle>(styleStr.Trim(), ignoreCase: true, out var st))
            {
                _vm.AnswerCardStyle = st;
                notes.Add($"样式={st}");
            }

            var kindStr = GetString(args, "previewKind");
            if (!string.IsNullOrWhiteSpace(kindStr) &&
                Enum.TryParse<PaperPreviewKind>(kindStr.Trim(), ignoreCase: true, out var pk))
            {
                _vm.PreviewKind = pk;
                notes.Add($"视图={pk}");
            }
        });

        if (GetInt(args, "pageNumber") is { } pn && _vm.PreviewPageCount > 0)
        {
            _vm.SetPreviewPage(pn);
            notes.Add($"第 {_vm.CurrentPreviewPageNumber}/{_vm.PreviewPageCount} 页");
        }

        string? selectedId = null;
        if (GetString(args, "selectQuestionId")?.Trim() is { Length: > 0 } qid)
        {
            var idx = FindQuestionIndex(qid);
            if (idx >= 0)
            {
                _vm.SelectedQuestion = _vm.Questions[idx];
                selectedId = _vm.SelectedQuestion.Id;
                notes.Add($"选中第 {selectedId} 题");
            }
        }

        if (GetBool(args, "zoomToFit") == true)
            _vm.ZoomToFit();

        var resp = new JsonObject
        {
            ["ok"] = true,
            ["previewKind"] = _vm.PreviewKind.ToString(),
            ["answerCardStyle"] = _vm.AnswerCardStyle.ToString(),
            ["pageNumber"] = _vm.CurrentPreviewPageNumber,
            ["totalPages"] = _vm.PreviewPageCount,
            ["selectedQuestionId"] = _vm.SelectedQuestion?.Id,
        };
        return new PaperCraftToolResult(
            true,
            resp.ToJsonString(WireJson),
            "切预览",
            notes.Count > 0 ? string.Join(" · ", notes) : $"{_vm.PreviewKind} 第 {_vm.CurrentPreviewPageNumber}/{_vm.PreviewPageCount} 页",
            FocusQuestionId: selectedId,
            FocusPreviewKind: _vm.PreviewKind,
            FocusPageNumber: _vm.CurrentPreviewPageNumber);
    }

    private PaperCraftToolResult RunImportOrLoad(JsonObject args)
    {
        var loadDemo = GetBool(args, "loadDemo") ?? false;
        var filePath = GetString(args, "filePath")?.Trim();

        if (loadDemo)
        {
            if (_vm.HasQuestions) _vm.PushUndoSnapshot("载入演示卷");
            _vm.LoadDemoPaper();
            return new PaperCraftToolResult(
                true,
                BuildOverviewJson().ToJsonString(WireJson),
                "载入演示卷",
                $"{_vm.Questions.Count} 题 · {_vm.MainTitle}",
                Tone: "success",
                IsUndoableMutation: _vm.UndoCount > 0);
        }

        if (string.IsNullOrWhiteSpace(filePath))
            return FailResult("import_or_load_paper", "请提供 filePath（.docx / .pdf）或设置 loadDemo=true。");

        if (_vm.HasQuestions) _vm.PushUndoSnapshot($"导入 {Path.GetFileName(filePath)}");
        _vm.ImportPaperFile(filePath);
        return new PaperCraftToolResult(
            true,
            BuildOverviewJson().ToJsonString(WireJson),
            "已导入试卷",
            $"{Path.GetFileName(filePath)}（{_vm.Questions.Count} 题）",
            Tone: "success",
            IsUndoableMutation: _vm.UndoCount > 0);
    }

    private PaperCraftToolResult RunExportOrSync(JsonObject args)
    {
        var action = GetString(args, "action")?.Trim().ToLowerInvariant();
        if (action == "export")
        {
            var outDir = GetString(args, "outputDirectory")?.Trim();
            if (string.IsNullOrWhiteSpace(outDir))
                return FailResult("export_or_sync_paper", "导出时必须提供 outputDirectory。");

            var fullDir = Path.GetFullPath(outDir);
            var res = _vm.ExportAll(fullDir);
            var obj = new JsonObject
            {
                ["ok"] = true,
                ["outputDirectory"] = fullDir,
                ["studentPdfPath"] = res.StudentPdfPath,
                ["studentDocxPath"] = res.StudentDocxPath,
                ["teacherAnswerPdfPath"] = res.TeacherAnswerPdfPath,
                ["teacherAnswerDocxPath"] = res.TeacherAnswerDocxPath,
                ["answerCardPdfPath"] = res.AnswerCardPdfPath,
                ["postLayoutPdfPath"] = res.PostLayoutPdfPath,
            };
            return new PaperCraftToolResult(
                true,
                obj.ToJsonString(WireJson),
                "导出完成",
                fullDir,
                Tone: "success");
        }

        if (action == "sync_homework")
        {
            if (!_vm.HasQuestions)
                return FailResult("export_or_sync_paper", "当前没有试题可同步，请先导入试卷。");
            if (GetBool(args, "asAnswerCardMode") is { } acm)
                _vm.SyncAsAnswerCardMode = acm;

            var tpl = _vm.SyncToHomework();
            var obj = new JsonObject
            {
                ["ok"] = true,
                ["templateId"] = tpl.Id.ToString(),
                ["name"] = tpl.Name,
                ["workMode"] = tpl.WorkMode.ToString(),
                ["questionCount"] = tpl.Questions.Count,
                ["pageWidth"] = tpl.PageWidth,
                ["pageHeight"] = tpl.PageHeight,
            };
            return new PaperCraftToolResult(
                true,
                obj.ToJsonString(WireJson),
                "已同步辑册",
                $"{tpl.Name}（{tpl.Questions.Count} 题）",
                Tone: "success");
        }

        return FailResult("export_or_sync_paper", $"不支持的 action：{action}（仅支持 export / sync_homework）。");
    }

    private PaperCraftToolResult RunUndo()
    {
        if (!_vm.TryUndo(out var desc))
            return FailResult("undo_last_change", "撤销栈为空，当前没有可撤销的操作。");

        var obj = new JsonObject
        {
            ["ok"] = true,
            ["undone"] = desc,
            ["remainingUndoCount"] = _vm.UndoCount,
            ["questionCount"] = _vm.Questions.Count,
        };
        return new PaperCraftToolResult(
            true,
            obj.ToJsonString(WireJson),
            "已撤销",
            desc ?? "上一步变更",
            Tone: "warning");
    }

    private int FindQuestionIndex(string id)
    {
        for (var i = 0; i < _vm.Questions.Count; i++)
        {
            if (string.Equals(_vm.Questions[i].Id.Trim(), id, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static JsonObject SerializeQuestion(ParsedExamQuestion q, int index, bool includeFull)
    {
        var cleanStem = (q.Stem ?? string.Empty).Replace("\r\n", "\n");
        var snippet = cleanStem.Length > 120 ? cleanStem[..120] + "…" : cleanStem;
        var obj = new JsonObject
        {
            ["index"] = index,
            ["id"] = q.Id,
            ["sectionTitle"] = q.SectionTitle,
            ["cardHeading"] = ExamQuestionFormatHelper.NormalizeCardSectionHeading(q.SectionTitle, "解答题"),
            ["kind"] = q.Kind.ToString(),
            ["score"] = q.Score,
            ["stem"] = includeFull ? cleanStem : snippet,
            ["hasAnswer"] = !string.IsNullOrWhiteSpace(q.Answer),
            ["answer"] = q.Answer,
            ["imageCount"] = q.EffectiveImages.Count,
            ["blankCount"] = ExamQuestionFormatHelper.CountBlankSlots(q),
            ["showsImageOnAnswerCard"] = ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(q),
        };
        if (includeFull)
        {
            obj["optionsText"] = q.OptionsText;
            obj["explanation"] = q.Explanation;
            obj["isJudgment"] = ExamQuestionFormatHelper.IsJudgmentQuestion(q);
            obj["isEssay"] = ExamQuestionFormatHelper.IsEssayQuestion(q);
            obj["isEnglishEssay"] = ExamQuestionFormatHelper.IsEnglishEssayQuestion(q);
        }
        return obj;
    }

    private static PaperCraftToolResult FailResult(string name, string message)
    {
        var json = new JsonObject { ["ok"] = false, ["error"] = message }.ToJsonString(WireJson);
        return new PaperCraftToolResult(false, json, DescribeToolVerb(name), message, Tone: "error");
    }

    private static bool TryParseEnum<TEnum>(JsonObject args, string key, ref TEnum value, out string? error)
        where TEnum : struct, Enum
    {
        error = null;
        if (!TryGetString(args, key, out var raw) || string.IsNullOrWhiteSpace(raw))
            return false;
        if (Enum.TryParse<TEnum>(raw.Trim(), ignoreCase: true, out var parsed))
        {
            value = parsed;
            return true;
        }
        error = $"参数 {key} 取值无效：{raw}（可选：{string.Join(", ", Enum.GetNames<TEnum>())}）。";
        return true;
    }

    private static string? GetString(JsonObject obj, string key) =>
        TryGetString(obj, key, out var v) ? v : null;

    private static bool TryGetString(JsonObject obj, string key, out string? value)
    {
        value = null;
        if (!obj.TryGetPropertyValue(key, out var node))
            return false;
        if (node is null)
        {
            value = string.Empty;
            return true;
        }
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }
        value = node.ToJsonString();
        return true;
    }

    private static bool? GetBool(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv) return null;
        if (jv.TryGetValue<bool>(out var b)) return b;
        if (jv.TryGetValue<string>(out var s) && bool.TryParse(s, out var pb)) return pb;
        return null;
    }

    private static int? GetInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv) return null;
        if (jv.TryGetValue<int>(out var iv)) return iv;
        if (jv.TryGetValue<double>(out var dv)) return (int)Math.Round(dv);
        if (jv.TryGetValue<string>(out var s) && int.TryParse(s, CultureInfo.InvariantCulture, out var pi)) return pi;
        return null;
    }

    private static double? GetDouble(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv) return null;
        if (jv.TryGetValue<double>(out var dv)) return dv;
        if (jv.TryGetValue<int>(out var iv)) return iv;
        if (jv.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var pd)) return pd;
        return null;
    }

    private static HashSet<string>? GetStringSet(JsonObject obj, string key)
    {
        if (obj[key] is not JsonArray arr) return null;
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in arr)
        {
            var s = n?.GetValue<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(s)) set.Add(s);
        }
        return set;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (var item in items) arr.Add(item);
        return arr;
    }

    private static JsonObject Schema(Dictionary<string, JsonObject> props, string[] required)
    {
        var pObj = new JsonObject();
        foreach (var (k, v) in props) pObj[k] = v;
        var rArr = new JsonArray();
        foreach (var r in required) rArr.Add(r);
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = pObj,
            ["required"] = rArr,
        };
    }

    private static JsonObject Str(string desc) => new() { ["type"] = "string", ["description"] = desc };
    private static JsonObject Bool(string desc) => new() { ["type"] = "boolean", ["description"] = desc };
    private static JsonObject Num(string desc) => new() { ["type"] = "number", ["description"] = desc };
    private static JsonObject Int(string desc, int min, int max) => new() { ["type"] = "integer", ["description"] = desc, ["minimum"] = min, ["maximum"] = max };
    private static JsonObject StrEnum(string desc, IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return new JsonObject { ["type"] = "string", ["description"] = desc, ["enum"] = arr };
    }
    private static JsonObject StrArr(string desc) => new()
    {
        ["type"] = "array",
        ["description"] = desc,
        ["items"] = new JsonObject { ["type"] = "string" },
    };
    private static JsonObject ObjArr(string desc, Dictionary<string, JsonObject> itemProps, string[] itemRequired) => new()
    {
        ["type"] = "array",
        ["description"] = desc,
        ["items"] = Schema(itemProps, itemRequired),
    };
}
