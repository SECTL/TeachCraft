using System.Text;

namespace Homework.App.Agent;

public enum MarkdownColumnAlignment
{
    Left,
    Center,
    Right,
}

public sealed record MarkdownSpan(
    string Text,
    bool Bold = false,
    bool Italic = false,
    bool Code = false,
    bool Strike = false,
    string? LinkUrl = null);

public sealed record MarkdownListItem(
    int IndentLevel,
    bool? IsChecked,
    string Marker,
    IReadOnlyList<MarkdownSpan> Inlines);

public abstract record MarkdownBlock;

public sealed record MarkdownHeadingBlock(int Level, IReadOnlyList<MarkdownSpan> Inlines) : MarkdownBlock;

public sealed record MarkdownParagraphBlock(IReadOnlyList<MarkdownSpan> Inlines) : MarkdownBlock;

public sealed record MarkdownListBlock(bool Ordered, IReadOnlyList<MarkdownListItem> Items) : MarkdownBlock;

public sealed record MarkdownCodeBlock(string Language, string Code) : MarkdownBlock;

public sealed record MarkdownQuoteBlock(string? CalloutKind, IReadOnlyList<MarkdownBlock> Children) : MarkdownBlock;

public sealed record MarkdownTableBlock(
    IReadOnlyList<IReadOnlyList<MarkdownSpan>> Headers,
    IReadOnlyList<MarkdownColumnAlignment> Alignments,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<MarkdownSpan>>> Rows) : MarkdownBlock;

public sealed record MarkdownRuleBlock : MarkdownBlock;

/// <summary>
/// 面向对话窗口的轻量级 GitHub 风格 Markdown 解析器（无第三方依赖）：
/// 支持标题、段落、行内加粗/斜体/删除线/代码/链接、多级有序/无序/复选列表、
/// 围栏代码块、引用/提示框以及对齐表格。
/// </summary>
public static class MarkdownParser
{
    public static IReadOnlyList<MarkdownBlock> Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return Array.Empty<MarkdownBlock>();

        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        return ParseLines(lines, 0, lines.Length);
    }

    private static List<MarkdownBlock> ParseLines(string[] lines, int start, int end)
    {
        var blocks = new List<MarkdownBlock>();
        var i = start;

        while (i < end)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                i++;
                continue;
            }

            if (TryParseFenceStart(trimmed, out var fenceChar, out var fenceLen, out var lang))
            {
                i++;
                var codeLines = new List<string>();
                while (i < end)
                {
                    var innerTrim = lines[i].Trim();
                    if (IsFenceEnd(innerTrim, fenceChar, fenceLen))
                    {
                        i++;
                        break;
                    }
                    codeLines.Add(lines[i]);
                    i++;
                }
                blocks.Add(new MarkdownCodeBlock(lang, string.Join("\n", codeLines)));
                continue;
            }

            if (IsHorizontalRule(trimmed))
            {
                blocks.Add(new MarkdownRuleBlock());
                i++;
                continue;
            }

            if (TryParseHeading(trimmed, out var level, out var headingText))
            {
                blocks.Add(new MarkdownHeadingBlock(level, ParseInlines(headingText)));
                i++;
                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                var quoteLines = new List<string>();
                while (i < end && lines[i].TrimStart().StartsWith('>'))
                {
                    var q = lines[i].TrimStart()[1..];
                    if (q.StartsWith(' ')) q = q[1..];
                    quoteLines.Add(q);
                    i++;
                }

                string? calloutKind = null;
                if (quoteLines.Count > 0 && TryParseCalloutPrefix(quoteLines[0], out var kind, out var rest))
                {
                    calloutKind = kind;
                    if (string.IsNullOrWhiteSpace(rest))
                        quoteLines.RemoveAt(0);
                    else
                        quoteLines[0] = rest;
                }

                var children = ParseLines(quoteLines.ToArray(), 0, quoteLines.Count);
                blocks.Add(new MarkdownQuoteBlock(calloutKind, children));
                continue;
            }

            if (i + 1 < end &&
                IsTableHeaderCandidate(trimmed) &&
                TryParseTableSeparator(lines[i + 1].Trim(), out var alignments))
            {
                var headersRaw = SplitTableRow(trimmed);
                while (alignments.Count < headersRaw.Count) alignments.Add(MarkdownColumnAlignment.Left);
                if (alignments.Count > headersRaw.Count) alignments = alignments.Take(headersRaw.Count).ToList();

                var headerCells = headersRaw.Select(ParseInlines).ToList<IReadOnlyList<MarkdownSpan>>();
                i += 2;

                var rows = new List<IReadOnlyList<IReadOnlyList<MarkdownSpan>>>();
                while (i < end)
                {
                    var rowTrim = lines[i].Trim();
                    if (string.IsNullOrEmpty(rowTrim) || !rowTrim.Contains('|'))
                        break;
                    var rawCells = SplitTableRow(rowTrim);
                    var normalized = new List<IReadOnlyList<MarkdownSpan>>(headerCells.Count);
                    for (var c = 0; c < headerCells.Count; c++)
                        normalized.Add(c < rawCells.Count ? ParseInlines(rawCells[c]) : Array.Empty<MarkdownSpan>());
                    rows.Add(normalized);
                    i++;
                }

                blocks.Add(new MarkdownTableBlock(headerCells, alignments, rows));
                continue;
            }

            if (TryParseListLine(line, out var ordered, out _, out _, out _))
            {
                var items = new List<MarkdownListItem>();
                while (i < end && TryParseListLine(lines[i], out var itemOrdered, out var indent, out var marker, out var body))
                {
                    if (items.Count > 0 && indent == 0 && itemOrdered != ordered)
                        break;

                    bool? isChecked = null;
                    if (body.StartsWith("[ ] ", StringComparison.Ordinal))
                    {
                        isChecked = false;
                        body = body[4..];
                    }
                    else if (body.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase))
                    {
                        isChecked = true;
                        body = body[4..];
                    }

                    var bodyBuf = new StringBuilder(body);
                    i++;
                    while (i < end && !string.IsNullOrWhiteSpace(lines[i]))
                    {
                        var next = lines[i];
                        var nextTrim = next.Trim();
                        if (TryParseListLine(next, out _, out _, out _, out _) ||
                            TryParseHeading(nextTrim, out _, out _) ||
                            TryParseFenceStart(nextTrim, out _, out _, out _) ||
                            nextTrim.StartsWith('>') ||
                            IsHorizontalRule(nextTrim))
                        {
                            break;
                        }
                        bodyBuf.Append(' ').Append(nextTrim);
                        i++;
                    }

                    items.Add(new MarkdownListItem(indent, isChecked, marker, ParseInlines(bodyBuf.ToString())));
                }

                blocks.Add(new MarkdownListBlock(ordered, items));
                continue;
            }

            var paraLines = new List<string> { line.TrimEnd() };
            i++;
            while (i < end)
            {
                var next = lines[i];
                var nextTrim = next.Trim();
                if (string.IsNullOrEmpty(nextTrim) ||
                    TryParseFenceStart(nextTrim, out _, out _, out _) ||
                    TryParseHeading(nextTrim, out _, out _) ||
                    nextTrim.StartsWith('>') ||
                    IsHorizontalRule(nextTrim) ||
                    TryParseListLine(next, out _, out _, out _, out _))
                {
                    break;
                }
                if (i + 1 < end && IsTableHeaderCandidate(nextTrim) && TryParseTableSeparator(lines[i + 1].Trim(), out _))
                    break;

                paraLines.Add(nextTrim);
                i++;
            }

            var joined = JoinParagraphLines(paraLines);
            blocks.Add(new MarkdownParagraphBlock(ParseInlines(joined)));
        }

        return blocks;
    }

    public static IReadOnlyList<MarkdownSpan> ParseInlines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<MarkdownSpan>();

        var result = new List<MarkdownSpan>();
        ParseInlineSegment(text, 0, text.Length, bold: false, italic: false, strike: false, result);
        return result;
    }

    private static void ParseInlineSegment(
        string text, int start, int end, bool bold, bool italic, bool strike, List<MarkdownSpan> output)
    {
        var plain = new StringBuilder();
        void FlushPlain()
        {
            if (plain.Length == 0) return;
            output.Add(new MarkdownSpan(plain.ToString(), bold, italic, Code: false, Strike: strike));
            plain.Clear();
        }

        var i = start;
        while (i < end)
        {
            var ch = text[i];

            if (ch == '\\' && i + 1 < end && IsEscapablePunctuation(text[i + 1]))
            {
                plain.Append(text[i + 1]);
                i += 2;
                continue;
            }

            if (ch == '`')
            {
                var tickCount = CountRun(text, i, end, '`');
                var closeIdx = FindClosingTicks(text, i + tickCount, end, tickCount);
                if (closeIdx >= 0)
                {
                    FlushPlain();
                    var code = text[(i + tickCount)..closeIdx].Trim();
                    output.Add(new MarkdownSpan(code, Bold: bold, Italic: italic, Code: true, Strike: strike));
                    i = closeIdx + tickCount;
                    continue;
                }
            }

            if (ch == '[')
            {
                if (TryReadLink(text, i, end, out var label, out var url, out var nextPos))
                {
                    FlushPlain();
                    output.Add(new MarkdownSpan(label, Bold: bold, Italic: italic, Code: false, Strike: strike, LinkUrl: url));
                    i = nextPos;
                    continue;
                }
            }

            if (i + 1 < end && ((ch == '*' && text[i + 1] == '*') || (ch == '_' && text[i + 1] == '_')))
            {
                var marker = ch == '*' ? "**" : "__";
                var closeIdx = text.IndexOf(marker, i + 2, end - (i + 2), StringComparison.Ordinal);
                if (closeIdx > i + 2)
                {
                    FlushPlain();
                    ParseInlineSegment(text, i + 2, closeIdx, bold: true, italic: italic, strike: strike, output);
                    i = closeIdx + 2;
                    continue;
                }
            }

            if (i + 1 < end && ch == '~' && text[i + 1] == '~')
            {
                var closeIdx = text.IndexOf("~~", i + 2, end - (i + 2), StringComparison.Ordinal);
                if (closeIdx > i + 2)
                {
                    FlushPlain();
                    ParseInlineSegment(text, i + 2, closeIdx, bold: bold, italic: italic, strike: true, output);
                    i = closeIdx + 2;
                    continue;
                }
            }

            if (ch == '*' || (ch == '_' && !IsWordCharBefore(text, i)))
            {
                var closeIdx = FindClosingSingleEmphasis(text, i + 1, end, ch);
                if (closeIdx > i + 1)
                {
                    FlushPlain();
                    ParseInlineSegment(text, i + 1, closeIdx, bold: bold, italic: true, strike: strike, output);
                    i = closeIdx + 1;
                    continue;
                }
            }

            plain.Append(ch);
            i++;
        }

        FlushPlain();
    }

    private static string JoinParagraphLines(List<string> paraLines)
    {
        if (paraLines.Count == 1) return paraLines[0];
        var sb = new StringBuilder();
        for (var i = 0; i < paraLines.Count; i++)
        {
            var line = paraLines[i];
            var hardBreak = line.EndsWith("  ", StringComparison.Ordinal);
            sb.Append(hardBreak ? line.TrimEnd() : line);
            if (i + 1 < paraLines.Count)
                sb.Append('\n');
        }
        return sb.ToString();
    }

    private static bool TryParseFenceStart(string trimmed, out char fenceChar, out int fenceLen, out string language)
    {
        fenceChar = '\0';
        fenceLen = 0;
        language = string.Empty;
        if (trimmed.Length < 3) return false;
        var first = trimmed[0];
        if (first != '`' && first != '~') return false;

        var count = CountRun(trimmed, 0, trimmed.Length, first);
        if (count < 3) return false;

        var info = trimmed[count..].Trim();
        if (first == '`' && info.Contains('`')) return false;

        fenceChar = first;
        fenceLen = count;
        language = info.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return true;
    }

    private static bool IsFenceEnd(string trimmed, char fenceChar, int minLen)
    {
        if (trimmed.Length < minLen || trimmed[0] != fenceChar) return false;
        var count = CountRun(trimmed, 0, trimmed.Length, fenceChar);
        return count >= minLen && count == trimmed.Length;
    }

    private static bool TryParseHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        if (!trimmed.StartsWith('#')) return false;
        var hashes = CountRun(trimmed, 0, trimmed.Length, '#');
        if (hashes is < 1 or > 6) return false;
        if (hashes >= trimmed.Length || trimmed[hashes] != ' ') return false;
        level = hashes;
        text = trimmed[(hashes + 1)..].Trim().TrimEnd('#').Trim();
        return text.Length > 0;
    }

    private static bool IsHorizontalRule(string trimmed)
    {
        if (trimmed.Length < 3) return false;
        var clean = trimmed.Replace(" ", "", StringComparison.Ordinal);
        if (clean.Length < 3) return false;
        var ch = clean[0];
        return (ch == '-' || ch == '*' || ch == '_') && clean.All(c => c == ch);
    }

    private static bool TryParseCalloutPrefix(string firstLine, out string kind, out string remainder)
    {
        kind = string.Empty;
        remainder = firstLine;
        var trimmed = firstLine.TrimStart();
        if (!trimmed.StartsWith("[!", StringComparison.Ordinal)) return false;
        var close = trimmed.IndexOf(']');
        if (close <= 2) return false;
        var tag = trimmed[2..close].Trim().ToUpperInvariant();
        if (tag is not ("NOTE" or "TIP" or "IMPORTANT" or "WARNING" or "CAUTION")) return false;
        kind = tag;
        remainder = trimmed[(close + 1)..].TrimStart();
        return true;
    }

    private static bool IsTableHeaderCandidate(string trimmed) => trimmed.Contains('|');

    private static bool TryParseTableSeparator(string trimmed, out List<MarkdownColumnAlignment> alignments)
    {
        alignments = [];
        if (!trimmed.Contains('|') || !trimmed.Contains('-')) return false;
        var cells = SplitTableRow(trimmed);
        if (cells.Count == 0) return false;

        foreach (var rawCell in cells)
        {
            var c = rawCell.Trim();
            if (c.Length < 2) return false;
            var left = c.StartsWith(':');
            var right = c.EndsWith(':');
            var core = c.Trim(':');
            if (core.Length < 2 || !core.All(ch => ch == '-')) return false;

            alignments.Add((left, right) switch
            {
                (true, true) => MarkdownColumnAlignment.Center,
                (false, true) => MarkdownColumnAlignment.Right,
                _ => MarkdownColumnAlignment.Left,
            });
        }

        return alignments.Count > 0;
    }

    private static List<string> SplitTableRow(string row)
    {
        var work = row.Trim();
        if (work.StartsWith('|')) work = work[1..];
        if (work.EndsWith('|') && !work.EndsWith(@"\|", StringComparison.Ordinal))
            work = work[..^1];

        var cells = new List<string>();
        var current = new StringBuilder();
        var inTicks = false;
        for (var i = 0; i < work.Length; i++)
        {
            var ch = work[i];
            if (ch == '\\' && i + 1 < work.Length && work[i + 1] == '|')
            {
                current.Append('|');
                i++;
                continue;
            }
            if (ch == '`') inTicks = !inTicks;
            if (ch == '|' && !inTicks)
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }
            current.Append(ch);
        }
        cells.Add(current.ToString().Trim());
        return cells;
    }

    private static bool TryParseListLine(
        string line, out bool ordered, out int indentLevel, out string marker, out string body)
    {
        ordered = false;
        indentLevel = 0;
        marker = string.Empty;
        body = string.Empty;

        var leadingSpaces = 0;
        while (leadingSpaces < line.Length && line[leadingSpaces] == ' ')
            leadingSpaces++;
        if (leadingSpaces < line.Length && line[leadingSpaces] == '\t')
            leadingSpaces += 2;
        indentLevel = leadingSpaces / 2;

        var rest = line.TrimStart();
        if (rest.Length >= 2 && (rest[0] == '-' || rest[0] == '*' || rest[0] == '+') && rest[1] == ' ')
        {
            ordered = false;
            marker = "•";
            body = rest[2..].TrimStart();
            return true;
        }

        var digitEnd = 0;
        while (digitEnd < rest.Length && char.IsDigit(rest[digitEnd]))
            digitEnd++;
        if (digitEnd > 0 && digitEnd + 1 < rest.Length &&
            (rest[digitEnd] == '.' || rest[digitEnd] == ')') &&
            rest[digitEnd + 1] == ' ')
        {
            ordered = true;
            marker = rest[..digitEnd] + ".";
            body = rest[(digitEnd + 2)..].TrimStart();
            return true;
        }

        return false;
    }

    private static int CountRun(string s, int index, int end, char ch)
    {
        var n = 0;
        while (index + n < end && s[index + n] == ch) n++;
        return n;
    }

    private static int FindClosingTicks(string s, int start, int end, int tickCount)
    {
        var i = start;
        while (i < end)
        {
            if (s[i] == '`')
            {
                var run = CountRun(s, i, end, '`');
                if (run == tickCount) return i;
                i += run;
                continue;
            }
            i++;
        }
        return -1;
    }

    private static bool TryReadLink(
        string s, int start, int end, out string label, out string url, out int nextPos)
    {
        label = string.Empty;
        url = string.Empty;
        nextPos = start;

        var closeBracket = s.IndexOf(']', start + 1, end - (start + 1));
        if (closeBracket <= start + 1 || closeBracket + 1 >= end || s[closeBracket + 1] != '(')
            return false;

        var closeParen = s.IndexOf(')', closeBracket + 2, end - (closeBracket + 2));
        if (closeParen <= closeBracket + 2)
            return false;

        label = s[(start + 1)..closeBracket];
        url = s[(closeBracket + 2)..closeParen].Trim();
        nextPos = closeParen + 1;
        return !string.IsNullOrWhiteSpace(url);
    }

    private static int FindClosingSingleEmphasis(string s, int start, int end, char marker)
    {
        for (var i = start; i < end; i++)
        {
            if (s[i] != marker) continue;
            if (i + 1 < end && s[i + 1] == marker) { i++; continue; }
            if (marker == '_' && i + 1 < end && char.IsLetterOrDigit(s[i + 1])) continue;
            if (s[i - 1] == ' ') continue;
            return i;
        }
        return -1;
    }

    private static bool IsWordCharBefore(string s, int index) =>
        index > 0 && (char.IsLetterOrDigit(s[index - 1]) || s[index - 1] == '_');

    private static bool IsEscapablePunctuation(char c) =>
        c is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '(' or ')' or '#' or '+' or '-' or '.' or '!' or '|';
}
