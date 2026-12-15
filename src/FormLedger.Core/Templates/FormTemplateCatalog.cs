using FormLedger.Core.Models;

namespace FormLedger.Core.Templates;

/// <summary>
/// 内置模板库。全部是数据描述；新增模板只在这里加一条，
/// 引擎（构建、导出、预览）不需要改。
/// </summary>
public static class FormTemplateCatalog
{
    public static IReadOnlyList<FormTemplate> All { get; } =
    [
        new FormTemplate(
            "roster", "花名册", "班级名册",
            "一人一行：学号、姓名、性别与备注，打印后贴在讲台或交给任课老师。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("number", "学号", FormColumnKind.RosterField, 12, FormColumn.NumberField),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("gender", "性别", FormColumnKind.RosterField, 6, FormColumn.GenderField),
                new FormColumn("note", "备注", FormColumnKind.Blank, 22),
            ],
            [], 0, 0, null),

        new FormTemplate(
            "homework-log", "作业登记表", "日常登记",
            "日期列按起始日期自动铺开，可跳过周末；格子里记「交 / 缺 / 补」。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("number", "学号", FormColumnKind.RosterField, 12, FormColumn.NumberField),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("span", "日期", FormColumnKind.Date, 8),
                new FormColumn("note", "备注", FormColumnKind.Blank, 16),
            ],
            [], 0, 10, null, DefaultSkipWeekends: true),

        new FormTemplate(
            "score-log", "成绩登记表", "日常登记",
            "每次考试一列，填完一学期就是一份完整的成绩流水。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("number", "学号", FormColumnKind.RosterField, 12, FormColumn.NumberField),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("span", "考试", FormColumnKind.Period, 9),
                new FormColumn("note", "备注", FormColumnKind.Blank, 16),
            ],
            [], 0, 8, "次"),

        new FormTemplate(
            "behavior-log", "课堂表现记录", "日常登记",
            "按日期记加减分，期末汇总时一列一列看得清。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("span", "日期", FormColumnKind.Date, 8),
                new FormColumn("note", "备注", FormColumnKind.Blank, 18),
            ],
            [], 0, 10, null, DefaultSkipWeekends: true),

        new FormTemplate(
            "duty-roster", "值日表", "班务",
            "岗位一行一项，每周一列；名单可选，格子里写当周值日生。",
            FormRowSource.Labels,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("label", "岗位", FormColumnKind.RowLabel, 12, Removable: false),
                new FormColumn("span", "周次", FormColumnKind.Period, 10),
                new FormColumn("note", "备注", FormColumnKind.Blank, 16),
            ],
            ["扫地", "拖地", "擦黑板", "倒垃圾", "整理讲台", "关门窗"], 6, 8, "周"),

        new FormTemplate(
            "leave-log", "请假登记表", "班务",
            "整表空白、按时间顺序手写：起止时间、事由与家长确认。",
            FormRowSource.Blank,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("student", "姓名", FormColumnKind.Blank, 10),
                new FormColumn("start", "开始时间", FormColumnKind.Blank, 14),
                new FormColumn("end", "结束时间", FormColumnKind.Blank, 14),
                new FormColumn("reason", "事由", FormColumnKind.Blank, 22),
                new FormColumn("parent", "家长确认", FormColumnKind.Blank, 10),
                new FormColumn("note", "备注", FormColumnKind.Blank, 16),
            ],
            [], 12, 0, null, RowHeight: 48),

        new FormTemplate(
            "parent-contact", "家长联系记录", "班务",
            "每次沟通一行：对象、方式与要点，后续跟进不漏。",
            FormRowSource.Blank,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("date", "日期", FormColumnKind.Blank, 12),
                new FormColumn("student", "学生姓名", FormColumnKind.Blank, 10),
                new FormColumn("relation", "家长 / 关系", FormColumnKind.Blank, 10),
                new FormColumn("phone", "联系方式", FormColumnKind.Blank, 14),
                new FormColumn("points", "沟通要点", FormColumnKind.Blank, 30),
                new FormColumn("follow", "跟进", FormColumnKind.Blank, 14),
            ],
            [], 12, 0, null, RowHeight: 64),

        new FormTemplate(
            "group-points", "小组积分表", "班务",
            "名单里有小组就按小组分行，没有就生成「第 N 组」；每周一列记积分。",
            FormRowSource.Groups,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("label", "小组", FormColumnKind.RowLabel, 12, Removable: false),
                new FormColumn("span", "周次", FormColumnKind.Period, 9),
                new FormColumn("total", "总分", FormColumnKind.Blank, 10),
            ],
            [], 6, 10, "周"),

        new FormTemplate(
            "attendance-log", "出勤登记表", "日常登记",
            "每天一列记录到校、迟到或请假，按名单逐人核对。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("number", "学号", FormColumnKind.RosterField, 12, FormColumn.NumberField),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("span", "日期", FormColumnKind.Date, 8),
                new FormColumn("note", "备注", FormColumnKind.Blank, 16),
            ],
            [], 0, 20, null, DefaultSkipWeekends: true),

        new FormTemplate(
            "reading-log", "阅读记录表", "学习",
            "按学生记录阅读日期、书目与页数，便于整理阶段阅读情况。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("date", "阅读日期", FormColumnKind.Blank, 12),
                new FormColumn("book", "书名", FormColumnKind.Blank, 22),
                new FormColumn("pages", "页数", FormColumnKind.Blank, 8),
                new FormColumn("reflection", "阅读摘记", FormColumnKind.Blank, 28),
            ],
            [], 0, 0, null, RowHeight: 52),

        new FormTemplate(
            "class-materials", "学习用品检查表", "学习",
            "逐人检查课本、练习册与文具，空白格留作勾记。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("textbook", "课本", FormColumnKind.Blank, 10),
                new FormColumn("workbook", "练习册", FormColumnKind.Blank, 12),
                new FormColumn("stationery", "文具", FormColumnKind.Blank, 10),
                new FormColumn("note", "备注", FormColumnKind.Blank, 18),
            ],
            [], 0, 0, null),

        new FormTemplate(
            "health-check", "健康情况登记表", "学生信息",
            "用于班级健康情况登记，姓名来自名单，其余信息由老师填写。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("date", "登记日期", FormColumnKind.Blank, 12),
                new FormColumn("condition", "情况说明", FormColumnKind.Blank, 24),
                new FormColumn("contact", "联系家长", FormColumnKind.Blank, 14),
                new FormColumn("follow", "处理 / 跟进", FormColumnKind.Blank, 22),
            ],
            [], 0, 0, null, RowHeight: 56),

        new FormTemplate(
            "uniform-order", "校服尺码统计表", "学生信息",
            "按名单汇总尺码与数量，便于班级统一登记和核对。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("number", "学号", FormColumnKind.RosterField, 12, FormColumn.NumberField),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("gender", "性别", FormColumnKind.RosterField, 6, FormColumn.GenderField),
                new FormColumn("size", "尺码", FormColumnKind.Blank, 10),
                new FormColumn("quantity", "数量", FormColumnKind.Blank, 8),
                new FormColumn("note", "备注", FormColumnKind.Blank, 16),
            ],
            [], 0, 0, null),

        new FormTemplate(
            "book-loan", "图书借阅登记表", "班务",
            "逐笔记录学生借书与归还情况，可直接作为纸质借阅台账。",
            FormRowSource.Blank,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("date", "借阅日期", FormColumnKind.Blank, 12),
                new FormColumn("student", "学生姓名", FormColumnKind.Blank, 10),
                new FormColumn("book", "书名 / 编号", FormColumnKind.Blank, 22),
                new FormColumn("return", "归还日期", FormColumnKind.Blank, 12),
                new FormColumn("status", "状态", FormColumnKind.Blank, 10),
                new FormColumn("note", "备注", FormColumnKind.Blank, 18),
            ],
            [], 16, 0, null, RowHeight: 48),

        new FormTemplate(
            "classroom-jobs", "教室岗位安排表", "班务",
            "按岗位分行、每周一列，安排讲台、门窗与电教设备维护。",
            FormRowSource.Labels,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("label", "岗位", FormColumnKind.RowLabel, 16, Removable: false),
                new FormColumn("span", "周次", FormColumnKind.Period, 10),
                new FormColumn("note", "备注", FormColumnKind.Blank, 18),
            ],
            ["讲台整理", "黑板维护", "门窗检查", "电教设备", "图书角", "绿植养护"], 6, 4, "周"),

        new FormTemplate(
            "group-rotation", "小组轮值表", "班务",
            "按名单小组或默认组别分行，记录各组每周承担的轮值任务。",
            FormRowSource.Groups,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("label", "小组", FormColumnKind.RowLabel, 12, Removable: false),
                new FormColumn("span", "周次", FormColumnKind.Period, 10),
                new FormColumn("task", "轮值任务", FormColumnKind.Blank, 20),
                new FormColumn("note", "备注", FormColumnKind.Blank, 16),
            ],
            [], 6, 4, "周"),

        new FormTemplate(
            "incident-log", "班级情况记录表", "班务",
            "按时间记录学生情况、处理方式与后续跟进，留存班级工作记录。",
            FormRowSource.Blank,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("date", "日期 / 时间", FormColumnKind.Blank, 14),
                new FormColumn("student", "相关学生", FormColumnKind.Blank, 12),
                new FormColumn("description", "情况记录", FormColumnKind.Blank, 28),
                new FormColumn("action", "处理方式", FormColumnKind.Blank, 22),
                new FormColumn("follow", "后续跟进", FormColumnKind.Blank, 20),
            ],
            [], 12, 0, null, RowHeight: 64),

        new FormTemplate(
            "activity-signup", "班级活动报名表", "学生信息",
            "按名单登记活动意向、参与确认与备注，方便班级汇总。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("gender", "性别", FormColumnKind.RosterField, 6, FormColumn.GenderField),
                new FormColumn("activity", "活动 / 项目", FormColumnKind.Blank, 20),
                new FormColumn("confirmed", "参与确认", FormColumnKind.Blank, 12),
                new FormColumn("note", "备注", FormColumnKind.Blank, 20),
            ],
            [], 0, 0, null),

        new FormTemplate(
            "parent-meeting", "家长会签到表", "家校联系",
            "记录到会家长、学生姓名与联系方式，供家长会签到和后续联系。",
            FormRowSource.Blank,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("student", "学生姓名", FormColumnKind.Blank, 12),
                new FormColumn("parent", "家长姓名", FormColumnKind.Blank, 12),
                new FormColumn("phone", "联系电话", FormColumnKind.Blank, 16),
                new FormColumn("attended", "是否到会", FormColumnKind.Blank, 10),
                new FormColumn("signature", "签名", FormColumnKind.Blank, 18),
                new FormColumn("note", "备注", FormColumnKind.Blank, 16),
            ],
            [], 16, 0, null, RowHeight: 48),

        new FormTemplate(
            "home-reading", "家庭阅读反馈表", "家校联系",
            "按名单汇总家庭阅读日期、时长与家长反馈，便于定期回收。",
            FormRowSource.Roster,
            [
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("date", "阅读日期", FormColumnKind.Blank, 12),
                new FormColumn("duration", "阅读时长", FormColumnKind.Blank, 12),
                new FormColumn("content", "阅读内容", FormColumnKind.Blank, 22),
                new FormColumn("feedback", "家长反馈", FormColumnKind.Blank, 24),
            ],
            [], 0, 0, null, RowHeight: 52),
    ];

    public static FormTemplate? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(template => string.Equals(template.Id, id, StringComparison.Ordinal));
}
