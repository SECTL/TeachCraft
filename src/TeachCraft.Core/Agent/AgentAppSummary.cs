using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TeachCraft.Core.Agent;

/// <summary>
/// 一个应用的只读摘要：只含计数、布尔与来自固定目录的名称（应用名 / 模板 ID / 班级名目录），
/// 绝不包含学生或教师姓名、学号、成绩、文件名或路径。
/// </summary>
public sealed record AgentAppSummary(
    string AppKey,
    string AppName,
    bool IsOpen,
    IReadOnlyDictionary<string, object?> Counts,
    string? Note = null);

/// <summary>
/// 只读应用摘要的目录、白名单与格式化。全部是纯函数：不读盘、不联网、不打开任何窗口。
/// </summary>
public static class AgentAppSummaryCatalog
{
    /// <summary>与 <see cref="AgentAppCatalog"/> 的 key 一一对齐。</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        "gradestrip",
        "seatgrid",
        "classblock",
        "gradeweave",
        "meetroster",
        "homework",
        "papercraft",
        "formledger",
        "retrybook",
        "rosters",
    ];

    /// <summary>
    /// 值允许是字符串的键（其余键只允许 int / long / bool）。
    /// 这些字符串都来自固定枚举或目录：应用名、模板 ID、班级名目录；名单库只报数量、不列名单名。
    /// </summary>
    public static IReadOnlySet<string> AllowedStringKeys { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "view",
        "selectedClass",
        "templateId",
    };

    /// <summary>来自固定枚举 / 模板目录的键：值不做 PII 词根检查（如模板 ID "score-log" 含 score 但只是目录名）。</summary>
    private static readonly HashSet<string> FixedCatalogStringKeys = new(StringComparer.Ordinal)
    {
        "view",
        "templateId",
    };

    /// <summary>键名本身不得是姓名 / 学号 / 成绩 / 路径类字段（小写比较）。</summary>
    private static readonly HashSet<string> ForbiddenKeys = new(StringComparer.Ordinal)
    {
        "name", "names", "studentname", "studentnames", "teachername", "teachernames",
        "studentid", "studentids", "students", "teachers", "roster", "rosters",
        "score", "scores", "path", "paths", "filepath", "fullpath", "filename", "files",
        "phone", "address", "idcard", "content", "text",
    };

    /// <summary>白名单字符串值里也不允许出现的 PII 词根（小写比较）。</summary>
    private static readonly string[] ForbiddenValueTokens =
    [
        "idcard", "phone", "score", "path", "file", "address",
    ];

    public static string AppNameOf(string key) =>
        AgentAppCatalog.All.FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.OrdinalIgnoreCase))?.Name
        ?? key;

    /// <summary>规范化一个应用 key；认不出返回 null。</summary>
    public static string? NormalizeKey(string? key)
    {
        var clean = (key ?? string.Empty).Trim();
        if (clean.Length == 0) return null;
        return Keys.FirstOrDefault(k => string.Equals(k, clean, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly IReadOnlyDictionary<string, object?> EmptyCounts =
        new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>未打开的应用：IsOpen=false，Counts 为空。</summary>
    public static AgentAppSummary NotOpen(string key) => new(key, AppNameOf(key), false, EmptyCounts);

    /// <summary>
    /// 给本地命令 / 对话用的中文多行文本。未打开写「未打开」。
    /// </summary>
    public static string FormatForCommand(IReadOnlyList<AgentAppSummary> summaries)
    {
        if (summaries.Count == 0) return "没有可显示的应用状态。";

        var lines = new List<string>(summaries.Count + 1)
        {
            "各应用当前状态（只含数量与状态，不含姓名 / 学号 / 成绩 / 路径）：",
        };

        foreach (var summary in summaries)
        {
            lines.Add(FormatLine(summary));
        }

        return string.Join('\n', lines);
    }

    private static string FormatLine(AgentAppSummary summary)
    {
        if (!summary.IsOpen) return $"· {summary.AppName}：未打开";

        var parts = new List<string>();
        foreach (var (key, value) in summary.Counts)
        {
            parts.Add($"{key}={FormatValue(value)}");
        }

        var note = string.IsNullOrWhiteSpace(summary.Note) ? string.Empty : $"（{summary.Note}）";
        return parts.Count == 0
            ? $"· {summary.AppName}：已打开{note}"
            : $"· {summary.AppName}：{string.Join(" · ", parts)}{note}";
    }

    private static string FormatValue(object? value) => value switch
    {
        null => "—",
        bool b => b ? "是" : "否",
        int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
        long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        string s => s,
        _ => "—",
    };

    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>给模型工具回执用的载荷对象（字段名固定：count / apps / appKey / appName / isOpen / counts / note）。</summary>
    public static object BuildModelPayload(IReadOnlyList<AgentAppSummary> summaries) => new
    {
        count = summaries.Count,
        apps = summaries.Select(s => new
        {
            appKey = s.AppKey,
            appName = s.AppName,
            isOpen = s.IsOpen,
            counts = s.Counts,
            note = s.Note,
        }).ToArray(),
    };

    /// <summary>
    /// 给模型工具回执用的精简 JSON，按 <see cref="AgentContextBudget.DefaultMaxToolOutputCharsForModel"/> 截断；
    /// 截断后仍是合法 JSON（带 truncated / preview）。
    /// </summary>
    public static string FormatForModel(IReadOnlyList<AgentAppSummary> summaries)
    {
        var json = JsonSerializer.Serialize(BuildModelPayload(summaries), WireJson);
        const int maxChars = AgentContextBudget.DefaultMaxToolOutputCharsForModel;
        if (json.Length <= maxChars) return json;

        // 截断后的 preview 里引号等字符会被再次转义，所以先按上限留出余量，再按实际长度收一次。
        var budget = Math.Max(256, maxChars - 160);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var wrapped = JsonSerializer.Serialize(new
            {
                truncated = true,
                maxChars,
                originalLength = json.Length,
                preview = AgentContextBudget.TruncateText(json, budget),
            }, WireJson);
            if (wrapped.Length <= maxChars || budget <= 256) return wrapped;
            budget = Math.Max(256, budget - (wrapped.Length - maxChars) - 16);
        }

        return JsonSerializer.Serialize(new
        {
            truncated = true,
            maxChars,
            originalLength = json.Length,
            preview = AgentContextBudget.TruncateText(json, 256),
        }, WireJson);
    }

    /// <summary>
    /// 字段白名单校验：Counts 的值只允许 int / long / bool / string；string 只允许出现在白名单键上，
    /// 且不得含 PII 词根。供源码闸门测试与运行时防御共用。
    /// </summary>
    public static bool IsPiiFree(AgentAppSummary summary)
    {
        if (summary is null) return false;
        if (string.IsNullOrWhiteSpace(summary.AppKey)) return false;
        if (summary.Counts is null) return false;
        // Note 是自由文本：生产路径从不设置它，任何非空 Note 都按不合规拒绝，防止 PII 从注释口子外泄。
        if (!string.IsNullOrWhiteSpace(summary.Note)) return false;

        foreach (var (key, value) in summary.Counts)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            if (ForbiddenKeys.Contains(key.ToLowerInvariant())) return false;

            switch (value)
            {
                case null:
                case int:
                case long:
                case bool:
                    break;
                case string text:
                    if (!AllowedStringKeys.Contains(key)) return false;
                    // 固定目录 ID（view / templateId）：只要求是短标识符，不含路径分隔符。
                    if (FixedCatalogStringKeys.Contains(key))
                    {
                        if (text.Length > 64 || text.Contains('/') || text.Contains('\\') || text.Contains(':'))
                            return false;
                        break;
                    }
                    var lowerValue = text.ToLowerInvariant();
                    foreach (var token in ForbiddenValueTokens)
                    {
                        if (lowerValue.Contains(token, StringComparison.Ordinal)) return false;
                    }
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    /// <summary>运行时防御：只保留白名单合规的条目，不合规的整条丢弃。</summary>
    public static IReadOnlyList<AgentAppSummary> FilterPiiFree(IReadOnlyList<AgentAppSummary> summaries) =>
        summaries.Where(IsPiiFree).ToArray();

    /// <summary>给模型工具回执：先做白名单过滤，再格式化。</summary>
    public static string FormatForModelSafe(IReadOnlyList<AgentAppSummary> summaries) =>
        FormatForModel(FilterPiiFree(summaries));
}
