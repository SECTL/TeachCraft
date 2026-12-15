using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using MeetRoster.Core.Models;
using TeachCraft.Shared;

namespace MeetRoster.Core.Import;

/// <summary>一份工作簿大致是什么：秩序册（带名单）、只有赛程，或两者都不是。</summary>
public enum MeetWorkbookKind
{
    /// <summary>带「代表队名单」（或至少「参赛队统计」）：按秩序册整本导入。</summary>
    OrderBook,

    /// <summary>只有「竞赛日程 / 项目分组表」：按赛程导入，保留现有班级。</summary>
    ScheduleOnly,

    Unknown,
}

public sealed class OrderBookImportResult
{
    public required MeetProject Project { get; init; }
    public required IReadOnlyList<RegistrationIssue> Issues { get; init; }
    public required IReadOnlyList<string> ClassNames { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? SourcePath { get; init; }
    /// <summary>是否读到了「竞赛日程」；没有日程时只导入名单与报名。</summary>
    public bool HasSchedule { get; init; }
    /// <summary>是否读到了「代表队名单」；没有名单时只有赛程。</summary>
    public bool HasRoster { get; init; }
    public int AthleteCount { get; init; }
}

/// <summary>
/// 秩序册一次导入：一份工作簿里同时有「代表队名单」（号码 + 姓名 + 性别）、
/// 「竞赛日程」与「项目分组表」（谁报了哪一项、第几组第几道）。
/// 与报名表导入的区别：报名表按班一人一份，秩序册是全校一本；这里把三者合成
/// 同一个 <see cref="MeetProject"/>，让赛程、高亮与导出都能直接用。
/// </summary>
public static class OrderBookImporter
{
    private static readonly Regex BlockHeader = new(
        @"^(?<grade>七|八|九|高一|高二|高三)(?:年级)?\s*(?<number>\d+)\s*班",
        RegexOptions.Compiled);

    /// <summary>
    /// 按路径导入：自己开一次工作簿，读完即关。
    /// 只导入一本时用它；需要先 <see cref="DetectKind(string)"/> 再导入时，
    /// 改用 <see cref="Import(string, XLWorkbook)"/> 复用同一个实例（见 <see cref="WorkbookSession"/>）。
    /// </summary>
    public static OrderBookImportResult Import(string path)
        => Import(path, CancellationToken.None);

    /// <summary>
    /// 按路径导入并支持取消：自己开一次工作簿，读完即关。
    /// 只导入一本时用它；需要先 <see cref="DetectKind(string)"/> 再导入时，
    /// 改用 <see cref="Import(string, XLWorkbook, CancellationToken)"/> 复用同一个实例（见 <see cref="WorkbookSession"/>）。
    /// </summary>
    public static OrderBookImportResult Import(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            throw new InvalidDataException("找不到秩序册文件：" + path);

        using var session = WorkbookSession.Open(path);
        return Import(path, session.Workbook, cancellationToken);
    }

    /// <summary>
    /// 用一份**已经打开**的工作簿导入。工作簿归调用方所有：这里只读，不释放它，
    /// 调用方可以在同一次会话里先 <see cref="DetectKind(XLWorkbook)"/> 再导入。
    /// </summary>
    public static OrderBookImportResult Import(
        string path, XLWorkbook workbook, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(workbook);

        var issues = new List<RegistrationIssue>();

        var project = new MeetProject
        {
            Title = TitleFromFileName(path),
            Venue = "田径场",
            Note = "由秩序册导入：号码、姓名与项目来自「代表队名单 + 项目分组表」；团体项目按班登记，不落到个人。",
            // 「原表高亮」导出要拿它当底板；导入后原文件被移动时导出会如实报错。
            SourcePath = Path.GetFullPath(path),
        };

        var rosterSheet = FindSheet(workbook, "代表队名单") ?? FindSheet(workbook, "名单");
        var hasRoster = rosterSheet is not null && ReadRoster(rosterSheet, project, issues, cancellationToken);
        if (!hasRoster)
        {
            // 没有代表队名单时，退到「参赛队统计」只建班级，避免整份文件读不出来。
            var statsSheet = FindSheet(workbook, "参赛队统计") ?? FindSheet(workbook, "统计");
            if (statsSheet is not null) ReadTeamStatistics(statsSheet, project);
        }

        var days = new List<MeetDay>();
        var hasSchedule = false;
        try
        {
            var schedule = ScheduleWorkbookImporter.Import(path, workbook);
            days = schedule.Days.ToList();
            hasSchedule = days.Count > 0;
            issues.AddRange(schedule.Issues);
        }
        catch (InvalidDataException ex)
        {
            issues.Add(new RegistrationIssue(ErrorText.Describe(ex, "读取秩序册"), false));
        }

        ApplyRegistration(project, days, issues, cancellationToken);

        foreach (var day in days)
            project.Days.Add(day);

        FillEventCatalog(project);
        NoteMissingGrouping(project, days, issues);

        var classNames = project.Classes
            .Select(c => c.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var athleteCount = project.Classes.Sum(c => c.Athletes.Count);
        // 认出了班组块（哪怕一个运动员都没读到）就不算「什么都没有」：如实给提醒，
        // 而不是抛一句与事实不符的「没有读到代表队名单」（审计 P2-2）。
        if (athleteCount == 0 && !hasSchedule && !hasRoster)
            throw new InvalidDataException(
                "这份工作簿里没有读到「代表队名单」或「竞赛日程」。秩序册需要至少包含其中一张表。");

        issues.Add(new RegistrationIssue(
            hasRoster && hasSchedule
                ? $"已读取 {project.Classes.Count} 个班 · {athleteCount} 名运动员 · {days.Count} 天赛程。"
                : hasRoster
                    ? $"已读取 {project.Classes.Count} 个班 · {athleteCount} 名运动员；没有找到「竞赛日程」，赛程页将为空。"
                    // 报错要说实话：小学年级的块头（如「三年级2班」）本就不在识别范围内，
                    // 说成「没有找到代表队名单」会让老师对着原文反复核对（审计 P2-21）。
                    : "没有找到可识别的「代表队名单」班组块（目前支持七 / 八 / 九年级与高中；小学年级的秩序册暂不支持）。只导入了赛程与分组名单。",
            false));

        return new OrderBookImportResult
        {
            Project = project,
            Issues = Deduplicate(issues),
            ClassNames = classNames,
            Title = project.Title,
            SourcePath = Path.GetFullPath(path),
            HasSchedule = hasSchedule,
            HasRoster = hasRoster,
            AthleteCount = athleteCount,
        };
    }

    /// <summary>
    /// 判断一份工作簿该怎么导：带名单表就是秩序册，只有日程 / 分组表就是赛程。
    /// 统一入口（顶栏「导入秩序册」）用它决定走哪条管线，用户不必自己选。
    /// </summary>
    public static MeetWorkbookKind DetectKind(string path)
    {
        try
        {
            // 文件不存在 / 打不开一律当「认不出」，与原实现一致：UI 只需给一句中文提示。
            using var session = WorkbookSession.Open(path);
            return DetectKind(session.Workbook);
        }
        catch
        {
            return MeetWorkbookKind.Unknown;
        }
    }

    /// <summary>
    /// 判断一份**已经打开**的工作簿该怎么导。只读表名，不改工作簿，也不释放它；
    /// 与 <see cref="Import(string, XLWorkbook)"/> 配合即可做到「一次导入只开一次文件」。
    /// </summary>
    public static MeetWorkbookKind DetectKind(XLWorkbook workbook)
    {
        ArgumentNullException.ThrowIfNull(workbook);

        var hasRoster = workbook.Worksheets.Any(w =>
            w.Name.Contains("代表队名单", StringComparison.Ordinal) ||
            w.Name.Contains("参赛队统计", StringComparison.Ordinal));
        if (hasRoster) return MeetWorkbookKind.OrderBook;

        var hasSchedule = workbook.Worksheets.Any(w =>
            w.Name.Contains("竞赛日程", StringComparison.Ordinal) ||
            w.Name.Contains("项目分组表", StringComparison.Ordinal));
        return hasSchedule ? MeetWorkbookKind.ScheduleOnly : MeetWorkbookKind.Unknown;
    }

    /// <summary>只读工作簿里的表名，供 UI 在导入前判断这是不是一份秩序册。</summary>
    public static bool LooksLikeOrderBook(string path) => DetectKind(path) == MeetWorkbookKind.OrderBook;

    // ----------------------------- 代表队名单 -----------------------------

    private static bool ReadRoster(
        IXLWorksheet sheet, MeetProject project, List<RegistrationIssue> issues,
        CancellationToken cancellationToken)
    {
        var lastRow = sheet.LastRowUsed()?.RowNumber() ?? 0;
        // 姓名列固定是 3 / 5 / 7 / 9 …（号码在它左边一列）。旧实现把上界写死在第 9 列，
        // 一行排 5–6 人的名单会**静默**丢掉第 11 列起的人（审计 P2-2）；这里按内容末列读。
        var lastColumn = sheet.LastColumnUsed(XLCellsUsedOptions.Contents)?.ColumnNumber() ?? 0;
        var headers = new List<(int Row, string Grade, int Number)>();
        for (var row = 1; row <= lastRow; row++)
        {
            var text = Clean(sheet.Cell(row, 1).GetString());
            var match = BlockHeader.Match(text);
            if (match.Success)
            {
                headers.Add((row, NormalizeGrade(match.Groups["grade"].Value),
                    int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture)));
            }
        }

        if (headers.Count == 0) return false;

        var placeholders = 0;
        var emptyClasses = new List<string>();
        var undeterminedRows = new List<int>();
        for (var index = 0; index < headers.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (startRow, grade, number) = headers[index];
            var endRow = index + 1 < headers.Count ? headers[index + 1].Row : lastRow + 1;
            var meetClass = new MeetClass
            {
                Name = $"{grade}{number}班",
                Group = grade,
            };

            var gender = string.Empty;
            for (var row = startRow + 1; row < endRow; row++)
            {
                var first = Clean(sheet.Cell(row, 1).GetString());
                if (first.StartsWith("领队", StringComparison.Ordinal))
                {
                    meetClass.LeaderContact = FieldValue(sheet.Cell(row, 2));
                    continue;
                }

                if (first.StartsWith("教练", StringComparison.Ordinal))
                {
                    meetClass.Coach = FieldValue(sheet.Cell(row, 2));
                    continue;
                }

                if (first.StartsWith("工作人员", StringComparison.Ordinal))
                {
                    meetClass.Staff = FieldValue(sheet.Cell(row, 2));
                    continue;
                }

                if (NormalizeGender(first) is { Length: > 0 } marker)
                {
                    gender = marker;
                    // 同一个单元格后面可能直接跟着一对号码 + 姓名。
                    placeholders += ReadAthletePairs(sheet, row, 2, gender, meetClass, lastColumn);
                    continue;
                }

                // 块内重复的表头行（「号码 姓名 …」）不是运动员。
                if (LooksLikeHeaderRow(sheet, row, lastColumn)) continue;

                // 还没遇到「男子 / 女子」标记时不能整行丢掉：有的秩序册不写标记行，
                // 而是把性别写在行内某一列。先按行内内容推断；仍然认不出才记一条提醒（审计 P2-2）。
                var rowGender = gender.Length > 0 ? gender : InferRowGender(sheet, row, lastColumn);
                if (rowGender.Length == 0)
                {
                    if (HasAthleteName(sheet, row, lastColumn)) undeterminedRows.Add(row);
                    continue;
                }

                placeholders += ReadAthletePairs(sheet, row, 2, rowGender, meetClass, lastColumn);
            }

            // 一个运动员都没读到也要把班留下：整班不出现在工程里是**无告警**的数据丢失（审计 P2-2）。
            project.Classes.Add(meetClass);
            if (meetClass.Athletes.Count == 0) emptyClasses.Add(meetClass.Name);
        }

        if (placeholders > 0)
            issues.Add(new RegistrationIssue(
                $"名单里有 {placeholders} 处“例：张三”占位，已跳过。", false));
        if (emptyClasses.Count > 0)
            issues.Add(new RegistrationIssue(
                $"有 {emptyClasses.Count} 个班没读到运动员（{string.Join("、", emptyClasses.Take(5))}"
                + (emptyClasses.Count > 5 ? " 等" : string.Empty)
                + "），已按空班保留，请核对名单的写法。", false));
        if (undeterminedRows.Count > 0)
            issues.Add(new RegistrationIssue(
                $"名单里有 {undeterminedRows.Count} 行在「男子 / 女子」标记之前，行内也没写性别，"
                + $"未能确定性别已跳过（第 {string.Join("、", undeterminedRows.Take(6))} 行"
                + (undeterminedRows.Count > 6 ? " 等" : string.Empty) + "）。", false));

        var duplicateBibs = project.Classes
            .SelectMany(c => c.Athletes.Select(a => a.Bib))
            .Where(b => b.Length > 0)
            .GroupBy(b => b, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (duplicateBibs.Count > 0)
            issues.Add(new RegistrationIssue(
                $"有 {duplicateBibs.Count} 个号码布重复（{string.Join("、", duplicateBibs.Take(5))}），请核对名单。", false));

        return project.Classes.Count > 0;
    }

    /// <summary>读取一行里成对的「号码 + 姓名」，返回跳过的占位行数。</summary>
    private static int ReadAthletePairs(
        IXLWorksheet sheet, int row, int firstColumn, string gender, MeetClass meetClass, int lastColumn)
    {
        var placeholders = 0;
        for (var column = firstColumn; column <= lastColumn; column += 2)
        {
            var name = Clean(sheet.Cell(row, column + 1).GetString());
            if (name.Length == 0) continue;

            if (name.StartsWith("例", StringComparison.Ordinal) ||
                name.Contains("张三", StringComparison.Ordinal))
            {
                placeholders++;
                continue;
            }

            // 行内的性别格（「男 / 女」）落在姓名位时不是人名：按性别词跳过，不造出叫「男」的运动员。
            if (NormalizeGender(name).Length > 0) continue;

            var bib = Clean(sheet.Cell(row, column).GetString());
            meetClass.Athletes.Add(new Athlete
            {
                Name = name,
                Bib = bib,
                Gender = gender,
            });
        }

        return placeholders;
    }

    /// <summary>把「男 / 男子 / 女 / 女子」归一成项目里用的「男子 / 女子」；认不出返回空串。</summary>
    private static string NormalizeGender(string value) => value switch
    {
        "男" or "男子" => "男子",
        "女" or "女子" => "女子",
        _ => string.Empty,
    };

    /// <summary>行内任意一列写了性别（整格就是「男 / 女 / 男子 / 女子」）时取它；否则返回空串。</summary>
    private static string InferRowGender(IXLWorksheet sheet, int row, int lastColumn)
    {
        for (var column = 1; column <= lastColumn; column++)
        {
            var gender = NormalizeGender(Clean(sheet.Cell(row, column).GetString()));
            if (gender.Length > 0) return gender;
        }

        return string.Empty;
    }

    private static readonly HashSet<string> RosterHeaderTokens = new(StringComparer.Ordinal)
    {
        "姓名", "性别", "号码", "号码布", "序号", "编号",
    };

    /// <summary>这一行是不是块内重复的表头（「号码 姓名 号码 姓名 …」）。</summary>
    private static bool LooksLikeHeaderRow(IXLWorksheet sheet, int row, int lastColumn)
    {
        for (var column = 1; column <= lastColumn; column++)
            if (RosterHeaderTokens.Contains(Clean(sheet.Cell(row, column).GetString())))
                return true;

        return false;
    }

    /// <summary>这一行的姓名位上有没有内容（用来判断「没读到性别」的那一行值不值得提醒）。</summary>
    private static bool HasAthleteName(IXLWorksheet sheet, int row, int lastColumn)
    {
        for (var column = 2; column <= lastColumn; column += 2)
            if (Clean(sheet.Cell(row, column + 1).GetString()).Length > 0)
                return true;

        return false;
    }

    /// <summary>没有代表队名单时，至少按「参赛队统计」建出班级（无运动员）。</summary>
    private static void ReadTeamStatistics(IXLWorksheet sheet, MeetProject project)
    {
        var lastRow = sheet.LastRowUsed()?.RowNumber() ?? 0;
        // 行循环里逐行 project.Classes.Any(...) 是 O(行 × 班)（审计 P3-15）；班级名进 HashSet 后 O(1)。
        var existing = project.Classes.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        for (var row = 1; row <= lastRow; row++)
        {
            var unit = Clean(sheet.Cell(row, 2).GetString());
            var group = NormalizeGrade(Clean(sheet.Cell(row, 3).GetString()));
            if (unit.Length == 0 || group.Length == 0) continue;
            if (!unit.EndsWith("班", StringComparison.Ordinal)) continue;

            var name = unit.StartsWith(group, StringComparison.Ordinal) ? unit : group + unit;
            if (!existing.Add(name)) continue;
            project.Classes.Add(new MeetClass { Name = name, Group = group });
        }
    }

    // ----------------------------- 报名（日程 + 分组表） -----------------------------

    private static void ApplyRegistration(
        MeetProject project, List<MeetDay> days, List<RegistrationIssue> issues,
        CancellationToken cancellationToken)
    {
        var byName = project.Classes.ToDictionary(c => c.Name, c => c, StringComparer.Ordinal);
        var byAthlete = new Dictionary<(string Class, string Name), Athlete>();
        var byBib = new Dictionary<string, Athlete>(StringComparer.Ordinal);
        foreach (var meetClass in project.Classes)
        {
            foreach (var athlete in meetClass.Athletes)
            {
                byAthlete[(meetClass.Name, athlete.Name)] = athlete;
                if (athlete.Bib.Length > 0) byBib.TryAdd(athlete.Bib, athlete);
            }
        }

        var unknownClasses = new HashSet<string>(StringComparer.Ordinal);
        var unknownAthletes = new HashSet<string>(StringComparer.Ordinal);
        var placeholders = 0;
        var genderMismatch = new HashSet<string>(StringComparer.Ordinal);
        var overflow = new HashSet<string>(StringComparer.Ordinal);

        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var slot in day.Slots)
            {
                if (slot.Category == MeetEventCategory.Ceremony) continue;

                var teamEvent = IsTeamEvent(slot.EventName);
                foreach (var entry in slot.Entries)
                {
                    if (entry.AthleteName.StartsWith("例", StringComparison.Ordinal))
                    {
                        placeholders++;
                        continue;
                    }

                    if (!byName.TryGetValue(entry.ClassName, out var meetClass))
                    {
                        unknownClasses.Add(entry.ClassName);
                        continue;
                    }

                    if (teamEvent)
                    {
                        if (!meetClass.TeamEvents.Contains(slot.EventName))
                            meetClass.TeamEvents.Add(slot.EventName);
                        continue;
                    }

                    var athlete = ResolveAthlete(entry, meetClass, byAthlete, byBib);
                    if (athlete is null)
                    {
                        unknownAthletes.Add($"{entry.ClassName} {entry.AthleteName}");
                        continue;
                    }

                    if (athlete.Bib.Length == 0 && entry.Bib.Length > 0) athlete.Bib = entry.Bib;

                    if (slot.Gender is "男子" or "女子" &&
                        athlete.Gender is "男子" or "女子" &&
                        athlete.Gender != slot.Gender)
                    {
                        genderMismatch.Add($"{athlete.Name}（名单为{athlete.Gender}，分组表在{slot.Gender}组）");
                    }

                    AddIndividualEvent(athlete, slot.EventName, overflow);
                }
            }
        }

        // 团体项目只记在班级上：秩序册按班列「第 1 组：10班 5班 …」，并不点名哪四名队员，
        // 把项目写到每个人头上会让报名表显示「全班都跑 4x100」，也会虚增项次。
        if (placeholders > 0)
            issues.Add(new RegistrationIssue($"分组表里有 {placeholders} 处“例：张三”占位，已跳过。", false));
        if (unknownClasses.Count > 0)
            issues.Add(new RegistrationIssue(
                $"分组表里有 {unknownClasses.Count} 个班级在名单中找不到（{string.Join("、", unknownClasses.Take(5))}），这些条目已跳过。", false));
        if (unknownAthletes.Count > 0)
            issues.Add(new RegistrationIssue(
                $"分组表里有 {unknownAthletes.Count} 条记录在名单中找不到对应姓名（{string.Join("、", unknownAthletes.Take(5))}），已跳过。", false));
        if (genderMismatch.Count > 0)
            issues.Add(new RegistrationIssue(
                $"名单与分组表的性别不一致：{string.Join("、", genderMismatch.Take(5))}。", false));
        if (overflow.Count > 0)
            issues.Add(new RegistrationIssue(
                $"{string.Join("、", overflow.Take(5))} 报了超过 2 个单项，只保留前两项。", false));
    }

    private static Athlete? ResolveAthlete(
        MeetEntry entry,
        MeetClass meetClass,
        Dictionary<(string Class, string Name), Athlete> byAthlete,
        Dictionary<string, Athlete> byBib)
    {
        if (byAthlete.TryGetValue((meetClass.Name, entry.AthleteName), out var athlete)) return athlete;

        // 姓名有空格 / 全角差异时按号码布兜底。
        if (entry.Bib.Length > 0 && byBib.TryGetValue(entry.Bib, out var byNumber)) return byNumber;

        var loose = meetClass.Athletes.FirstOrDefault(a =>
            string.Equals(Squeeze(a.Name), Squeeze(entry.AthleteName), StringComparison.Ordinal));
        return loose;
    }

    private static void AddIndividualEvent(Athlete athlete, string eventName, HashSet<string> overflow)
    {
        if (eventName.Length == 0) return;
        if (athlete.IndividualEvent1 == eventName || athlete.IndividualEvent2 == eventName) return;

        if (athlete.IndividualEvent1.Length == 0)
        {
            athlete.IndividualEvent1 = eventName;
            return;
        }

        if (athlete.IndividualEvent2.Length == 0)
        {
            athlete.IndividualEvent2 = eventName;
            return;
        }

        overflow.Add(athlete.Name);
    }

    /// <summary>
    /// 竞赛日程里有些项目在分组表中还没有名单（预赛晋级后的决赛常见）。
    /// 这不是错误，但要如实说明，免得老师以为导入漏了数据。
    /// </summary>
    private static void NoteMissingGrouping(
        MeetProject project, IReadOnlyList<MeetDay> days, List<RegistrationIssue> issues)
    {
        if (project.Classes.Count == 0) return;

        var empty = days
            .SelectMany(d => d.Slots)
            .Where(s => s.Category != MeetEventCategory.Ceremony && s.Entries.Count == 0)
            .Select(s => $"{s.Grade}{s.Gender}{s.EventName}{s.Stage}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (empty.Count == 0) return;
        issues.Add(new RegistrationIssue(
            $"有 {empty.Count} 个时段在分组表里还没有名单（多为待晋级产生的决赛），已保留时段但无参赛记录："
            + string.Join("、", empty.Take(4)) + (empty.Count > 4 ? " 等" : string.Empty),
            false));
    }

    private static void FillEventCatalog(MeetProject project)
    {
        foreach (var name in MeetCatalog.IndividualEvents)
            project.Events.Add(new MeetEvent { Name = name, Category = MeetCatalog.IndividualCategories[name] });

        foreach (var name in MeetCatalog.TeamEvents)
            project.Events.Add(new MeetEvent { Name = name, Gender = "混合", Category = MeetEventCategory.Team });
    }

    // ----------------------------- 工具方法 -----------------------------

    private static string TitleFromFileName(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        stem = Regex.Replace(stem, @"[（(][^）)]*[）)]", string.Empty).Trim();
        stem = Regex.Replace(stem, @"(秩序册|秩序表|总秩序册)$", string.Empty).Trim();
        return stem.Length > 0 ? stem : "运动会秩序册";
    }

    private static IXLWorksheet? FindSheet(XLWorkbook workbook, string keyword) =>
        workbook.Worksheets.FirstOrDefault(w =>
            w.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));

    private static bool IsTeamEvent(string eventName) =>
        eventName.Contains("接力", StringComparison.Ordinal) ||
        eventName.Contains("跳绳", StringComparison.Ordinal);

    private static string NormalizeGrade(string value)
    {
        var text = Clean(value);
        // 正则里「年」是可选的（有的秩序册写「七 1班」），所以这里要能吃裸年级字。
        if (text.StartsWith("七年级", StringComparison.Ordinal) || text == "七年级" || text == "七") return "七年级";
        if (text.StartsWith("八年级", StringComparison.Ordinal) || text == "八年级" || text == "八") return "八年级";
        if (text.StartsWith("九年级", StringComparison.Ordinal) || text == "九年级" || text == "九") return "九年级";
        if (text.StartsWith("高一", StringComparison.Ordinal)) return "高一年级";
        if (text.StartsWith("高二", StringComparison.Ordinal)) return "高二年级";
        if (text.StartsWith("高三", StringComparison.Ordinal)) return "高三年级";
        return text;
    }

    /// <summary>
    /// 读「领队 / 教练 / 工作人员」后面的值：把模板占位「（不填）」当空，
    /// 并把被 Excel 压成科学计数法的手机号还原成 11 位数字（1.7876832726E10 → 17876832726）。
    /// </summary>
    private static string FieldValue(IXLCell cell)
    {
        var text = Clean(cell.GetString());
        if (text is "（不填）" or "(不填)" or "不填") return string.Empty;

        if (text.Contains('E', StringComparison.OrdinalIgnoreCase) &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            var digits = number.ToString("F0", CultureInfo.InvariantCulture);
            if (digits.Length == 11 && digits[0] == '1') return digits;
        }

        return text;
    }

    private static string Squeeze(string value) =>
        (value ?? string.Empty)
            .Normalize(System.Text.NormalizationForm.FormKC)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim();

    private static string Clean(string value) =>
        (value ?? string.Empty).Replace("　", " ", StringComparison.Ordinal).Trim();

    private static IReadOnlyList<RegistrationIssue> Deduplicate(List<RegistrationIssue> issues) =>
        issues
            .GroupBy(i => (i.Message, i.IsError))
            .Select(g => g.First())
            .ToList();
}
