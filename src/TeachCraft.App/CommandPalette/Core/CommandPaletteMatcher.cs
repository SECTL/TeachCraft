using System;
using System.Collections.Generic;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 匹配评分。纯函数：同一条命令与同一个查询永远得到同一个分数。
///
/// 分数段按「命中面」分档，同档内按命中方式（完全相等 &gt; 前缀 &gt; 子串 &gt; 模糊子序列）递减：
/// 标题 1000 / ID 950 / 别名 880 / 拼音首字母 840 / 拼音全拼 660 / 副标题 500 起。
/// 档差至少 20 分，是为了让「最近使用加分」（上限 40）只能在同档内改变次序，
/// 绝不能把「副标题里蹭到词」的命令顶到「标题命中」前面。
///
/// 多个检索词是 AND 语义：每个词都要命中，总分是各词最高分之和；任一词落空即整体不命中。
/// </summary>
public static class CommandPaletteMatcher
{
    /// <summary>完全不命中的分数。</summary>
    public const int NoMatch = 0;

    /// <summary>
    /// 整条查询与标题逐字相等时的加分：标题就是这个的命令必须排第一，
    /// 连「ID 末段正好是查询」的加分（<see cref="IdTailQueryBonus"/>）也压不过它。
    /// </summary>
    public const int TitleWholeQueryBonus = 200;

    /// <summary>整条查询原样出现在 ID 里时的加分：搜「word-pdf」不能先看到「pdf-word」。</summary>
    public const int IdContiguousQueryBonus = 30;

    /// <summary>
    /// 整条查询正好是 ID 的末段（<c>images-pdf</c>、<c>seatgrid</c>、<c>lock-now</c>）时的加分：
    /// 老师照着 ID 敲，就该精确命中那一条，而不是被另一条标题以「PDF」开头的命令抢走。
    /// </summary>
    public const int IdTailQueryBonus = 120;

    private const int TitleExact = 1000;
    private const int TitlePrefix = 900;
    private const int TitleSubstring = 800;
    private const int TitleSubsequence = 620;

    private const int IdExact = 950;
    private const int IdPrefix = 850;
    private const int IdSubstring = 720;

    private const int KeywordExact = 880;
    private const int KeywordPrefix = 780;
    private const int KeywordSubstring = 700;
    private const int KeywordSubsequence = 560;

    // 标题自己的拼音高于别名里的拼音：同是「zx」，
    // 「织序」的标题首字母必须排在「智学网」「秩序册」这些别名首字母前面。
    private const int TitleInitialsExact = 840;
    private const int TitleInitialsPrefix = 760;
    private const int TitleInitialsSubstring = 660;

    private const int KeywordInitialsExact = 800;
    private const int KeywordInitialsPrefix = 700;
    private const int KeywordInitialsSubstring = 620;

    private const int TitleFullPrefix = 620;
    private const int TitleFullSubstring = 560;

    private const int KeywordFullPrefix = 580;
    private const int KeywordFullSubstring = 520;

    private const int SubtitlePrefix = 480;
    private const int SubtitleSubstring = 460;

    /// <summary>模糊子序列每跨过一个字符扣的分。</summary>
    private const int GapPenalty = 8;

    /// <summary>模糊子序列允许的最大跨度：太散的结果是噪音，不是命中。</summary>
    private const int MaxSubsequenceGaps = 12;

    /// <summary>
    /// 整条命令的得分；<see cref="NoMatch"/> 表示不命中。
    /// 空查询由调用方处理（空查询等于「全部列出」），这里返回 <see cref="NoMatch"/>。
    /// </summary>
    public static int Score(CommandPaletteSearchFields fields, string? query)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var tokens = CommandPaletteQuery.Tokenize(query);
        if (tokens.Length == 0) return NoMatch;

        var total = 0;
        foreach (var token in tokens)
        {
            var best = ScoreToken(token, fields);
            if (best == NoMatch) return NoMatch;
            total += best;
        }

        // 「Word 转 PDF」与「PDF 转 Word」逐词得分一样（都是三个词全中），
        // 但老师打的是完整标题就该看到那条命令，而不是靠声明次序碰运气。
        var normalizedQuery = CommandPaletteQuery.Normalize(query);
        if (string.Equals(fields.Title, normalizedQuery, StringComparison.Ordinal))
            total += TitleWholeQueryBonus;
        if (fields.Id.Contains(normalizedQuery, StringComparison.Ordinal))
            total += IdContiguousQueryBonus;
        if (fields.Id.Length == normalizedQuery.Length || fields.Id.EndsWith(" " + normalizedQuery, StringComparison.Ordinal))
            total += IdTailQueryBonus;

        return total;
    }

    /// <summary>单个检索词在一条命令上的最高分。</summary>
    public static int ScoreToken(string token, CommandPaletteSearchFields fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (string.IsNullOrEmpty(token)) return NoMatch;

        var best = ScoreText(token, fields.Title, TitleExact, TitlePrefix, TitleSubstring, TitleSubsequence);
        best = Math.Max(best, ScoreText(token, fields.Id, IdExact, IdPrefix, IdSubstring, 0));

        foreach (var keyword in fields.Keywords)
            best = Math.Max(best, ScoreText(token, keyword, KeywordExact, KeywordPrefix, KeywordSubstring, KeywordSubsequence));

        best = Math.Max(best, ScoreText(
            token, fields.TitlePinyinInitials,
            TitleInitialsExact, TitleInitialsPrefix, TitleInitialsSubstring, 0));
        foreach (var initials in fields.KeywordPinyinInitials)
            best = Math.Max(best, ScoreText(
                token, initials,
                KeywordInitialsExact, KeywordInitialsPrefix, KeywordInitialsSubstring, 0));

        // 全拼与副标题不单独设「完全相等」档：整条命令的标题都撞不上的精确匹配，
        // 在这两个面上等同前缀命中，抬高了只会在拼音里制造假的第一名。
        best = Math.Max(best, ScoreText(
            token, fields.TitlePinyinFull, TitleFullPrefix, TitleFullPrefix, TitleFullSubstring, 0));
        foreach (var full in fields.KeywordPinyinFull)
            best = Math.Max(best, ScoreText(
                token, full, KeywordFullPrefix, KeywordFullPrefix, KeywordFullSubstring, 0));

        best = Math.Max(best, ScoreText(token, fields.Subtitle, SubtitlePrefix, SubtitlePrefix, SubtitleSubstring, 0));
        return best;
    }

    private static int ScoreText(string token, string haystack, int exact, int prefix, int substring, int subsequence)
    {
        if (string.IsNullOrEmpty(haystack)) return NoMatch;

        if (string.Equals(token, haystack, StringComparison.Ordinal)) return exact;
        if (haystack.StartsWith(token, StringComparison.Ordinal)) return prefix;
        if (haystack.Contains(token, StringComparison.Ordinal)) return substring;
        if (subsequence <= 0 || token.Length < 2) return NoMatch;

        var span = SubsequenceSpan(token, haystack);
        if (span < 0) return NoMatch;

        var gaps = span - token.Length;
        if (gaps > MaxSubsequenceGaps) return NoMatch;

        var score = subsequence - gaps * GapPenalty;
        return score > NoMatch ? score : NoMatch;
    }

    /// <summary>
    /// 检索词的字符按顺序出现在检索面里时，返回首尾跨度；不是子序列返回 -1。
    /// 用最左贪心：每个字符取最早能取到的位置，跨度最小，扣分最轻。
    /// </summary>
    private static int SubsequenceSpan(string token, string haystack)
    {
        var tokenIndex = 0;
        var first = -1;
        var last = -1;

        for (var i = 0; i < haystack.Length && tokenIndex < token.Length; i++)
        {
            if (haystack[i] != token[tokenIndex]) continue;
            if (first < 0) first = i;
            last = i;
            tokenIndex++;
        }

        return tokenIndex == token.Length ? last - first + 1 : -1;
    }
}
