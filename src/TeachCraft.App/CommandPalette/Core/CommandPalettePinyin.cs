using System.Text;
using TinyPinyin;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 汉字 → 全拼与首字母。拼音只是检索增强：取不到读音的字原样保留，
/// 绝不让一条命令因为生僻字而在索引里消失。
///
/// 与辑册 / 归位用的是同一个 TinyPinyin 包（经由项目引用传递到本程序集），
/// 这里不再另引一份数据表。
/// </summary>
public static class CommandPalettePinyin
{
    /// <summary>全拼（无声调、无空格、小写），例如「归位」→「guiwei」。</summary>
    public static string Full(string? text)
    {
        var builder = new StringBuilder();
        if (string.IsNullOrEmpty(text)) return string.Empty;

        foreach (var c in text)
        {
            if (IsChinese(c))
            {
                builder.Append(Read(c));
            }
            else if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }

    /// <summary>拼音首字母（拉丁字母与数字原样小写保留），例如「归位 SeatGrid」→「gwseatgrid」。</summary>
    public static string Initials(string? text)
    {
        var builder = new StringBuilder();
        if (string.IsNullOrEmpty(text)) return string.Empty;

        foreach (var c in text)
        {
            if (IsChinese(c))
            {
                var pinyin = Read(c);
                if (pinyin.Length > 0) builder.Append(pinyin[0]);
            }
            else if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }

    /// <summary>是否落在 CJK 统一表意文字区（要翻拼音的字符）。</summary>
    public static bool IsChineseChar(char c) => c is >= '㐀' and <= '鿿';

    private static bool IsChinese(char c) => IsChineseChar(c);

    private static string Read(char c)
    {
        try
        {
            var pinyin = PinyinHelper.GetPinyin(c);
            return string.IsNullOrEmpty(pinyin)
                ? c.ToString().ToLowerInvariant()
                : pinyin.ToLowerInvariant();
        }
        catch
        {
            // 个别生僻字取不到读音：原样保留，标题本身仍可搜到。
            return c.ToString().ToLowerInvariant();
        }
    }
}
