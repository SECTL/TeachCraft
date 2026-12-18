using System.Text.RegularExpressions;

namespace TeachCraft.Core.Agent;

/// <summary>Agent 能识别的本地命令类型。</summary>
public enum AgentCommandKind
{
    Help,
    MemoryAdded,
    MemoryList,
    MemoryRemoved,
    TaskAdded,
    TaskList,
    TaskCompleted,
    Summary,
    AppSummary,
    SessionCleared,
    OpenApp,
    WorkflowList,
    WorkflowCreate,
    WorkflowPreview,
    WorkflowRun,
    WorkflowDelete,
    WorkflowUndo,
    WorkflowUsage,
    Guidance,
}

/// <summary>流程步骤的解析结果：只描述这一步要做什么，副作用由执行器施加。</summary>
public sealed record AgentWorkflowStepDraft(
    AgentWorkflowStepKind Kind,
    string Argument,
    IReadOnlyList<string> Tags,
    string Text);

/// <summary>解析结果：只描述意图与参数，副作用由调用方施加。</summary>
public sealed record AgentIntent(
    AgentCommandKind Kind,
    string? Argument = null,
    IReadOnlyList<string>? Tags = null,
    string? AppKey = null,
    IReadOnlyList<AgentWorkflowStepDraft>? Steps = null);

/// <summary>可由 Agent 打开的本机应用。</summary>
public sealed record AgentAppTarget(string Key, string Name, IReadOnlyList<string> Aliases);

/// <summary>
/// 本机应用目录。键与工具箱的应用 key 一致，打开动作由宿主窗口接线。
/// </summary>
public static class AgentAppCatalog
{
    public static IReadOnlyList<AgentAppTarget> All { get; } =
    [
        new("gradestrip", "分晓 · 成绩条", ["分晓", "成绩条", "成绩单", "gradestrip"]),
        new("seatgrid", "归位 · 座位表", ["归位", "座位表", "座位", "seatgrid"]),
        new("classblock", "时序 · 课程表", ["时序", "课程表", "classblock"]),
        new("gradeweave", "织序 · 课表编排", ["织序", "课表编排", "排课", "gradeweave"]),
        new("meetroster", "竞名 · 运动会", ["竞名", "运动会", "报名表", "meetroster"]),
        new("homework", "辑册 · 作业归档", ["辑册", "作业", "作业归档", "homework"]),
        new("papercraft", "成卷 · 试卷排版", ["成卷", "试卷", "试卷排版", "papercraft"]),
        new("formledger", "制式 · 表格模板", ["制式", "表格模板", "表格", "formledger"]),
        new("retrybook", "温题 · 错题本", ["温题", "错题本", "错题", "重练卷", "retrybook"]),
        // 名单库只开窗口：Agent 不读名单内容，名单更不会进会话或发给模型。
        new("rosters", "本机班级名单库", ["名单库", "班级名单", "学生名单", "rosters", "roster"]),
    ];

    /// <summary>按最长别名匹配，避免「课程表」同时命中时序与织序时选错。</summary>
    public static AgentAppTarget? Match(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        AgentAppTarget? best = null;
        var bestLength = 0;
        foreach (var target in All)
        {
            foreach (var alias in target.Aliases)
            {
                if (alias.Length <= bestLength) continue;
                if (!text.Contains(alias, StringComparison.OrdinalIgnoreCase)) continue;
                best = target;
                bestLength = alias.Length;
            }
        }

        return best;
    }
}

/// <summary>
/// 本地命令引擎：纯函数，不读磁盘、不联网。
/// 它不假装是语言模型——认不出的输入会如实给出可用命令清单。
/// </summary>
public static class AgentCommandEngine
{
    private static readonly Regex TagPattern = new(@"#([^\s#]+)", RegexOptions.Compiled);
    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled);

    /// <summary>流程步骤之间的分隔符：箭头、短线、分号、竖线与换行。</summary>
    private static readonly Regex StepSeparatorPattern =
        new(@"\s*(?:→|⇒|->|=>|；|;|\||｜|\r?\n)\s*", RegexOptions.Compiled);

    public static IReadOnlyList<(string Syntax, string Description)> Commands { get; } =
    [
        ("/记住 内容 #标签", "写入一条长期记忆，可加标签"),
        ("/记忆 [关键词]", "列出或搜索记忆"),
        ("/忘掉 关键词", "删除命中的第一条记忆"),
        ("/任务 [标题]", "不带标题时列出任务，带标题时新建任务"),
        ("/完成 关键词", "把命中的第一条任务标记为完成"),
        ("/总结", "生成本会话的本地摘要"),
        ("/概况 [应用名]", "查看各应用当前状态的计数摘要（只在本机计算，不含姓名 / 成绩）"),
        ("/打开 应用名", "打开本机应用（分晓 / 归位 / 时序 / 织序 / 竞名 / 辑册 / 成卷 / 制式 / 温题 / 名单库）"),
        ("/清空", "清空当前会话的对话记录，记忆与任务保留"),
        ("/流程 列表", "列出已保存的流程"),
        ("/流程 新建 名称：步骤 → 步骤", "把常用操作存成命名流程（步骤：记住 / 忘掉 / 新建任务 / 完成 / 打开）"),
        ("/流程 预览 名称", "查看流程每一步会做什么，不执行"),
        ("/流程 运行 名称", "先校验全部步骤，再一次执行并保存，可撤销"),
        ("/流程 撤销", "撤销上一次流程运行"),
        ("/流程 删除 名称", "删除一个流程"),
        ("/帮助", "查看这份命令清单"),
    ];

    public static string HelpText
    {
        get
        {
            var lines = Commands.Select(command => $"{command.Syntax}  —  {command.Description}");
            return "可用命令（全部在本机执行，不联网）：\n" + string.Join('\n', lines);
        }
    }

    public static string Guidance =>
        "我只在本机工作，命令解析不发起网络请求。\n" +
        "可以直接说「记住 ……」「新建任务 ……」「打开归位」，或输入 /帮助 查看全部命令。";

    /// <summary>流程命令的写法说明；<paramref name="reason"/> 非空时先说这句实话。</summary>
    public static string WorkflowUsage(string? reason = null)
    {
        const string usage =
            "流程的写法：\n" +
            "/流程 列表\n" +
            "/流程 新建 名称：步骤 → 步骤（步骤之间用 → 或 ; 隔开）\n" +
            "/流程 预览 名称\n" +
            "/流程 运行 名称\n" +
            "/流程 撤销\n" +
            "/流程 删除 名称\n" +
            "步骤只能是：记住 …… / 忘掉 …… / 新建任务 …… / 完成 …… / 打开 ……。";
        return string.IsNullOrWhiteSpace(reason) ? usage : reason + "\n" + usage;
    }

    public static AgentIntent Parse(string? input)
    {
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0) return new AgentIntent(AgentCommandKind.Guidance);

        if (text.StartsWith('/'))
        {
            var space = text.IndexOf(' ');
            var head = space < 0 ? text[1..] : text[1..space];
            var tail = space < 0 ? string.Empty : text[(space + 1)..].Trim();
            return ParseCommand(head, tail);
        }

        if (TryStripPrefix(text, out var memory, "记住", "记下", "请记住"))
            return BuildMemoryAdded(memory);

        if (TryStripPrefix(text, out var query, "查找记忆", "搜索记忆", "查记忆", "找记忆"))
            return new AgentIntent(AgentCommandKind.MemoryList, query);

        if (TryStripPrefix(text, out var app, "打开", "启动"))
        {
            var target = AgentAppCatalog.Match(app);
            return target is null
                ? new AgentIntent(AgentCommandKind.OpenApp, app)
                : new AgentIntent(AgentCommandKind.OpenApp, target.Name, AppKey: target.Key);
        }

        if (TryStripPrefix(text, out var task, "新建任务", "添加任务", "加个任务"))
            return new AgentIntent(AgentCommandKind.TaskAdded, task);

        if (text is "任务" or "待办" or "任务清单")
            return new AgentIntent(AgentCommandKind.TaskList);

        if (TryStripPrefix(text, out var done, "完成任务", "完成"))
            return new AgentIntent(AgentCommandKind.TaskCompleted, done);

        // 流程不会因为一句自然语言就自动执行：必须明确发送 /流程 运行。
        if (TryStripPrefix(text, out _, "运行流程", "执行流程", "跑流程"))
            return new AgentIntent(
                AgentCommandKind.WorkflowUsage,
                "流程不会自动运行；请明确发送 /流程 运行 名称。");

        if (text is "总结" or "总结一下" or "汇总")
            return new AgentIntent(AgentCommandKind.Summary);

        // 「概况」永远在本机计算：只给各应用的计数与布尔状态，不发给模型。
        if (text is "概况" or "应用概况" or "各应用状态" or "应用状态")
            return new AgentIntent(AgentCommandKind.AppSummary);

        if (TryStripPrefix(text, out var summaryFilter, "应用概况", "各应用状态", "概况"))
            return BuildAppSummary(summaryFilter);

        if (TryMatchAppStatusQuestion(text, out var appKey))
            return new AgentIntent(AgentCommandKind.AppSummary, AgentAppSummaryCatalog.AppNameOf(appKey), AppKey: appKey);

        if (text is "帮助" or "怎么用" or "能做什么")
            return new AgentIntent(AgentCommandKind.Help);

        return new AgentIntent(AgentCommandKind.Guidance);
    }

    private static AgentIntent ParseCommand(string head, string tail) => head switch
    {
        "帮助" or "help" or "?" => new AgentIntent(AgentCommandKind.Help),
        "记住" or "记下" => BuildMemoryAdded(tail),
        "记忆" or "memory" => new AgentIntent(AgentCommandKind.MemoryList, tail.Length == 0 ? null : tail),
        "忘掉" or "删除记忆" => new AgentIntent(AgentCommandKind.MemoryRemoved, tail),
        "任务" or "todo" => tail.Length == 0
            ? new AgentIntent(AgentCommandKind.TaskList)
            : new AgentIntent(AgentCommandKind.TaskAdded, tail),
        "完成" or "完成任务" => new AgentIntent(AgentCommandKind.TaskCompleted, tail),
        "总结" or "summary" => new AgentIntent(AgentCommandKind.Summary),
        "概况" or "overview" or "appsummary" => BuildAppSummary(tail),
        "清空" or "clear" => new AgentIntent(AgentCommandKind.SessionCleared),
        "打开" or "open" => BuildOpenApp(tail),
        "流程" or "workflow" => ParseWorkflow(tail),
        _ => new AgentIntent(AgentCommandKind.Guidance),
    };

    private static AgentIntent ParseWorkflow(string tail)
    {
        var text = tail.Trim();
        if (text.Length == 0) return new AgentIntent(AgentCommandKind.WorkflowList);

        var space = text.IndexOf(' ');
        var head = space < 0 ? text : text[..space];
        var rest = space < 0 ? string.Empty : text[(space + 1)..].Trim();

        return head switch
        {
            "列表" or "清单" or "list" => new AgentIntent(AgentCommandKind.WorkflowList),
            "运行" or "执行" or "run" => new AgentIntent(AgentCommandKind.WorkflowRun, rest),
            "预览" or "查看" or "preview" => new AgentIntent(AgentCommandKind.WorkflowPreview, rest),
            "撤销" or "undo" => new AgentIntent(AgentCommandKind.WorkflowUndo),
            "删除" or "移除" or "delete" => new AgentIntent(AgentCommandKind.WorkflowDelete, rest),
            "新建" or "创建" or "添加" or "new" => BuildWorkflowCreate(rest),
            _ => new AgentIntent(
                AgentCommandKind.WorkflowUsage,
                $"没有认出流程指令「{head}」。"),
        };
    }

    /// <summary>
    /// /流程 新建 名称：步骤 → 步骤。名称与步骤之间用「：」「:」或「=」隔开；
    /// 若名称本身包含冒号（如「10:30汇总：记住 ……」），优先取能让右侧全部解析成合法步骤的分隔位置；
    /// 解析不出步骤时如实返回原因，一个流程都不创建。
    /// </summary>
    private static AgentIntent BuildWorkflowCreate(string rest)
    {
        var firstSeparator = rest.IndexOfAny(['：', ':', '=']);
        if (firstSeparator < 0)
            return new AgentIntent(
                AgentCommandKind.WorkflowUsage,
                "还缺步骤。写法：/流程 新建 名称：步骤 → 步骤。");

        string? firstProblem = null;
        for (var idx = firstSeparator; idx >= 0 && idx < rest.Length; idx = rest.IndexOfAny(['：', ':', '='], idx + 1))
        {
            var candidateName = rest[..idx].Trim();
            var candidateBody = rest[(idx + 1)..];
            var candidateSteps = ParseWorkflowSteps(candidateBody, out var problem);
            firstProblem ??= problem;
            if (problem is null)
                return new AgentIntent(AgentCommandKind.WorkflowCreate, candidateName, Steps: candidateSteps);
        }

        return new AgentIntent(AgentCommandKind.WorkflowUsage, firstProblem ?? "还没有写步骤。");
    }

    /// <summary>
    /// 把一段步骤文字拆成草稿。认不出任何一步时 <paramref name="problem"/> 给出原因，
    /// 调用方必须一个流程都不创建——不允许只存下一半步骤。
    /// </summary>
    public static IReadOnlyList<AgentWorkflowStepDraft> ParseWorkflowSteps(string? body, out string? problem)
    {
        problem = null;
        var drafts = new List<AgentWorkflowStepDraft>();
        var text = (body ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            problem = "还没有写步骤。";
            return drafts;
        }

        var parts = StepSeparatorPattern.Split(text).Where(part => part.Trim().Length > 0).ToArray();
        for (var index = 0; index < parts.Length; index++)
        {
            if (TryParseWorkflowStep(parts[index], out var draft))
            {
                drafts.Add(draft);
                continue;
            }

            problem = $"第 {index + 1} 步「{Trim(parts[index], 24)}」认不出；步骤只能是 记住 / 忘掉 / 新建任务 / 完成 / 打开。";
            return drafts;
        }

        return drafts;
    }

    /// <summary>一步流程文字 → 草稿。写法与单步命令一致，容忍开头的 /。</summary>
    public static bool TryParseWorkflowStep(string? text, out AgentWorkflowStepDraft draft)
    {
        draft = null!;
        var raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0) return false;

        var body = raw.StartsWith('/') ? raw[1..].Trim() : raw;
        var original = raw;

        if (TryStripPrefix(body, out var memory, "记住", "记下", "请记住"))
        {
            var (content, tags) = SplitTags(memory);
            draft = new AgentWorkflowStepDraft(AgentWorkflowStepKind.Remember, content, tags, original);
            return true;
        }

        if (TryStripPrefix(body, out var forget, "忘掉", "删除记忆"))
        {
            draft = new AgentWorkflowStepDraft(AgentWorkflowStepKind.Forget, forget, Array.Empty<string>(), original);
            return true;
        }

        if (TryStripPrefix(body, out var task, "新建任务", "添加任务", "加个任务", "任务"))
        {
            draft = new AgentWorkflowStepDraft(AgentWorkflowStepKind.TaskAdd, task, Array.Empty<string>(), original);
            return true;
        }

        if (TryStripPrefix(body, out var done, "完成任务", "完成"))
        {
            draft = new AgentWorkflowStepDraft(AgentWorkflowStepKind.TaskDone, done, Array.Empty<string>(), original);
            return true;
        }

        if (TryStripPrefix(body, out var app, "打开", "启动"))
        {
            draft = new AgentWorkflowStepDraft(AgentWorkflowStepKind.OpenApp, app, Array.Empty<string>(), original);
            return true;
        }

        return false;
    }

    private static AgentIntent BuildOpenApp(string text)
    {
        var target = AgentAppCatalog.Match(text);
        return target is null
            ? new AgentIntent(AgentCommandKind.OpenApp, text)
            : new AgentIntent(AgentCommandKind.OpenApp, target.Name, AppKey: target.Key);
    }

    /// <summary>/概况 [应用名]：带应用名时解析为应用 key（认不出保留原文，由调用方列出可用应用名）。</summary>
    private static AgentIntent BuildAppSummary(string text)
    {
        var raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0) return new AgentIntent(AgentCommandKind.AppSummary);

        var target = AgentAppCatalog.Match(raw)
            ?? AgentAppCatalog.All.FirstOrDefault(a => string.Equals(a.Key, raw, StringComparison.OrdinalIgnoreCase));
        return target is null
            ? new AgentIntent(AgentCommandKind.AppSummary, raw)
            : new AgentIntent(AgentCommandKind.AppSummary, target.Name, AppKey: target.Key);
    }

    /// <summary>自然语言问某个应用的状态：「织序现在怎么样」「归位状态」「织序怎么样了」。</summary>
    private static bool TryMatchAppStatusQuestion(string text, out string appKey)
    {
        appKey = string.Empty;
        foreach (var suffix in AppStatusSuffixes)
        {
            if (!text.EndsWith(suffix, StringComparison.Ordinal)) continue;
            var prefix = text[..^suffix.Length].Trim();
            var target = AgentAppCatalog.Match(prefix);
            if (target is null) continue;
            appKey = target.Key;
            return true;
        }

        return false;
    }

    private static readonly string[] AppStatusSuffixes =
    [
        "现在怎么样", "现在什么情况", "现在什么状态", "状态怎么样", "怎么样了", "怎么样", "状态",
    ];

    private static AgentIntent BuildMemoryAdded(string text)
    {
        var (content, tags) = SplitTags(text);
        return new AgentIntent(AgentCommandKind.MemoryAdded, content, tags);
    }

    /// <summary>把行内的 #标签 摘出来，剩下的文字作为记忆正文。</summary>
    public static (string Content, IReadOnlyList<string> Tags) SplitTags(string? text)
    {
        var raw = text ?? string.Empty;
        var tags = TagPattern.Matches(raw).Select(match => match.Groups[1].Value).ToArray();
        var content = WhitespacePattern.Replace(TagPattern.Replace(raw, " "), " ").Trim();
        return (content, AgentMemoryEntry.NormalizeTags(tags));
    }

    private static bool TryStripPrefix(string text, out string remainder, params string[] prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal)) continue;
            remainder = text[prefix.Length..].Trim().TrimStart('：', ':', '，', ',', ' ');
            return true;
        }

        remainder = string.Empty;
        return false;
    }

    public static string Greeting(int pinnedMemoryCount, int openTaskCount)
    {
        var memoryLine = pinnedMemoryCount == 0
            ? "还没有常驻记忆；说「记住 ……」就能让下次会话也看到。"
            : $"已带入 {pinnedMemoryCount} 条常驻记忆。";
        var taskLine = openTaskCount == 0 ? "任务清单是空的。" : $"还有 {openTaskCount} 项任务未完成。";
        return $"这是本机 Agent 工作台。{memoryLine}{taskLine}输入 /帮助 查看全部命令。";
    }

    public static string FormatMemoryList(IReadOnlyList<AgentMemoryEntry> memories, string? query)
    {
        if (memories.Count == 0)
            return string.IsNullOrWhiteSpace(query) ? "还没有任何记忆。" : $"没有找到包含「{query}」的记忆。";

        var header = string.IsNullOrWhiteSpace(query)
            ? $"共 {memories.Count} 条记忆："
            : $"找到 {memories.Count} 条包含「{query}」的记忆：";
        var lines = memories.Take(20).Select((memory, index) =>
        {
            var pin = memory.Pinned ? "★ " : string.Empty;
            var tags = memory.HasTags ? "  " + memory.TagLine : string.Empty;
            return $"{index + 1}. {pin}{memory.Content}{tags}";
        });
        return header + "\n" + string.Join('\n', lines);
    }

    public static string FormatTaskList(IReadOnlyList<AgentTaskItem> tasks)
    {
        if (tasks.Count == 0) return "任务清单是空的；说「新建任务 ……」就能加一项。";

        var open = tasks.Count(task => !task.Done);
        var lines = tasks.Select(task => $"{(task.Done ? "✓" : "○")} {task.Title}");
        return $"共 {tasks.Count} 项，未完成 {open} 项：\n" + string.Join('\n', lines);
    }

    /// <summary>记忆搜索：常驻在前、更新时间新的在前。视图模型与流程执行器共用这一条规则。</summary>
    public static IReadOnlyList<AgentMemoryEntry> SearchMemories(
        IEnumerable<AgentMemoryEntry> memories,
        string? query)
    {
        ArgumentNullException.ThrowIfNull(memories);
        var text = (query ?? string.Empty).Trim();
        var source = string.IsNullOrEmpty(text)
            ? memories
            : memories.Where(memory =>
                memory.Content.Contains(text, StringComparison.OrdinalIgnoreCase)
                || memory.Tags.Any(tag => tag.Contains(text, StringComparison.OrdinalIgnoreCase)));

        return source
            .OrderByDescending(memory => memory.Pinned)
            .ThenByDescending(memory => memory.UpdatedAt)
            .ToArray();
    }

    /// <summary>关键词命中的第一条记忆；调用方必须先保证关键词非空。</summary>
    public static AgentMemoryEntry? FindMemory(IEnumerable<AgentMemoryEntry> memories, string query) =>
        SearchMemories(memories, query).FirstOrDefault();

    /// <summary>关键词命中的第一项未完成任务；调用方必须先保证关键词非空。</summary>
    public static AgentTaskItem? FindOpenTask(IEnumerable<AgentTaskItem> tasks, string query)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        var text = (query ?? string.Empty).Trim();
        if (text.Length == 0) return null;

        return tasks.FirstOrDefault(task =>
            !task.Done && task.Title.Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>本地摘要：只统计已有数据，不推断、不臆造。</summary>
    public static string Summarize(
        AgentSession session,
        IReadOnlyList<AgentMemoryEntry> memories,
        IReadOnlyList<AgentTaskItem> tasks)
    {
        var userTurns = session.Turns.Count(turn => turn.Role == AgentTurnRole.User);
        var assistantTurns = session.Turns.Count - userTurns;
        var recent = session.Turns
            .Where(turn => turn.Role == AgentTurnRole.User)
            .TakeLast(3)
            .Select(turn => "· " + Trim(turn.Text, 40));

        var pinned = memories.Where(memory => memory.Pinned).Take(5).Select(memory => "· " + Trim(memory.Content, 40));
        var open = tasks.Where(task => !task.Done).Take(5).Select(task => "· " + Trim(task.Title, 40));

        var lines = new List<string>
        {
            $"会话：{session.Title}",
            $"对话：你 {userTurns} 条 / Agent {assistantTurns} 条",
            "最近提到的：",
            recent.DefaultIfEmpty("· （还没有你的发言）").Aggregate((a, b) => a + "\n" + b),
            $"常驻记忆：{memories.Count(memory => memory.Pinned)} 条",
            pinned.DefaultIfEmpty("· （无）").Aggregate((a, b) => a + "\n" + b),
            $"未完成任务：{tasks.Count(task => !task.Done)} 项",
            open.DefaultIfEmpty("· （无）").Aggregate((a, b) => a + "\n" + b),
        };

        return string.Join('\n', lines);
    }

    private static string Trim(string text, int max)
    {
        var flat = WhitespacePattern.Replace(text.ReplaceLineEndings(" "), " ").Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
