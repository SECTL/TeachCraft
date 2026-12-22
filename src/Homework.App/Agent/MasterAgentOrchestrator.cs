using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.Core.Grading;
using Homework.Core.Persistence;

namespace Homework.App.Agent;

/// <summary>待老师点击确认后执行的写操作批次（仅在「写前确认」模式下产出）。</summary>
public sealed record MasterAgentPendingApproval(
    IReadOnlyList<MasterAgentToolCall> Calls,
    string SummaryText);

/// <summary>总控 Agent 多轮 ReAct 过程中的单步工作详情条目（思考卡 / 工具卡）。</summary>
public sealed record MasterAgentThinkingStep(
    int Round,
    string Kind,
    string Title,
    string Content,
    string TimeLabel,
    string StepId = "",
    string Status = "done",
    long DurationMs = 0,
    string? ToolName = null,
    string? ToolArgumentsJson = null,
    string? ToolResultJson = null,
    bool Success = true,
    string Tone = "neutral",
    Guid? PageId = null,
    IReadOnlyList<ExternalSubagentWorker>? ParallelWorkers = null);

/// <summary>总控 Agent 一轮对话编排的最终产出。</summary>
public sealed record MasterAgentRunResult(
    string? AssistantText,
    IReadOnlyList<MasterAgentActionBadge> Actions,
    MasterAgentPendingApproval? PendingApproval = null,
    bool HasUndoableMutation = false,
    IReadOnlyList<MasterAgentThinkingStep>? ThinkingSteps = null,
    long TotalDurationMs = 0,
    long TotalReasoningMs = 0,
    int TotalRounds = 0,
    string? ModelName = null);

/// <summary>
/// 多轮工具调用循环（ReAct 调度器）：
/// 自动衔接「探测现状 → 修改答案/设置 → 并发局部重批/重匹配 → 汇报变更摘要」，
/// 支持自由直写（单步可撤销）与「写前确认」两种安全模式。
/// </summary>
public sealed class MasterAgentOrchestrator
{
    public const int MaxToolRounds = 12;

    private readonly BatchWorkspaceViewModel _workspace;
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly Func<HomeworkGradingSettings, IMasterAgentLlmClient> _createClient;
    private readonly MasterAgentToolExecutor _executor;
    private readonly IReadOnlyList<MasterAgentToolSpec> _tools;

    public MasterAgentOrchestrator(
        BatchWorkspaceViewModel workspace,
        IHomeworkGradingSettingsStore settingsStore,
        Func<HomeworkGradingSettings, IMasterAgentLlmClient> createClient,
        MasterAgentToolExecutor executor)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _createClient = createClient ?? throw new ArgumentNullException(nameof(createClient));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _tools = _executor.BuildToolSpecs();
    }

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task<MasterAgentRunResult> RunTurnAsync(
        List<MasterAgentChatMessage> conversationHistory,
        bool requireConfirmBeforeMutation,
        Action<string>? onPhaseText,
        Action<MasterAgentActionBadge>? onActionBadge,
        Action<IReadOnlyList<ExternalSubagentWorker>>? onWorkers,
        CancellationToken token,
        Action<MasterAgentThinkingStep>? onThinkingStep = null)
    {
        ArgumentNullException.ThrowIfNull(conversationHistory);
        token.ThrowIfCancellationRequested();

        var totalWatch = Stopwatch.StartNew();
        long totalReasoningMs = 0;
        var executedActions = new List<MasterAgentActionBadge>();
        var thinkingSteps = new List<MasterAgentThinkingStep>();
        var roundsUsed = 0;
        string? usedModel = null;
        var hasUndoable = false;

        void UpsertStep(MasterAgentThinkingStep step)
        {
            if (string.Equals(step.Status, "superseded", StringComparison.Ordinal))
            {
                thinkingSteps.RemoveAll(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
                onThinkingStep?.Invoke(step);
                return;
            }

            var idx = string.IsNullOrEmpty(step.StepId)
                ? -1
                : thinkingSteps.FindIndex(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
            if (idx >= 0)
                thinkingSteps[idx] = step;
            else
                thinkingSteps.Add(step);

            onThinkingStep?.Invoke(step);
        }

        for (var round = 0; round < MaxToolRounds; round++)
        {
            token.ThrowIfCancellationRequested();
            var settings = _settingsStore.Load().Normalized();
            usedModel = string.IsNullOrWhiteSpace(settings.Model) ? usedModel : settings.Model;
            var client = _createClient(settings);
            if (client is NoopMasterAgentLlmClient)
            {
                return new MasterAgentRunResult(
                    "总控 Agent 暂未接通大模型：请先在辑册「批改设置」里填好接口地址、模型名称与 API key，并开启「AI 批改」或「AI 匹配」开关。",
                    executedActions,
                    HasUndoableMutation: hasUndoable,
                    ThinkingSteps: thinkingSteps,
                    TotalDurationMs: totalWatch.ElapsedMilliseconds,
                    TotalReasoningMs: totalReasoningMs,
                    TotalRounds: roundsUsed,
                    ModelName: usedModel);
            }

            roundsUsed = round + 1;
            onPhaseText?.Invoke(round == 0
                ? $"第 {round + 1} 轮 · 正在深度推理与规划…"
                : $"第 {round + 1} 轮 · 正在汇总回执并决策下一步…");

            var thoughtStepId = $"round-{round + 1}-thought";
            UpsertStep(new MasterAgentThinkingStep(
                Round: round + 1,
                Kind: "reasoning",
                Title: $"第 {round + 1} 轮模型推理",
                Content: "正在结合上下文规划工具与分析结果…",
                TimeLabel: DateTimeOffset.Now.ToString("HH:mm:ss"),
                StepId: thoughtStepId,
                Status: "running"));

            var messages = new List<MasterAgentChatMessage>(conversationHistory.Count + 1)
            {
                new("system", BuildSystemPrompt(settings, requireConfirmBeforeMutation)),
            };
            messages.AddRange(conversationHistory);

            var llmWatch = Stopwatch.StartNew();
            var turn = await client.CompleteAsync(messages, _tools, token).ConfigureAwait(false);
            llmWatch.Stop();
            totalReasoningMs += llmWatch.ElapsedMilliseconds;
            var now = DateTimeOffset.Now.ToString("HH:mm:ss");

            var thoughtText = !string.IsNullOrWhiteSpace(turn.Reasoning)
                ? turn.Reasoning.Trim()
                : (turn.ToolCalls.Count > 0 && !string.IsNullOrWhiteSpace(turn.Text) ? turn.Text.Trim() : null);

            if (!string.IsNullOrWhiteSpace(thoughtText))
            {
                UpsertStep(new MasterAgentThinkingStep(
                    Round: round + 1,
                    Kind: "reasoning",
                    Title: string.IsNullOrWhiteSpace(turn.Reasoning)
                        ? $"第 {round + 1} 轮决策说明"
                        : $"第 {round + 1} 轮深度思考",
                    Content: thoughtText,
                    TimeLabel: now,
                    StepId: thoughtStepId,
                    Status: "done",
                    DurationMs: llmWatch.ElapsedMilliseconds));
            }
            else
            {
                UpsertStep(new MasterAgentThinkingStep(
                    Round: round + 1,
                    Kind: "reasoning",
                    Title: string.Empty,
                    Content: string.Empty,
                    TimeLabel: now,
                    StepId: thoughtStepId,
                    Status: "superseded"));
            }

            if (turn.ToolCalls.Count == 0)
            {
                var finalText = string.IsNullOrWhiteSpace(turn.Text)
                    ? "已完成处理。"
                    : turn.Text.Trim();
                conversationHistory.Add(new MasterAgentChatMessage(
                    "assistant", finalText, ReasoningContent: turn.Reasoning));
                return new MasterAgentRunResult(
                    finalText,
                    executedActions,
                    HasUndoableMutation: hasUndoable,
                    ThinkingSteps: thinkingSteps,
                    TotalDurationMs: totalWatch.ElapsedMilliseconds,
                    TotalReasoningMs: totalReasoningMs,
                    TotalRounds: roundsUsed,
                    ModelName: usedModel);
            }

            conversationHistory.Add(new MasterAgentChatMessage(
                "assistant",
                turn.Text,
                ToolCalls: turn.ToolCalls,
                ReasoningContent: turn.Reasoning));

            if (requireConfirmBeforeMutation && turn.ToolCalls.Any(c => MasterAgentToolExecutor.IsMutationTool(c.Name)))
            {
                var mutCalls = turn.ToolCalls.Where(c => MasterAgentToolExecutor.IsMutationTool(c.Name)).ToList();
                var summary = string.Join("；", mutCalls.Select(c => $"{c.Name}({ShortArgs(c.ArgumentsJson)})"));
                foreach (var call in mutCalls)
                {
                    UpsertStep(new MasterAgentThinkingStep(
                        Round: round + 1,
                        Kind: "tool",
                        Title: $"待老师批准 · {DescribeToolVerb(call.Name)}",
                        Content: "等待写前确认后执行",
                        TimeLabel: now,
                        StepId: $"tool-{round + 1}-{call.CallId}",
                        Status: "pending",
                        ToolName: call.Name,
                        ToolArgumentsJson: FormatPrettyJson(call.ArgumentsJson),
                        Success: true,
                        Tone: "warning"));
                }

                return new MasterAgentRunResult(
                    string.IsNullOrWhiteSpace(turn.Text)
                        ? $"我计划执行以下变更，请老师确认后继续：{summary}"
                        : turn.Text.Trim(),
                    executedActions,
                    PendingApproval: new MasterAgentPendingApproval(turn.ToolCalls, summary),
                    HasUndoableMutation: hasUndoable,
                    ThinkingSteps: thinkingSteps,
                    TotalDurationMs: totalWatch.ElapsedMilliseconds,
                    TotalReasoningMs: totalReasoningMs,
                    TotalRounds: roundsUsed,
                    ModelName: usedModel);
            }

            await ExecuteToolCallsAsync(
                round + 1,
                turn.ToolCalls, conversationHistory, executedActions,
                u => { if (u) hasUndoable = true; },
                onPhaseText, onActionBadge, onWorkers, UpsertStep, token).ConfigureAwait(false);
        }

        const string capMsg = "已完成本轮多项操作，已达单轮最大工具调用步数（12 步）；如需继续请发下一条指令。";
        conversationHistory.Add(new MasterAgentChatMessage("assistant", capMsg));
        return new MasterAgentRunResult(
            capMsg,
            executedActions,
            HasUndoableMutation: hasUndoable,
            ThinkingSteps: thinkingSteps,
            TotalDurationMs: totalWatch.ElapsedMilliseconds,
            TotalReasoningMs: totalReasoningMs,
            TotalRounds: roundsUsed,
            ModelName: usedModel);
    }

    public async Task<MasterAgentRunResult> ResumeApprovedToolsAsync(
        List<MasterAgentChatMessage> conversationHistory,
        MasterAgentPendingApproval approval,
        bool requireConfirmBeforeMutation,
        Action<string>? onPhaseText,
        Action<MasterAgentActionBadge>? onActionBadge,
        Action<IReadOnlyList<ExternalSubagentWorker>>? onWorkers,
        CancellationToken token,
        Action<MasterAgentThinkingStep>? onThinkingStep = null)
    {
        ArgumentNullException.ThrowIfNull(conversationHistory);
        ArgumentNullException.ThrowIfNull(approval);

        var resumeWatch = Stopwatch.StartNew();
        var executedActions = new List<MasterAgentActionBadge>();
        var thinkingSteps = new List<MasterAgentThinkingStep>();
        var hasUndoable = false;

        void UpsertStep(MasterAgentThinkingStep step)
        {
            if (string.Equals(step.Status, "superseded", StringComparison.Ordinal))
            {
                thinkingSteps.RemoveAll(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
                onThinkingStep?.Invoke(step);
                return;
            }
            var idx = string.IsNullOrEmpty(step.StepId)
                ? -1
                : thinkingSteps.FindIndex(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
            if (idx >= 0) thinkingSteps[idx] = step;
            else thinkingSteps.Add(step);
            onThinkingStep?.Invoke(step);
        }

        await ExecuteToolCallsAsync(
            0,
            approval.Calls, conversationHistory, executedActions,
            u => { if (u) hasUndoable = true; },
            onPhaseText, onActionBadge, onWorkers, UpsertStep, token).ConfigureAwait(false);

        var continued = await RunTurnAsync(
            conversationHistory, requireConfirmBeforeMutation, onPhaseText, onActionBadge, onWorkers, token, onThinkingStep).ConfigureAwait(false);
        executedActions.AddRange(continued.Actions);
        if (continued.ThinkingSteps is { Count: > 0 } moreSteps)
            thinkingSteps.AddRange(moreSteps);

        return continued with
        {
            Actions = executedActions,
            HasUndoableMutation = hasUndoable || continued.HasUndoableMutation,
            ThinkingSteps = thinkingSteps,
            TotalDurationMs = resumeWatch.ElapsedMilliseconds,
        };
    }

    private async Task ExecuteToolCallsAsync(
        int roundNumber,
        IReadOnlyList<MasterAgentToolCall> calls,
        List<MasterAgentChatMessage> history,
        List<MasterAgentActionBadge> executedActions,
        Action<bool> markUndoable,
        Action<string>? onPhaseText,
        Action<MasterAgentActionBadge>? onActionBadge,
        Action<IReadOnlyList<ExternalSubagentWorker>>? onWorkers,
        Action<MasterAgentThinkingStep>? emitStep,
        CancellationToken token)
    {
        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            token.ThrowIfCancellationRequested();

            var verb = DescribeToolVerb(call.Name);
            onPhaseText?.Invoke($"第 {Math.Max(1, roundNumber)} 轮 · 正在{verb}（{call.Name}）…");

            var stepId = $"tool-{roundNumber}-{i}-{(string.IsNullOrWhiteSpace(call.CallId) ? call.Name : call.CallId)}";
            var prettyArgs = FormatPrettyJson(call.ArgumentsJson);
            emitStep?.Invoke(new MasterAgentThinkingStep(
                Round: roundNumber,
                Kind: "tool",
                Title: $"正在{verb}",
                Content: ShortArgs(call.ArgumentsJson),
                TimeLabel: DateTimeOffset.Now.ToString("HH:mm:ss"),
                StepId: stepId,
                Status: "running",
                ToolName: call.Name,
                ToolArgumentsJson: prettyArgs));

            var workerSnapshot = new Dictionary<string, ExternalSubagentWorker>(StringComparer.Ordinal);
            void CaptureWorkers(IReadOnlyList<ExternalSubagentWorker> workers)
            {
                lock (workerSnapshot)
                {
                    foreach (var w in workers)
                        workerSnapshot[w.WorkerId] = w;
                }
                onWorkers?.Invoke(workers);
            }

            var toolWatch = Stopwatch.StartNew();
            var outcome = await _executor.ExecuteAsync(call, token, onPhaseText, CaptureWorkers).ConfigureAwait(false);
            toolWatch.Stop();

            executedActions.Add(outcome.Badge);
            onActionBadge?.Invoke(outcome.Badge);
            if (outcome.Badge.IsUndoable) markUndoable(true);

            IReadOnlyList<ExternalSubagentWorker>? capturedList;
            lock (workerSnapshot)
            {
                capturedList = workerSnapshot.Count > 0
                    ? workerSnapshot.Values.OrderBy(w => w.WorkerId, StringComparer.Ordinal).Take(8).ToArray()
                    : null;
            }

            emitStep?.Invoke(new MasterAgentThinkingStep(
                Round: roundNumber,
                Kind: "tool",
                Title: outcome.Badge.Title,
                Content: outcome.Badge.Detail,
                TimeLabel: DateTimeOffset.Now.ToString("HH:mm:ss"),
                StepId: stepId,
                Status: outcome.Success ? "done" : "error",
                DurationMs: toolWatch.ElapsedMilliseconds,
                ToolName: call.Name,
                ToolArgumentsJson: prettyArgs,
                ToolResultJson: FormatPrettyJson(outcome.JsonPayload, maxChars: 2400),
                Success: outcome.Success,
                Tone: outcome.Badge.Tone,
                PageId: outcome.Badge.PageId,
                ParallelWorkers: capturedList));

            history.Add(new MasterAgentChatMessage(
                Role: "tool",
                Content: outcome.JsonPayload,
                ToolCallId: call.CallId,
                Name: call.Name));
        }
    }

    private static string DescribeToolVerb(string toolName) => toolName switch
    {
        "get_workspace_overview" => "读取批次概览",
        "list_pages" => "检索作业页清单",
        "diagnose_grading_errors" => "诊断批改超时与服务异常",
        "search_students" => "检索班级名单",
        "get_page_details" => "读取单页批改详情",
        "locate_page_in_ui" => "联动定位画布焦点",
        "inspect_templates" => "读取已布置作业清单",
        "update_template_questions" => "修改作业答案与分值",
        "update_template_options" => "调整作业布置配置",
        "inspect_settings" => "检查系统批改设置",
        "update_grading_settings" => "热更新系统运行参数",
        "regrade_targets" => "局部裁剪高并发重批",
        "override_grades" => "直接改判指定题目",
        "rematch_pages" => "局部裁剪高并发重匹配",
        "assign_page_student" => "调整学生匹配归属",
        "confirm_ai_suggestions" => "确认待复核 AI 建议",
        "set_expected_pages" => "修改每人应交页数",
        "run_batch_cleanup" => "清理空白页或顺延背面",
        "undo_last_action" => "回退最近一次修改",
        _ => $"执行 {toolName}",
    };

    private static string? FormatPrettyJson(string? raw, int maxChars = 1600)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string formatted;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            formatted = JsonSerializer.Serialize(doc.RootElement, PrettyJsonOptions);
        }
        catch (JsonException)
        {
            formatted = raw.Trim();
        }
        return formatted.Length <= maxChars
            ? formatted
            : formatted[..maxChars] + "\n…（已截断，完整返回已供模型读取）";
    }

    private string BuildSystemPrompt(HomeworkGradingSettings settings, bool requireConfirm)
    {
        var b = _workspace.Batch;
        var t = _workspace.SelectedGradingTemplate;
        var sel = _workspace.SelectedPage;
        return $"""
你是「辑册 · WorkFolio」软件内置的**总控 Agent（Master Agent Orchestrator）**，直接面向任课老师服务，拥有调动批改、名单匹配、改布置作业答案、系统参数配置与工作区核对的高自由度权限。

【当前实时工作区上下文】
- 批次名称：{b.Name}（batchId={b.Id}，状态={b.State}，共 {b.Pages.Count} 页，已匹配 {b.Pages.Count - b.UnmatchedCount} 页，未匹配 {b.UnmatchedCount} 页，每人应交 {b.ExpectedPagesPerStudent} 页）
- 当前画布选中页：{(sel is null ? "未选中" : $"{sel.Label} / {sel.StatusText} (pageId={sel.Id})")}
- 当前已布置作业：{(t is null ? "尚未选择作业" : $"{t.Name}（templateId={t.Id}，模式={t.WorkMode switch { GradingWorkMode.AnswerCard => "答题卡模式", GradingWorkMode.Essay => "作文批改", GradingWorkMode.Dictation => "默写 / 听写", _ => "原卷作答" }}，共 {t.Questions.Count} 题，来源={t.AnswerSource}，计分={t.ScoreMode}{(string.IsNullOrWhiteSpace(t.PaperContext) ? string.Empty : $"，原卷说明={t.PaperContext}")}{(t.WorkMode == GradingWorkMode.AnswerCard ? $"，原卷参考图={(t.ReferencePaperPages?.Count ?? 0)}页" : string.Empty)}）")}
- 当前系统设置：模型={(string.IsNullOrWhiteSpace(settings.Model) ? "未配置" : settings.Model)}，超时上限={settings.TimeoutSeconds}s，并行上限={settings.MaxParallelism}，分批={settings.BatchUnit}×{settings.BatchSize}，双遍复核={(settings.DoublePass ? "开" : "关")}，思考={settings.Effort}
- 执行授权模式：{(requireConfirm ? "写前确认模式" : "高自由度自动执行模式（所有批次改动均进单步撤销栈，直接一步到位完成老师要求）")}

【核心协作原则】
1. **先查实再动手**：修改具体页/题/学生之前，优先调用 `get_workspace_overview` / `list_pages` / `get_page_details` / `inspect_templates` / `search_students` 拿准真实 GUID 和当前内容，绝不凭空编造 `pageId` 或 `studentId`。
   - **答题卡模式专项**：改判、重批或写评语前，务必先核对 `inspect_templates` 中的 `PaperContext`、每题 `Label`、`Rubric` 与 `Answer`（以及 `referencePaperPageCount`）；调用 `regrade_targets` 时，系统会自动将本机保存的原卷参考图与学生答题卡裁图一并发送给视觉模型。
2. **多步连贯自主完成**：
   - 若老师要求「修改第 X 题答案（或分值/评分细则）并重新批改」，请连贯调用 `update_template_questions` + `regrade_targets`（必要时附带 `customGuidance`），不要让老师自己再点按钮；
   - 若老师要求「修改并行度/双遍/分批/超时上限等设置并重跑」，请先调用 `update_grading_settings`（新设置立即可用于后续重批/重匹配）再直接触发执行；
   - **超时与服务报错诊断自愈**：若老师提出或转来因请求超时、连接失败、HTTP 报错导致的批改失败，请先调用 `diagnose_grading_errors` 查明全部失败题、详细报错信息（耗时/超时上限/模型/端点/报文体积/网关错误）及当前并行、分批与超时参数；先向老师说明根因，再按需用 `update_grading_settings` 提高 `timeoutSeconds`（如 240–360 秒）或适当降低 `maxParallelism`（如 2–4）缓解网关排队，接着调用 `regrade_targets`（`verdictFilter="timeout"` 或 `"service_error"`）**只补批失败题**，不覆盖已批改成功或老师手工改判的结果；
   - 若老师指出某道题全班或某几位同学判错需要统一改判，可用 `override_grades` 一步改完并自动切到对应页面方便核对；`regrade_targets` 会自动将视觉模型定位的学生作答位置写入 `answerRect` 及各小题 `subMarks`，`override_grades` 也可传 `answerRect` / `subMarks` 让大题里的每个小问分别把 ✓ / ✕ 打在答案上；
   - 若涉及未匹配/待确认/错顺页，合理调度 `rematch_pages`、`assign_page_student`、`confirm_ai_suggestions`、`run_batch_cleanup`。
3. **隐私与安全边界**：
   - `regrade_targets` 与 `rematch_pages` 均仅向视觉模型发送严格裁剪的局部题目/姓名区域图，绝不发送整页原图；
   - 严禁尝试读取或索要 `ApiKey`；
   - 对话窗口已原生支持完整 Markdown（标题、加粗、列表、行内代码、代码块、引用块、表格），汇报变更摘要、统计数据或改判对比时请优先使用结构清晰的 Markdown 排版（如表格/清单），清晰说明**改了什么（改前 → 改后）、哪些页受影响、以及随时可用左上角或对话撤销**。
""";
    }

    private static string ShortArgs(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "{}";
        var compact = json.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length <= 48 ? compact : compact[..48] + "…";
    }
}
