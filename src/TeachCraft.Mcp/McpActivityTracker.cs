using System.Text.Json.Nodes;
using Homework.Core.Persistence;

namespace TeachCraft.Mcp;

/// <summary>
/// 每次 MCP 工具调用的实时活动追踪器（写入 .workbuddy-sync.signal），
/// 让「知微」主窗口与「辑册」窗口同步看到 WorkBuddy Agent 正在读哪份批次、裁哪几页、多少子代理并行以及每条结果流水。
/// </summary>
internal sealed class McpActivityTracker
{
    private const int MaxEntries = 16;

    private readonly object _sync = new();
    private readonly ExternalBatchSyncSignalStore _store;
    private readonly List<ExternalActivityEntry> _entries = [];
    private DateTimeOffset _lastUtc = DateTimeOffset.MinValue;
    private long _publishSequence;
    private Guid _lastBatchId = Guid.Empty;
    private int _lastParallelAgents;

    public McpActivityTracker(TeachCraftMcpEnvironment env)
    {
        ArgumentNullException.ThrowIfNull(env);
        var batchesDir = new FileHomeworkBatchStore(env.BatchesDirectory).RootDirectory;
        _store = new ExternalBatchSyncSignalStore(batchesDir);
    }

    public McpToolDefinition WrapTool(McpToolDefinition definition)
    {
        return definition with
        {
            Handler = async (args, token) =>
            {
                long seqAfterStart = -1;
                if (!string.Equals(definition.Name, "homework_report_external_progress", StringComparison.Ordinal))
                {
                    seqAfterStart = PublishToolStarted(definition.Name, args);
                }
                else
                {
                    lock (_sync) seqAfterStart = _publishSequence;
                }

                var result = await definition.Handler(args, token).ConfigureAwait(false);

                long currentSeq;
                lock (_sync) currentSeq = _publishSequence;

                // 如果具体处理器自身已发布精确信号（如 match / grade / progress），保留其状态（包括持续运行态）。
                if (currentSeq == seqAfterStart &&
                    !string.Equals(definition.Name, "homework_report_external_progress", StringComparison.Ordinal))
                {
                    PublishToolCompleted(definition.Name, args, result);
                }

                return result;
            },
        };
    }

    public void PublishCustom(
        Guid batchId,
        string action,
        string phase,
        string stepTitle,
        string summaryText,
        string focusLabel = "",
        string? toolName = null,
        bool isRunning = false,
        int completedCount = 0,
        int totalCount = 0,
        int matchedCount = 0,
        int suggestedCount = 0,
        int unmatchedCount = 0,
        int gradedCount = 0,
        int parallelAgentCount = 0,
        Guid? highlightPageId = null,
        IReadOnlyList<Guid>? activePageIds = null,
        IEnumerable<ExternalActivityEntry>? prependEntries = null,
        IReadOnlyList<ExternalSubagentWorker>? workers = null)
    {
        lock (_sync)
        {
            if (batchId != Guid.Empty) _lastBatchId = batchId;
            if (parallelAgentCount > 0) _lastParallelAgents = parallelAgentCount;
            else if (!isRunning && action is "match" or "grade") parallelAgentCount = _lastParallelAgents;

            if (prependEntries is not null)
            {
                // 按传入顺序插到最新顶部，超限裁尾。
                var additions = prependEntries.Where(e => e is not null).ToList();
                for (var i = additions.Count - 1; i >= 0; i--)
                    _entries.Insert(0, additions[i]);
                if (_entries.Count > MaxEntries)
                    _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
            }

            IReadOnlyList<ExternalSubagentWorker>? resolvedWorkers = workers;
            if (resolvedWorkers is null && isRunning && activePageIds is { Count: > 0 })
            {
                var actionText = phase == "cropping"
                    ? "裁剪区域图…"
                    : action == "grade-progress" ? "AI 批改中…" : "识别姓名中…";
                resolvedWorkers = activePageIds
                    .Take(8)
                    .Select((pid, idx) => new ExternalSubagentWorker($"W{idx + 1}", $"页 #{idx + 1}", actionText, "running", pid))
                    .ToArray();
            }

            var utc = NextMonotonicUtc();
            _publishSequence++;
            var signal = new ExternalBatchSyncSignal(
                BatchId: batchId != Guid.Empty ? batchId : _lastBatchId,
                Source: "workbuddy-mcp",
                Action: action,
                UpdatedAtUtc: utc,
                SummaryText: summaryText,
                CompletedCount: completedCount,
                TotalCount: totalCount,
                MatchedCount: matchedCount,
                SuggestedCount: suggestedCount,
                UnmatchedCount: unmatchedCount,
                GradedCount: gradedCount,
                HighlightPageId: highlightPageId,
                Phase: phase,
                ParallelAgentCount: parallelAgentCount,
                CurrentStepTitle: stepTitle,
                CurrentFocusLabel: focusLabel,
                ToolName: toolName,
                IsRunning: isRunning,
                ActivePageIds: activePageIds?.ToArray(),
                RecentEntries: _entries.ToArray(),
                Workers: resolvedWorkers?.ToArray());

            _store.TryWrite(signal);
        }
    }

    private long PublishToolStarted(string toolName, JsonObject args)
    {
        var (title, focus) = DescribeToolStart(toolName, args);
        var batchId = TryParseGuidArg(args, "batchId");

        lock (_sync)
        {
            if (batchId != Guid.Empty) _lastBatchId = batchId;
            var utc = NextMonotonicUtc();
            _publishSequence++;
            var signal = new ExternalBatchSyncSignal(
                BatchId: batchId != Guid.Empty ? batchId : _lastBatchId,
                Source: "workbuddy-mcp",
                Action: "tool-progress",
                UpdatedAtUtc: utc,
                SummaryText: string.IsNullOrEmpty(focus) ? title : $"{title}（{focus}）",
                Phase: ResolvePhase(toolName),
                ParallelAgentCount: _lastParallelAgents,
                CurrentStepTitle: title,
                CurrentFocusLabel: focus,
                ToolName: toolName,
                IsRunning: true,
                RecentEntries: _entries.ToArray());
            _store.TryWrite(signal);
            return _publishSequence;
        }
    }

    private void PublishToolCompleted(string toolName, JsonObject args, McpToolCallResult result)
    {
        var (tag, title, focus) = DescribeToolDone(toolName, args, result.IsError);
        var batchId = TryParseGuidArg(args, "batchId");
        var timeLabel = DateTimeOffset.Now.ToString("HH:mm:ss");
        var outcome = result.IsError
            ? FirstLine(result.Text, 80)
            : title;

        lock (_sync)
        {
            if (batchId != Guid.Empty) _lastBatchId = batchId;
            _entries.Insert(0, new ExternalActivityEntry(
                TimeLabel: timeLabel,
                Tag: tag,
                TargetLabel: string.IsNullOrWhiteSpace(focus) ? "本机数据" : focus,
                OutcomeText: outcome,
                Tone: result.IsError ? "error" : "success"));
            if (_entries.Count > MaxEntries)
                _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);

            var utc = NextMonotonicUtc();
            _publishSequence++;
            var signal = new ExternalBatchSyncSignal(
                BatchId: batchId != Guid.Empty ? batchId : _lastBatchId,
                Source: "workbuddy-mcp",
                Action: "tool-done",
                UpdatedAtUtc: utc,
                SummaryText: result.IsError ? outcome : (string.IsNullOrEmpty(focus) ? title : $"{title} · {focus}"),
                Phase: result.IsError ? "error" : "done",
                ParallelAgentCount: _lastParallelAgents,
                CurrentStepTitle: result.IsError ? "操作未完成" : title,
                CurrentFocusLabel: focus,
                ToolName: toolName,
                IsRunning: false,
                RecentEntries: _entries.ToArray());
            _store.TryWrite(signal);
        }
    }

    private DateTimeOffset NextMonotonicUtc()
    {
        var now = DateTimeOffset.UtcNow;
        if (now <= _lastUtc)
            now = _lastUtc.AddTicks(1);
        _lastUtc = now;
        return now;
    }

    private static Guid TryParseGuidArg(JsonObject args, string key) =>
        Guid.TryParse(TeachCraftMcpTools.GetString(args, key), out var g) ? g : Guid.Empty;

    private static string ResolvePhase(string toolName) => toolName switch
    {
        "homework_visual_ai_match" or "homework_apply_ai_matches" => "matching",
        "homework_visual_ai_grade" or "homework_apply_ai_gradings" => "grading",
        "homework_inspect_live_page" => "matching",
        "homework_prepare_page_crops" => "cropping",
        "teachcraft_run_tool" => "tool",
        _ => "reading",
    };

    private static (string Title, string Focus) DescribeToolStart(string toolName, JsonObject args)
    {
        var batchName = TeachCraftMcpTools.GetString(args, "batchName");
        return toolName switch
        {
            "teachcraft_overview" => ("正在检查知微工作区概况", ""),
            "homework_list_batches" => ("正在扫描已保存作业批次", ""),
            "homework_get_batch_report" => ("正在统计全班缺交与错题报告", batchName ?? "最新批次"),
            "homework_get_batch_details" => ("正在读取批次名单与页面结构", batchName ?? "目标批次"),
            "homework_visual_ai_match" => ("正在调度软件可视化 AI 匹配", batchName ?? "目标批次"),
            "homework_visual_ai_grade" => ("正在调度软件可视化 AI 批改", batchName ?? "目标批次"),
            "homework_inspect_live_page" => ("正在软件内实时定位并读取页面图像", batchName ?? "作业页"),
            "homework_prepare_page_crops" => ("正在准备高精度区域裁剪图", batchName ?? "作业页"),
            "homework_apply_ai_matches" => ("正在实时写入 AI 匹配到软件撤销栈", batchName ?? "目标批次"),
            "homework_apply_ai_gradings" => ("正在实时写入 AI 批改到软件画布", batchName ?? "目标批次"),
            "homework_scan_inbox_status" => ("正在检查扫描收件箱队列", ""),
            "homework_deliver_to_scan_inbox" => ("正在安全投递作业到扫描收件箱", ""),
            "homework_create_fillin_sheet" => ("正在生成 300 DPI 学号填涂卡", Path.GetFileName(TeachCraftMcpTools.GetString(args, "outputPath") ?? "答题卡")),
            "homework_export_batch" => ("正在无损导出作业归档", batchName ?? "作业批次"),
            "teachcraft_run_tool" => ($"正在运行 {TeachCraftMcpTools.GetString(args, "kind") ?? "文档工具"}",
                Path.GetFileName(TeachCraftMcpTools.GetString(args, "output") ?? string.Empty)),
            _ => ($"正在调用 {toolName}", ""),
        };
    }

    private static (string Tag, string Title, string Focus) DescribeToolDone(
        string toolName, JsonObject args, bool isError)
    {
        var batchName = TeachCraftMcpTools.GetString(args, "batchName");
        if (isError) return ("失败", $"{toolName} 未成功", batchName ?? string.Empty);

        return toolName switch
        {
            "teachcraft_overview" => ("概况", "已读取知微概况", "工具箱与收件箱"),
            "homework_list_batches" => ("列表", "已列出作业批次", "本机归档"),
            "homework_get_batch_report" => ("统计", "已生成缺交与学情报告", batchName ?? "作业批次"),
            "homework_get_batch_details" => ("读批", "已读取名单、区域与页详情", batchName ?? "作业批次"),
            "homework_visual_ai_match" => ("匹配", "已完成软件可视化匹配调度", batchName ?? "作业批次"),
            "homework_visual_ai_grade" => ("批改", "已完成软件可视化批改调度", batchName ?? "作业批次"),
            "homework_inspect_live_page" => ("看页", "已聚焦并在内存中读取作业页", batchName ?? "作业页"),
            "homework_prepare_page_crops" => ("裁图", "已完成区域图片裁剪", batchName ?? "作业页"),
            "homework_scan_inbox_status" => ("扫描", "已读取扫描收件箱状态", "待导入队列"),
            "homework_deliver_to_scan_inbox" => ("投递", "已安全复制到扫描收件箱", "原件保留"),
            "homework_create_fillin_sheet" => ("制卡", "已生成 A4 学号答题卡", Path.GetFileName(TeachCraftMcpTools.GetString(args, "outputPath") ?? "")),
            "homework_export_batch" => ("导出", "已完成作业归档导出", Path.GetFileName(TeachCraftMcpTools.GetString(args, "outputDirectory") ?? "")),
            "teachcraft_run_tool" => ("工具", $"已完成 {TeachCraftMcpTools.GetString(args, "kind") ?? "文档处理"}",
                Path.GetFileName(TeachCraftMcpTools.GetString(args, "output") ?? string.Empty)),
            _ => ("完成", $"已完成 {toolName}", string.Empty),
        };
    }

    private static string FirstLine(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen] + "…";
    }
}
