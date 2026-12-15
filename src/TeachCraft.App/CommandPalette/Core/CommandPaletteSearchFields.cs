using System;
using System.Collections.Generic;
using System.Linq;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 一条命令预先算好的检索面。索引构建时算一次，查询时只做比较——
/// 40 来条命令每敲一个字都重算拼音既浪费，也容易让结果顺序抖动。
/// </summary>
public sealed class CommandPaletteSearchFields
{
    private CommandPaletteSearchFields(
        string title,
        string id,
        string subtitle,
        IReadOnlyList<string> keywords,
        string titlePinyinInitials,
        string titlePinyinFull,
        IReadOnlyList<string> keywordPinyinInitials,
        IReadOnlyList<string> keywordPinyinFull)
    {
        Title = title;
        Id = id;
        Subtitle = subtitle;
        Keywords = keywords;
        TitlePinyinInitials = titlePinyinInitials;
        TitlePinyinFull = titlePinyinFull;
        KeywordPinyinInitials = keywordPinyinInitials;
        KeywordPinyinFull = keywordPinyinFull;
        PinyinInitials = Join(titlePinyinInitials, keywordPinyinInitials);
        PinyinFull = Join(titlePinyinFull, keywordPinyinFull);
    }

    public string Title { get; }

    public string Id { get; }

    public string Subtitle { get; }

    public IReadOnlyList<string> Keywords { get; }

    /// <summary>标题与中文别名的首字母串（诊断与测试用；评分走下面分开的两组面）。</summary>
    public IReadOnlyList<string> PinyinInitials { get; }

    /// <summary>标题与中文别名的全拼串（诊断与测试用）。</summary>
    public IReadOnlyList<string> PinyinFull { get; }

    /// <summary>标题自己的拼音首字母串。</summary>
    public string TitlePinyinInitials { get; }

    /// <summary>标题自己的全拼串。</summary>
    public string TitlePinyinFull { get; }

    /// <summary>中文别名的拼音首字母串。</summary>
    public IReadOnlyList<string> KeywordPinyinInitials { get; }

    /// <summary>中文别名的全拼串。</summary>
    public IReadOnlyList<string> KeywordPinyinFull { get; }

    public static CommandPaletteSearchFields Build(CommandPaletteItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var keywords = item.Keywords
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(CommandPaletteQuery.Normalize)
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // 拼音面只取含汉字的片段：纯英文别名再翻一遍拼音没有意义。
        // 标题与别名分开存：搜「zx」时「织序」的标题首字母必须压过别处「智学网」「秩序册」的别名首字母。
        var chineseKeywords = item.Keywords
            .Where(k => k.Any(CommandPalettePinyin.IsChineseChar))
            .ToArray();

        var keywordInitials = chineseKeywords
            .Select(CommandPalettePinyin.Initials)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var keywordFull = chineseKeywords
            .Select(CommandPalettePinyin.Full)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new CommandPaletteSearchFields(
            CommandPaletteQuery.Normalize(item.Title),
            CommandPaletteQuery.Normalize(item.Id),
            CommandPaletteQuery.Normalize(item.Subtitle),
            keywords,
            CommandPalettePinyin.Initials(item.Title),
            CommandPalettePinyin.Full(item.Title),
            keywordInitials,
            keywordFull);
    }

    private static IReadOnlyList<string> Join(string title, IReadOnlyList<string> keywords)
    {
        var all = new List<string>();
        if (title.Length > 0) all.Add(title);
        all.AddRange(keywords);
        return all;
    }
}
