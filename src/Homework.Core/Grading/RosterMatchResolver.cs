using System.Text;
using System.Text.RegularExpressions;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;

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

    /// <summary>
    /// 多班名单下的「先读班级 → 班内查找 → 若该班无此人再复读一次班级 → 仍无此人则全校查找」完整异步流程。
    /// 单班名单直接走 <see cref="Resolve"/>，绝不多花一次模型调用。
    /// </summary>
    public static async Task<RosterMatchDecision> ResolveWithClassPriorityAsync(
        IRosterMatchReader reader,
        SKBitmap crop,
        IReadOnlyList<HomeworkClass> classes,
        IReadOnlyList<HomeworkStudent> roster,
        Func<Guid, int> pagesOf,
        int expectedPagesPerStudent,
        CancellationToken token,
        RosterMatchReading? initialReading = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(crop);
        ArgumentNullException.ThrowIfNull(classes);
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(pagesOf);

        var first = initialReading ?? await reader.ReadAsync(crop, token).ConfigureAwait(false);
        if (classes.Count <= 1)
            return Resolve(first, roster, pagesOf, expectedPagesPerStudent);

        if (!NeedsClassReread(first, classes, roster, pagesOf, expectedPagesPerStudent))
            return ResolveByClassThenSchool(first, null, classes, roster, pagesOf, expectedPagesPerStudent);

        RosterMatchReading? reread = null;
        try
        {
            reread = await reader.ReadClassAsync(crop, first.ClassName, token).ConfigureAwait(false);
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
            // 复读班级单次失败时保留首轮读数并回退到全校查找，不中断整批也不丢掉已读到的姓名/学号。
            reread = null;
        }

        return ResolveByClassThenSchool(first, reread, classes, roster, pagesOf, expectedPagesPerStudent);
    }

    /// <summary>判断是否需要发起第二次「复读班级」请求：仅在多班名单、有姓名/学号读数且首轮班内未命中时为 true。</summary>
    public static bool NeedsClassReread(
        RosterMatchReading first,
        IReadOnlyList<HomeworkClass> classes,
        IReadOnlyList<HomeworkStudent> roster,
        Func<Guid, int> pagesOf,
        int expectedPagesPerStudent)
    {
        if (classes.Count <= 1) return false;
        if (NormalizeName(first.Name).Length == 0 &&
            NormalizeNumber(first.StudentNumber).Length == 0 &&
            string.IsNullOrWhiteSpace(first.ClassName))
            return false;

        var firstClass = MatchClass(first.ClassName, classes);
        if (firstClass is null)
            return true;

        var classRoster = roster.Where(s => s.ClassId == firstClass.Id).ToList();
        var classDecision = Resolve(first, classRoster, pagesOf, expectedPagesPerStudent);
        return classDecision.Status == RosterMatchStatus.Unmatched;
    }

    /// <summary>
    /// 纯同步双轮班级优先解析：先在首轮班级内查找；若该班无此人，再按复读班级查找；
    /// 仍无此人则在全校名单内查找，并保留透明的中文说明。
    /// </summary>
    public static RosterMatchDecision ResolveByClassThenSchool(
        RosterMatchReading first,
        RosterMatchReading? reread,
        IReadOnlyList<HomeworkClass> classes,
        IReadOnlyList<HomeworkStudent> roster,
        Func<Guid, int> pagesOf,
        int expectedPagesPerStudent)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(classes);
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(pagesOf);

        if (classes.Count <= 1)
            return Resolve(first, roster, pagesOf, expectedPagesPerStudent);

        var merged = MergeReadings(first, reread);
        var classNameById = classes.ToDictionary(c => c.Id, c => c.Name);
        var studentClassById = roster.ToDictionary(
            s => s.Id,
            s => classNameById.TryGetValue(s.ClassId, out var cn) ? cn : "未知班级");

        var firstClass = MatchClass(first.ClassName, classes);
        if (firstClass is not null)
        {
            var firstRoster = roster.Where(s => s.ClassId == firstClass.Id).ToList();
            var firstDecision = Resolve(first, firstRoster, pagesOf, expectedPagesPerStudent);
            if (firstDecision.Status != RosterMatchStatus.Unmatched)
                return AnnotateClassHit(firstDecision, firstClass.Name);
        }

        var secondClass = reread is not null ? MatchClass(reread.ClassName, classes) : null;
        if (secondClass is not null && secondClass.Id != firstClass?.Id)
        {
            var secondRoster = roster.Where(s => s.ClassId == secondClass.Id).ToList();
            var secondDecision = Resolve(merged, secondRoster, pagesOf, expectedPagesPerStudent);
            if (secondDecision.Status != RosterMatchStatus.Unmatched)
            {
                var prefix = firstClass is not null
                    ? $"原班「{firstClass.Name}」无此人，复读班级为「{secondClass.Name}」后命中。"
                    : $"复读识别为「{secondClass.Name}」后在该班命中。";
                return CombineReason(secondDecision, prefix);
            }
        }

        var schoolDecision = Resolve(merged, roster, pagesOf, expectedPagesPerStudent);
        if (firstClass is not null)
        {
            if (schoolDecision.StudentId is { } sid && studentClassById.TryGetValue(sid, out var actualClass))
                return CombineReason(schoolDecision, $"原班「{firstClass.Name}」无此人，复读班级后在全校名单命中「{actualClass}」。");

            if (schoolDecision.Status == RosterMatchStatus.Unmatched)
                return schoolDecision with { Reason = $"原班「{firstClass.Name}」无此人，复读班级后在全校名单中仍未找到；{schoolDecision.Reason}" };

            return CombineReason(schoolDecision, $"原班「{firstClass.Name}」无此人，已复读班级并转入全校名单查找。");
        }

        if (secondClass is not null)
        {
            if (schoolDecision.StudentId is { } sid && studentClassById.TryGetValue(sid, out var actualClass))
                return CombineReason(schoolDecision, $"复读班级「{secondClass.Name}」无此人，已在全校名单命中「{actualClass}」。");

            if (schoolDecision.Status == RosterMatchStatus.Unmatched)
                return schoolDecision with { Reason = $"复读班级「{secondClass.Name}」无此人，全校名单中仍未找到；{schoolDecision.Reason}" };

            return CombineReason(schoolDecision, $"复读班级「{secondClass.Name}」无此人，已转入全校名单查找。");
        }

        return schoolDecision.Status == RosterMatchStatus.Unmatched
            ? schoolDecision
            : CombineReason(schoolDecision, "未识别到唯一班级，已在全校名单中查找。");
    }

    private static RosterMatchReading MergeReadings(RosterMatchReading first, RosterMatchReading? reread)
    {
        if (reread is null) return first;
        return new RosterMatchReading(
            NormalizeName(first.Name).Length > 0 ? first.Name : reread.Name,
            NormalizeNumber(first.StudentNumber).Length > 0 ? first.StudentNumber : reread.StudentNumber,
            first.Confidence ?? reread.Confidence,
            first.Ambiguous && reread.Ambiguous,
            first.Reason ?? reread.Reason,
            first.Model,
            first.ReadAt,
            !string.IsNullOrWhiteSpace(reread.ClassName) ? reread.ClassName : first.ClassName);
    }

    private static RosterMatchDecision AnnotateClassHit(RosterMatchDecision decision, string className) =>
        decision.Status == RosterMatchStatus.Matched
            ? decision
            : decision with { Reason = $"[班级：{className}] {decision.Reason}" };

    private static RosterMatchDecision CombineReason(RosterMatchDecision decision, string prefix) =>
        string.IsNullOrWhiteSpace(decision.Reason)
            ? decision with { Reason = prefix }
            : decision with { Reason = $"{prefix} {decision.Reason}" };

    /// <summary>
    /// 把 AI 读到的班级文本匹配到名单里的唯一班级（兼容 九(1)班 / 初三一班 / 901 / 高一3班 / 2024级1班 / 1班 等）。
    /// 有歧义（命中 ≥2 个班级）一律返回 null，绝不猜班。
    /// </summary>
    public static HomeworkClass? MatchClass(string? rawClassName, IReadOnlyList<HomeworkClass> classes)
    {
        if (string.IsNullOrWhiteSpace(rawClassName) || classes.Count == 0) return null;
        var target = ParseClassKey(rawClassName);
        if (target.Compact.Length == 0 && target.ClassNo is null) return null;

        var parsed = classes.Select(c => (Class: c, Key: ParseClassKey(c.Name))).ToArray();

        if (target.Compact.Length > 0)
        {
            var exact = parsed.Where(p => string.Equals(p.Key.Compact, target.Compact, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1) return exact[0].Class;
            if (exact.Count > 1) return null;
        }

        if (target.Grade is not null && target.ClassNo is not null)
        {
            var byGradeAndNo = parsed
                .Where(p => p.Key.Grade == target.Grade && p.Key.ClassNo == target.ClassNo)
                .ToList();
            if (byGradeAndNo.Count == 1) return byGradeAndNo[0].Class;
            if (byGradeAndNo.Count > 1) return null;
        }

        if (target.Grade is null && target.ClassNo is not null)
        {
            var byNoOnly = parsed.Where(p => p.Key.ClassNo == target.ClassNo).ToList();
            if (byNoOnly.Count == 1) return byNoOnly[0].Class;
        }

        return null;
    }

    private sealed record ClassKey(int? Grade, int? ClassNo, string Compact);

    private static readonly Regex GradePrefixRegex = new(
        @"(?<cohort>20\d{2})\s*级[^\d]*(?<cno>\d{1,3})",
        RegexOptions.Compiled);

    private static readonly Regex GradeAndClassRegex = new(
        @"(?<grade>初一|初二|初三|高一|高二|高三|高\d|初\d|\d{1,2}\s*年级|\d{1,2}(?=[(\-]))[^\d]*(?<cno>\d{1,3})",
        RegexOptions.Compiled);

    private static readonly Regex CompactCodeRegex = new(
        @"^(?<grade>[1-9]|1[0-2])(?<cno>\d{2})$",
        RegexOptions.Compiled);

    private static readonly Regex ClassOnlyRegex = new(
        @"^(?<cno>\d{1,3})$",
        RegexOptions.Compiled);

    private static ClassKey ParseClassKey(string raw)
    {
        var s = NormalizeClassText(raw);
        if (s.Length == 0) return new(null, null, string.Empty);

        var cohortMatch = GradePrefixRegex.Match(s);
        if (cohortMatch.Success &&
            int.TryParse(cohortMatch.Groups["cohort"].Value, out var cohort) &&
            int.TryParse(cohortMatch.Groups["cno"].Value, out var cohortClassNo))
        {
            return new(cohort, cohortClassNo, $"{cohort}级{cohortClassNo}");
        }

        var codeMatch = CompactCodeRegex.Match(s);
        if (codeMatch.Success &&
            int.TryParse(codeMatch.Groups["grade"].Value, out var codeGrade) &&
            int.TryParse(codeMatch.Groups["cno"].Value, out var codeClassNo) &&
            codeClassNo > 0)
        {
            return new(codeGrade, codeClassNo, $"{codeGrade}-{codeClassNo}");
        }

        var gcMatch = GradeAndClassRegex.Match(s);
        if (gcMatch.Success &&
            ParseGradeToken(gcMatch.Groups["grade"].Value) is { } grade &&
            int.TryParse(gcMatch.Groups["cno"].Value, out var classNo) &&
            classNo > 0)
        {
            return new(grade, classNo, $"{grade}-{classNo}");
        }

        // 处理 "九1班"（已归一成 "91班" → "91"）之类的两位数简称？仅在带「班」且 2 位以内避免混淆：不猜 91 是 9-1 还是 91 班！
        var digitsOnly = s.Replace("(", string.Empty, StringComparison.Ordinal)
            .Replace(")", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);
        var onlyMatch = ClassOnlyRegex.Match(digitsOnly);
        if (onlyMatch.Success && int.TryParse(onlyMatch.Groups["cno"].Value, out var onlyNo) && onlyNo > 0)
            return new(null, onlyNo, s);

        return new(null, null, s);
    }

    private static int? ParseGradeToken(string token)
    {
        var t = token.Replace(" ", string.Empty, StringComparison.Ordinal);
        return t switch
        {
            "初一" or "初1" => 7,
            "初二" or "初2" => 8,
            "初三" or "初3" => 9,
            "高一" or "高1" => 10,
            "高二" or "高2" => 11,
            "高三" or "高3" => 12,
            _ when t.EndsWith("年级", StringComparison.Ordinal) && int.TryParse(t[..^2], out var n) && n is >= 1 and <= 12 => n,
            _ when int.TryParse(t, out var g) && g is >= 1 and <= 12 => g,
            _ => null,
        };
    }

    private static string NormalizeClassText(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (char.IsWhiteSpace(ch)) continue;
            // 全角数字 / 括号转半角
            var c = ch switch
            {
                >= '０' and <= '９' => (char)(ch - '０' + '0'),
                '（' => '(',
                '）' => ')',
                '－' or '—' or '–' => '-',
                '?' or '？' => '\0',
                _ => ch,
            };
            if (c != '\0') sb.Append(c);
        }

        var text = sb.ToString();
        if (text.EndsWith("班级", StringComparison.Ordinal)) text = text[..^2];
        else if (text.EndsWith("班", StringComparison.Ordinal)) text = text[..^1];

        // 把独立汉字年级/班号转为阿拉伯数字（保留初一/高二等词义供 ParseGradeToken 精确识别）。
        text = text.Replace("年级", "年级", StringComparison.Ordinal);
        text = ReplaceChineseNumerals(text);
        return text;
    }

    private static string ReplaceChineseNumerals(string input)
    {
        if (input.Length == 0) return input;
        var result = new StringBuilder(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            // 保留 "初一/初二/初三/高一/高二/高三" 前缀原样，避免破坏学段区分。
            if (i > 0 && input[i - 1] is '初' or '高' && ch is '一' or '二' or '三')
            {
                result.Append(ch);
                continue;
            }

            if (IsChineseDigit(ch) || ch == '十')
            {
                var start = i;
                while (i < input.Length && (IsChineseDigit(input[i]) || input[i] == '十'))
                    i++;
                var num = ParseChineseNumber(input[start..i]);
                result.Append(num.HasValue ? num.Value.ToString() : input[start..i]);
                i--;
                continue;
            }

            result.Append(ch);
        }
        return result.ToString();
    }

    private static bool IsChineseDigit(char c) => c is '零' or '〇' or '一' or '二' or '两' or '三' or '四' or '五' or '六' or '七' or '八' or '九';

    private static int? ParseChineseNumber(string s)
    {
        if (s.Length == 0) return null;
        if (s == "十") return 10;
        var total = 0;
        var current = 0;
        foreach (var ch in s)
        {
            if (ch == '十')
            {
                total += (current == 0 ? 1 : current) * 10;
                current = 0;
            }
            else
            {
                var d = ch switch
                {
                    '零' or '〇' => 0,
                    '一' => 1,
                    '二' or '两' => 2,
                    '三' => 3,
                    '四' => 4,
                    '五' => 5,
                    '六' => 6,
                    '七' => 7,
                    '八' => 8,
                    '九' => 9,
                    _ => -1,
                };
                if (d < 0) return null;
                current = current * 10 + d;
            }
        }
        return total + current;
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
