using System;
using System.Text;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 查询与检索面的统一规范化。标题与查询走同一套规则，
/// 否则「全角输入的 PDF」永远匹配不到半角写的标题。
///
/// 规则（顺序固定）：
/// 1. NFKC：全角字母数字标点折成半角，IME 全角空格折成普通空格；
/// 2. 转小写（不随系统区域设置）；
/// 3. 连续空白折成一个空格并去掉首尾空白；
/// 4. 分隔符（· ・ — - / 空格）一律折成空格，检索面与查询都折，
///    这样「归位 · SeatGrid」既能按「归位 seatgrid」也能按「归位·seatgrid」命中。
/// </summary>
public static class CommandPaletteQuery
{
    private static readonly char[] Separators =
    {
        ' ', '\t', '\r', '\n', '　', '·', '・', '‧', '•',
        '-', '—', '–', '_', '/', '\\', ',', '，', '、', '。', '.',
    };

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var normalized = text.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(normalized.Length);
        var pendingSpace = false;

        foreach (var c in normalized)
        {
            if (Array.IndexOf(Separators, c) >= 0)
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    /// <summary>拆成必须全部命中的检索词（AND 语义）。</summary>
    public static string[] Tokenize(string? query)
    {
        var normalized = Normalize(query);
        if (normalized.Length == 0) return Array.Empty<string>();
        return normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }
}
