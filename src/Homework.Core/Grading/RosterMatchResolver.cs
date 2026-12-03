using System.Text;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace Homework.Core.Grading;

/// <summary>AI 名单匹配的落点：唯一命中、建议（待人工确认）、歧义、未命中、超应交页数。</summary>
public enum RosterMatchStatus
{
    Matched,
    Suggested,
    Ambiguous,
    Unmatched,
    OverCapacity,
}

/// <summary>
/// 一次名单匹配解析的结果。只有 Matched / Suggested 才带 StudentId；Suggested 必然 NeedsConfirmation=true。
/// 本记录不写匹配、不改批次，由调用方决定写入；Reason 面向老师、可读中文。
/// </summary>
public sealed record RosterMatchDecision(
    Guid? StudentId,
    RosterMatchStatus Status,
    bool NeedsConfirmation,
    string? Reason);

/// <summary>
/// 把 AI 读到的姓名 / 学号解析成唯一学生。规则固定、不猜、不静默占用名额：
/// <list type="number">
/// <item>姓名双侧去除空白与标点后 Ordinal 精确相等 → Matched（多人同名 → Ambiguous）；</item>
/// <item>学号双侧去前导零（全零归一为 "0"）后相等 → Matched（多人 → Ambiguous）；</item>
/// <item>模糊：读数姓名去掉空白与标点后长度 ≥2，且与某名学生的姓名共享 ≥2 个不同字符——</item>
/// <item>唯一候选 → Suggested（NeedsConfirmation=true，Reason 写明读到什么、与谁相同）；</item>
/// <item>多名候选 → Ambiguous 并列出候选姓名；0 名 → Unmatched。</item>
/// <item>任何候选者当前已匹配页数达到应交页数 → OverCapacity，不选中，写明原因。</item>
/// <item>姓名与学号都为空（含全 ? / 全标点）→ Unmatched，绝不抛错。</item>
/// </list>
/// </summary>
public static class RosterMatchResolver
{
    public static RosterMatchDecision Resolve(
        RosterMatchReading reading,
        IReadOnlyList<HomeworkStudent> roster,
        Func<Guid, int> pagesOf,
        int expectedPagesPerStudent)
    {
        ArgumentNullException.ThrowIfNull(reading);
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(pagesOf);

        var name = NormalizeName(reading.Name);
        var number = NormalizeNumber(reading.StudentNumber);
        var rawName = string.IsNullOrWhiteSpace(reading.Name) ? string.Empty : reading.Name.Trim();

        if (name.Length == 0 && number.Length == 0)
            return new(null, RosterMatchStatus.Unmatched, false, "AI 没有读到姓名或学号，请人工匹配。");

        if (name.Length > 0)
        {
            var exact = roster
                .Where(s => string.Equals(NormalizeName(s.Name), name, StringComparison.Ordinal))
                .ToList();
            if (exact.Count == 1)
                return Select(exact[0], pagesOf, expectedPagesPerStudent);
            if (exact.Count > 1)
                return new(null, RosterMatchStatus.Ambiguous, false,
                    $"AI 读到『{rawName}』，与多名学生同名（{Names(exact)}），无法确定归属，请人工匹配。");
        }

        if (number.Length > 0)
        {
            var exact = roster
                .Where(s => string.Equals(NormalizeNumber(s.Number), number, StringComparison.Ordinal))
                .ToList();
            if (exact.Count == 1)
                return Select(exact[0], pagesOf, expectedPagesPerStudent);
            if (exact.Count > 1)
                return new(null, RosterMatchStatus.Ambiguous, false,
                    $"AI 读到的学号与多名学生匹配（{Names(exact)}），无法确定归属，请人工匹配。");
        }

        if (name.Length >= 2)
        {
            var candidates = roster
                .Select(s => (Student: s, Shared: SharedDistinctChars(name, NormalizeName(s.Name))))
                .Where(pair => pair.Shared >= 2)
                .ToList();
            if (candidates.Count == 1)
            {
                var (student, shared) = candidates[0];
                var capacity = CheckCapacity(student, pagesOf, expectedPagesPerStudent);
                if (capacity is not null) return capacity;
                return new(student.Id, RosterMatchStatus.Suggested, true,
                    $"AI 读到『{rawName}』，与『{student.Name}』有 {shared} 字相同，请确认。");
            }
            if (candidates.Count > 1)
                return new(null, RosterMatchStatus.Ambiguous, false,
                    $"AI 读到『{rawName}』，与多名学生（{Names([.. candidates.Select(p => p.Student)])}）相近，无法确定归属，请人工匹配。");
        }

        return new(null, RosterMatchStatus.Unmatched, false,
            name.Length > 0
                ? $"名单中没有与『{rawName}』足够相近的学生，请人工匹配。"
                : $"AI 读到的学号 {reading.StudentNumber} 在名单中没有对应学生，请人工匹配。");
    }

    /// <summary>命中者页数未满即选中；已满则不自动占用，交人工处理。</summary>
    private static RosterMatchDecision Select(
        HomeworkStudent student, Func<Guid, int> pagesOf, int expectedPagesPerStudent) =>
        CheckCapacity(student, pagesOf, expectedPagesPerStudent)
        ?? new(student.Id, RosterMatchStatus.Matched, false, null);

    private static RosterMatchDecision? CheckCapacity(
        HomeworkStudent student, Func<Guid, int> pagesOf, int expectedPagesPerStudent)
    {
        if (pagesOf(student.Id) < expectedPagesPerStudent) return null;
        return new(null, RosterMatchStatus.OverCapacity, false,
            $"『{student.Name}』已匹配页数已达应交页数（{expectedPagesPerStudent} 页），不自动占用，请人工处理。");
    }

    /// <summary>姓名归一：去掉全部空白与标点（含看不清用的 ?），只留实字。</summary>
    private static string NormalizeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsPunctuation(ch)) continue;
            builder.Append(ch);
        }
        return builder.ToString();
    }

    /// <summary>学号归一：去两端空白，前导零用填涂识别的同一实现去（全零归一为 "0"）。</summary>
    private static string NormalizeNumber(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : FillInNumberResolver.StripLeadingZeros(value.Trim());

    private static int SharedDistinctChars(string left, string right)
    {
        var other = new HashSet<char>(right);
        var shared = new HashSet<char>();
        foreach (var ch in left)
            if (other.Contains(ch)) shared.Add(ch);
        return shared.Count;
    }

    private static string Names(IReadOnlyList<HomeworkStudent> students) =>
        string.Join("、", students.Select(s => $"『{s.Name}』"));
}
