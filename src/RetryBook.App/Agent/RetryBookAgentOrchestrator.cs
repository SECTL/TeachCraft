using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.Core.Grading;

namespace RetryBook.App.Agent;

/// <summary>待老师点击确认后执行的写操作批次（仅在「写前确认」模式下产出）。</summary>
public sealed record RetryBookAgentPendingApproval(
    IReadOnlyList<MasterAgentToolCall> Calls,
    string SummaryText);

/// <summary>温题 Agent 多轮 ReAct 过程中的单步工作详情条目（思考卡 / 工具卡）。</summary>
public sealed record RetryBookAgentStep(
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
    Guid? ItemId = null);

/// <summary>温题 Agent 一轮对话编排的最终产出。</summary>
public sealed record RetryBookAgentRunResult(
    string? AssistantText,
    IReadOnlyList<RetryBookAgentActionBadge> Actions,
    RetryBookAgentPendingApproval? PendingApproval = null,
    bool HasUndoableMutation = false,
    IReadOnlyList<RetryBookAgentStep>? ThinkingSteps = null,
    long TotalDurationMs = 0,
    long TotalReasoningMs = 0,
    int TotalRounds = 0,
    string? ModelName = null);

/// <summary>温题 Agent 工具执行产生的界面徽标。</summary>
public sealed record RetryBookAgentActionBadge(
    string ToolName,
    string Title,
    string Detail,
    string Tone = "neutral",
    bool IsUndoable = false,
    Guid? ItemId = null);

/// <summary>
/// 多轮工具调用循环（ReAct 调度器）：「查错题 → 改错题 / 勾选 / 改卷面 → 汇报」。
/// 支持「写前确认」与「直写 · 可撤销」两种安全模式；模型客户端由「AI 批改」那条通道装配，
/// 本类自身不含任何网络原语，未接通模型时零请求直接返回说明文字。
/// </summary>
public sealed class RetryBookAgentOrchestrator
{
    public const int MaxToolRounds = 12;

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly RetryBookViewModel _vm;
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly Func<HomeworkGradingSettings, IMasterAgentLlmClient> _createClient;
    private readonly RetryBookAgentToolExecutor _executor;
    private readonly IReadOnlyList<MasterAgentToolSpec> _tools;

    public RetryBookAgentOrchestrator(
        RetryBookViewModel viewModel,
        IHomeworkGradingSettingsStore settingsStore,
        Func<HomeworkGradingSettings, IMasterAgentLlmClient> createClient,
        RetryBookAgentToolExecutor executor)
    {
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _createClient = createClient ?? throw new ArgumentNullException(nameof(createClient));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _tools = _executor.BuildToolSpecs();
    }

    public async Task<RetryBookAgentRunResult> RunTurnAsync(
        List<MasterAgentChatMessage> conversationHistory,
        bool requireConfirmBeforeMutation,
        Action<string>? onPhaseText,
        Action<RetryBookAgentActionBadge>? onActionBadge,
        CancellationToken token,
        Action<RetryBookAgentStep>? onStep = null,
        Action<string>? onAnswerTextStream = null,
        int minToolStepVisibleMs = 0)
    {
        ArgumentNullException.ThrowIfNull(conversationHistory);
        token.ThrowIfCancellationRequested();

        var totalWatch = Stopwatch.StartNew();
        long totalReasoningMs = 0;
        var executedActions = new List<RetryBookAgentActionBadge>();
        var steps = new List<RetryBookAgentStep>();
        var roundsUsed = 0;
        string? usedModel = null;
        var hasUndoable = false;

        void UpsertStep(RetryBookAgentStep step)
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
                return new RetryBookAgentRunResult(
                    "温题 Agent 暂未接通大模型：请点上方「模型设置」填好接口地址、模型名称与 API key（与辑册共用同一份加密配置），并开启「AI 批改」或「AI 匹配」开关。",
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
                        UpsertStep(new RetryBookAgentStep(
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
                        reasoningCollapsedOnce = true;
                        UpsertStep(new RetryBookAgentStep(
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
                UpsertStep(new RetryBookAgentStep(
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
                UpsertStep(new RetryBookAgentStep(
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
                return new RetryBookAgentRunResult(
                    finalText,
                    executedActions,
                    HasUndoableMutation: hasUndoable,
                    ThinkingSteps: steps,
                    TotalDurationMs: totalWatch.ElapsedMilliseconds,
                    TotalReasoningMs: totalReasoningMs,
                    TotalRounds: roundsUsed,
                    ModelName: usedModel);
            }

            if (streamAnswer.Length > 0)
                onAnswerTextStream?.Invoke(string.Empty);

            conversationHistory.Add(new MasterAgentChatMessage(
                "assistant", turn.Text, ToolCalls: turn.ToolCalls, ReasoningContent: turn.Reasoning));

            if (requireConfirmBeforeMutation && turn.ToolCalls.Any(c => RetryBookAgentToolExecutor.IsMutationTool(c.Name)))
            {
                var mutCalls = turn.ToolCalls.Where(c => RetryBookAgentToolExecutor.IsMutationTool(c.Name)).ToList();
                var summary = string.Join("；", mutCalls.Select(c => $"{RetryBookAgentToolExecutor.DescribeToolVerb(c.Name)}({ShortArgs(c.ArgumentsJson)})"));
                foreach (var call in mutCalls)
                {
                    UpsertStep(new RetryBookAgentStep(
                        Round: round + 1,
                        Kind: "tool",
                        Title: $"待老师批准 · {RetryBookAgentToolExecutor.DescribeToolVerb(call.Name)}",
                        Content: "等待写前确认后执行",
                        TimeLabel: now,
                        StepId: $"tool-{round + 1}-{call.CallId}",
                        Status: "pending",
                        ToolName: call.Name,
                        ToolArgumentsJson: FormatPrettyJson(call.ArgumentsJson),
                        Success: true,
                        Tone: "warning"));
                }

                return new RetryBookAgentRunResult(
                    string.IsNullOrWhiteSpace(turn.Text)
                        ? $"我计划执行以下变更，请老师确认后继续：{summary}"
                        : turn.Text.Trim(),
                    executedActions,
                    PendingApproval: new RetryBookAgentPendingApproval(turn.ToolCalls, summary),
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
        return new RetryBookAgentRunResult(
            capMsg,
            executedActions,
            HasUndoableMutation: hasUndoable,
            ThinkingSteps: steps,
            TotalDurationMs: totalWatch.ElapsedMilliseconds,
            TotalReasoningMs: totalReasoningMs,
            TotalRounds: roundsUsed,
            ModelName: usedModel);
    }

    public async Task<RetryBookAgentRunResult> ResumeApprovedToolsAsync(
        List<MasterAgentChatMessage> conversationHistory,
        RetryBookAgentPendingApproval approval,
        bool requireConfirmBeforeMutation,
        Action<string>? onPhaseText,
        Action<RetryBookAgentActionBadge>? onActionBadge,
        CancellationToken token,
        Action<RetryBookAgentStep>? onStep = null,
        Action<string>? onAnswerTextStream = null,
        int minToolStepVisibleMs = 0)
    {
        ArgumentNullException.ThrowIfNull(conversationHistory);
        ArgumentNullException.ThrowIfNull(approval);

        var executed = new List<RetryBookAgentActionBadge>();
        var steps = new List<RetryBookAgentStep>();
        var hasUndoable = false;

        void CollectStep(RetryBookAgentStep step)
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
        List<RetryBookAgentActionBadge> executedActions,
        Action<bool> markUndoable,
        Action<string>? onPhaseText,
        Action<RetryBookAgentActionBadge>? onActionBadge,
        Action<RetryBookAgentStep> upsertStep,
        int minToolStepVisibleMs,
        CancellationToken token)
    {
        foreach (var call in calls)
        {
            token.ThrowIfCancellationRequested();
            var verb = RetryBookAgentToolExecutor.DescribeToolVerb(call.Name);
            var stepId = $"tool-{round}-{call.CallId}";
            onPhaseText?.Invoke($"第 {round} 轮 · 正在{verb}…");

            upsertStep(new RetryBookAgentStep(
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

            var badge = new RetryBookAgentActionBadge(
                call.Name, res.BadgeTitle, res.BadgeDetail, res.Tone, res.IsUndoableMutation, res.FocusItemId);
            executedActions.Add(badge);
            onActionBadge?.Invoke(badge);

            upsertStep(new RetryBookAgentStep(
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
                Tone: res.Tone,
                ItemId: res.FocusItemId));

            history.Add(new MasterAgentChatMessage(
                Role: "tool",
                Content: res.JsonPayload,
                ToolCallId: call.CallId,
                Name: call.Name));
        }
    }

    private string BuildSystemPrompt(bool requireConfirm)
    {
        var modeDesc = requireConfirm
            ? "当前为「写前确认」模式：写操作（update_items / remove_items / set_mastered / select_for_sheet / update_sheet_settings / undo_last_change）会先由老师点击批准后再执行；读取类工具可直接调用。"
            : "当前为「直写 · 可撤销」模式：明确需求请直接调用工具完成修改，无需反复追问；每次修改都会进入撤销栈，老师可随时一键撤销。";

        return $"""
            你是「知微 · 温题（RetryBook）」内置的错题本与重练卷 AI Agent 助手。
            当前窗口快照：
            - 错题本：《{_vm.BookName}》（学科：{(string.IsNullOrWhiteSpace(_vm.BookSubject) ? "未填" : _vm.BookSubject)}）
            - 错题：{_vm.ItemCount} 条 · 已掌握 {_vm.MasteredCount} 条 · 待重练 {_vm.ReadyCount} 条
            - 知识点：{_vm.KnowledgePointCount} 个 · 关联学生 {_vm.LinkedStudentCount} 名 · 来源页 {_vm.SourcePageCount} 页
            - 重练卷：已勾选 {_vm.SheetSelectedCount} 题，标题「{_vm.SheetTitle}」，每题 {(_vm.SheetScore ?? 0):0.##} 分，按知识点分节={(_vm.SheetGroupByKnowledge ? "是" : "否")}，纸张={_vm.SheetPaperSize}
            - 可撤销步数：{(_vm.CanUndo ? "有" : "无")}

            工作原则：
            1. {modeDesc}
            2. 修改具体错题之前，先调用 `get_book_overview` / `list_items` / `get_item` 拿准真实的 `itemId` 与当前内容，绝不凭空编造 `itemId`。
            3. 多条错题的同类改动请合并在一次 `update_items` / `set_mastered` / `remove_items` 调用里完成，这样只占一步撤销。
            4. 导出（`export_sheet` / `export_workbook`）必须由老师给出输出文件的完整路径；没有路径时如实说明，不要替老师猜位置。
            5. 错题内容里可能包含学生姓名等个人信息：只在老师明确要求时才改动关联学生，不要把姓名列表复述进无关的汇报里。
            6. 回复简洁清晰、使用中文 Markdown，说明改了什么、涉及多少条错题；执行了可撤销写入时提示可用顶栏「撤销」回退。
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
