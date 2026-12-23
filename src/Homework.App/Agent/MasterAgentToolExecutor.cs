using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Threading;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using SkiaSharp;
using TeachCraft.Shared;

namespace Homework.App.Agent;

/// <summary>总控 Agent 单次工具执行后的精简摘要（渲染在对话轨迹与操作徽章中）。</summary>
public sealed record MasterAgentActionBadge(
    string ToolName,
    string Title,
    string Detail,
    string Tone = "neutral",
    Guid? PageId = null,
    bool IsUndoable = false);

/// <summary>工具执行的结果信封，兼顾返给大模型 JSON 与界面可视化展示。</summary>
public sealed record MasterAgentToolOutcome(
    bool Success,
    string JsonPayload,
    MasterAgentActionBadge Badge);

/// <summary>
/// 批改/匹配总控 Agent 的高自由度工具箱。
/// 所有操作直接作用在当前打开的 <see cref="BatchWorkspaceViewModel"/>、模板存储与设置存储上，
/// 批改与匹配严格裁剪局部区域送模、绝不传送整页原图，所有批次修改全部走单步可撤销栈，绝不泄露或篡改 API key。
/// </summary>
public sealed class MasterAgentToolExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<string> MutationToolNames = new(StringComparer.Ordinal)
    {
        "update_template_questions",
        "update_template_options",
        "update_grading_settings",
        "regrade_targets",
        "override_grades",
        "rematch_pages",
        "assign_page_student",
        "confirm_ai_suggestions",
        "set_expected_pages",
        "run_batch_cleanup",
        "undo_last_action",
    };

    private readonly BatchWorkspaceViewModel _workspace;
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly IGradingTemplateStore _templateStore;
    private readonly Func<HomeworkGradingSettings, IGradingEngine> _createGradingEngine;
    private readonly Func<HomeworkGradingSettings, IRosterMatchReader> _createRosterReader;
    private readonly Action _reloadGradingOptions;

    public MasterAgentToolExecutor(
        BatchWorkspaceViewModel workspace,
        IHomeworkGradingSettingsStore settingsStore,
        IGradingTemplateStore templateStore,
        Func<HomeworkGradingSettings, IGradingEngine> createGradingEngine,
        Func<HomeworkGradingSettings, IRosterMatchReader> createRosterReader,
        Action reloadGradingOptions)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _templateStore = templateStore ?? throw new ArgumentNullException(nameof(templateStore));
        _createGradingEngine = createGradingEngine ?? throw new ArgumentNullException(nameof(createGradingEngine));
        _createRosterReader = createRosterReader ?? throw new ArgumentNullException(nameof(createRosterReader));
        _reloadGradingOptions = reloadGradingOptions ?? throw new ArgumentNullException(nameof(reloadGradingOptions));
    }

    public static bool IsMutationTool(string toolName) => MutationToolNames.Contains(toolName);

    public IReadOnlyList<MasterAgentToolSpec> BuildToolSpecs() =>
    [
        new(
            "get_workspace_overview",
            "读取当前批次的总览信息：页数、已匹配/待确认/未匹配/已批改统计、每人应交页数、当前选中页与题目、当前已布置的作业信息、各题全班正确率与错题分布，以及脱敏后的系统设置。",
            EmptySchema()),
        new(
            "list_pages",
            "列出批次中的作业页（可按状态筛选，含请求超时与接口服务报错页），返回每页 pageId、序号、标签、学生姓名/学号/班级、AI匹配建议及各题批改/超时概览。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["filter"] = StrEnum("筛选范围", ["all", "matched", "unmatched", "suggested", "needs_review", "ungraded", "timeout", "service_error"]),
                ["limit"] = IntProp("最多返回条数（1–200，默认 80）", 1, 200),
            })),
        new(
            "diagnose_grading_errors",
            "扫描当前批次所有批改结果，分类汇总因请求超时、连接失败、HTTP 服务错误、鉴权拒绝、返回解析异常导致的题目及详细报错文本，结合当前超时上限、并发数、分批模式与参考卷页数给出瓶颈诊断与一键调优/补批建议。",
            EmptySchema()),
        new(
            "search_students",
            "按姓名、学号、班级或未交齐状态检索班级名单，返回 studentId 与已分配页数 / 应交页数。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["query"] = Str("姓名或学号关键词"),
                ["className"] = Str("班级精确名称筛选"),
                ["onlyIncomplete"] = BoolProp("是否只看尚未交齐的学生（默认 false）"),
            })),
        new(
            "get_page_details",
            "读取指定作业页的逐题批改结果、学生识别答案、标准答案、判分理由、置信度、是否锁定人工结论及匹配详情。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["pageId"] = Str("作业页 GUID"),
            }, ["pageId"])),
        new(
            "locate_page_in_ui",
            "把辑册主窗口画布焦点切换并滚动定位到指定作业页和可选题号，便于老师边聊边对照原卷。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["pageId"] = Str("作业页 GUID"),
                ["questionId"] = Str("可选题号，如 2 或 15.1"),
            }, ["pageId"])),
        new(
            "inspect_templates",
            "列出本机保存的全部「布置作业」记录（含当前正在使用的作业标记）以及每道题的编号、标签、标准答案、满分分值与区域坐标。",
            EmptySchema()),
        new(
            "update_template_questions",
            "修改已布置作业中的标准答案、满分分值、题目标签或区域框（支持新增或删除题号），校验规范化后保存到本机并立即同步到当前辑册。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["templateId"] = Str("可选，已布置作业 GUID（templateId）；省略时修改当前选中的作业"),
                ["updates"] = ObjArray("要更新或新增的题目数组", new Dictionary<string, JsonObject>
                {
                    ["questionId"] = Str("题号（仅数字与单个点号，如 1 或 15.2）"),
                    ["answer"] = Str("新标准答案（传 null 或空串可清空答案）"),
                    ["clearAnswer"] = BoolProp("是否将标准答案设为空（如仅按AI解题）"),
                    ["score"] = NumProp("新分值（>=0）"),
                    ["label"] = Str("新题目标签 / 原卷题面"),
                    ["rubric"] = Str("可选，评分细则/给分点（答题卡模式或步骤给分）"),
                    ["clearRubric"] = BoolProp("是否清空该题评分细则"),
                    ["rect"] = RectProp("可选，新的归一化题目坐标 {x,y,width,height}"),
                }, ["questionId"]),
                ["removeQuestionIds"] = StrArray("可选，要从本次作业移除的题号数组"),
            })),
        new(
            "update_template_options",
            "修改当前或指定已布置作业的名称、作业类型（Paper=原卷作答 / AnswerCard=答题卡模式 / Essay=作文批改 / Dictation=默写听写）、原卷背景说明、答案来源、答案卷形态或判分模式。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["templateId"] = Str("可选，已布置作业 GUID（templateId）；省略时作用于当前选中的作业"),
                ["name"] = Str("新的作业名称"),
                ["workMode"] = StrEnum("作业类型（Paper=原卷作答, AnswerCard=答题卡模式, Essay=作文批改, Dictation=默写/听写）", ["Paper", "AnswerCard", "Essay", "Dictation"]),
                ["paperContext"] = Str("可选，答题卡模式原卷整体背景与题目说明"),
                ["answerSource"] = StrEnum("答案来源", ["TeacherAnswerSheet", "TeacherOnPaper", "AiSolved"]),
                ["answerSheetForm"] = StrEnum("答案卷形态", ["SameLayoutAsPaper", "SeparateDocument"]),
                ["scoreMode"] = StrEnum("判分呈现方式", ["Correctness", "Points"]),
            })),
        new(
            "inspect_settings",
            "读取当前 AI 批改与匹配系统设置（不含 API key 明文）。",
            EmptySchema()),
        new(
            "update_grading_settings",
            "直接修改 AI 批改与匹配设置（超时上限 TimeoutSeconds、并行上限 MaxParallelism、请求单位 BatchUnit、每批数量 BatchSize、双遍复核 DoublePass、思考深度 Effort、裁边裕度、长边上限、开关等），保存并立即热刷新生效。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["enabled"] = BoolProp("是否启用 AI 批改"),
                ["aiMatchingEnabled"] = BoolProp("是否启用 AI 匹配"),
                ["model"] = Str("切换使用的模型名称"),
                ["batchUnit"] = StrEnum("批改分批单位", ["Question", "Page", "Paper"]),
                ["batchSize"] = IntProp("每批合并题/页数（1–50）", 1, 50),
                ["maxParallelism"] = IntProp("最高并发子任务数（1–200）", 1, 200),
                ["timeoutSeconds"] = IntProp("单次 AI 请求超时上限（秒，15–600，默认 180）", HomeworkGradingSettings.TimeoutSecondsMin, HomeworkGradingSettings.TimeoutSecondsMax),
                ["doublePass"] = BoolProp("是否开启双遍一致复核"),
                ["effort"] = Str("模型思考强度（留空或 none/low/medium/high）"),
                ["marksOnlyDefault"] = BoolProp("导出是否默认仅标对错符号"),
                ["confirmBeforeRun"] = BoolProp("点击窗口主按钮执行批改前是否弹窗确认"),
                ["regionMargin"] = NumProp("题目裁剪外扩比例（0–0.2）"),
                ["maxEdge"] = IntProp("送模图片长边像素上限（800–6000）", 800, 6000),
            })),
        new(
            "regrade_targets",
            "按条件筛选页与题目（支持只补批 timeout 请求超时或 service_error 服务报错题），只裁剪对应题目区域并按并发与超时参数调用视觉模型重新批改（支持老师临时补充评分要求 customGuidance、最新作业答案与可选覆写人工判分），支持整步撤销。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["templateId"] = Str("可选，使用的已布置作业 GUID；默认用当前选中作业"),
                ["pageIds"] = StrArray("可选，限定要重批的 pageId 列表；省略则遍历所有已匹配学生页"),
                ["questionIds"] = StrArray("可选，限定要重批的题号列表（如 [\"2\", \"5\"]）；省略则重批当前作业全部题"),
                ["verdictFilter"] = StrEnum("按现有结论筛选目标题（timeout=仅请求超时题，service_error=全部超时/网络/HTTP服务失败题）", ["all", "problem", "incorrect", "partial", "needs_review", "ungraded", "timeout", "service_error"]),
                ["customGuidance"] = Str("可选，老师补充的本轮重批说明或放宽/从严细则，如：等效分数也判全对、步骤对一半给1.5分"),
                ["overrideManual"] = BoolProp("是否允许覆写老师此前手工改判过的题（默认 false 保护手工结论）"),
                ["maxParallelismOverride"] = IntProp("可选，临时覆盖本次并发数（1–200）", 1, 200),
                ["timeoutSecondsOverride"] = IntProp("可选，临时覆盖本次单次请求超时上限（秒，15–600）", HomeworkGradingSettings.TimeoutSecondsMin, HomeworkGradingSettings.TimeoutSecondsMax),
            })),
        new(
            "override_grades",
            "不调视觉模型，直接按指定结论/分值/原因批量改判某几页的某些题，原子入撤销栈。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["overrides"] = ObjArray("改判项数组", new Dictionary<string, JsonObject>
                {
                    ["pageId"] = Str("作业页 GUID"),
                    ["questionId"] = Str("题号"),
                    ["verdict"] = StrEnum("新判定", ["Correct", "Partial", "Incorrect", "Blank", "Unreadable"]),
                    ["score"] = NumProp("可选，新得分；省略则随判定保留或重设"),
                    ["reason"] = Str("可选，写明改判原因/批注"),
                    ["answerRect"] = RectProp("可选，留痕在页面上的归一化答案区域 {x,y,width,height}，用于把批改勾叉直接打在学生答案上"),
                    ["subMarks"] = ObjArray("可选，大题包含多个小问时逐小题打勾/叉 [{label?, verdict, answerRect?}]", new Dictionary<string, JsonObject>
                    {
                        ["label"] = Str("小问标签，如 (1)、(2)"),
                        ["verdict"] = StrEnum("小问判定", ["Correct", "Partial", "Incorrect", "Blank", "Unreadable"]),
                        ["answerRect"] = RectProp("可选，该小问手写答案在整页上的归一化坐标 {x,y,width,height}"),
                    }, ["verdict"]),
                }, ["pageId", "questionId", "verdict"]),
            }, ["overrides"])),
        new(
            "rematch_pages",
            "对未匹配或指定页重新裁剪姓名/学号区，高并发调用视觉匹配引擎按班级名单重新定位学生与待确认建议，支持整步撤销。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["pageIds"] = StrArray("可选，指定重匹配的 pageId；省略则按 scope 处理"),
                ["scope"] = StrEnum("未传 pageIds 时的范围（默认 unmatched）", ["unmatched", "suggested", "unconfirmed"]),
                ["overwriteExisting"] = BoolProp("是否允许改写已有匹配（默认 false）"),
                ["autoPairContinuation"] = BoolProp("匹配完是否自动顺延紧跟其后的背面空白/未匹配页（默认 false）"),
            })),
        new(
            "assign_page_student",
            "手动将作业页指定给某位学生，或取消匹配并附上说明原因，原子入撤销栈。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["assignments"] = ObjArray("分配数组", new Dictionary<string, JsonObject>
                {
                    ["pageId"] = Str("作业页 GUID"),
                    ["studentId"] = Str("目标学生 GUID（当 unmatch=true 时可省略）"),
                    ["unmatch"] = BoolProp("是否取消该页现有匹配"),
                    ["needsConfirmation"] = BoolProp("是否标记为橙色 AI 待确认建议"),
                    ["reason"] = Str("可选，说明原因"),
                }, ["pageId"]),
            }, ["assignments"])),
        new(
            "confirm_ai_suggestions",
            "批量确认带有橙色待确认标记的 AI 匹配建议（保留学生匹配并清除待确认红/橙角标）。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["pageIds"] = StrArray("可选，指定确认的 pageId；省略且 allSuggested=true 时全部确认"),
                ["allSuggested"] = BoolProp("是否一键确认当前全部待确认建议（默认 true）"),
            })),
        new(
            "set_expected_pages",
            "调整当前批次的「每人应交页数」（1–99）。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["expectedPages"] = IntProp("新的每人应交页数（1–99）", 1, 99),
            }, ["expectedPages"])),
        new(
            "run_batch_cleanup",
            "执行本机纯离线整理：检测或清理未匹配的空白废页，及/或将紧跟已匹配正面后的未匹配背面顺延归给同一学生。",
            ObjSchema(new Dictionary<string, JsonObject>
            {
                ["cleanBlankPages"] = BoolProp("是否清理检测到的未匹配空白页"),
                ["pairSequentialPages"] = BoolProp("是否把背面未匹配页顺延匹配给前页学生"),
                ["previewOnly"] = BoolProp("是否仅检测汇报候选空白页而不删除（默认 false）"),
            })),
        new(
            "undo_last_action",
            "撤销当前批次最近一次写入变更（例如刚执行的改判、重批或匹配改动）。",
            EmptySchema()),
    ];

    public async Task<MasterAgentToolOutcome> ExecuteAsync(
        MasterAgentToolCall call,
        CancellationToken token,
        Action<string>? onProgress = null,
        Action<IReadOnlyList<ExternalSubagentWorker>>? onWorkers = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        token.ThrowIfCancellationRequested();

        JsonObject args;
        try
        {
            args = string.IsNullOrWhiteSpace(call.ArgumentsJson)
                ? new JsonObject()
                : (JsonNode.Parse(call.ArgumentsJson) as JsonObject ?? new JsonObject());
        }
        catch (JsonException)
        {
            return Fail(call.Name, "参数错误", "模型传入的工具参数不是合法 JSON。");
        }

        try
        {
            return call.Name switch
            {
                "get_workspace_overview" => await RunOnUiAsync(GetWorkspaceOverview).ConfigureAwait(false),
                "list_pages" => await RunOnUiAsync(() => ListPages(args)).ConfigureAwait(false),
                "diagnose_grading_errors" => await RunOnUiAsync(DiagnoseGradingErrors).ConfigureAwait(false),
                "search_students" => await RunOnUiAsync(() => SearchStudents(args)).ConfigureAwait(false),
                "get_page_details" => await RunOnUiAsync(() => GetPageDetails(args)).ConfigureAwait(false),
                "locate_page_in_ui" => await RunOnUiAsync(() => LocatePageInUi(args)).ConfigureAwait(false),
                "inspect_templates" => await RunOnUiAsync(InspectTemplates).ConfigureAwait(false),
                "update_template_questions" => await RunOnUiAsync(() => UpdateTemplateQuestions(args)).ConfigureAwait(false),
                "update_template_options" => await RunOnUiAsync(() => UpdateTemplateOptions(args)).ConfigureAwait(false),
                "inspect_settings" => InspectSettings(),
                "update_grading_settings" => await RunOnUiAsync(() => UpdateGradingSettings(args)).ConfigureAwait(false),
                "regrade_targets" => await RegradeTargetsAsync(args, token, onProgress, onWorkers).ConfigureAwait(false),
                "override_grades" => await RunOnUiAsync(() => OverrideGrades(args)).ConfigureAwait(false),
                "rematch_pages" => await RematchPagesAsync(args, token, onProgress, onWorkers).ConfigureAwait(false),
                "assign_page_student" => await RunOnUiAsync(() => AssignPageStudent(args)).ConfigureAwait(false),
                "confirm_ai_suggestions" => await RunOnUiAsync(() => ConfirmAiSuggestions(args)).ConfigureAwait(false),
                "set_expected_pages" => await RunOnUiAsync(() => SetExpectedPages(args)).ConfigureAwait(false),
                "run_batch_cleanup" => await RunBatchCleanupAsync(args, token).ConfigureAwait(false),
                "undo_last_action" => await RunOnUiAsync(UndoLastAction).ConfigureAwait(false),
                _ => Fail(call.Name, "未知工具", $"不支持的工具：{call.Name}"),
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (HomeworkException ex)
        {
            return Fail(call.Name, "操作被拒绝", ex.Message);
        }
        catch (Exception ex)
        {
            return Fail(call.Name, "执行失败", ErrorText.Describe(ex, call.Name));
        }
    }

    private MasterAgentToolOutcome GetWorkspaceOverview()
    {
        var b = _workspace.Batch;
        var settings = _settingsStore.Load();
        var activeTemplate = _workspace.SelectedGradingTemplate;

        var questionStats = new List<object>();
        if (activeTemplate is not null)
        {
            foreach (var q in activeTemplate.Questions)
            {
                var results = b.Pages
                    .Select(p => p.Grading is not null && p.Grading.TryGetValue(q.Id, out var r) ? r : null)
                    .Where(r => r is not null)
                    .Cast<GradingResult>()
                    .ToList();
                questionStats.Add(new
                {
                    questionId = q.Id,
                    label = q.Label,
                    answer = q.Answer,
                    rubric = q.Rubric,
                    score = q.Score,
                    pageNumber = q.PageNumber,
                    referencePageNumber = q.ReferencePageNumber,
                    referencePageEnd = q.ReferencePageEnd,
                    gradedCount = results.Count,
                    correctCount = results.Count(r => r.Verdict == GradingVerdict.Correct),
                    partialCount = results.Count(r => r.Verdict == GradingVerdict.Partial),
                    incorrectCount = results.Count(r => r.Verdict == GradingVerdict.Incorrect),
                    manualReviewCount = results.Count(r => r.NeedsManualReview),
                });
            }
        }

        var payload = new
        {
            batchId = b.Id,
            batchName = b.Name,
            state = b.State.ToString(),
            pageCount = b.Pages.Count,
            matchedCount = b.Pages.Count(p => p.StudentId is not null),
            unmatchedCount = b.UnmatchedCount,
            suggestedCount = b.Pages.Count(p => p.MatchSuggestion is { NeedsConfirmation: true }),
            gradedPageCount = b.Pages.Count(p => p.Grading is { Count: > 0 }),
            timeoutQuestionCount = b.Pages.Sum(p => p.Grading?.Values.Count(GradingVerdictOption.IsTimeoutFailure) ?? 0),
            serviceErrorQuestionCount = b.Pages.Sum(p => p.Grading?.Values.Count(GradingVerdictOption.IsServiceFailure) ?? 0),
            expectedPagesPerStudent = b.ExpectedPagesPerStudent,
            hasMatchRegion = b.MatchRegion is { IsUsable: true },
            matchRegion = b.MatchRegion,
            rosterCount = b.Students.Count,
            incompleteStudentsCount = b.IncompleteStudents.Count,
            selectedPage = _workspace.SelectedPage is { } sel
                ? new { pageId = sel.Id, label = sel.Label, studentName = sel.Student?.Name, studentNumber = sel.Student?.Number }
                : null,
            selectedQuestionId = _workspace.SelectedGradingQuestionId,
            canUndo = _workspace.CanUndo,
            undoLabel = _workspace.UndoLabel,
            activeTemplate = activeTemplate is null ? null : new
            {
                id = activeTemplate.Id,
                name = activeTemplate.Name,
                workMode = activeTemplate.WorkMode.ToString(),
                paperContext = activeTemplate.PaperContext,
                referencePaperName = activeTemplate.ReferencePaperName,
                referencePaperPageCount = activeTemplate.ReferencePaperPages?.Count ?? 0,
                answerSource = activeTemplate.AnswerSource.ToString(),
                scoreMode = activeTemplate.ScoreMode.ToString(),
                questionCount = activeTemplate.Questions.Count,
            },
            questionStats,
            settings = RedactSettings(settings),
        };

        return Ok(
            "get_workspace_overview",
            "读取批次概览",
            $"{b.Name} · {b.Pages.Count} 页 / {b.Students.Count} 名学生",
            payload,
            "neutral");
    }

    private MasterAgentToolOutcome ListPages(JsonObject args)
    {
        var filter = (GetString(args, "filter") ?? "all").Trim().ToLowerInvariant();
        var limit = Math.Clamp(GetInt(args, "limit") ?? 80, 1, 200);
        var b = _workspace.Batch;
        var studentById = b.Students.ToDictionary(s => s.Id);
        var classById = b.Classes.ToDictionary(c => c.Id, c => c.Name);

        var filtered = b.Pages
            .OrderBy(p => p.Index)
            .Where(p => filter switch
            {
                "matched" => p.StudentId is not null,
                "unmatched" => p.StudentId is null,
                "suggested" => p.MatchSuggestion is { NeedsConfirmation: true },
                "needs_review" => p.Grading is not null && p.Grading.Values.Any(r => r.NeedsManualReview),
                "ungraded" => p.Grading is null || p.Grading.Count == 0,
                "timeout" => p.Grading is not null && p.Grading.Values.Any(GradingVerdictOption.IsTimeoutFailure),
                "service_error" => p.Grading is not null && p.Grading.Values.Any(GradingVerdictOption.IsServiceFailure),
                _ => true,
            })
            .Take(limit)
            .Select(p =>
            {
                HomeworkStudent? student = p.StudentId is { } sid && studentById.TryGetValue(sid, out var st) ? st : null;
                var clsName = student is not null && classById.TryGetValue(student.ClassId, out var cn) ? cn : null;
                return new
                {
                    pageId = p.Id,
                    index = p.Index + 1,
                    label = p.UnknownLabel,
                    studentId = student?.Id,
                    studentName = student?.Name,
                    studentNumber = student?.Number,
                    className = clsName,
                    needsMatchConfirmation = p.MatchSuggestion?.NeedsConfirmation ?? false,
                    matchReason = p.MatchSuggestion?.Reason,
                    gradedCount = p.Grading?.Count ?? 0,
                    problemCount = p.Grading?.Values.Count(r => r.Verdict != GradingVerdict.Correct) ?? 0,
                    manualReviewCount = p.Grading?.Values.Count(r => r.NeedsManualReview) ?? 0,
                    timeoutCount = p.Grading?.Values.Count(GradingVerdictOption.IsTimeoutFailure) ?? 0,
                    serviceErrorCount = p.Grading?.Values.Count(GradingVerdictOption.IsServiceFailure) ?? 0,
                };
            })
            .ToList();

        return Ok(
            "list_pages",
            $"列出页列表（{filter}）",
            $"返回 {filtered.Count} 页",
            new { filter, count = filtered.Count, pages = filtered },
            "neutral");
    }

    private MasterAgentToolOutcome DiagnoseGradingErrors()
    {
        var b = _workspace.Batch;
        var settings = _settingsStore.Load().Normalized();
        var activeTemplate = _workspace.SelectedGradingTemplate;
        var studentById = b.Students.ToDictionary(s => s.Id);

        int timeoutCount = 0, networkCount = 0, httpErrorCount = 0, authCount = 0, parseErrorCount = 0, disabledCount = 0, illegibleCount = 0;
        var affectedPages = new HashSet<Guid>();
        var serviceItems = new List<object>();
        var illegibleItems = new List<object>();
        var reasonCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var page in b.Pages.OrderBy(p => p.Index))
        {
            if (page.Grading is not { Count: > 0 }) continue;
            var student = page.StudentId is { } sid && studentById.TryGetValue(sid, out var st) ? st : null;

            foreach (var (qId, res) in page.Grading.OrderBy(kv => kv.Key, GradingStatistics.QuestionIdComparer))
            {
                var kind = GradingVerdictOption.ClassifyFailureKind(res);
                if (kind == "none") continue;

                switch (kind)
                {
                    case "timeout": timeoutCount++; break;
                    case "network": networkCount++; break;
                    case "http_error": httpErrorCount++; break;
                    case "auth": authCount++; break;
                    case "parse_error": parseErrorCount++; break;
                    case "disabled": disabledCount++; break;
                    default: illegibleCount++; break;
                }

                var reasonText = !string.IsNullOrWhiteSpace(res.Reason) ? res.Reason : (res.ReviewReason ?? string.Empty);
                var entry = new
                {
                    pageId = page.Id,
                    pageIndex = page.Index + 1,
                    pageLabel = page.UnknownLabel,
                    studentName = student?.Name,
                    questionId = qId,
                    category = kind,
                    verdictLabel = GradingVerdictOption.LabelFor(res.Verdict, res.Reason, res.ReviewReason),
                    reason = reasonText,
                    isManual = res.IsManual,
                };

                if (kind != "illegible")
                {
                    affectedPages.Add(page.Id);
                    if (serviceItems.Count < 40) serviceItems.Add(entry);
                    if (!string.IsNullOrWhiteSpace(reasonText))
                        reasonCounts[reasonText] = reasonCounts.GetValueOrDefault(reasonText, 0) + 1;
                }
                else if (illegibleItems.Count < 15)
                {
                    illegibleItems.Add(entry);
                }
            }
        }

        var totalServiceErrors = timeoutCount + networkCount + httpErrorCount + authCount + parseErrorCount + disabledCount;
        var recommendations = new List<string>();
        var refPageCount = activeTemplate?.ReferencePaperPages?.Count ?? 0;

        if (timeoutCount > 0)
        {
            if (settings.TimeoutSeconds < 240)
                recommendations.Add($"当前单次请求超时上限为 {settings.TimeoutSeconds}s，建议用 update_grading_settings 将 timeoutSeconds 提高到 240–360 秒。");
            else if (settings.TimeoutSeconds < 420)
                recommendations.Add($"当前超时上限已设 {settings.TimeoutSeconds}s 仍超时，可视网关耗时调至 360–480 秒，并重点降低并发数减少网关排队。");

            if (settings.MaxParallelism > 4)
                recommendations.Add($"当前并行上限为 {settings.MaxParallelism}，高并发容易导致中转/推理网关排队超限，建议先将 maxParallelism 降到 2–4。");

            if (settings.BatchUnit == GradingBatchUnit.Paper || settings.BatchSize > 4)
                recommendations.Add($"当前分批配置为 {settings.BatchUnit}×{settings.BatchSize}，单次请求附带图片较多，建议改为 Question 或缩小 batchSize；补批超时题时直接调用 regrade_targets(verdictFilter=\"timeout\") 按单题发送更稳。");

            if (settings.DoublePass)
                recommendations.Add("当前开启了双遍复核（DoublePass=true），请求量与耗时翻倍；补批超时题前可先临时关闭或降低并发。");

            if (refPageCount > 4)
                recommendations.Add($"当前答题卡关联了 {refPageCount} 页原卷参考图，多图上下文会增加模型首字延迟；单题补批时系统已自动将裁图长边压至 1600px 以减轻载荷。");

            recommendations.Add($"调优参数后，调用 regrade_targets(verdictFilter=\"timeout\") 可只重批这 {timeoutCount} 道超时题，不影响已批改成功与老师手工改判的题。");
        }

        if (networkCount > 0 || httpErrorCount > 0)
            recommendations.Add("检测到连接或上游 HTTP 报错（如 429/502/503/504），建议降低 maxParallelism 后调用 regrade_targets(verdictFilter=\"service_error\") 重试失败题；若持续 5xx 则需检查网关或切换备用模型。");

        if (authCount > 0)
            recommendations.Add("存在鉴权/额度拒绝（HTTP 401/403），请提醒老师到「批改设置」核对 API key 与账户余额，不要盲目重试。");

        if (parseErrorCount > 0)
            recommendations.Add("存在模型返回为空或 JSON 解析失败，可通过 regrade_targets(verdictFilter=\"service_error\") 对异常题单独补批。");

        if (totalServiceErrors == 0)
            recommendations.Add(illegibleCount > 0
                ? $"未发现超时或服务接口报错；仅有 {illegibleCount} 题属于真实字迹看不清，可直接人工复核。"
                : "当前批次未发现请求超时或批改服务报错。");

        var errorSamples = reasonCounts
            .OrderByDescending(kv => kv.Value)
            .Take(6)
            .Select(kv => new { reason = kv.Key, count = kv.Value })
            .ToList();

        var summaryDetail = totalServiceErrors > 0
            ? $"超时 {timeoutCount} · 连接 {networkCount} · 服务错 {httpErrorCount} · 返回异常 {parseErrorCount}（涉 {affectedPages.Count} 页）"
            : (illegibleCount > 0 ? $"无服务故障 · 字迹看不清 {illegibleCount} 题" : "批改服务正常，无超时或报错");

        return Ok(
            "diagnose_grading_errors",
            "诊断批改超时与服务异常",
            summaryDetail,
            new
            {
                totalServiceErrors,
                affectedPageCount = affectedPages.Count,
                counts = new
                {
                    timeout = timeoutCount,
                    network = networkCount,
                    httpError = httpErrorCount,
                    auth = authCount,
                    parseError = parseErrorCount,
                    disabled = disabledCount,
                    illegible = illegibleCount,
                },
                errorSamples,
                affectedItems = serviceItems,
                illegibleItems,
                referencePaperPageCount = refPageCount,
                settings = RedactSettings(settings),
                recommendations,
            },
            totalServiceErrors > 0 ? "warning" : "neutral");
    }

    private MasterAgentToolOutcome SearchStudents(JsonObject args)
    {
        var query = GetString(args, "query")?.Trim();
        var className = GetString(args, "className")?.Trim();
        var onlyIncomplete = GetBool(args, "onlyIncomplete") ?? false;

        var b = _workspace.Batch;
        var classById = b.Classes.ToDictionary(c => c.Id, c => c.Name);
        var nameCounts = b.Students.GroupBy(s => s.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count());
        var expected = b.ExpectedPagesPerStudent;

        var students = b.Students
            .Select(s =>
            {
                var cls = classById.GetValueOrDefault(s.ClassId, string.Empty);
                var count = b.PagesOf(s.Id).Count;
                return new
                {
                    studentId = s.Id,
                    name = s.Name,
                    number = s.Number,
                    className = cls,
                    assignedPages = count,
                    expectedPages = expected,
                    remainingCapacity = Math.Max(0, expected - count),
                    isDuplicateName = nameCounts.GetValueOrDefault(s.Name, 0) > 1,
                };
            })
            .Where(x => string.IsNullOrEmpty(className) || string.Equals(x.className, className, StringComparison.OrdinalIgnoreCase))
            .Where(x => !onlyIncomplete || x.remainingCapacity > 0)
            .Where(x => string.IsNullOrEmpty(query) ||
                        x.name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        x.number.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(100)
            .ToList();

        return Ok(
            "search_students",
            "检索班级名单",
            $"匹配到 {students.Count} 名学生",
            new { count = students.Count, students },
            "neutral");
    }

    private MasterAgentToolOutcome GetPageDetails(JsonObject args)
    {
        if (!Guid.TryParse(GetString(args, "pageId"), out var pageId))
            return Fail("get_page_details", "参数无效", "请提供合法的 pageId。");

        var b = _workspace.Batch;
        var page = b.Pages.FirstOrDefault(p => p.Id == pageId);
        if (page is null)
            return Fail("get_page_details", "找不到页", $"当前批次不存在页 {pageId}。");

        var student = page.StudentId is { } sid ? b.Students.FirstOrDefault(s => s.Id == sid) : null;
        var activeTemplate = _workspace.SelectedGradingTemplate;
        var questionById = activeTemplate?.Questions.ToDictionary(q => q.Id, StringComparer.Ordinal)
            ?? new Dictionary<string, GradingQuestion>(StringComparer.Ordinal);
        var grades = (page.Grading ?? new Dictionary<string, GradingResult>())
            .OrderBy(kv => kv.Key, GradingStatistics.QuestionIdComparer)
            .Select(kv =>
            {
                questionById.TryGetValue(kv.Key, out var q);
                return new
                {
                    questionId = kv.Key,
                    questionLabel = q?.Label,
                    rubric = q?.Rubric,
                    referencePageNumber = q?.ReferencePageNumber,
                    referencePageEnd = q?.ReferencePageEnd,
                    verdict = kv.Value.Verdict.ToString(),
                    verdictLabel = GradingVerdictOption.LabelFor(kv.Value.Verdict, kv.Value.Reason, kv.Value.ReviewReason),
                    failureKind = GradingVerdictOption.ClassifyFailureKind(kv.Value),
                    score = kv.Value.Score,
                    studentAnswer = kv.Value.StudentAnswer,
                    correctAnswer = kv.Value.CorrectAnswer,
                    reason = kv.Value.Reason,
                    confidence = kv.Value.Confidence,
                    needsManualReview = kv.Value.NeedsManualReview,
                    unstable = kv.Value.Unstable,
                    isManual = kv.Value.IsManual,
                    questionRect = kv.Value.Rect,
                    answerRect = kv.Value.AnswerRect,
                    subMarks = kv.Value.SubMarks?.Select(s => new
                    {
                        s.Label,
                        verdict = s.Verdict.ToString(),
                        s.AnswerRect,
                    }),
                };
            })
            .ToList();

        return Ok(
            "get_page_details",
            $"查看 {page.UnknownLabel}",
            student is not null ? $"{student.Name} · {grades.Count} 题已批改" : $"未匹配 · {grades.Count} 题",
            new
            {
                pageId = page.Id,
                index = page.Index + 1,
                label = page.UnknownLabel,
                workMode = activeTemplate?.WorkMode.ToString(),
                paperContext = activeTemplate?.PaperContext,
                referencePaperPageCount = activeTemplate?.ReferencePaperPages?.Count ?? 0,
                student = student is null ? null : new { student.Id, student.Name, student.Number },
                matchSuggestion = page.MatchSuggestion,
                grades,
            },
            "neutral",
            page.Id);
    }

    private MasterAgentToolOutcome LocatePageInUi(JsonObject args)
    {
        if (!Guid.TryParse(GetString(args, "pageId"), out var pageId))
            return Fail("locate_page_in_ui", "参数无效", "请提供合法的 pageId。");

        var questionId = GetString(args, "questionId")?.Trim();
        if (!_workspace.FocusPageAndQuestion(pageId, questionId))
            return Fail("locate_page_in_ui", "跳转失败", $"当前批次不存在页 {pageId}。");

        var sel = _workspace.SelectedPage;
        return Ok(
            "locate_page_in_ui",
            $"定位到 {sel?.Label ?? "目标页"}",
            string.IsNullOrEmpty(questionId) ? (sel?.StatusText ?? "已选中") : $"{sel?.StatusText} · 第 {questionId} 题",
            new { located = true, pageId, label = sel?.Label, questionId },
            "success",
            pageId);
    }

    private MasterAgentToolOutcome InspectTemplates()
    {
        var active = _workspace.SelectedGradingTemplate;
        var list = _templateStore.List();
        return Ok(
            "inspect_templates",
            "读取已布置作业",
            $"共 {list.Count} 份作业" + (active is not null ? $"（当前：{active.Name}）" : string.Empty),
            new
            {
                activeTemplateId = active?.Id,
                templates = list.Select(t => new
                {
                    t.Id,
                    t.Name,
                    isActive = active?.Id == t.Id,
                    workMode = t.WorkMode.ToString(),
                    t.PaperContext,
                    t.ReferencePaperName,
                    referencePaperPageCount = t.ReferencePaperPages?.Count ?? 0,
                    essayConfig = t.EssayConfig,
                    dictationConfig = t.DictationConfig,
                    answerSource = t.AnswerSource.ToString(),
                    answerSheetForm = t.AnswerSheetForm.ToString(),
                    scoreMode = t.ScoreMode.ToString(),
                    questions = t.Questions.Select(q => new
                    {
                        q.Id,
                        q.Label,
                        q.Answer,
                        q.Score,
                        q.Rubric,
                        q.PageNumber,
                        q.ReferencePageNumber,
                        q.ReferencePageEnd,
                        q.Rect,
                    }),
                }),
            },
            "neutral");
    }

    private MasterAgentToolOutcome UpdateTemplateQuestions(JsonObject args)
    {
        var target = ResolveTargetTemplate(GetString(args, "templateId"), out var resolveErr);
        if (target is null)
            return Fail("update_template_questions", "无法更新作业", resolveErr ?? "当前没有选中的已布置作业。");

        var removeIds = GetStringArray(args, "removeQuestionIds").ToHashSet(StringComparer.Ordinal);
        var questions = target.Questions
            .Where(q => !removeIds.Contains(q.Id))
            .ToList();

        var changedSummary = new List<string>();
        if (args.TryGetPropertyValue("updates", out var updatesNode) && updatesNode is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject obj) continue;
                var qid = GetString(obj, "questionId")?.Trim();
                if (string.IsNullOrWhiteSpace(qid)) continue;

                var existingIdx = questions.FindIndex(q => string.Equals(q.Id, qid, StringComparison.Ordinal));
                var baseQ = existingIdx >= 0
                    ? questions[existingIdx]
                    : new GradingQuestion(qid, $"第 {qid} 题", new NormalizedRect(0.1, 0.1, 0.8, 0.2), null, 1.0);

                var newAnswer = baseQ.Answer;
                if (GetBool(obj, "clearAnswer") == true)
                {
                    newAnswer = null;
                }
                else if (obj.ContainsKey("answer"))
                {
                    var ansRaw = GetString(obj, "answer");
                    newAnswer = string.IsNullOrWhiteSpace(ansRaw) ? null : ansRaw.Trim();
                }

                var newScore = GetDouble(obj, "score") ?? baseQ.Score;
                var newLabel = GetString(obj, "label")?.Trim();
                if (string.IsNullOrEmpty(newLabel)) newLabel = baseQ.Label;

                var newRubric = baseQ.Rubric;
                if (GetBool(obj, "clearRubric") == true)
                    newRubric = null;
                else if (obj.ContainsKey("rubric"))
                {
                    var rubRaw = GetString(obj, "rubric");
                    newRubric = string.IsNullOrWhiteSpace(rubRaw) ? null : rubRaw.Trim();
                }

                var newRect = baseQ.Rect;
                if (obj.TryGetPropertyValue("rect", out var rectNode) && rectNode is JsonObject rObj)
                {
                    var rx = GetDouble(rObj, "x");
                    var ry = GetDouble(rObj, "y");
                    var rw = GetDouble(rObj, "width");
                    var rh = GetDouble(rObj, "height");
                    if (rx.HasValue && ry.HasValue && rw.HasValue && rh.HasValue)
                        newRect = new NormalizedRect(rx.Value, ry.Value, rw.Value, rh.Value).Clamp();
                }

                var updatedQ = baseQ with
                {
                    Label = newLabel,
                    Answer = newAnswer,
                    Score = newScore,
                    Rect = newRect,
                    Rubric = newRubric,
                };

                if (existingIdx >= 0)
                    questions[existingIdx] = updatedQ;
                else
                    questions.Add(updatedQ);

                changedSummary.Add(newAnswer is null ? $"{qid} 答案清空" : $"{qid}→「{newAnswer}」({newScore:0.##}分)");
            }
        }

        if (removeIds.Count > 0)
            changedSummary.Add($"移除题号：{string.Join(",", removeIds)}");

        var nextTemplate = (target with
        {
            Questions = questions.OrderBy(q => q.Id, GradingStatistics.QuestionIdComparer).ToList(),
        }).Normalize(requireAnswers: target.WorkMode != GradingWorkMode.Essay && target.AnswerSource != GradingAnswerSource.AiSolved);

        _templateStore.Save(nextTemplate);
        if (!string.IsNullOrEmpty(_templateStore.LastError))
            return Fail("update_template_questions", "保存作业信息失败", _templateStore.LastError);

        _reloadGradingOptions();
        var reloaded = _workspace.GradingTemplates.FirstOrDefault(t => t.Id == nextTemplate.Id);
        if (reloaded is not null)
            _workspace.SelectedGradingTemplate = reloaded;

        var detail = changedSummary.Count > 0 ? string.Join("；", changedSummary) : $"已保存 {nextTemplate.Name}";
        return Ok(
            "update_template_questions",
            $"更新作业「{nextTemplate.Name}」",
            detail,
            new
            {
                saved = true,
                templateId = nextTemplate.Id,
                templateName = nextTemplate.Name,
                changes = changedSummary,
                questions = nextTemplate.Questions.Select(q => new { q.Id, q.Label, q.Answer, q.Score, q.Rubric, q.PageNumber }),
            },
            "success");
    }

    private MasterAgentToolOutcome UpdateTemplateOptions(JsonObject args)
    {
        var target = ResolveTargetTemplate(GetString(args, "templateId"), out var resolveErr);
        if (target is null)
            return Fail("update_template_options", "无法修改作业配置", resolveErr ?? "当前没有选中的已布置作业。");

        var name = GetString(args, "name")?.Trim();
        var workModeRaw = GetString(args, "workMode")?.Trim();
        var hasPaperContext = args.ContainsKey("paperContext");
        var paperContext = hasPaperContext ? GetString(args, "paperContext")?.Trim() : target.PaperContext;
        if (string.IsNullOrWhiteSpace(paperContext)) paperContext = null;
        var sourceRaw = GetString(args, "answerSource")?.Trim();
        var formRaw = GetString(args, "answerSheetForm")?.Trim();
        var scoreModeRaw = GetString(args, "scoreMode")?.Trim();

        var workMode = Enum.TryParse<GradingWorkMode>(workModeRaw, true, out var parsedWorkMode)
            ? parsedWorkMode
            : target.WorkMode;
        var answerSource = Enum.TryParse<GradingAnswerSource>(sourceRaw, true, out var parsedSrc)
            ? parsedSrc
            : target.AnswerSource;
        var answerSheetForm = Enum.TryParse<GradingAnswerSheetForm>(formRaw, true, out var parsedForm)
            ? parsedForm
            : target.AnswerSheetForm;
        var scoreMode = Enum.TryParse<GradingScoreMode>(scoreModeRaw, true, out var parsedMode)
            ? parsedMode
            : target.ScoreMode;

        var updated = (target with
        {
            Name = string.IsNullOrEmpty(name) ? target.Name : name,
            WorkMode = workMode,
            PaperContext = paperContext,
            AnswerSource = answerSource,
            AnswerSheetForm = answerSheetForm,
            ScoreMode = scoreMode,
        }).Normalize(requireAnswers: workMode != GradingWorkMode.Essay && answerSource != GradingAnswerSource.AiSolved);

        _templateStore.Save(updated);
        if (!string.IsNullOrEmpty(_templateStore.LastError))
            return Fail("update_template_options", "保存作业信息失败", _templateStore.LastError);

        _reloadGradingOptions();
        var reloaded = _workspace.GradingTemplates.FirstOrDefault(t => t.Id == updated.Id);
        if (reloaded is not null)
            _workspace.SelectedGradingTemplate = reloaded;

        return Ok(
            "update_template_options",
            $"更新作业配置「{updated.Name}」",
            $"模式={updated.WorkMode} · 来源={updated.AnswerSource} · 计分={updated.ScoreMode}",
            new
            {
                saved = true,
                templateId = updated.Id,
                updated.Name,
                workMode = updated.WorkMode.ToString(),
                paperContext = updated.PaperContext,
                answerSource = updated.AnswerSource.ToString(),
                answerSheetForm = updated.AnswerSheetForm.ToString(),
                scoreMode = updated.ScoreMode.ToString(),
            },
            "success");
    }

    private MasterAgentToolOutcome InspectSettings()
    {
        var settings = _settingsStore.Load();
        return Ok(
            "inspect_settings",
            "读取批改/匹配设置",
            $"模型 {(string.IsNullOrWhiteSpace(settings.Model) ? "未填" : settings.Model)} · 并行 {settings.MaxParallelism}",
            RedactSettings(settings),
            "neutral");
    }

    private MasterAgentToolOutcome UpdateGradingSettings(JsonObject args)
    {
        var current = _settingsStore.Load();
        var changes = new List<string>();

        var enabled = GetBool(args, "enabled") ?? current.Enabled;
        if (enabled != current.Enabled) changes.Add($"AI批改={(enabled ? "开" : "关")}");

        var aiMatch = GetBool(args, "aiMatchingEnabled") ?? current.AiMatchingEnabled;
        if (aiMatch != current.AiMatchingEnabled) changes.Add($"AI匹配={(aiMatch ? "开" : "关")}");

        var model = GetString(args, "model")?.Trim();
        if (string.IsNullOrEmpty(model)) model = current.Model;
        else if (!string.Equals(model, current.Model, StringComparison.Ordinal)) changes.Add($"模型→{model}");

        var batchUnit = current.BatchUnit;
        var unitRaw = GetString(args, "batchUnit");
        if (!string.IsNullOrWhiteSpace(unitRaw) && Enum.TryParse<GradingBatchUnit>(unitRaw.Trim(), true, out var parsedUnit))
        {
            if (parsedUnit != current.BatchUnit) changes.Add($"分批={parsedUnit}");
            batchUnit = parsedUnit;
        }

        var batchSize = GetInt(args, "batchSize") ?? current.BatchSize;
        if (batchSize != current.BatchSize) changes.Add($"每批={batchSize}");

        var maxParallelism = GetInt(args, "maxParallelism") ?? current.MaxParallelism;
        if (maxParallelism != current.MaxParallelism) changes.Add($"并行={maxParallelism}");

        var timeoutSeconds = GetInt(args, "timeoutSeconds") is { } ts
            ? Math.Clamp(ts, HomeworkGradingSettings.TimeoutSecondsMin, HomeworkGradingSettings.TimeoutSecondsMax)
            : current.Normalized().TimeoutSeconds;
        if (timeoutSeconds != current.Normalized().TimeoutSeconds) changes.Add($"超时={timeoutSeconds}s");

        var doublePass = GetBool(args, "doublePass") ?? current.DoublePass;
        if (doublePass != current.DoublePass) changes.Add($"双遍={(doublePass ? "开" : "关")}");

        var effort = current.Effort;
        if (args.ContainsKey("effort"))
        {
            effort = (GetString(args, "effort") ?? string.Empty).Trim();
            if (!string.Equals(effort, current.Effort, StringComparison.Ordinal))
                changes.Add($"思考={(string.IsNullOrEmpty(effort) ? "默认" : effort)}");
        }

        var marksOnly = GetBool(args, "marksOnlyDefault") ?? current.MarksOnlyDefault;
        if (marksOnly != current.MarksOnlyDefault) changes.Add($"仅标符号={(marksOnly ? "开" : "关")}");

        var confirmBefore = GetBool(args, "confirmBeforeRun") ?? current.ConfirmBeforeRun;
        if (confirmBefore != current.ConfirmBeforeRun) changes.Add($"运行前弹窗={(confirmBefore ? "开" : "关")}");

        var margin = GetDouble(args, "regionMargin") is { } m ? Math.Clamp(m, 0.0, 0.2) : current.RegionMargin;
        var maxEdge = GetInt(args, "maxEdge") is { } edge ? Math.Clamp(edge, 800, 6000) : current.MaxEdge;

        var updated = (current with
        {
            Enabled = enabled,
            AiMatchingEnabled = aiMatch,
            Model = model,
            BatchUnit = batchUnit,
            BatchSize = batchSize,
            MaxParallelism = maxParallelism,
            TimeoutSeconds = timeoutSeconds,
            DoublePass = doublePass,
            Effort = effort,
            MarksOnlyDefault = marksOnly,
            ConfirmBeforeRun = confirmBefore,
            RegionMargin = margin,
            MaxEdge = maxEdge,
        }).Normalized();

        if (!_settingsStore.TrySave(updated))
            return Fail("update_grading_settings", "保存设置失败", _settingsStore.LastError ?? "无法写入本机设置文件。");

        _reloadGradingOptions();
        var summary = changes.Count > 0 ? string.Join(" · ", changes) : "已校验并应用设置";
        return Ok(
            "update_grading_settings",
            "更新系统设置",
            summary,
            new { saved = true, changes, settings = RedactSettings(updated) },
            "success");
    }

    private async Task<MasterAgentToolOutcome> RegradeTargetsAsync(
        JsonObject args,
        CancellationToken token,
        Action<string>? onProgress,
        Action<IReadOnlyList<ExternalSubagentWorker>>? onWorkers)
    {
        var settings = _settingsStore.Load().Normalized();
        var overrideManual = GetBool(args, "overrideManual") ?? false;
        var preparation = await RunOnUiAsync(() =>
        {
            var batch = _workspace.Batch;
            if (batch.State != HomeworkBatchState.Editing)
            {
                var reason = batch.State == HomeworkBatchState.Committed
                    ? "当前批次已提交/导出过，处于只读锁定状态，补批结果无法写回。请先在主窗口点「更多 → 重新打开编辑」（或重新点击「总 Agent 解决超时」确认解锁）后再重试。"
                    : "当前批次已放弃，不能再重新批改。";
                return (Error: reason, Items: new List<(HomeworkPage Page, GradingQuestion Question, GradingResult? OldResult)>(), Template: (GradingTemplate?)null);
            }

            var template = ResolveTargetTemplate(GetString(args, "templateId"), out var tErr);
            if (template is null)
                return (Error: tErr ?? "请先布置或选择一份作业。", Items: [], Template: null);

            if (!settings.Enabled)
                return (Error: "当前设置中未启用 AI 批改（Enabled=false），请先让我开启 AI 批改或在设置里打开开关。", Items: [], Template: null);

            var pageFilter = ParseGuidSet(args, "pageIds");
            var qFilter = GetStringArray(args, "questionIds").ToHashSet(StringComparer.Ordinal);
            var verdictFilter = (GetString(args, "verdictFilter") ?? "all").Trim().ToLowerInvariant();
            var customGuidance = GetString(args, "customGuidance")?.Trim();

            var pages = batch.Pages
                .Where(p => pageFilter is not null ? pageFilter.Contains(p.Id) : p.StudentId is not null)
                .OrderBy(p => p.Index)
                .ToList();

            var studentPageNumbers = new Dictionary<Guid, int>();
            foreach (var group in batch.Pages.Where(p => p.StudentId is not null).GroupBy(p => p.StudentId!.Value))
            {
                var pNo = 1;
                foreach (var pg in group.OrderBy(p => p.Index))
                    studentPageNumbers[pg.Id] = pNo++;
            }

            var questions = template.Questions
                .Where(q => qFilter.Count == 0 || qFilter.Contains(q.Id))
                .ToList();

            var workItems = new List<(HomeworkPage Page, GradingQuestion Question, GradingResult? OldResult)>();
            foreach (var p in pages)
            {
                var pNo = studentPageNumbers.TryGetValue(p.Id, out var mapped) ? mapped : 1;
                foreach (var q in questions)
                {
                    if (template.HasMultiPageQuestions && q.PageNumber is > 0 && q.PageNumber.Value != pNo)
                        continue;
                    GradingResult? oldRes = p.Grading is not null && p.Grading.TryGetValue(q.Id, out var r) ? r : null;
                    if (oldRes is { IsManual: true } && !overrideManual) continue;

                    var matchedVerdict = verdictFilter switch
                    {
                        "problem" => oldRes is not null && oldRes.Verdict != GradingVerdict.Correct,
                        "incorrect" => oldRes is { Verdict: GradingVerdict.Incorrect },
                        "partial" => oldRes is { Verdict: GradingVerdict.Partial },
                        "needs_review" => oldRes is { NeedsManualReview: true },
                        "ungraded" => oldRes is null,
                        "timeout" => GradingVerdictOption.IsTimeoutFailure(oldRes),
                        "service_error" => GradingVerdictOption.IsServiceFailure(oldRes),
                        _ => true,
                    };
                    if (!matchedVerdict) continue;

                    var effectiveQ = string.IsNullOrWhiteSpace(customGuidance)
                        ? q
                        : q with
                        {
                            Rubric = string.IsNullOrWhiteSpace(q.Rubric)
                                ? $"【老师补充评分细则】{customGuidance}"
                                : $"{q.Rubric}\n【老师补充评分细则】{customGuidance}",
                        };
                    workItems.Add((p, effectiveQ, oldRes));
                }
            }

            return (Error: (string?)null, Items: workItems, Template: template);
        }).ConfigureAwait(false);

        if (preparation.Error is not null)
            return Fail("regrade_targets", "无法重批", preparation.Error);

        var template = preparation.Template!;
        var targets = preparation.Items;
        if (targets.Count == 0)
        {
            return Ok(
                "regrade_targets",
                "没有符合条件的重批目标",
                "请放宽筛选条件或允许覆写手工结论",
                new { regradedCount = 0, diffs = Array.Empty<object>() },
                "neutral");
        }

        var parallelism = Math.Clamp(GetInt(args, "maxParallelismOverride") ?? settings.MaxParallelism, 1, 200);
        var timeoutOverride = GetInt(args, "timeoutSecondsOverride") is { } rawTimeout
            ? Math.Clamp(rawTimeout, HomeworkGradingSettings.TimeoutSecondsMin, HomeworkGradingSettings.TimeoutSecondsMax)
            : (int?)null;
        var effectiveSettings = timeoutOverride.HasValue
            ? (settings with { TimeoutSeconds = timeoutOverride.Value }).Normalized()
            : settings;
        var engine = _createGradingEngine(effectiveSettings);
        if (engine is NoopGradingEngine)
            return Fail("regrade_targets", "模型引擎不可用", "请检查模型接口地址、模型名称与 API key 配置。");

        var decodedCache = new Dictionary<Guid, SKBitmap>();
        var crops = new List<(HomeworkPage Page, GradingQuestion Question, SKBitmap Crop, GradingResult? OldResult)>(targets.Count);
        var failedDecode = 0;

        try
        {
            onProgress?.Invoke($"正在按题裁剪 {targets.Count} 处作答区域（不传整页）…");
            var cropMaxEdge = Math.Min(Math.Max(1, effectiveSettings.MaxEdge), GradingOptions.GradingCropMaxEdge);
            foreach (var group in targets.GroupBy(t => t.Page.Id))
            {
                token.ThrowIfCancellationRequested();
                var page = group.First().Page;
                if (string.IsNullOrWhiteSpace(page.SourcePath) || !File.Exists(page.SourcePath))
                {
                    failedDecode += group.Count();
                    continue;
                }

                using var decoded = PageImageDecoder.DecodePage(page, Math.Clamp(effectiveSettings.MaxEdge, 800, 6000), GradingOptions.PdfDpi);
                foreach (var (_, question, oldRes) in group)
                {
                    var bitmap = GradingRegionCropper.Crop(decoded.Bitmap, question.Rect, effectiveSettings.RegionMargin, cropMaxEdge);
                    crops.Add((page, question, bitmap, oldRes));
                }
            }

            if (crops.Count == 0)
                return Fail("regrade_targets", "裁剪失败", "目标作业页原图文件不存在或无法解码。");

            var resultsLock = new object();
            var completed = 0;
            string? authFailure = null;
            var failedItems = new List<object>();
            var workerStates = new List<ExternalSubagentWorker>();
            var newResults = new Dictionary<(Guid PageId, string QuestionId), GradingResult>();
            var diffs = new List<((Guid PageId, string QuestionId) Key, object Entry)>();

            var refImages = template.WorkMode == GradingWorkMode.AnswerCard
                ? _templateStore.LoadReferencePageImages(template)
                : [];
            var runContext = new GradingRunContext(
                template.WorkMode,
                template.PaperContext,
                template.EssayConfig,
                template.DictationConfig,
                template.Policy ?? effectiveSettings.DefaultPolicy,
                refImages);
            using var gate = new SemaphoreSlim(parallelism, parallelism);
            var tasks = crops.Select(async (slot, idx) =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref authFailure) is not null)
                        return;

                    GradingResult first;
                    try
                    {
                        var item = new GradingBatchItem(slot.Page.Id, slot.Page.Index + 1, slot.Question, slot.Crop);
                        var firstBatch = await engine.GradeBatchWithContextAsync([item], template.AnswerSource, runContext, token).ConfigureAwait(false);
                        first = firstBatch.FirstOrDefault(r => r.QuestionId == slot.Question.Id)?.Result
                                ?? GradingResult.Unreadable("模型未返回该题结论") with { Rect = slot.Question.Rect, Score = slot.Question.Score };

                        if (effectiveSettings.DoublePass)
                        {
                            var secondBatch = await engine.GradeBatchWithContextAsync([item], template.AnswerSource, runContext, token).ConfigureAwait(false);
                            var second = secondBatch.FirstOrDefault(r => r.QuestionId == slot.Question.Id)?.Result;
                            first = BatchWorkspaceViewModel.CombineDoublePass(first, second);
                        }

                        first = BatchWorkspaceViewModel.WithMappedAnswerRect(
                            first, slot.Question.Rect, effectiveSettings.RegionMargin) with
                        {
                            Rect = slot.Question.Rect,
                            ShowScore = template.ScoreMode == GradingScoreMode.Points,
                            MaxScore = slot.Question.Score,
                            IsManual = false,
                        };
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (HomeworkException ex) when (ex.UserFacingMessage.Contains("服务拒绝", StringComparison.Ordinal))
                    {
                        Interlocked.CompareExchange(ref authFailure, ex.UserFacingMessage, null);
                        return;
                    }
                    catch (Exception ex)
                    {
                        var msg = ErrorText.Describe(ex, "批改");
                        first = GradingResult.Unreadable(msg) with
                        {
                            Rect = slot.Question.Rect,
                            Score = slot.Question.Score,
                            MaxScore = slot.Question.Score,
                            ShowScore = template.ScoreMode == GradingScoreMode.Points,
                            IsManual = false,
                        };
                        lock (resultsLock)
                        {
                            failedItems.Add(new
                            {
                                pageId = slot.Page.Id,
                                pageLabel = slot.Page.UnknownLabel,
                                questionId = slot.Question.Id,
                                category = GradingVerdictOption.ClassifyFailureKind(first),
                                reason = msg,
                            });
                        }
                    }

                    lock (resultsLock)
                    {
                        var key = (slot.Page.Id, slot.Question.Id);
                        newResults[key] = first;
                        completed++;
                        diffs.Add((key, new
                        {
                            pageId = slot.Page.Id,
                            pageLabel = slot.Page.UnknownLabel,
                            questionId = slot.Question.Id,
                            oldVerdict = slot.OldResult?.Verdict.ToString(),
                            newVerdict = first.Verdict.ToString(),
                            newVerdictLabel = GradingVerdictOption.LabelFor(first.Verdict, first.Reason, first.ReviewReason),
                            newScore = first.Score,
                            studentAnswer = first.StudentAnswer,
                            reason = first.Reason,
                        }));
                        if (workerStates.Count < 8)
                        {
                            var wid = $"W{(idx % Math.Min(8, parallelism)) + 1}";
                            workerStates.RemoveAll(w => w.WorkerId == wid);
                            workerStates.Add(new ExternalSubagentWorker(
                                wid,
                                $"{slot.Page.UnknownLabel}·Q{slot.Question.Id}",
                                $"{GradingVerdictOption.LabelFor(first.Verdict, first.Reason, first.ReviewReason)} ({completed}/{crops.Count})",
                                first.NeedsManualReview ? "warning" : "done",
                                slot.Page.Id));
                        }
                    }

                    onProgress?.Invoke($"并发重批中：{completed}/{crops.Count} 题");
                    if (onWorkers is not null)
                    {
                        List<ExternalSubagentWorker> snapshotWorkers;
                        lock (resultsLock) snapshotWorkers = [.. workerStates];
                        onWorkers(snapshotWorkers);
                    }
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);

            if (authFailure is not null)
                return Fail("regrade_targets", "批改服务鉴权失败", authFailure);

            var writtenKeys = new HashSet<(Guid PageId, string QuestionId)>();
            var skippedManualInFlight = 0;
            var writeOutcome = await RunOnUiAsync(() =>
            {
                var before = _workspace.Batch.Capture();
                var applied = _workspace.ApplyExternalMutation("总控 Agent 重批", batch =>
                {
                    foreach (var pageGroup in newResults.GroupBy(kv => kv.Key.PageId))
                    {
                        var page = batch.Pages.FirstOrDefault(p => p.Id == pageGroup.Key);
                        if (page is null) continue;
                        var existing = page.Grading;
                        var nextDict = existing is null
                            ? new Dictionary<string, GradingResult>(StringComparer.Ordinal)
                            : new Dictionary<string, GradingResult>(existing, StringComparer.Ordinal);
                        var pageModified = false;
                        foreach (var kv in pageGroup)
                        {
                            var qId = kv.Key.QuestionId;
                            if (!overrideManual && existing is not null && existing.TryGetValue(qId, out var cur) && cur.IsManual)
                            {
                                skippedManualInFlight++;
                                continue;
                            }
                            if (nextDict.TryGetValue(qId, out var prev) && GradingResultValuesEqual(prev, kv.Value))
                                continue;
                            nextDict[qId] = kv.Value;
                            writtenKeys.Add(kv.Key);
                            pageModified = true;
                        }
                        if (!pageModified || GradingsEqual(existing, nextDict)) continue;
                        batch.SetGrading(page.Id, nextDict);
                    }
                });

                if (!applied)
                    return (Applied: false, RecordedInUndo: false);

                var recordedInUndo = !before.Equals(_workspace.Batch.Capture());
                var firstWritten = writtenKeys.FirstOrDefault();
                if (firstWritten.PageId != Guid.Empty)
                    _workspace.FocusPageAndQuestion(firstWritten.PageId, firstWritten.QuestionId);
                return (Applied: true, RecordedInUndo: recordedInUndo);
            }).ConfigureAwait(false);

            if (!writeOutcome.Applied)
                return Fail("regrade_targets", "当前批次已锁定", "批次已提交/导出或已放弃，无法写回重批结果。若需写回，请先在主窗口点「更多 → 重新打开编辑」后再重试。");

            var writtenValues = newResults.Where(kv => writtenKeys.Contains(kv.Key)).Select(kv => kv.Value).ToList();
            var correctNow = writtenValues.Count(r => r.Verdict == GradingVerdict.Correct);
            var reviewNow = writtenValues.Count(r => r.NeedsManualReview);
            var stillFailedCount = newResults.Values.Count(GradingVerdictOption.IsServiceFailure);
            var focusId = writtenKeys.FirstOrDefault().PageId;
            var appliedDiffs = diffs.Where(d => writtenKeys.Contains(d.Key)).Select(d => d.Entry).Take(40).ToList();
            var detail = $"全对 {correctNow} · 待审 {reviewNow}"
                + (failedItems.Count > 0 ? $" · 本轮异常 {failedItems.Count}" : "")
                + (skippedManualInFlight > 0 ? $" · 保留人工改判 {skippedManualInFlight}" : "")
                + (failedDecode > 0 ? $" · 原图跳过 {failedDecode}" : "");
            return Ok(
                "regrade_targets",
                $"并发重批完成（{writtenKeys.Count}/{crops.Count} 题）",
                detail,
                new
                {
                    attemptedCount = crops.Count,
                    regradedCount = writtenKeys.Count,
                    failedCount = failedItems.Count,
                    stillFailedCount,
                    skippedDecodeCount = failedDecode,
                    parallelismUsed = parallelism,
                    timeoutSecondsUsed = effectiveSettings.TimeoutSeconds,
                    doublePassUsed = effectiveSettings.DoublePass,
                    diffs = appliedDiffs,
                    failures = failedItems.Take(20).ToList(),
                },
                (reviewNow > 0 || failedItems.Count > 0) ? "warning" : (writeOutcome.RecordedInUndo ? "success" : "neutral"),
                focusId != Guid.Empty ? focusId : null,
                isUndoable: writeOutcome.RecordedInUndo);
        }
        finally
        {
            foreach (var (_, _, crop, _) in crops) crop.Dispose();
            foreach (var bmp in decodedCache.Values) bmp.Dispose();
        }
    }

    private MasterAgentToolOutcome OverrideGrades(JsonObject args)
    {
        if (_workspace.Batch.State != HomeworkBatchState.Editing)
        {
            var reason = _workspace.Batch.State == HomeworkBatchState.Committed
                ? "当前批次已提交/导出过，处于只读锁定状态。请先在主窗口点「更多 → 重新打开编辑」后再改判。"
                : "当前批次已放弃，不能改判。";
            return Fail("override_grades", "禁止修改", reason);
        }

        if (!args.TryGetPropertyValue("overrides", out var node) || node is not JsonArray arr || arr.Count == 0)
            return Fail("override_grades", "参数缺失", "请至少传入一条改判项。");

        var parsed = new List<(Guid PageId, string QuestionId, GradingVerdict Verdict, double? Score, string? Reason, NormalizedRect? AnswerRect, IReadOnlyList<GradingSubMark>? SubMarks)>();
        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;
            if (!Guid.TryParse(GetString(obj, "pageId"), out var pid)) continue;
            var qid = GetString(obj, "questionId")?.Trim();
            var vStr = GetString(obj, "verdict")?.Trim();
            if (string.IsNullOrEmpty(qid) || !Enum.TryParse<GradingVerdict>(vStr, true, out var verdict)) continue;
            NormalizedRect? answerRect = obj["answerRect"] is JsonObject ansObj
                && HomeworkExternalSyncApplicator.TryParseNormalizedRect(ansObj, out var parsedAnsRect)
                ? parsedAnsRect
                : null;
            IReadOnlyList<GradingSubMark>? subMarks = ParseOverrideSubMarks(obj);
            parsed.Add((pid, qid, verdict, GetDouble(obj, "score"), GetString(obj, "reason")?.Trim(), answerRect, subMarks));
        }

        if (parsed.Count == 0)
            return Fail("override_grades", "参数无效", "没有可执行的合法改判项。");

        var template = _workspace.SelectedGradingTemplate;
        var applied = 0;
        Guid? firstPage = null;
        string? firstQ = null;

        var before = _workspace.Batch.Capture();
        var mutated = _workspace.ApplyExternalMutation("总控 Agent 改判", batch =>
        {
            foreach (var grp in parsed.GroupBy(x => x.PageId))
            {
                var page = batch.Pages.FirstOrDefault(p => p.Id == grp.Key);
                if (page is null) continue;
                var orig = page.Grading;
                var next = orig is null
                    ? new Dictionary<string, GradingResult>(StringComparer.Ordinal)
                    : new Dictionary<string, GradingResult>(orig, StringComparer.Ordinal);
                var pageModified = false;

                foreach (var item in grp)
                {
                    var tq = template?.Questions.FirstOrDefault(q => q.Id == item.QuestionId);
                    var existing = next.GetValueOrDefault(item.QuestionId);
                    var newScore = item.Score
                                   ?? (item.Verdict == GradingVerdict.Correct
                                       ? (tq?.Score ?? existing?.Score ?? 0)
                                       : item.Verdict is GradingVerdict.Incorrect or GradingVerdict.Blank
                                           ? 0
                                           : (existing?.Score ?? tq?.Score ?? 0));
                    var candidate = new GradingResult(
                        Verdict: item.Verdict,
                        StudentAnswer: existing?.StudentAnswer,
                        CorrectAnswer: existing?.CorrectAnswer ?? tq?.Answer,
                        ModelSolvedAnswer: existing?.ModelSolvedAnswer,
                        Confidence: 1.0,
                        Reason: item.Verdict == GradingVerdict.Correct ? null : (item.Reason ?? existing?.Reason ?? "总控 Agent 改判"),
                        Model: existing?.Model ?? "master-agent",
                        GradedAt: DateTimeOffset.UtcNow,
                        Rect: existing?.Rect ?? tq?.Rect ?? new NormalizedRect(0.1, 0.1, 0.8, 0.2),
                        Score: newScore,
                        Unstable: false,
                        NeedsManualReview: false,
                        ReviewReason: null,
                        TeacherNote: existing?.TeacherNote,
                        ShowScore: existing?.ShowScore ?? (template?.ScoreMode == GradingScoreMode.Points),
                        IsManual: true,
                        AnswerRect: item.Verdict == GradingVerdict.Blank
                            ? null
                            : item.AnswerRect ?? existing?.AnswerRect,
                        SubMarks: item.Verdict == GradingVerdict.Blank
                            ? null
                            : item.SubMarks ?? existing?.SubMarks);

                    if (existing is not null && GradingResultValuesEqual(existing, candidate))
                        continue;

                    next[item.QuestionId] = candidate;
                    pageModified = true;
                }

                if (!pageModified || GradingsEqual(orig, next)) continue;

                foreach (var qid in grp.Select(x => x.QuestionId).Distinct(StringComparer.Ordinal))
                {
                    if (orig is null || !orig.TryGetValue(qid, out var origVal) || !GradingResultValuesEqual(origVal, next[qid]))
                    {
                        applied++;
                        firstPage ??= page.Id;
                        firstQ ??= qid;
                    }
                }

                batch.SetGrading(page.Id, next);
            }
        });

        if (!mutated)
            return Fail("override_grades", "禁止修改", "当前批次已结束编辑。");

        var recordedInUndo = !before.Equals(_workspace.Batch.Capture());

        if (firstPage.HasValue)
            _workspace.FocusPageAndQuestion(firstPage.Value, firstQ);

        return Ok(
            "override_grades",
            $"直接改判 {applied} 题",
            recordedInUndo ? "已标记为人工/Agent 确认结论（支持撤销）" : "与当前批改结论一致，未产生实质变更",
            new { appliedCount = applied },
            recordedInUndo ? "success" : "neutral",
            firstPage,
            isUndoable: recordedInUndo);
    }

    private static IReadOnlyList<GradingSubMark>? ParseOverrideSubMarks(JsonObject obj)
    {
        if (!obj.TryGetPropertyValue("subMarks", out var node) || node is not JsonArray arr)
            return null;
        var list = new List<GradingSubMark>();
        foreach (var entry in arr)
        {
            if (entry is not JsonObject subObj) continue;
            var vRaw = GetString(subObj, "verdict")?.Trim();
            if (string.IsNullOrEmpty(vRaw) || !Enum.TryParse<GradingVerdict>(vRaw, true, out var v))
                continue;
            NormalizedRect? subRect = v != GradingVerdict.Blank
                && subObj["answerRect"] is JsonObject rObj
                && HomeworkExternalSyncApplicator.TryParseNormalizedRect(rObj, out var parsedRect)
                    ? parsedRect
                    : null;
            var label = GetString(subObj, "label")?.Trim();
            list.Add(new GradingSubMark(string.IsNullOrEmpty(label) ? null : label, v, subRect));
        }
        return list.Count > 0 ? list : null;
    }

    private async Task<MasterAgentToolOutcome> RematchPagesAsync(
        JsonObject args,
        CancellationToken token,
        Action<string>? onProgress,
        Action<IReadOnlyList<ExternalSubagentWorker>>? onWorkers)
    {
        var settings = _settingsStore.Load().Normalized();
        var prep = await RunOnUiAsync(() =>
        {
            var batch = _workspace.Batch;
            if (batch.State != HomeworkBatchState.Editing)
                return (
                    Error: (string?)"当前批次已结束编辑。",
                    Pages: new List<HomeworkPage>(),
                    Region: (NormalizedRect?)null,
                    Classes: new List<HomeworkClass>(),
                    Roster: new List<HomeworkStudent>(),
                    Counts: new Dictionary<Guid, int>(),
                    Expected: 1);
            if (batch.MatchRegion is not { IsUsable: true } region)
                return (
                    Error: (string?)"尚未框选姓名/学号匹配区域（MatchRegion），请先在左侧点「框选匹配区域」。",
                    Pages: new List<HomeworkPage>(),
                    Region: (NormalizedRect?)null,
                    Classes: new List<HomeworkClass>(),
                    Roster: new List<HomeworkStudent>(),
                    Counts: new Dictionary<Guid, int>(),
                    Expected: 1);
            if (!settings.AiMatchingEnabled)
                return (
                    Error: (string?)"AI 匹配开关未开启（AiMatchingEnabled=false），请先让我开启或在设置里启用。",
                    Pages: new List<HomeworkPage>(),
                    Region: (NormalizedRect?)null,
                    Classes: new List<HomeworkClass>(),
                    Roster: new List<HomeworkStudent>(),
                    Counts: new Dictionary<Guid, int>(),
                    Expected: 1);

            var explicitIds = ParseGuidSet(args, "pageIds");
            var scope = (GetString(args, "scope") ?? "unmatched").Trim().ToLowerInvariant();
            var overwrite = GetBool(args, "overwriteExisting") ?? false;

            var pages = batch.Pages
                .OrderBy(p => p.Index)
                .Where(p => explicitIds is not null
                    ? explicitIds.Contains(p.Id) && (overwrite || p.StudentId is null || p.MatchSuggestion is { NeedsConfirmation: true })
                    : scope switch
                    {
                        "suggested" => p.MatchSuggestion is { NeedsConfirmation: true },
                        "unconfirmed" => p.StudentId is null || p.MatchSuggestion is { NeedsConfirmation: true },
                        _ => p.StudentId is null,
                    })
                .ToList();
            var counts = batch.Pages
                .Where(p => p.StudentId is not null)
                .GroupBy(p => p.StudentId!.Value)
                .ToDictionary(g => g.Key, g => g.Count());
            return (
                Error: (string?)null,
                Pages: pages,
                Region: region,
                Classes: batch.Classes.ToList(),
                Roster: batch.Students.ToList(),
                Counts: counts,
                Expected: batch.ExpectedPagesPerStudent);
        }).ConfigureAwait(false);

        if (prep.Error is not null)
            return Fail("rematch_pages", "无法重匹配", prep.Error);
        if (prep.Pages.Count == 0)
            return Ok("rematch_pages", "没有待重匹配页", "当前条件没有符合的作业页", new { matched = 0, suggested = 0 }, "neutral");

        var reader = _createRosterReader(settings);
        if (reader is NoopGradingEngine)
            return Fail("rematch_pages", "匹配引擎不可用", "请检查模型接口地址、模型名称与 API key 配置。");

        var region = prep.Region!;
        var crops = new List<(HomeworkPage Page, SKBitmap Crop)>();
        try
        {
            onProgress?.Invoke($"正在裁剪 {prep.Pages.Count} 页姓名区域…");
            foreach (var p in prep.Pages)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(p.SourcePath) || !File.Exists(p.SourcePath)) continue;
                using var decoded = PageImageDecoder.DecodePage(p, RosterMatchOptions.MaxEdge, RosterMatchOptions.PdfDpi);
                crops.Add((p, GradingRegionCropper.Crop(decoded.Bitmap, region, RosterMatchOptions.MarginRatio, RosterMatchOptions.MaxEdge)));
            }

            if (crops.Count == 0)
                return Fail("rematch_pages", "裁剪失败", "待匹配作业页源文件不存在或无法解码。");

            var parallelism = Math.Clamp(settings.MaxParallelism, 1, 200);
            var readings = new Dictionary<Guid, (RosterMatchReading First, RosterMatchReading? Reread)>();
            var readLock = new object();
            var completed = 0;

            using var gate = new SemaphoreSlim(parallelism, parallelism);
            var tasks = crops.Select(async (slot, idx) =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var reading = await reader.ReadAsync(slot.Crop, token).ConfigureAwait(false);
                    RosterMatchReading? reread = null;
                    if (RosterMatchResolver.NeedsClassReread(
                            reading, prep.Classes, prep.Roster,
                            sid => prep.Counts.GetValueOrDefault(sid), prep.Expected))
                    {
                        try
                        {
                            reread = await reader.ReadClassAsync(slot.Crop, reading.ClassName, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (HomeworkException ex) when (ex.Message.Contains("服务拒绝", StringComparison.Ordinal))
                        {
                            throw;
                        }
                        catch
                        {
                            reread = null;
                        }
                    }

                    lock (readLock)
                    {
                        readings[slot.Page.Id] = (reading, reread);
                        completed++;
                    }
                    onProgress?.Invoke($"并发重匹配中：{completed}/{crops.Count} 页");
                    onWorkers?.Invoke(
                    [
                        new ExternalSubagentWorker($"M{(idx % Math.Min(8, parallelism)) + 1}", slot.Page.UnknownLabel,
                            string.IsNullOrWhiteSpace(reading.Name) ? "未读出姓名" : $"读到「{reading.Name}」", "done", slot.Page.Id),
                    ]);
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);

            var autoPair = GetBool(args, "autoPairContinuation") ?? false;
            var overwriteExisting = GetBool(args, "overwriteExisting") ?? false;
            int matchedCount = 0, suggestedCount = 0, unmatchedCount = 0;
            Guid? highlightPage = null;

            var writeOutcome = await RunOnUiAsync(() =>
            {
                var before = _workspace.Batch.Capture();
                var applied = _workspace.ApplyExternalMutation("总控 Agent 重匹配", batch =>
                {
                    var classes = batch.Classes.ToList();
                    var roster = batch.Students.ToList();
                    var expected = batch.ExpectedPagesPerStudent;
                    foreach (var (page, _) in crops)
                    {
                        if (!readings.TryGetValue(page.Id, out var pair)) continue;
                        var currentPage = batch.Pages.FirstOrDefault(p => p.Id == page.Id);
                        if (currentPage is null) continue;
                        if (!overwriteExisting && currentPage.StudentId is not null && currentPage.MatchSuggestion is not { NeedsConfirmation: true })
                            continue;

                        var decision = RosterMatchResolver.ResolveByClassThenSchool(
                            pair.First,
                            pair.Reread,
                            classes,
                            roster,
                            sid => batch.PagesOf(sid).Count(p => p.Id != currentPage.Id),
                            expected);

                        if (decision.StudentId is { } sid)
                        {
                            batch.Rematch(currentPage.Id, sid);
                            if (decision.Status == RosterMatchStatus.Suggested)
                            {
                                batch.SetMatchSuggestion(currentPage.Id, new PageMatchSuggestion(true, decision.Reason));
                                suggestedCount++;
                                highlightPage ??= currentPage.Id;
                            }
                            else
                            {
                                if (!string.IsNullOrWhiteSpace(decision.Reason))
                                    batch.SetMatchSuggestion(currentPage.Id, new PageMatchSuggestion(false, decision.Reason));
                                matchedCount++;
                            }
                        }
                        else
                        {
                            if (overwriteExisting && currentPage.StudentId is not null)
                            {
                                batch.Unmatch(currentPage.Id);
                                if (currentPage.Recognition is not null)
                                    batch.SetRecognition(currentPage.Id, null);
                            }
                            batch.SetMatchSuggestion(currentPage.Id, new PageMatchSuggestion(false, decision.Reason));
                            unmatchedCount++;
                            highlightPage ??= currentPage.Id;
                        }
                    }

                    if (autoPair && expected >= 2)
                    {
                        var plan = SequentialContinuationPlanner.Plan(batch, expected);
                        foreach (var item in plan.Assignments)
                            batch.Rematch(item.PageId, item.StudentId);
                    }
                });

                if (!applied)
                    return (Applied: false, RecordedInUndo: false);

                var recordedInUndo = !before.Equals(_workspace.Batch.Capture());
                if (highlightPage.HasValue)
                    _workspace.FocusPageAndQuestion(highlightPage.Value);
                return (Applied: true, RecordedInUndo: recordedInUndo);
            }).ConfigureAwait(false);

            if (!writeOutcome.Applied)
                return Fail("rematch_pages", "当前批次已结束编辑", "批次已提交或放弃，无法写回重匹配结果。");

            return Ok(
                "rematch_pages",
                $"并发重匹配完成（{crops.Count} 页）",
                $"直接匹配 {matchedCount} · 待确认 {suggestedCount} · 未匹配 {unmatchedCount}",
                new { matchedCount, suggestedCount, unmatchedCount, processedPages = crops.Count },
                suggestedCount > 0 ? "warning" : (writeOutcome.RecordedInUndo ? "success" : "neutral"),
                highlightPage,
                isUndoable: writeOutcome.RecordedInUndo);
        }
        finally
        {
            foreach (var (_, crop) in crops) crop.Dispose();
        }
    }

    private MasterAgentToolOutcome AssignPageStudent(JsonObject args)
    {
        if (_workspace.Batch.State != HomeworkBatchState.Editing)
            return Fail("assign_page_student", "禁止修改", "当前批次已结束编辑。");
        if (!args.TryGetPropertyValue("assignments", out var node) || node is not JsonArray arr || arr.Count == 0)
            return Fail("assign_page_student", "参数缺失", "请提供至少一项分配操作。");

        var changedCount = 0;
        Guid? firstPage = null;
        var before = _workspace.Batch.Capture();
        var mutated = _workspace.ApplyExternalMutation("总控 Agent 指派匹配", batch =>
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject obj) continue;
                if (!Guid.TryParse(GetString(obj, "pageId"), out var pid)) continue;
                var page = batch.Pages.FirstOrDefault(p => p.Id == pid);
                if (page is null) continue;

                var prevStudentId = page.StudentId;
                var prevRecognition = page.Recognition;
                var prevSuggestion = page.MatchSuggestion;

                var unmatch = GetBool(obj, "unmatch") ?? false;
                var reason = GetString(obj, "reason")?.Trim();
                var needsConf = GetBool(obj, "needsConfirmation") ?? false;

                if (unmatch)
                {
                    if (page.StudentId is not null) batch.Unmatch(pid);
                    if (page.Recognition is not null) batch.SetRecognition(pid, null);
                    batch.SetMatchSuggestion(pid, string.IsNullOrEmpty(reason) ? null : new PageMatchSuggestion(false, reason));
                }
                else
                {
                    if (!Guid.TryParse(GetString(obj, "studentId"), out var sid)) continue;
                    if (batch.Students.All(s => s.Id != sid)) continue;

                    batch.Rematch(pid, sid);
                    var targetSuggestion = needsConf || !string.IsNullOrEmpty(reason)
                        ? new PageMatchSuggestion(needsConf, reason)
                        : null;
                    if (targetSuggestion is not null)
                        batch.SetMatchSuggestion(pid, targetSuggestion);
                }

                if (page.StudentId != prevStudentId
                    || !Equals(page.Recognition, prevRecognition)
                    || !Equals(page.MatchSuggestion, prevSuggestion))
                {
                    changedCount++;
                    firstPage ??= pid;
                }
            }
        });

        if (!mutated)
            return Fail("assign_page_student", "禁止修改", "当前批次已结束编辑。");

        var recordedInUndo = !before.Equals(_workspace.Batch.Capture());

        if (firstPage.HasValue)
            _workspace.FocusPageAndQuestion(firstPage.Value);

        return Ok(
            "assign_page_student",
            $"调整 {changedCount} 页学生归属",
            recordedInUndo ? "已实时更新名单匹配（支持撤销）" : "与当前匹配状态一致，未产生实质变更",
            new { updatedCount = changedCount },
            recordedInUndo ? "success" : "neutral",
            firstPage,
            isUndoable: recordedInUndo);
    }

    private MasterAgentToolOutcome ConfirmAiSuggestions(JsonObject args)
    {
        if (_workspace.Batch.State != HomeworkBatchState.Editing)
            return Fail("confirm_ai_suggestions", "禁止修改", "当前批次已结束编辑。");

        var explicitIds = ParseGuidSet(args, "pageIds");
        var confirmed = 0;
        Guid? firstId = null;

        var before = _workspace.Batch.Capture();
        var mutated = _workspace.ApplyExternalMutation("确认 AI 匹配建议", batch =>
        {
            foreach (var page in batch.Pages)
            {
                if (page.MatchSuggestion is not { NeedsConfirmation: true }) continue;
                if (explicitIds is not null && !explicitIds.Contains(page.Id)) continue;
                batch.SetMatchSuggestion(page.Id, null);
                confirmed++;
                firstId ??= page.Id;
            }
        });

        if (!mutated)
            return Fail("confirm_ai_suggestions", "禁止修改", "当前批次已结束编辑。");

        var recordedInUndo = !before.Equals(_workspace.Batch.Capture());

        return Ok(
            "confirm_ai_suggestions",
            $"已确认 {confirmed} 条匹配建议",
            confirmed > 0 ? "已清除待确认标记" : "当前没有待确认项",
            new { confirmedCount = confirmed },
            "success",
            firstId,
            isUndoable: recordedInUndo);
    }

    private MasterAgentToolOutcome SetExpectedPages(JsonObject args)
    {
        if (_workspace.Batch.State != HomeworkBatchState.Editing)
            return Fail("set_expected_pages", "当前批次已结束编辑", "批次已提交或放弃，不能修改应交页数。");

        var pages = GetInt(args, "expectedPages");
        if (pages is null or < 1 or > 99)
            return Fail("set_expected_pages", "参数无效", "expectedPages 必须在 1 到 99 之间。");

        if (pages.Value == _workspace.ExpectedPagesPerStudent)
        {
            return Ok(
                "set_expected_pages",
                $"每人应交页数保持 {pages.Value}",
                "与当前设置相同，未做修改",
                new { expectedPages = _workspace.ExpectedPagesPerStudent },
                "neutral",
                isUndoable: false);
        }

        var applied = _workspace.ApplyExternalMutation("设置应交页数", batch => batch.SetExpectedPages(pages.Value));
        if (!applied)
            return Fail("set_expected_pages", "当前批次已结束编辑", "批次已提交或放弃，不能修改应交页数。");

        return Ok(
            "set_expected_pages",
            $"每人应交页数 → {pages.Value}",
            "已更新应交页数统计与配额上限",
            new { expectedPages = _workspace.ExpectedPagesPerStudent },
            "success",
            isUndoable: true);
    }

    private async Task<MasterAgentToolOutcome> RunBatchCleanupAsync(JsonObject args, CancellationToken token)
    {
        var cleanBlank = GetBool(args, "cleanBlankPages") ?? false;
        var pairSeq = GetBool(args, "pairSequentialPages") ?? false;
        var previewOnly = GetBool(args, "previewOnly") ?? false;

        var removedBlanks = 0;
        var detectedBlanks = new List<object>();
        if (cleanBlank)
        {
            var candidates = await _workspace.DetectBlankUnmatchedPagesAsync(null, token).ConfigureAwait(false);
            foreach (var c in candidates)
                detectedBlanks.Add(new { pageId = c.PageId, label = c.Label });
            if (!previewOnly && candidates.Count > 0)
            {
                removedBlanks = await RunOnUiAsync(() =>
                    _workspace.RemovePages(candidates.Select(c => c.PageId).ToList(), "总控清理空白页")).ConfigureAwait(false);
            }
        }

        var pairedCount = 0;
        if (pairSeq)
        {
            pairedCount = await RunOnUiAsync(() =>
                _workspace.ApplySequentialContinuation(expandExpectedToTwoIfNeeded: _workspace.ExpectedPagesPerStudent < 2)).ConfigureAwait(false);
        }

        return Ok(
            "run_batch_cleanup",
            previewOnly ? "空白页检测完成" : "完成批次清理与顺延",
            $"空白页 {(previewOnly ? $"发现 {detectedBlanks.Count}" : $"移除 {removedBlanks}")} · 顺延 {pairedCount} 页",
            new { previewOnly, detectedBlanks, removedBlanks, pairedCount },
            "success",
            isUndoable: !previewOnly && (removedBlanks > 0 || pairedCount > 0));
    }

    private MasterAgentToolOutcome UndoLastAction()
    {
        if (!_workspace.CanUndo)
            return Fail("undo_last_action", "无可撤销步骤", "当前撤销栈为空。");

        var label = _workspace.UndoLabel ?? "上一步变更";
        _workspace.Undo();
        return Ok(
            "undo_last_action",
            $"已撤销「{label}」",
            _workspace.CanUndo ? $"下一可撤销：{_workspace.UndoLabel}" : "已回退至初始状态",
            new { undone = true, undoneLabel = label, canUndoMore = _workspace.CanUndo },
            "success");
    }

    private GradingTemplate? ResolveTargetTemplate(string? templateIdRaw, out string? error)
    {
        error = null;
        if (!string.IsNullOrWhiteSpace(templateIdRaw))
        {
            if (!Guid.TryParse(templateIdRaw.Trim(), out var tid))
            {
                error = $"无效作业 GUID：{templateIdRaw}";
                return null;
            }
            var found = _templateStore.Load(tid) ?? _workspace.GradingTemplates.FirstOrDefault(t => t.Id == tid);
            if (found is null)
                error = $"找不到已布置作业 {tid}。";
            return found;
        }

        var selected = _workspace.SelectedGradingTemplate;
        if (selected is null)
            error = "当前工作区尚未选中已布置作业，请先在「布置作业…」创建一份作业信息。";
        return selected;
    }

    private async Task<T> RunOnUiAsync<T>(Func<T> func)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
            return func();
        return await Dispatcher.UIThread.InvokeAsync(func).GetTask().ConfigureAwait(false);
    }

    private static object RedactSettings(HomeworkGradingSettings s)
    {
        var n = s.Normalized();
        return new
        {
            enabled = n.Enabled,
            aiMatchingEnabled = n.AiMatchingEnabled,
            baseUrl = n.BaseUrl,
            model = n.Model,
            hasApiKey = !string.IsNullOrWhiteSpace(n.ApiKey),
            batchUnit = n.BatchUnit.ToString(),
            batchSize = n.BatchSize,
            maxParallelism = n.MaxParallelism,
            timeoutSeconds = n.TimeoutSeconds,
            doublePass = n.DoublePass,
            effort = n.Effort,
            marksOnlyDefault = n.MarksOnlyDefault,
            confirmBeforeRun = n.ConfirmBeforeRun,
            regionMargin = n.RegionMargin,
            maxEdge = n.MaxEdge,
        };
    }

    private static bool GradingsEqual(
        IReadOnlyDictionary<string, GradingResult>? left,
        IReadOnlyDictionary<string, GradingResult>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || !GradingResultValuesEqual(value, other))
                return false;
        }
        return true;
    }

    private static bool GradingResultValuesEqual(GradingResult left, GradingResult right)
    {
        if (ReferenceEquals(left, right)) return true;
        return left.Verdict == right.Verdict
            && string.Equals(left.StudentAnswer, right.StudentAnswer, StringComparison.Ordinal)
            && string.Equals(left.CorrectAnswer, right.CorrectAnswer, StringComparison.Ordinal)
            && string.Equals(left.ModelSolvedAnswer, right.ModelSolvedAnswer, StringComparison.Ordinal)
            && Nullable.Equals(left.Confidence, right.Confidence)
            && string.Equals(left.Reason, right.Reason, StringComparison.Ordinal)
            && string.Equals(left.Model, right.Model, StringComparison.Ordinal)
            && left.Rect == right.Rect
            && left.Score.Equals(right.Score)
            && Nullable.Equals(left.MaxScore, right.MaxScore)
            && string.Equals(left.StepBreakdown, right.StepBreakdown, StringComparison.Ordinal)
            && left.IsObjective == right.IsObjective
            && left.Unstable == right.Unstable
            && left.NeedsManualReview == right.NeedsManualReview
            && string.Equals(left.ReviewReason, right.ReviewReason, StringComparison.Ordinal)
            && string.Equals(left.TeacherNote, right.TeacherNote, StringComparison.Ordinal)
            && left.ShowScore == right.ShowScore
            && left.IsManual == right.IsManual
            && left.AnswerRect == right.AnswerRect
            && SubMarksEqual(left.SubMarks, right.SubMarks);
    }

    private static bool SubMarksEqual(
        IReadOnlyList<GradingSubMark>? left,
        IReadOnlyList<GradingSubMark>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i]) return false;
        }
        return true;
    }

    private static MasterAgentToolOutcome Ok(
        string toolName,
        string title,
        string detail,
        object payload,
        string tone = "neutral",
        Guid? pageId = null,
        bool isUndoable = false) =>
        new(
            true,
            JsonSerializer.Serialize(payload, JsonOptions),
            new MasterAgentActionBadge(toolName, title, detail, tone, pageId, isUndoable));

    private static MasterAgentToolOutcome Fail(string toolName, string title, string reason) =>
        new(
            false,
            JsonSerializer.Serialize(new { error = true, message = reason }, JsonOptions),
            new MasterAgentActionBadge(toolName, title, reason, "error"));

    private static string? GetString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? GetBool(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static int? GetInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        return null;
    }

    private static double? GetDouble(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        return null;
    }

    private static List<string> GetStringArray(JsonObject obj, string key)
    {
        var list = new List<string>();
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonArray arr) return list;
        foreach (var item in arr)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                list.Add(s.Trim());
        }
        return list;
    }

    private static HashSet<Guid>? ParseGuidSet(JsonObject obj, string key)
    {
        var list = GetStringArray(obj, key);
        if (list.Count == 0) return null;
        var set = new HashSet<Guid>();
        foreach (var raw in list)
        {
            if (Guid.TryParse(raw, out var g))
                set.Add(g);
        }
        return set.Count > 0 ? set : null;
    }

    private static JsonObject EmptySchema() => ObjSchema(new Dictionary<string, JsonObject>());

    private static JsonObject ObjSchema(Dictionary<string, JsonObject> props, string[]? required = null)
    {
        var propObj = new JsonObject();
        foreach (var kv in props) propObj[kv.Key] = kv.Value;
        var root = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = propObj,
        };
        if (required is { Length: > 0 })
        {
            var reqArr = new JsonArray();
            foreach (var r in required) reqArr.Add(r);
            root["required"] = reqArr;
        }
        return root;
    }

    private static JsonObject Str(string desc) => new() { ["type"] = "string", ["description"] = desc };
    private static JsonObject BoolProp(string desc) => new() { ["type"] = "boolean", ["description"] = desc };
    private static JsonObject NumProp(string desc) => new() { ["type"] = "number", ["description"] = desc };

    private static JsonObject IntProp(string desc, int min, int max) => new()
    {
        ["type"] = "integer",
        ["description"] = desc,
        ["minimum"] = min,
        ["maximum"] = max,
    };

    private static JsonObject StrEnum(string desc, string[] values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return new JsonObject
        {
            ["type"] = "string",
            ["description"] = desc,
            ["enum"] = arr,
        };
    }

    private static JsonObject StrArray(string desc) => new()
    {
        ["type"] = "array",
        ["description"] = desc,
        ["items"] = new JsonObject { ["type"] = "string" },
    };

    private static JsonObject ObjArray(string desc, Dictionary<string, JsonObject> itemProps, string[]? required = null) =>
        new()
        {
            ["type"] = "array",
            ["description"] = desc,
            ["items"] = ObjSchema(itemProps, required),
        };

    private static JsonObject RectProp(string desc) => new()
    {
        ["type"] = "object",
        ["description"] = desc,
        ["properties"] = new JsonObject
        {
            ["x"] = new JsonObject { ["type"] = "number" },
            ["y"] = new JsonObject { ["type"] = "number" },
            ["width"] = new JsonObject { ["type"] = "number" },
            ["height"] = new JsonObject { ["type"] = "number" },
        },
        ["required"] = new JsonArray("x", "y", "width", "height"),
    };
}
