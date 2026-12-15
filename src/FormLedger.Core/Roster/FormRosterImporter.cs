using FormLedger.Core.Models;
using SeatGrid.Core;
using SeatGrid.Core.Models;
using SeatGrid.Core.Roster;
using TeachCraft.Shared;

namespace FormLedger.Core.Roster;

/// <summary>名单导入结果：名单本身，加上需要让老师知道的提醒。</summary>
public sealed record FormRosterImportResult(FormRoster Roster, IReadOnlyList<string> Warnings);

/// <summary>
/// 名单进入制式的两条路：文件（xlsx / xls / csv，带不带表头都认）与粘贴文本。
/// 文件识别直接复用归位的 <see cref="RosterImporter"/>——同一套识别口径，
/// 归位认得出的名单制式一定也认得出，不在这里另写一份。
/// </summary>
public static class FormRosterImporter
{
    private static readonly string[] NameHeaders = ["姓名", "名字", "学生", "学生姓名", "name"];
    private static readonly string[] NumberHeaders = ["学号", "编号", "考号", "座号", "序号", "number", "no"];
    private static readonly string[] GenderHeaders = ["性别", "gender", "sex"];
    private static readonly string[] GroupHeaders = ["小组", "组别", "分组", "原小组", "原组", "group"];

    /// <summary>从文件导入。className 为空时用文件名（不含扩展名）当班级名。</summary>
    public static FormRosterImportResult ImportFile(string path, string? className = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FormLedgerException("找不到名单文件，请重新选择。");

        var extension = Path.GetExtension(path);
        if (!extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".xls", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".csv", StringComparison.OrdinalIgnoreCase))
            throw new FormLedgerException("名单文件只支持 .xlsx、.xls 和 .csv 格式。");

        RosterImportResult imported;
        try
        {
            imported = RosterImporter.Import(path);
        }
        catch (SeatGridException ex)
        {
            // 归位的报错文案已经是给老师看的中文，由 ErrorText 原样透传。
            var reason = ErrorText.Describe(ex, "读取这份名单");
            throw new FormLedgerException(reason, ex);
        }

        var students = imported.Students
            .Select(student => FormStudent.Create(
                student.Number,
                student.Name,
                student.Gender == Gender.Unknown ? string.Empty : student.GenderLabel,
                student.OriginalGroup))
            .ToArray();

        var name = string.IsNullOrWhiteSpace(className)
            ? Path.GetFileNameWithoutExtension(path)
            : className.Trim();

        var warnings = new List<string>(imported.Warnings);
        if (students.Length > 0 && students.All(student => student.Number.Length == 0))
        {
            warnings.Add("名单里没有识别到学号（可能没有学号列，或没有表头）。如需学号，请在第一行写上「学号」「姓名」等列名。");
        }

        return new FormRosterImportResult(new FormRoster(name, students, path), warnings);
    }

    /// <summary>
    /// 粘贴文本逐行解析。首行只要有一格写着「姓名」等表头就按表头取列；
    /// 否则按位置：1 列 = 姓名，2 列 = 学号 + 姓名（第二列是「男 / 女」时为 姓名 + 性别），
    /// 3 列 = 学号 + 姓名 + 性别或小组，4 列 = 学号 + 姓名 + 性别 + 小组。
    /// 只靠空格分隔时，只有首段像学号（带数字、不含汉字）才拆出学号，英文名里的空格不会被拆开。
    /// 姓名空的行跳过并记提醒。
    /// </summary>
    public static FormRosterImportResult ParseText(string? text, string? className = null)
    {
        var warnings = new List<string>();
        var students = new List<FormStudent>();
        if (string.IsNullOrWhiteSpace(text))
            return new FormRosterImportResult(
                new FormRoster(className?.Trim() ?? string.Empty, students), warnings);

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var map = (FormPasteMap?)null;
        var seenNumbers = new HashSet<string>(StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < lines.Length; index++)
        {
            var lineNumber = index + 1;
            var line = lines[index];
            var raw = RawSplit(line);
            if (raw.Count == 0) continue;

            if (map is null && LooksLikeHeader(raw))
            {
                map = MapHeader(raw);
                continue;
            }

            // 没有表头也没有分隔符的行按「学号 姓名 [性别]」合并。
            var parts = map is null && !HasDelimiter(line) ? MergeWhitespace(raw) : raw;

            string number;
            string name;
            string gender;
            string group;

            if (map is not null)
            {
                name = Pick(parts, map.Name);
                number = Pick(parts, map.Number);
                gender = NormalizeGender(Pick(parts, map.Gender));
                group = Pick(parts, map.Group);
            }
            else
            {
                switch (parts.Count)
                {
                    case 1:
                        number = string.Empty;
                        name = parts[0];
                        gender = string.Empty;
                        group = string.Empty;
                        break;
                    case 2:
                        if (IsGender(parts[1]))
                        {
                            number = string.Empty;
                            name = parts[0];
                            gender = NormalizeGender(parts[1]);
                            group = string.Empty;
                        }
                        else
                        {
                            number = parts[0];
                            name = parts[1];
                            gender = string.Empty;
                            group = string.Empty;
                        }

                        break;
                    case 3:
                        number = parts[0];
                        name = parts[1];
                        gender = IsGender(parts[2]) ? NormalizeGender(parts[2]) : string.Empty;
                        group = IsGender(parts[2]) ? string.Empty : parts[2];
                        break;
                    default:
                        number = parts[0];
                        name = parts[1];
                        gender = NormalizeGender(parts[2]);
                        group = parts[3];
                        break;
                }
            }

            if (name.Length == 0 || name.All(char.IsDigit) || IsGender(name))
            {
                warnings.Add($"第 {lineNumber} 行没有姓名，已跳过。");
                continue;
            }

            if (number.Length > 0 && !seenNumbers.Add(number))
                warnings.Add($"学号「{number}」重复（第 {lineNumber} 行），已全部保留，请核对。");
            if (!seenNames.Add(name))
                warnings.Add($"姓名「{name}」重复（第 {lineNumber} 行），已全部保留，可用学号区分。");

            students.Add(FormStudent.Create(number, name, gender, group));
        }

        if (students.Count == 0)
        {
            throw new FormLedgerException(warnings.Count > 0
                ? "没有解析到学生姓名：每一行都被跳过了。请每行写「学号 姓名」或「姓名」，也可以在第一行写上「学号」「姓名」等列名后再粘贴。"
                : "没有解析到学生姓名。请每行写一位学生，或直接从 Excel 复制姓名列。");
        }

        return new FormRosterImportResult(
            new FormRoster(className?.Trim() ?? string.Empty, students), warnings);
    }

    private static bool HasDelimiter(string line) =>
        line.Contains('\t') || line.Contains(',') || line.Contains('，');

    /// <summary>
    /// 按分隔符原样切分：制表符、逗号（含全角）优先；都没有时按空白切。
    /// 逗号切分保留空字段——「01,」这种缺姓名的行必须留着空位才能被记成错误。
    /// </summary>
    private static List<string> RawSplit(string line)
    {
        string[] raw;
        if (line.Contains('\t')) raw = line.Split('\t');
        else if (line.Contains(',') || line.Contains('，')) raw = line.Split([',', '，']);
        else raw = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        return raw.Select(part => part.Trim()).ToList();
    }

    /// <summary>
    /// 只靠空白分隔的行：首段像学号就拆出来，末尾是「男 / 女」就当性别，其余原样拼回姓名。
    /// 这样「01 苏晚晴」「01 Tom Smith」「Tom Smith」「苏晚晴 女」都落在正确的位置上。
    /// </summary>
    private static List<string> MergeWhitespace(List<string> tokens)
    {
        if (tokens.Count <= 1) return tokens;

        var index = 0;
        var number = string.Empty;
        if (IsNumberLike(tokens[0]))
        {
            number = tokens[0];
            index = 1;
        }

        var gender = string.Empty;
        if (tokens.Count - index >= 2 && IsGender(tokens[^1]))
        {
            gender = tokens[^1];
            tokens.RemoveAt(tokens.Count - 1);
        }

        var merged = new List<string>(3);
        if (number.Length > 0) merged.Add(number);
        merged.Add(string.Join(' ', tokens.Skip(index)));
        if (gender.Length > 0) merged.Add(gender);
        return merged;
    }

    /// <summary>
    /// 带数字的短串才像学号。只认 ASCII 字母数字——汉字是字母（char.IsLetter 为真），
    /// 不排除的话「2026级1班」会被当成学号。
    /// </summary>
    private static bool IsNumberLike(string value) =>
        value.Length > 0
        && value.Any(char.IsAsciiDigit)
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>
    /// 首行只要有一个单元格写着姓名表头，就按表头取列；其余列按名字认，认不出的列忽略。
    /// 不要求整行都是认识的表头——「序号,班级,姓名」这种带无关列的表头也必须认得，
    /// 否则后续行会把「八年级1班」当成姓名。
    /// </summary>
    private static bool LooksLikeHeader(IReadOnlyList<string> parts) =>
        parts.Any(part => NameHeaders.Contains(NormalizeHeader(part)));

    private static FormPasteMap MapHeader(IReadOnlyList<string> parts)
    {
        var map = new FormPasteMap();
        for (var i = 0; i < parts.Count; i++)
        {
            var normalized = NormalizeHeader(parts[i]);
            if (map.Name < 0 && NameHeaders.Contains(normalized)) map.Name = i;
            else if (map.Number < 0 && NumberHeaders.Contains(normalized)) map.Number = i;
            else if (map.Gender < 0 && GenderHeaders.Contains(normalized)) map.Gender = i;
            else if (map.Group < 0 && GroupHeaders.Contains(normalized)) map.Group = i;
        }

        return map;
    }

    private static string Pick(IReadOnlyList<string> parts, int index) =>
        index >= 0 && index < parts.Count ? parts[index] : string.Empty;

    private static string NormalizeHeader(string value) =>
        value.Trim().Replace(" ", string.Empty).Replace("　", string.Empty).ToLowerInvariant();

    private static bool IsGender(string value)
    {
        var normalized = NormalizeHeader(value);
        return normalized is "男" or "女" or "男生" or "女生";
    }

    private static string NormalizeGender(string value) =>
        IsGender(value) ? (NormalizeHeader(value).StartsWith("男", StringComparison.Ordinal) ? "男" : "女") : string.Empty;

    private sealed class FormPasteMap
    {
        public int Name { get; set; } = -1;
        public int Number { get; set; } = -1;
        public int Gender { get; set; } = -1;
        public int Group { get; set; } = -1;
    }
}
