using System.Globalization;
using ClosedXML.Excel;
using SeatGrid.Core.Models;

namespace TeachCraft.PerfBench.Corpus;

public static class AppSuiteCorpus
{
    private static readonly string[] ClassBlockTeachers =
    [
        "施", "穆", "骆", "章", "洪", "翟", "敖", "尹", "幸", "游",
        "茹", "荀", "虞", "芮", "束", "竺", "眭", "扈", "邴", "糜",
    ];

    private static readonly string[] ClassBlockSubjects =
        ["语文", "数学", "英语", "物理", "化学", "生物", "政治", "历史", "地理"];

    public static string WriteClassBlockMaster(string directory, int classes = 20)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "示例中学总表.xlsx");
        var days = new[] { "星期一", "星期二", "星期三", "星期四", "星期五" };

        using var wb = new XLWorkbook();

        var duty = wb.AddWorksheet("分工表");
        duty.Cell(1, 1).Value = "九年级分工表（2026年春）";
        duty.Cell(2, 1).Value = "班级";
        duty.Cell(2, 2).Value = "班主任";
        for (var i = 0; i < classes; i++)
        {
            duty.Cell(3 + i, 1).Value = $"九{i + 1}班";
            duty.Cell(3 + i, 2).Value = $"{ClassBlockTeachers[i % ClassBlockTeachers.Length]}老师";
        }

        var sheet = wb.AddWorksheet("课程表");
        sheet.Cell(1, 1).Value = "九年级课程总表 2026年5月";
        sheet.Cell(2, 1).Value = "班级";
        for (var d = 0; d < 5; d++)
        {
            sheet.Cell(2, 2 + d * 10).Value = days[d];
            sheet.Range(2, 2 + d * 10, 2, 11 + d * 10).Merge();
        }
        for (var p = 0; p < 7; p++)
            sheet.Cell(3, 2 + p).Value = p + 1;

        var sub = new[] { "课后服务1", "课后服务2", "晚修" };
        for (var d = 0; d < 5; d++)
            for (var k = 0; k < 3; k++)
                sheet.Cell(3, 9 + d * 10 + k).Value = sub[k];

        for (var r = 0; r < classes; r++)
        {
            sheet.Cell(4 + r, 1).Value = $"九{r + 1}班";
            for (var d = 0; d < 5; d++)
            {
                for (var p = 0; p < 7; p++)
                {
                    var s = ClassBlockSubjects[(r + d + p) % ClassBlockSubjects.Length];
                    var t = ClassBlockTeachers[(r * 3 + p) % ClassBlockTeachers.Length];
                    sheet.Cell(4 + r, 2 + d * 10 + p).Value = $"{s} {t}老师";
                }
                sheet.Cell(4 + r, 9 + d * 10).Value = "培优辅差";
                sheet.Cell(4 + r, 10 + d * 10).Value = "阳光体育";
                sheet.Cell(4 + r, 11 + d * 10).Value = $"{ClassBlockTeachers[r % ClassBlockTeachers.Length]}老师";
            }
        }

        sheet.Cell(classes + 12, 3).Value =
            "早读安排：一、三英语，二、四语文，周五自由阅读；请各班按时进入教室，值班教师巡查记录。";

        var lunch = wb.AddWorksheet("午学");
        lunch.Cell(1, 1).Value = "午学安排";
        lunch.Cell(2, 1).Value = "班级";
        for (var d = 0; d < 5; d++) lunch.Cell(2, 2 + d).Value = $"{days[d]}12:00";
        for (var r = 0; r < classes; r++)
        {
            lunch.Cell(3 + r, 1).Value = $"九{r + 1}班";
            for (var d = 0; d < 5; d++) lunch.Cell(3 + r, 2 + d).Value = "午学";
        }

        wb.SaveAs(path);
        return path;
    }

    public static IReadOnlyList<Student> BuildSeatGridStudents(int count = 56)
    {
        var list = new List<Student>(count);
        for (var i = 0; i < count; i++)
        {
            list.Add(new Student
            {
                Name = $"学生{i + 1:00}",
                Gender = i % 2 == 0 ? Gender.Male : Gender.Female,
                Number = (202601 + i).ToString(CultureInfo.InvariantCulture),
                Height = 158 + (i % 22),
                Vision = 4.5 + (i % 6) * 0.1,
                Score = 600 - i * 3.5,
            });
        }
        return list;
    }

    // ---- MeetRoster 60-class x 30-athlete corpus (matching MeetPerfCorpus) ----

    private static readonly string[] MeetGrades = ["七年级", "八年级", "九年级"];
    private static readonly string[] MeetSurnames =
    [
        "沈", "苏", "陈", "林", "顾", "韩", "温", "陆", "程", "叶",
        "许", "周", "宋", "秦", "江", "谢", "白", "唐", "齐", "楚",
        "燕", "洛", "岑", "裴", "祁", "舒", "慕", "商", "卫", "邵",
        "柏", "花", "柳", "闻", "简", "季", "常", "宁", "傅", "单",
        "曲", "詹", "边", "娄", "蔚", "衡", "步", "都", "麦", "束",
    ];
    private static readonly string[] MeetGivenNames =
    [
        "晚晴", "见夏", "知远", "明川", "映棠", "临溪", "予安", "听澜", "知雨", "之遥",
        "青禾", "知微", "以宁", "叙白", "观澜", "行舟", "望舒", "疏桐", "沐白", "清让",
        "若谷", "星野", "拾光", "云开", "竹青", "砚秋", "松寒", "月白", "染墨", "溪亭",
        "帆影", "栀夏", "鹿鸣", "澄川", "山晓", "岚烟", "序秋", "棠溪", "沐辰", "砚清",
        "榆川", "禾风", "汀兰", "澜舟", "疏影", "越川", "榕白", "星禾", "岚川", "泽秋",
        "南枝", "北亭", "拾月", "渡舟", "听雪", "栖迟", "知秋", "望川", "归远", "明溪",
    ];
    private static readonly string[] MeetStaff =
    [
        "沈青禾", "韩知微", "顾知远", "程叙白", "温以宁", "陆明川",
        "苏映棠", "叶临溪", "裴知让", "商晚舟", "洛听白", "楚言蹊",
    ];

    private sealed record MeetAthleteEntry(string Name, string Bib);
    private sealed record MeetClassBlock(string Grade, int Number, IReadOnlyList<MeetAthleteEntry> Males, IReadOnlyList<MeetAthleteEntry> Females)
    {
        public string Name => Grade + Number + "班";
        public int Count => Males.Count + Females.Count;
    }
    private sealed record MeetSlotSpec(string Gender, string EventName, string Stage, int EntryCount = 0, int TeamClasses = 0, bool SingleHeat = false)
    {
        public bool IsTeam => TeamClasses > 0;
    }
    private sealed record MeetSectionSpec(string DateText, string Period, string Section, MeetSlotSpec[] Slots);
    private sealed record MeetPlannedEntry(string Bib, string Name, int ClassNumber);
    private sealed record MeetHeatPlan(int Number, IReadOnlyList<MeetPlannedEntry> Entries);
    private sealed record MeetSlotPlan(string Grade, string Gender, string EventName, string Stage, bool IsTeam, IReadOnlyList<MeetHeatPlan> Heats)
    {
        public int EntryCount => Heats.Sum(h => h.Entries.Count);
        public string FullEventName => Gender + EventName;
    }
    private sealed record MeetSectionPlan(MeetSectionSpec Section, IReadOnlyList<MeetSlotPlan> Slots);

    private sealed class MeetGradePool
    {
        private readonly Dictionary<string, int> _used = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _cursors = new(StringComparer.Ordinal);

        public MeetGradePool(string grade, List<MeetClassBlock> classes)
        {
            Grade = grade;
            Classes = classes;
            var perGender = classes.Count == 0 ? 0 : classes[0].Males.Count;
            for (var slot = 0; slot < perGender; slot++)
            {
                foreach (var c in classes)
                {
                    if (slot < c.Males.Count) Males.Add((c, c.Males[slot]));
                    if (slot < c.Females.Count) Females.Add((c, c.Females[slot]));
                }
            }
        }

        public string Grade { get; }
        public List<MeetClassBlock> Classes { get; }
        public List<(MeetClassBlock Class, MeetAthleteEntry Athlete)> Males { get; } = [];
        public List<(MeetClassBlock Class, MeetAthleteEntry Athlete)> Females { get; } = [];

        public List<(MeetClassBlock Class, MeetAthleteEntry Athlete)> Pick(string gender, int count)
        {
            var pool = gender == "女子" ? Females : Males;
            var picked = new List<(MeetClassBlock Class, MeetAthleteEntry Athlete)>();
            if (pool.Count == 0 || count <= 0) return picked;

            var cursor = _cursors.TryGetValue(gender, out var v) ? v : 0;
            var taken = new HashSet<string>(StringComparer.Ordinal);
            for (var guard = 0; picked.Count < count && guard < pool.Count * 4; guard++)
            {
                var item = pool[cursor % pool.Count];
                cursor++;
                if (!taken.Add(item.Athlete.Bib)) continue;
                var used = _used.TryGetValue(item.Athlete.Bib, out var t) ? t : 0;
                if (used >= 2)
                {
                    taken.Remove(item.Athlete.Bib);
                    continue;
                }
                _used[item.Athlete.Bib] = used + 1;
                picked.Add(item);
            }
            _cursors[gender] = cursor;
            return picked;
        }
    }

    private static readonly MeetSectionSpec[] MeetSections =
    [
        new("2026-11-11", "上午", "径赛",
        [
            new("男子", "100米", "预赛", EntryCount: 64),
            new("女子", "100米", "预赛", EntryCount: 64),
            new("男子", "400米", "决赛", EntryCount: 56),
            new("女子", "400米", "决赛", EntryCount: 56),
            new("男子", "1000米", "决赛", EntryCount: 24, SingleHeat: true),
            new("女子", "800米", "决赛", EntryCount: 24, SingleHeat: true),
        ]),
        new("2026-11-11", "下午", "田赛",
        [
            new("男子", "跳高", "决赛", EntryCount: 56),
            new("女子", "跳高", "决赛", EntryCount: 56),
            new("男子", "实心球", "决赛", EntryCount: 56),
            new("女子", "实心球", "决赛", EntryCount: 56),
            new("男子", "立定跳远", "决赛", EntryCount: 56),
            new("女子", "立定跳远", "决赛", EntryCount: 56),
        ]),
        new("2026-11-12", "上午", "径赛",
        [
            new("男子", "200米", "预赛", EntryCount: 64),
            new("女子", "200米", "预赛", EntryCount: 64),
            new("男子", "100米", "决赛", EntryCount: 8),
            new("女子", "100米", "决赛", EntryCount: 8),
            new("男子", "200米", "决赛", EntryCount: 8),
            new("女子", "200米", "决赛", EntryCount: 8),
        ]),
        new("2026-11-12", "下午", "趣味赛",
        [
            new("混合", "一分钟跳绳", "决赛", TeamClasses: 20),
        ]),
        new("2026-11-12", "下午", "径赛",
        [
            new("混合", "4x100米接力", "决赛", TeamClasses: 20),
            new("混合", "20*50米男女混合接力", "决赛", TeamClasses: 20),
        ]),
    ];

    public static string WriteMeetOrderBook(string directory, int classes = 60)
    {
        Directory.CreateDirectory(directory);
        var names = MeetSurnames.SelectMany(s => MeetGivenNames.Select(g => s + g)).ToArray();
        var perGrade = (classes + MeetGrades.Length - 1) / MeetGrades.Length;
        var classList = new List<MeetClassBlock>(classes);

        for (var idx = 0; idx < classes; idx++)
        {
            var grade = MeetGrades[Math.Min(idx / perGrade, MeetGrades.Length - 1)];
            var num = idx % perGrade + 1;
            var males = new List<MeetAthleteEntry>(15);
            var females = new List<MeetAthleteEntry>(15);
            for (var slot = 0; slot < 30; slot++)
            {
                var ordinal = idx * 30 + slot;
                var name = names[ordinal * 181 % names.Length];
                var bib = ((idx + 1) * 100 + slot + 1).ToString("D4", CultureInfo.InvariantCulture);
                var entry = new MeetAthleteEntry(name, bib);
                if (slot < 15) males.Add(entry); else females.Add(entry);
            }
            classList.Add(new MeetClassBlock(grade, num, males, females));
        }

        var pools = classList.GroupBy(c => c.Grade).Select(g => new MeetGradePool(g.Key, g.ToList())).ToList();
        var plan = new List<MeetSectionPlan>(MeetSections.Length);
        foreach (var sec in MeetSections)
        {
            var slots = new List<MeetSlotPlan>();
            foreach (var pool in pools)
            {
                foreach (var spec in sec.Slots)
                {
                    if (spec.IsTeam)
                    {
                        var teamCls = pool.Classes.Take(Math.Min(spec.TeamClasses, pool.Classes.Count)).ToList();
                        var heats = new List<MeetHeatPlan>();
                        for (var s = 0; s < teamCls.Count; s += 8)
                        {
                            var page = teamCls.Skip(s).Take(8).Select(c => new MeetPlannedEntry("", "", c.Number)).ToList();
                            heats.Add(new MeetHeatPlan(s / 8 + 1, page));
                        }
                        slots.Add(new MeetSlotPlan(pool.Grade, spec.Gender, spec.EventName, spec.Stage, true, heats));
                    }
                    else
                    {
                        var picked = pool.Pick(spec.Gender, spec.EntryCount);
                        var entries = picked.Select(p => new MeetPlannedEntry(p.Athlete.Bib, p.Athlete.Name, p.Class.Number)).ToList();
                        var heats = new List<MeetHeatPlan>();
                        var heatSize = spec.SingleHeat ? int.MaxValue : 8;
                        for (var s = 0; s < entries.Count; s += heatSize)
                        {
                            var page = entries.Skip(s).Take(heatSize).ToList();
                            heats.Add(new MeetHeatPlan(s / heatSize + 1, page));
                        }
                        slots.Add(new MeetSlotPlan(pool.Grade, spec.Gender, spec.EventName, spec.Stage, false, heats));
                    }
                }
            }
            plan.Add(new MeetSectionPlan(sec, slots));
        }

        var path = Path.Combine(directory, "示例中学田径运动会秩序册.xlsx");
        using var wb = new XLWorkbook();

        // 代表队名单
        var roster = wb.AddWorksheet("代表队名单");
        roster.Cell(1, 1).Value = "代表队名单";
        var rRow = 3;
        for (var idx = 0; idx < classList.Count; idx++)
        {
            var c = classList[idx];
            roster.Cell(rRow++, 1).Value = $"{c.Grade} {c.Number}班 ({c.Count})人";
            roster.Cell(rRow, 1).Value = "领队: "; roster.Cell(rRow++, 2).Value = MeetStaff[idx % MeetStaff.Length];
            roster.Cell(rRow, 1).Value = "教练: "; roster.Cell(rRow++, 2).Value = MeetStaff[(idx + 5) % MeetStaff.Length];
            roster.Cell(rRow, 1).Value = "工作人员: "; roster.Cell(rRow++, 2).Value = MeetStaff[(idx + 9) % MeetStaff.Length];
            rRow = WriteMeetGender(roster, rRow, "男子", c.Males);
            rRow = WriteMeetGender(roster, rRow, "女子", c.Females);
        }

        // 竞赛日程
        var sched = wb.AddWorksheet("竞赛日程");
        sched.Cell(1, 1).Value = "示例中学田径运动会";
        var sRow = 3;
        foreach (var sp in plan)
        {
            sched.Cell(sRow, 1).Value = $"{sp.Section.DateText}  {sp.Section.Period}  {sp.Section.Section}";
            sRow += 2;
            string[] heads = ["序号", "组别", "性别", "比赛项目", "赛次", "人数", "组数", "录取", "时间"];
            for (var i = 0; i < heads.Length; i++) sched.Cell(sRow, 1 + i).Value = heads[i];
            sRow++;
            var clock = new TimeOnly(sp.Section.Period == "上午" ? 8 : 14, 30);
            var seq = 1;
            foreach (var slot in sp.Slots)
            {
                sched.Cell(sRow, 1).Value = seq++;
                sched.Cell(sRow, 2).Value = slot.Grade;
                sched.Cell(sRow, 3).Value = slot.Gender;
                sched.Cell(sRow, 4).Value = slot.EventName;
                sched.Cell(sRow, 5).Value = slot.Stage;
                sched.Cell(sRow, 6).Value = slot.EntryCount;
                sched.Cell(sRow, 7).Value = Math.Max(1, slot.Heats.Count);
                sched.Cell(sRow, 8).Value = slot.IsTeam ? 8 : 7;
                sched.Cell(sRow, 9).Value = clock.ToString("HH:mm", CultureInfo.InvariantCulture);
                sRow++;
                clock = clock.AddMinutes(8);
            }
        }

        // 项目分组表
        var grp = wb.AddWorksheet("项目分组表");
        grp.Cell(1, 1).Value = "项目分组表";
        var gRow = 2;
        foreach (var slot in plan.SelectMany(s => s.Slots))
        {
            grp.Cell(gRow, 1).Value = slot.Grade;
            grp.Cell(gRow, 3).Value = slot.FullEventName;
            grp.Cell(gRow, 6).Value = slot.Stage;
            grp.Cell(gRow, 7).Value = slot.IsTeam
                ? $"{slot.EntryCount}队/{Math.Max(1, slot.Heats.Count)}组/取 8 名"
                : $"{slot.EntryCount}人/{Math.Max(1, slot.Heats.Count)}组/取 7 名";
            gRow++;
            foreach (var heat in slot.Heats)
            {
                if (slot.IsTeam)
                {
                    grp.Cell(gRow, 1).Value = $"第 {heat.Number} 组";
                    for (var i = 0; i < heat.Entries.Count; i++) grp.Cell(gRow, 2 + i).Value = i + 1;
                    gRow++;
                    for (var i = 0; i < heat.Entries.Count; i++) grp.Cell(gRow, 2 + i).Value = heat.Entries[i].ClassNumber + "班";
                    gRow++;
                }
                else
                {
                    for (var ps = 0; ps < heat.Entries.Count; ps += 8)
                    {
                        var page = heat.Entries.Skip(ps).Take(8).ToList();
                        grp.Cell(gRow, 1).Value = ps == 0 ? $"第 {heat.Number} 组" : string.Empty;
                        for (var i = 0; i < page.Count; i++) grp.Cell(gRow, 2 + i).Value = ps + i + 1;
                        gRow++;
                        for (var i = 0; i < page.Count; i++) grp.Cell(gRow, 2 + i).Value = page[i].Bib;
                        gRow++;
                        for (var i = 0; i < page.Count; i++) grp.Cell(gRow, 2 + i).Value = page[i].Name;
                        gRow++;
                        for (var i = 0; i < page.Count; i++) grp.Cell(gRow, 2 + i).Value = page[i].ClassNumber + "班";
                        gRow++;
                    }
                }
            }
        }

        wb.SaveAs(path);
        return path;
    }

    private static int WriteMeetGender(IXLWorksheet sheet, int row, string gender, IReadOnlyList<MeetAthleteEntry> athletes)
    {
        for (var start = 0; start < athletes.Count; start += 4)
        {
            if (start == 0) sheet.Cell(row, 1).Value = gender;
            for (var offset = 0; offset < 4 && start + offset < athletes.Count; offset++)
            {
                var a = athletes[start + offset];
                sheet.Cell(row, 2 + offset * 2).Value = a.Bib;
                sheet.Cell(row, 3 + offset * 2).Value = a.Name;
            }
            row++;
        }
        return row;
    }
}
