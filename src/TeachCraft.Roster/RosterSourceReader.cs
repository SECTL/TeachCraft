using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ExcelDataReader;

namespace TeachCraft.Roster;

/// <summary>从文件或粘贴文本读出来的名单：条目 + 建议的名称 / 班级名 + 需要告诉老师的提醒。</summary>
public sealed record RosterSourceResult(
    string SuggestedName,
    string SuggestedClassName,
    IReadOnlyList<RosterEntry> Entries,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 把「Excel / CSV 文件」或「粘贴文本」读成名单库条目。
/// <para>
/// 口径与归位、制式的名单识别保持一致（同一套表头词表），但**学号一律按文本处理**：
/// 文本格原样保留，数字格套了 <c>00000</c> 这类补零格式时按格式补回前导零。
/// 重复姓名、名单顺序、原始班级名称都原样保留，不去重、不排序。
/// </para>
/// </summary>
public static class RosterSourceReader
{
    private const int MaxRows = 5000;
    private const int MaxColumns = 80;

    // 粘贴文本按「整格等于表头词」判定；文件按「包含中文表头词或整格等于英文表头词」判定。
    private static readonly string[] NameHeaders = ["姓名", "名字", "学生", "学生姓名", "名称", "name"];
    private static readonly string[] NumberHeaders = ["学号", "编号", "考号", "座号", "number", "no"];
    private static readonly string[] GenderHeaders = ["性别", "gender", "sex"];

    private static readonly string[] NameHeaderContains = ["姓名", "名字", "学生", "名称"];
    private static readonly string[] NameHeaderExact = ["name"];
    private static readonly string[] NumberHeaderContains = ["学号", "编号", "考号", "座号"];
    private static readonly string[] NumberHeaderExact = ["number", "no"];
    private static readonly string[] GenderHeaderContains = ["性别"];
    private static readonly string[] GenderHeaderExact = ["gender", "sex"];
    private static readonly string[] ClassHeaderContains = ["班级"];
    private static readonly string[] ClassHeaderExact = ["class"];

    /// <summary>读一份 xlsx / xls / csv 名单文件。</summary>
    public static RosterSourceResult ReadFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new RosterException("找不到名单文件，请重新选择。");

        var extension = Path.GetExtension(path);
        if (!extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".xls", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".csv", StringComparison.OrdinalIgnoreCase))
        {
            throw new RosterException("名单文件只支持 .xlsx、.xls 和 .csv 格式。");
        }

        List<List<string[]>> sheets;
        try
        {
            sheets = ReadSheets(path);
        }
        catch (RosterException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new RosterException("读取这份名单失败，请确认文件没有损坏、也没有被其他程序占用。", ex);
        }

        SheetParseResult? best = null;
        var bestScore = int.MinValue;
        foreach (var grid in sheets)
        {
            if (grid.Count == 0) continue;

            var parsed = ParseGrid(grid);
            if (parsed.Entries.Count == 0) continue;

            var score = parsed.Entries.Count * 10 + (parsed.HasHeader ? 5 : 0) + (parsed.HasGender ? 3 : 0);
            if (score > bestScore)
            {
                bestScore = score;
                best = parsed;
            }
        }

        if (best is null)
        {
            throw new RosterException(
                "没有在文件里找到学生姓名。请确认名单包含「姓名」列，或直接提供一列学生姓名。");
        }

        var fileName = Path.GetFileNameWithoutExtension(path);
        var warnings = new List<string>(best.Warnings);
        AppendDuplicateWarnings(best.Entries, warnings);

        return new RosterSourceResult(
            fileName,
            string.IsNullOrWhiteSpace(best.ClassName) ? fileName : best.ClassName,
            best.Entries,
            warnings);
    }

    /// <summary>
    /// 粘贴文本逐行解析。首行只要有一格写着「姓名」等表头就按表头取列；否则按位置：
    /// 1 列 = 姓名，2 列 = 学号 + 姓名（第二列是「男 / 女」时为 姓名 + 性别），
    /// 3 列 = 学号 + 姓名 + 性别或小组，4 列 = 学号 + 姓名 + 性别 + 小组。
    /// </summary>
    public static RosterSourceResult ReadText(string? text, string? className = null)
    {
        var warnings = new List<string>();
        var entries = new List<RosterEntry>();
        var cleanClass = className?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(text))
            return new RosterSourceResult(
                string.IsNullOrWhiteSpace(cleanClass) ? "粘贴的名单" : cleanClass,
                cleanClass,
                entries,
                warnings);

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        PasteMap? map = null;

        for (var index = 0; index < lines.Length; index++)
        {
            var lineNumber = index + 1;
            var raw = RawSplit(lines[index]);
            if (raw.Count == 0) continue;

            if (map is null && LooksLikeHeader(raw))
            {
                map = MapHeader(raw);
                continue;
            }

            var parts = map is null && !HasDelimiter(lines[index]) ? MergeWhitespace(raw) : raw;

            string number;
            string name;
            string gender;
            string group;

            if (map is not null)
            {
                name = Pick(parts, map.Name);
                number = Pick(parts, map.Number);
                gender = RosterEntry.NormalizeGender(Pick(parts, map.Gender));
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
                            gender = RosterEntry.NormalizeGender(parts[1]);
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
                        gender = IsGender(parts[2]) ? RosterEntry.NormalizeGender(parts[2]) : string.Empty;
                        group = IsGender(parts[2]) ? string.Empty : parts[2];
                        break;
                    default:
                        number = parts[0];
                        name = parts[1];
                        gender = RosterEntry.NormalizeGender(parts[2]);
                        group = parts[3];
                        break;
                }
            }

            var cleanName = CleanName(name);
            if (cleanName is null)
            {
                warnings.Add($"第 {lineNumber} 行没有姓名，已跳过。");
                continue;
            }

            entries.Add(new RosterEntry(cleanName, number.Trim(), gender, null, null, null, string.Empty, group.Trim()));
        }

        if (entries.Count == 0)
        {
            throw new RosterException(
                "没有解析到学生姓名。请每行写「学号 姓名」或「姓名」，也可以在第一行写上「学号」「姓名」等列名后再粘贴。");
        }

        AppendDuplicateWarnings(entries, warnings);

        return new RosterSourceResult(
            string.IsNullOrWhiteSpace(cleanClass) ? "粘贴的名单" : cleanClass,
            cleanClass,
            entries,
            warnings);
    }

    private static void AppendDuplicateWarnings(IReadOnlyList<RosterEntry> entries, List<string> warnings)
    {
        var duplicateNames = entries
            .GroupBy(entry => entry.CleanName, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        if (duplicateNames.Count > 0)
        {
            var sample = string.Join("、", duplicateNames.Take(3));
            warnings.Add($"发现 {duplicateNames.Count} 个重名（如 {sample}），已全部保留，可用学号区分。");
        }

        var duplicateNumbers = entries
            .Where(entry => entry.HasNumber)
            .GroupBy(entry => entry.CleanNumber, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        if (duplicateNumbers.Count > 0)
        {
            var sample = string.Join("、", duplicateNumbers.Take(3));
            warnings.Add($"发现 {duplicateNumbers.Count} 个重复学号（如 {sample}），已全部保留，请核对。");
        }
    }

    private static List<List<string[]>> ReadSheets(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var sheets = new List<List<string[]>>();
        using var stream = File.OpenRead(path);
        using var reader = CreateReader(path, stream);

        do
        {
            var grid = new List<string[]>();
            while (reader.Read())
            {
                var columnCount = Math.Min(reader.FieldCount, MaxColumns);
                var row = new string[columnCount];
                for (var column = 0; column < columnCount; column++)
                {
                    row[column] = CellText(reader, column);
                }

                grid.Add(row);
                if (grid.Count >= MaxRows) break;
            }

            sheets.Add(grid);
        }
        while (reader.NextResult());

        return sheets;
    }

    private static IExcelDataReader CreateReader(string path, Stream stream)
    {
        var configuration = new ExcelReaderConfiguration
        {
            FallbackEncoding = Encoding.GetEncoding(936),
        };

        return string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase)
            ? ExcelReaderFactory.CreateCsvReader(stream, configuration)
            : ExcelReaderFactory.CreateReader(stream, configuration);
    }

    /// <summary>
    /// 单元格 → 文本。数字格套了补零格式（如 <c>00000</c>）时按格式补回前导零，
    /// 否则学号写成数字格就会丢零。
    /// </summary>
    private static string CellText(IExcelDataReader reader, int column)
    {
        object? value;
        try
        {
            value = reader.GetValue(column);
        }
        catch (Exception)
        {
            return string.Empty;
        }

        if (value is null || value is DBNull) return string.Empty;

        if (value is double number)
        {
            var format = TryGetNumberFormat(reader, column);
            if (TryGetZeroPadding(format, out var digits)
                && number >= 0
                && Math.Abs(number - Math.Round(number)) < 0.0000001)
            {
                return ((long)Math.Round(number)).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
            }
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
    }

    private static string? TryGetNumberFormat(IExcelDataReader reader, int column)
    {
        try
        {
            return reader.GetNumberFormatString(column);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryGetZeroPadding(string? format, out int digits)
    {
        digits = 0;
        if (string.IsNullOrWhiteSpace(format)) return false;

        var section = format.Split(';')[0].Trim();
        if (section.Length == 0) return false;

        foreach (var ch in section)
        {
            if (ch != '0') return false;
            digits++;
        }

        return digits > 1;
    }

    private static SheetParseResult ParseGrid(List<string[]> grid)
    {
        var columns = FindHeader(grid);
        var hasHeader = columns is not null;
        var map = columns ?? DetectColumns(grid);

        if (map.Name < 0) return new SheetParseResult(new List<RosterEntry>(), new List<string>(), false, false, null);

        var entries = new List<RosterEntry>();
        var warnings = new List<string>();
        var skipped = 0;
        var hasGender = false;
        var classValues = new HashSet<string>(StringComparer.Ordinal);
        var startRow = hasHeader ? map.HeaderRow + 1 : 0;

        if (hasHeader)
        {
            var known = new HashSet<int>
            {
                map.Name, map.Gender, map.Number, map.Height, map.Vision, map.Score, map.Notes, map.Group, map.Class,
            };

            var unknown = new List<string>();
            var header = grid[map.HeaderRow];
            for (var column = 0; column < header.Length; column++)
            {
                if (known.Contains(column)) continue;
                var text = header[column].Trim();
                if (text.Length > 0 && unknown.Count < 6) unknown.Add(text);
            }

            if (unknown.Count > 0)
                warnings.Add($"这些列没有识别：{string.Join("、", unknown)}（不影响导入）。");
        }

        for (var rowIndex = startRow; rowIndex < grid.Count; rowIndex++)
        {
            var row = grid[rowIndex];
            var name = CleanName(Get(row, map.Name));
            if (name is null)
            {
                skipped++;
                continue;
            }

            var gender = RosterEntry.NormalizeGender(Get(row, map.Gender));
            if (gender.Length > 0) hasGender = true;

            var classValue = Get(row, map.Class).Trim();
            if (classValue.Length > 0) classValues.Add(classValue);

            entries.Add(new RosterEntry(
                name,
                Get(row, map.Number).Trim(),
                gender,
                ParseHeight(Get(row, map.Height)),
                ParseVision(Get(row, map.Vision)),
                ParseNumber(Get(row, map.Score)),
                Get(row, map.Notes).Trim(),
                Get(row, map.Group).Trim()));
        }

        if (!hasGender)
            warnings.Add("没有识别到有效的性别信息，性别会留空。");

        if (skipped > 0)
            warnings.Add($"跳过 {skipped} 行空姓名或表头行。");

        var className = classValues.Count == 1 ? classValues.First() : null;
        return new SheetParseResult(entries, warnings, hasHeader, hasGender, className);
    }

    private static ColumnMap? FindHeader(List<string[]> grid)
    {
        ColumnMap? best = null;
        var bestMatches = 0;
        var scanRows = Math.Min(20, grid.Count);

        for (var rowIndex = 0; rowIndex < scanRows; rowIndex++)
        {
            var map = MapHeader(grid[rowIndex], rowIndex);
            if (map.Name < 0) continue;

            if (map.Matched > bestMatches)
            {
                bestMatches = map.Matched;
                best = map;
            }
        }

        return best;
    }

    private static ColumnMap MapHeader(string[] row, int rowIndex)
    {
        var map = new ColumnMap { HeaderRow = rowIndex };
        var indexColumn = -1;

        for (var column = 0; column < row.Length; column++)
        {
            var header = NormalizeHeader(row[column]);
            if (header.Length == 0) continue;

            // 学号先于姓名：「学生学号」不能被「学生」误判成姓名列。
            if (map.Number < 0 && HeaderMatches(header, NumberHeaderContains, NumberHeaderExact))
            {
                map.Number = column;
                map.Matched++;
                continue;
            }

            if (map.Name < 0 && HeaderMatches(header, NameHeaderContains, NameHeaderExact))
            {
                map.Name = column;
                map.Matched++;
                continue;
            }

            if (map.Gender < 0 && HeaderMatches(header, GenderHeaderContains, GenderHeaderExact))
            {
                map.Gender = column;
                map.Matched++;
                continue;
            }

            if (map.Class < 0 && HeaderMatches(header, ClassHeaderContains, ClassHeaderExact))
            {
                map.Class = column;
                map.Matched++;
                continue;
            }

            if (header == "序号")
            {
                if (indexColumn < 0) indexColumn = column;
                continue;
            }

            if (map.Height < 0 && header.Contains("身高")) { map.Height = column; map.Matched++; continue; }
            if (map.Vision < 0 && (header.Contains("视力") || header.Contains("裸眼"))) { map.Vision = column; map.Matched++; continue; }
            if (map.Score < 0 && (header.Contains("总分") || header.Contains("总成绩") || header == "成绩"
                                   || header.Contains("分数") || header.Contains("得分") || header == "score"))
            {
                map.Score = column;
                map.Matched++;
                continue;
            }

            if (map.Notes < 0 && (header.Contains("备注") || header.Contains("说明"))) { map.Notes = column; map.Matched++; continue; }
            if (map.Group < 0 && (header.Contains("小组") || header.Contains("组别") || header.Contains("分组") || header == "原组"))
            {
                map.Group = column;
                map.Matched++;
            }
        }

        if (map.Number < 0 && indexColumn >= 0)
        {
            map.Number = indexColumn;
            map.Matched++;
        }

        return map;
    }

    private static ColumnMap DetectColumns(List<string[]> grid)
    {
        var map = new ColumnMap { HeaderRow = -1 };
        var columnCount = grid.Count == 0 ? 0 : grid.Max(row => row.Length);
        var sample = grid.Take(120).ToList();

        var bestNameScore = 0;
        for (var column = 0; column < columnCount; column++)
        {
            var score = sample.Count(row => IsNameLike(Get(row, column)));
            if (score > bestNameScore)
            {
                bestNameScore = score;
                map.Name = column;
            }
        }

        if (map.Name < 0 || bestNameScore < 2) return map;

        var bestGenderScore = 0;
        for (var column = 0; column < columnCount; column++)
        {
            if (column == map.Name) continue;

            var values = sample.Select(row => Get(row, column)).Where(value => value.Length > 0).ToList();
            if (values.Count == 0) continue;

            var genderScore = values.Count(value => RosterEntry.NormalizeGender(value).Length > 0);
            if (genderScore > bestGenderScore && genderScore >= Math.Max(2, values.Count * 0.3))
            {
                bestGenderScore = genderScore;
                map.Gender = column;
            }
        }

        // 没有表头时：姓名列左边那列如果几乎全是数字，就当学号。
        for (var column = 0; column < columnCount; column++)
        {
            if (column == map.Name) continue;

            var values = sample.Select(row => Get(row, column)).Where(value => value.Length > 0).ToList();
            if (values.Count == 0) continue;

            var numeric = values.Count(value => value.All(char.IsAsciiDigit));
            if (numeric >= values.Count * 0.8 && numeric >= 2)
            {
                map.Number = column;
                break;
            }
        }

        return map;
    }

    private static bool HeaderMatches(string header, string[] contains, string[] exact) =>
        contains.Any(word => header.Contains(word, StringComparison.Ordinal))
        || exact.Contains(header, StringComparer.Ordinal);

    private static bool IsNameHeader(string header)
    {
        if (header.Contains("家长") || header.Contains("父亲") || header.Contains("母亲") || header.Contains("联系人"))
            return false;

        return HeaderMatches(header, NameHeaderContains, NameHeaderExact);
    }

    private static string NormalizeHeader(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var text = Regex.Replace(value.Trim(), @"[\s\u3000]+", string.Empty);
        return Regex.Replace(text, @"[（）()【】\[\]：:·.\-_/\\]", string.Empty).ToLowerInvariant();
    }

    private static string? CleanName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var name = value.Trim().Replace('\u3000', ' ');
        name = Regex.Replace(name, @"\s+", " ");

        if (IsCjkNameWithSpaces(name)) name = name.Replace(" ", string.Empty);

        if (name.Length < 2 || name.Length > 20) return null;
        if (name.All(char.IsDigit)) return null;
        if (name.Contains("合计") || name.Contains("平均") || name.Contains("总计")
            || name.Contains("班级") || name.Contains("班主任")) return null;

        var normalized = NormalizeHeader(name);
        if (IsHeaderWord(normalized)) return null;

        return name.Length == 0 ? null : name;
    }

    /// <summary>整格就是一个表头词（或性别 / 序号列名）时，这一行是表头而不是学生。</summary>
    private static bool IsHeaderWord(string normalized) =>
        NameHeaders.Contains(normalized, StringComparer.Ordinal)
        || normalized.Contains("性别", StringComparison.Ordinal)
        || normalized == "序号";

    private static bool IsCjkNameWithSpaces(string value) =>
        value.All(c => c == ' ' || c == '·' || IsCjk(c));

    private static bool IsNameLike(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        var text = value.Trim().Replace(" ", string.Empty);
        if (text.Length < 2 || text.Length > 20) return false;
        if (text.All(char.IsDigit)) return false;
        if (text is "男" or "女" or "男生" or "女生") return false;
        if (text.Contains("合计") || text.Contains("平均") || text.Contains("姓名")) return false;

        if (text.All(c => IsCjk(c) || c == '·')) return text.Any(IsCjk);

        return text.Any(char.IsLetter);
    }

    private static bool IsCjk(char c) => c is >= '\u4e00' and <= '\u9fff';

    private static double? ParseHeight(string? value)
    {
        var parsed = ParseNumber(value);
        if (parsed is null) return null;

        var height = parsed.Value;
        if (height > 0 && height < 3) height *= 100;

        return height is >= 80 and <= 250 ? Math.Round(height, 1) : null;
    }

    private static double? ParseVision(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var numbers = Regex.Matches(value, @"\d+(?:\.\d+)?")
            .Select(match => double.TryParse(
                match.Value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed) ? parsed : (double?)null)
            .Where(number => number is > 0 and <= 10)
            .Select(number => number!.Value)
            .ToList();

        return numbers.Count == 0 ? null : numbers.Min();
    }

    private static double? ParseNumber(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var match = Regex.Match(value.Replace(",", string.Empty), @"-?\d+(?:\.\d+)?");
        return match.Success
               && double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static string Get(string[] row, int column) =>
        column >= 0 && column < row.Length ? row[column] : string.Empty;

    private static bool HasDelimiter(string line) =>
        line.Contains('\t') || line.Contains(',') || line.Contains('，');

    private static List<string> RawSplit(string line)
    {
        string[] raw;
        if (line.Contains('\t')) raw = line.Split('\t');
        else if (line.Contains(',') || line.Contains('，')) raw = line.Split([',', '，']);
        else raw = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        return raw.Select(part => part.Trim()).ToList();
    }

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

    private static bool IsNumberLike(string value) =>
        value.Length > 0
        && value.Any(char.IsAsciiDigit)
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool LooksLikeHeader(IReadOnlyList<string> parts) =>
        parts.Any(part => NameHeaders.Contains(NormalizeHeader(part)));

    private static PasteMap MapHeader(IReadOnlyList<string> parts)
    {
        var map = new PasteMap();
        for (var index = 0; index < parts.Count; index++)
        {
            var normalized = NormalizeHeader(parts[index]);
            if (map.Name < 0 && NameHeaders.Contains(normalized)) map.Name = index;
            else if (map.Number < 0 && NumberHeaders.Contains(normalized)) map.Number = index;
            else if (map.Gender < 0 && GenderHeaders.Contains(normalized)) map.Gender = index;
            else if (map.Group < 0 && (normalized.Contains("小组") || normalized.Contains("组别")
                                         || normalized.Contains("分组") || normalized == "原组")) map.Group = index;
        }

        return map;
    }

    private static string Pick(IReadOnlyList<string> parts, int index) =>
        index >= 0 && index < parts.Count ? parts[index] : string.Empty;

    private static bool IsGender(string value)
    {
        var normalized = NormalizeHeader(value);
        return normalized is "男" or "女" or "男生" or "女生";
    }

    private sealed class ColumnMap
    {
        public int HeaderRow { get; init; }
        public int Name { get; set; } = -1;
        public int Number { get; set; } = -1;
        public int Gender { get; set; } = -1;
        public int Class { get; set; } = -1;
        public int Height { get; set; } = -1;
        public int Vision { get; set; } = -1;
        public int Score { get; set; } = -1;
        public int Notes { get; set; } = -1;
        public int Group { get; set; } = -1;
        public int Matched { get; set; }
    }

    private sealed class PasteMap
    {
        public int Name { get; set; } = -1;
        public int Number { get; set; } = -1;
        public int Gender { get; set; } = -1;
        public int Group { get; set; } = -1;
    }

    private sealed record SheetParseResult(
        List<RosterEntry> Entries,
        List<string> Warnings,
        bool HasHeader,
        bool HasGender,
        string? ClassName);
}
