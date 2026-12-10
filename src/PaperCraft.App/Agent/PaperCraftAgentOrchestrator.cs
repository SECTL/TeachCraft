using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.Core.Grading;

namespace PaperCraft.App.Agent;

/// <summary>待老师点击确认后执行的成卷写操作批次（仅在「写前确认」模式下产出）。</summary>
public sealed record PaperCraftAgentPendingApproval(
    IReadOnlyList<MasterAgentToolCall> Calls,
    string SummaryText);

/// <summary>单步工具操作徽章（点击可定位试题或预览页）。</summary>
public sealed record PaperCraftAgentActionBadge(
    string ToolName,
    string Title,
    string Detail,
    string Tone = "neutral",
    bool IsUndoable = false,
    string? FocusQuestionId = null,
    PaperPreviewKind? FocusPreviewKind = null,
    int? FocusPageNumber = null);

/// <summary>多轮 ReAct 过程中的单步工作详情（深度思考 / 工具调用）。</summary>
public sealed record PaperCraftAgentStep(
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
    string Tone = "neutral");

/// <summary>成卷 Agent 一轮对话编排的最终产出。</summary>
public sealed record PaperCraftAgentRunResult(
    string? AssistantText,
    IReadOnlyList<PaperCraftAgentActionBadge> Actions,
    PaperCraftAgentPendingApproval? PendingApproval = null,
    bool HasUndoableMutation = false,
    IReadOnlyList<PaperCraftAgentStep>? ThinkingSteps = null,
    long TotalDurationMs = 0,
    long TotalReasoningMs = 0,
    int TotalRounds = 0,
    string? ModelName = null);

/// <summary>
/// 「成卷 · PaperCraft」多轮 ReAct Agent 调度器：
/// 与辑册 <c>MasterAgentOrchestrator</c> 同构，复用 <see cref="IMasterAgentLlmClient"/> 与本机共享 AI 设置，
/// 自动完成「查看试卷/设置 → 精准改题/改大题/调版面/切预览/导出 → 汇报摘要」，
/// 支持自由直写（每步进撤销栈）与「写前确认」双模式。
/// </summary>
public sealed class PaperCraftAgentOrchestrator
{
    public const int MaxToolRounds = 12;

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly PaperCraftViewModel _vm;
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly Func<HomeworkGradingSettings, IMasterAgentLlmClient> _createClient;
    private readonly PaperCraftAgentToolExecutor _executor;
    private readonly IReadOnlyList<MasterAgentToolSpec> _tools;

    public PaperCraftAgentOrchestrator(
        PaperCraftViewModel viewModel,
        IHomeworkGradingSettingsStore settingsStore,
        Func<HomeworkGradingSettings, IMasterAgentLlmClient> createClient,
        PaperCraftAgentToolExecutor executor)
    {
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _createClient = createClient ?? throw new ArgumentNullException(nameof(createClient));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _tools = _executor.BuildToolSpecs();
    }

    public async Task<PaperCraftAgentRunResult> RunTurnAsync(
        List<MasterAgentChatMessage> conversationHistory,
        bool requireConfirmBeforeMutation,
        Action<string>? onPhaseText,
        Action<PaperCraftAgentActionBadge>? onActionBadge,
        CancellationToken token,
        Action<PaperCraftAgentStep>? onStep = null,
        Action<string>? onAnswerTextStream = null,
        int minToolStepVisibleMs = 0)
    {
        ArgumentNullException.ThrowIfNull(conversationHistory);
        token.ThrowIfCancellationRequested();

        var totalWatch = Stopwatch.StartNew();
        long totalReasoningMs = 0;
        var executedActions = new List<PaperCraftAgentActionBadge>();
        var steps = new List<PaperCraftAgentStep>();
        var roundsUsed = 0;
        string? usedModel = null;
        var hasUndoable = false;

        void UpsertStep(PaperCraftAgentStep step)
        {
            if (string.Equals(step.Status, "superseded", StringComparison.Ordinal))
            {
                steps.RemoveAll(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
                onStep?.Invoke(step);
                return;
            }
            var idx = string.IsNullOrEmpty(step.StepId)
                ? -1
                : steps.FindIndex(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
            if (idx >= 0) steps[idx] = step;
            else steps.Add(step);
            onStep?.Invoke(step);
        }

        for (var round = 0; round < MaxToolRounds; round++)
        {
            token.ThrowIfCancellationRequested();
            var settings = _settingsStore.Load().Normalized();
            usedModel = string.IsNullOrWhiteSpace(settings.Model) ? usedModel : settings.Model;
            var client = _createClient(settings);
            if (client is NoopMasterAgentLlmClient)
            {
                return new PaperCraftAgentRunResult(
                    "成卷 Agent 暂未接通大模型：请点上方 **模型芯片 / AI 设置** 填好接口地址、模型名称与 API key（与辑册共用同一份加密配置），并开启「AI 批改」或「AI 匹配」开关；也可以直接通过 **WorkBuddy** 联动本机 `teachcraft` MCP 工具操控成卷。",
                    executedActions,
                    HasUndoableMutation: hasUndoable,
                    ThinkingSteps: steps,
                    TotalDurationMs: totalWatch.ElapsedMilliseconds,
                    TotalReasoningMs: totalReasoningMs,
                    TotalRounds: roundsUsed,
                    ModelName: usedModel);
            }

            roundsUsed = round + 1;
            onPhaseText?.Invoke(round == 0
                ? "正在连接模型并等待响应…"
                : $"第 {round + 1} 轮 · 正在等待模型响应…");

            var thoughtStepId = $"round-{round + 1}-thought";
            var startTimeLabel = DateTimeOffset.Now.ToString("HH:mm:ss");
            var hasEmittedReasoningStep = false;

            var messages = new List<MasterAgentChatMessage>(conversationHistory.Count + 1)
            {
                new("system", BuildSystemPrompt(requireConfirmBeforeMutation)),
            };
            messages.AddRange(conversationHistory);

            var streamReasoning = new System.Text.StringBuilder();
            var streamAnswer = new System.Text.StringBuilder();
            var reasoningCollapsedOnce = false;
            var lastStreamEmitMs = 0L;
            var llmWatch = Stopwatch.StartNew();

            void OnDelta(MasterAgentStreamDelta delta)
            {
                var elapsed = llmWatch.ElapsedMilliseconds;
                if (!string.IsNullOrEmpty(delta.ReasoningDelta))
                {
                    streamReasoning.Append(delta.ReasoningDelta);
                    if (!hasEmittedReasoningStep || elapsed - lastStreamEmitMs >= 32 || streamReasoning.Length <= 24)
                    {
                        if (!hasEmittedReasoningStep)
                        {
                            hasEmittedReasoningStep = true;
                            onPhaseText?.Invoke($"第 {round + 1} 轮 · 正在深度思考…");
                        }
                        lastStreamEmitMs = elapsed;
                        UpsertStep(new PaperCraftAgentStep(
                            Round: round + 1,
                            Kind: "reasoning",
                            Title: $"第 {round + 1} 轮深度思考",
                            Content: streamReasoning.ToString(),
                            TimeLabel: startTimeLabel,
                            StepId: thoughtStepId,
                            Status: "running",
                            DurationMs: elapsed));
                    }
                }

                if (!string.IsNullOrEmpty(delta.TextDelta))
                {
                    if (!reasoningCollapsedOnce && hasEmittedReasoningStep)
                    {
                        // 思考刚切入正文输出时，立即把思考卡收起，把舞台让给渐变正文！
                        reasoningCollapsedOnce = true;
                        UpsertStep(new PaperCraftAgentStep(
                            Round: round + 1,
                            Kind: "reasoning",
                            Title: $"第 {round + 1} 轮深度思考",
                            Content: streamReasoning.ToString().Trim(),
                            TimeLabel: DateTimeOffset.Now.ToString("HH:mm:ss"),
                            StepId: thoughtStepId,
                            Status: "done",
                            DurationMs: elapsed));
                        onPhaseText?.Invoke("正在生成回复…");
                    }
                    else if (streamAnswer.Length == 0)
                    {
                        onPhaseText?.Invoke("正在生成回复…");
                    }
                    streamAnswer.Append(delta.TextDelta);
                    onAnswerTextStream?.Invoke(streamAnswer.ToString());
                }
            }

            var turn = await client.StreamCompleteAsync(messages, _tools, OnDelta, token).ConfigureAwait(false);
            llmWatch.Stop();
            totalReasoningMs += llmWatch.ElapsedMilliseconds;
            var now = DateTimeOffset.Now.ToString("HH:mm:ss");

            var thoughtText = !string.IsNullOrWhiteSpace(turn.Reasoning)
                ? turn.Reasoning.Trim()
                : (turn.ToolCalls.Count > 0 && !string.IsNullOrWhiteSpace(turn.Text) ? turn.Text.Trim() : null);

            if (!string.IsNullOrWhiteSpace(thoughtText))
            {
                UpsertStep(new PaperCraftAgentStep(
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
            else if (hasEmittedReasoningStep)
            {
                UpsertStep(new PaperCraftAgentStep(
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
                return new PaperCraftAgentRunResult(
                    finalText,
                    executedActions,
                    HasUndoableMutation: hasUndoable,
                    ThinkingSteps: steps,
                    TotalDurationMs: totalWatch.ElapsedMilliseconds,
                    TotalReasoningMs: totalReasoningMs,
                    TotalRounds: roundsUsed,
                    ModelName: usedModel);
            }

            // 本轮进入工具调用：清空临时流式正文，留给最终答复轮
            if (streamAnswer.Length > 0)
                onAnswerTextStream?.Invoke(string.Empty);

            conversationHistory.Add(new MasterAgentChatMessage(
                "assistant", turn.Text, ToolCalls: turn.ToolCalls, ReasoningContent: turn.Reasoning));

            if (requireConfirmBeforeMutation && turn.ToolCalls.Any(c => PaperCraftAgentToolExecutor.IsMutationTool(c.Name)))
            {
                var mutCalls = turn.ToolCalls.Where(c => PaperCraftAgentToolExecutor.IsMutationTool(c.Name)).ToList();
                var summary = string.Join("；", mutCalls.Select(c => $"{PaperCraftAgentToolExecutor.DescribeToolVerb(c.Name)}({ShortArgs(c.ArgumentsJson)})"));
                foreach (var call in mutCalls)
                {
                    UpsertStep(new PaperCraftAgentStep(
                        Round: round + 1,
                        Kind: "tool",
                        Title: $"待老师批准 · {PaperCraftAgentToolExecutor.DescribeToolVerb(call.Name)}",
                        Content: "等待写前确认后执行",
                        TimeLabel: now,
                        StepId: $"tool-{round + 1}-{call.CallId}",
                        Status: "pending",
                        ToolName: call.Name,
                        ToolArgumentsJson: FormatPrettyJson(call.ArgumentsJson),
                        Success: true,
                        Tone: "warning"));
                }

                return new PaperCraftAgentRunResult(
                    string.IsNullOrWhiteSpace(turn.Text)
                        ? $"我计划执行以下变更，请老师确认后继续：{summary}"
                        : turn.Text.Trim(),
                    executedActions,
                    PendingApproval: new PaperCraftAgentPendingApproval(turn.ToolCalls, summary),
                    HasUndoableMutation: hasUndoable,
                    ThinkingSteps: steps,
                    TotalDurationMs: totalWatch.ElapsedMilliseconds,
                    TotalReasoningMs: totalReasoningMs,
                    TotalRounds: roundsUsed,
                    ModelName: usedModel);
            }

            await ExecuteCallsAsync(
                round + 1, turn.ToolCalls, conversationHistory, executedActions,
                u => { if (u) hasUndoable = true; },
                onPhaseText, onActionBadge, UpsertStep, minToolStepVisibleMs, token).ConfigureAwait(false);
        }

        const string capMsg = "已完成本轮多项操作，已达单轮最大工具调用步数（12 步）；如需继续请发下一条指令。";
        conversationHistory.Add(new MasterAgentChatMessage("assistant", capMsg));
        return new PaperCraftAgentRunResult(
            capMsg,
            executedActions,
            HasUndoableMutation: hasUndoable,
            ThinkingSteps: steps,
            TotalDurationMs: totalWatch.ElapsedMilliseconds,
            TotalReasoningMs: totalReasoningMs,
            TotalRounds: roundsUsed,
            ModelName: usedModel);
    }

    public async Task<PaperCraftAgentRunResult> ResumeApprovedToolsAsync(
        List<MasterAgentChatMessage> conversationHistory,
        PaperCraftAgentPendingApproval approval,
        bool requireConfirmBeforeMutation,
        Action<string>? onPhaseText,
        Action<PaperCraftAgentActionBadge>? onActionBadge,
        CancellationToken token,
        Action<PaperCraftAgentStep>? onStep = null,
        Action<string>? onAnswerTextStream = null,
        int minToolStepVisibleMs = 0)
    {
        ArgumentNullException.ThrowIfNull(conversationHistory);
        ArgumentNullException.ThrowIfNull(approval);

        var executed = new List<PaperCraftAgentActionBadge>();
        var steps = new List<PaperCraftAgentStep>();
        var hasUndoable = false;

        void CollectStep(PaperCraftAgentStep step)
        {
            if (string.Equals(step.Status, "superseded", StringComparison.Ordinal))
            {
                steps.RemoveAll(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
                onStep?.Invoke(step);
                return;
            }
            var idx = string.IsNullOrEmpty(step.StepId)
                ? -1
                : steps.FindIndex(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
            if (idx >= 0) steps[idx] = step;
            else steps.Add(step);
            onStep?.Invoke(step);
        }

        await ExecuteCallsAsync(
            1, approval.Calls, conversationHistory, executed,
            u => { if (u) hasUndoable = true; },
            onPhaseText, onActionBadge, CollectStep, minToolStepVisibleMs, token).ConfigureAwait(false);

        var followUp = await RunTurnAsync(
            conversationHistory,
            requireConfirmBeforeMutation,
            onPhaseText,
            b =>
            {
                executed.Add(b);
                onActionBadge?.Invoke(b);
            },
            token,
            CollectStep,
            onAnswerTextStream,
            minToolStepVisibleMs).ConfigureAwait(false);

        return followUp with
        {
            Actions = executed,
            HasUndoableMutation = hasUndoable || followUp.HasUndoableMutation,
            ThinkingSteps = steps,
        };
    }

    private async Task ExecuteCallsAsync(
        int round,
        IReadOnlyList<MasterAgentToolCall> calls,
        List<MasterAgentChatMessage> history,
        List<PaperCraftAgentActionBadge> executedActions,
        Action<bool> markUndoable,
        Action<string>? onPhaseText,
        Action<PaperCraftAgentActionBadge>? onActionBadge,
        Action<PaperCraftAgentStep> upsertStep,
        int minToolStepVisibleMs,
        CancellationToken token)
    {
        foreach (var call in calls)
        {
            token.ThrowIfCancellationRequested();
            var verb = PaperCraftAgentToolExecutor.DescribeToolVerb(call.Name);
            var stepId = $"tool-{round}-{call.CallId}";
            onPhaseText?.Invoke($"第 {round} 轮 · 正在{verb}…");

            upsertStep(new PaperCraftAgentStep(
                Round: round,
                Kind: "tool",
                Title: verb,
                Content: "正在执行工具操作…",
                TimeLabel: DateTimeOffset.Now.ToString("HH:mm:ss"),
                StepId: stepId,
                Status: "running",
                ToolName: call.Name,
                ToolArgumentsJson: FormatPrettyJson(call.ArgumentsJson)));

            var sw = Stopwatch.StartNew();
            var res = await _executor.ExecuteAsync(call.Name, call.ArgumentsJson, token).ConfigureAwait(false);
            if (minToolStepVisibleMs > 0 && sw.ElapsedMilliseconds < minToolStepVisibleMs)
            {
                var remain = (int)(minToolStepVisibleMs - sw.ElapsedMilliseconds);
                if (remain > 0)
                    await Task.Delay(remain, token).ConfigureAwait(false);
            }
            sw.Stop();

            if (res.IsUndoableMutation) markUndoable(true);

            var badge = new PaperCraftAgentActionBadge(
                call.Name,
                res.BadgeTitle,
                res.BadgeDetail,
                res.Tone,
                res.IsUndoableMutation,
                res.FocusQuestionId,
                res.FocusPreviewKind,
                res.FocusPageNumber);
            executedActions.Add(badge);
            onActionBadge?.Invoke(badge);

            upsertStep(new PaperCraftAgentStep(
                Round: round,
                Kind: "tool",
                Title: verb,
                Content: res.BadgeDetail,
                TimeLabel: DateTimeOffset.Now.ToString("HH:mm:ss"),
                StepId: stepId,
                Status: res.Success ? "done" : "error",
                DurationMs: sw.ElapsedMilliseconds,
                ToolName: call.Name,
                ToolArgumentsJson: FormatPrettyJson(call.ArgumentsJson),
                ToolResultJson: FormatPrettyJson(res.JsonPayload),
                Success: res.Success,
                Tone: res.Tone));

            history.Add(new MasterAgentChatMessage(
                Role: "tool",
                Content: res.JsonPayload,
                ToolCallId: call.CallId,
                Name: call.Name));
        }
    }

    private string BuildSystemPrompt(bool requireConfirm)
    {
        var count = _vm.Questions.Count;
        var total = _vm.Questions.Sum(q => Math.Max(0, q.Score));
        var selected = _vm.SelectedQuestion is { } sq ? $"第 {sq.Id} 题（{sq.SectionTitle}，{sq.Kind}，{sq.Score:0.##}分）" : "无";
        var modeDesc = requireConfirm
            ? "当前为「写前确认」模式：写操作会先由老师点击批准后再执行，但读取类工具（get_paper_overview / list_questions / get_question / set_preview）可直接调用。"
            : "当前为「自由直写（单步可撤销）」模式：明确需求请直接调用工具完成修改，无需反复追问；每步修改都会进入撤销栈，老师可随时一键撤销。";

        return $"""
            你是「知微 · 成卷（PaperCraft）」内置的试卷排版与答题卡 AI Agent 助手。
            当前窗口快照：
            - 试卷标题：《{_vm.MainTitle}》（来源：{_vm.SourceLabel}）
            - 题量与总分：{count} 题 · 共 {total:0.##} 分
            - 当前选中题：{selected}
            - 当前预览：{_vm.PreviewKind}（第 {_vm.CurrentPreviewPageNumber}/{_vm.PreviewPageCount} 页），答题卡样式={_vm.AnswerCardStyle}，纸张={_vm.PaperSize}，PDF DPI={_vm.PdfDpi}
            - 撤销栈深度：{_vm.UndoCount} 步

            工作原则：
            1. {modeDesc}
            2. 修改前若不确定题号、大题名或当前设置，先调用 `get_paper_overview` / `list_questions` / `get_question` 查实，不要凭空猜测。
            3. 修改多道题时优先合并在一次 `update_questions` 调用中完成，修改多项排版/智学网参数时合并在一次 `update_settings` 中完成，这样只触发一次预览刷新且只需一步撤销。
            4. 绝不擅自改动未要求修改的题目插图或题干；若只需改分值、答案、大题名或题型，**不要**传 `stem` 字段（可完整保留原图文混排块顺序）。
            5. 答题卡样式说明：`ByPaperOrder`（按原卷题序）、`ByQuestionType`（按题型归类）、`Zhixuewang`（1:1 智学网网阅卡，支持 `TwoColumnB4`/`OneColumnA4`、`FillInGrid`/`BarcodeBox`、4–12 位考号、禁答区、顶部报告查询栏/二维码、页码方块、拆分单多选、同步考号格）。
            6. 回复简洁清晰、使用中文 Markdown，列出具体改了哪些题号/参数及最终总分或预览页数；若执行了可撤销写入，顺手提示可点击顶栏「撤销」回退。
            """;
    }

    private static string ShortArgs(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return string.Empty;
        var flat = json.Replace("\r", "").Replace("\n", " ").Trim();
        return flat.Length > 72 ? flat[..72] + "…" : flat;
    }

    private static string FormatPrettyJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is null) return raw;
            var pretty = node.ToJsonString(PrettyJson);
            return pretty.Length > 4000 ? pretty[..4000] + "\n…(已截断)" : pretty;
        }
        catch (JsonException)
        {
            return raw.Length > 4000 ? raw[..4000] + "…" : raw;
        }
    }
}
