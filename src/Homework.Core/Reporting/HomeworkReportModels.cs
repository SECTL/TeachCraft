using Homework.Core.Recognition;

namespace Homework.Core.Reporting;

/// <summary>讲义报告版式：普通试卷讲义或作文讲义。</summary>
public enum HomeworkReportHandoutKind
{
    Paper,
    Essay,
}

/// <summary>报告预览与导出的两份独立载体页签。</summary>
public enum HomeworkReportTab
{
    Handout,
    ScoreSheet,
}

/// <summary>普通试卷讲义末尾「要讲的题目」默认筛选策略。</summary>
public enum ReportQuestionFilterPreset
{
    /// <summary>错的人占多数（错误人数 / 已批人数 &gt; 50%）。</summary>
    MajorityWrong,

    /// <summary>重点讲评 + 选择性讲解（正确率 &lt; 60%）。</summary>
    Below60,

    /// <summary>含思维点拨（正确率 &lt; 85%）。</summary>
    Below85,

    /// <summary>全部已批改题目。</summary>
    All,
}

/// <summary>当某道要讲题「错的人占多数」时的学生名单呈现方式。</summary>
public enum ReportWrongListMajorityMode
{
    /// <summary>默认：无论错的人多少，始终完整列出全部做错学生。</summary>
    AlwaysListWrong,

    /// <summary>错误过半时标注「多数同学答错」并改为仅列答对学生。</summary>
    ShowCorrectWhenMajorityWrong,
}

/// <summary>小分表单元格呈现模式。</summary>
public enum ScoreSheetCellMode
{
    /// <summary>对错符号（✓ / × / ½ / 空），对齐图 4。</summary>
    Symbol,

    /// <summary>实得分数值。</summary>
    Score,

    /// <summary>对错符号与实得分并显。</summary>
    SymbolAndScore,
}

/// <summary>普通试卷讲义「合格率」圆环计算口径。</summary>
public enum ReportPassRateMode
{
    /// <summary>单档占比：合格档【60%~80%）占实交人数比例，对齐图 3。</summary>
    Tier60To80,

    /// <summary>累计及格率：≥60% 占实交人数比例。</summary>
    Cumulative60Plus,
}

/// <summary>报告 PDF 与预览纸张方向（A4）。</summary>
public enum ReportOrientation
{
    Portrait,
    Landscape,
}

/// <summary>作文讲义学生总分分层预设。</summary>
public enum EssayTierPreset
{
    /// <summary>四档（A / B / C / D，对齐图 1）。</summary>
    StandardABCD,

    /// <summary>六档细分（A+ / A / B+ / B / C / D）。</summary>
    DetailedAPlusToD,
}

/// <summary>报告构建与排版选项（纯数据，不落盘）。</summary>
public sealed record HomeworkReportOptions(
    HomeworkReportHandoutKind? HandoutKindOverride = null,
    string? ClassNameFilter = null,
    ReportQuestionFilterPreset QuestionFilterPreset = ReportQuestionFilterPreset.MajorityWrong,
    IReadOnlySet<string>? CustomQuestionIds = null,
    ReportWrongListMajorityMode WrongListMajorityMode = ReportWrongListMajorityMode.AlwaysListWrong,
    bool IncludeQuestionCrop = false,
    ReportPassRateMode PassRateMode = ReportPassRateMode.Tier60To80,
    bool UseScoreRateForPaper = false,
    ScoreSheetCellMode ScoreSheetCellMode = ScoreSheetCellMode.Symbol,
    ReportOrientation ScoreSheetOrientation = ReportOrientation.Landscape,
    EssayTierPreset EssayTierPreset = EssayTierPreset.StandardABCD,
    int EssayHighlightMaxCount = 8,
    bool EssayShowAllStudentsInScoreTable = true,
    bool EssayShortenStudentNumber = true,
    IReadOnlySet<Guid>? IncludedBatchIds = null)
{
    public static HomeworkReportOptions Default { get; } = new();
}

/// <summary>原卷空白题目裁图定位规格（仅在 Paper 模式且存在本地空白原卷时产生）。</summary>
public sealed record ReportQuestionCropSpec(
    int ReferencePageNumber,
    NormalizedRect Rect);

/// <summary>做错 / 答对学生条目。</summary>
public sealed record ReportStudentMark(
    Guid StudentId,
    string DisplayName,
    string Note = "");

/// <summary>普通试卷讲义与小分表共用的学生分层行。</summary>
public sealed record ReportTierGroup(
    string Name,
    string RangeLabel,
    int Count,
    double Ratio,
    IReadOnlyList<string> StudentNames,
    string ColorKey);

/// <summary>题目整体分析讲评建议分组行。</summary>
public sealed record ReportAdviceGroup(
    string Name,
    string RangeLabel,
    IReadOnlyList<string> QuestionIds,
    IReadOnlyList<string> DisplayLabels);

/// <summary>普通试卷单题统计与讲评详情。</summary>
public sealed record ReportQuestionDetail(
    string QuestionId,
    string DisplayLabel,
    string PromptText,
    string ReferenceAnswer,
    string? Rubric,
    double MaxScore,
    int GradedCount,
    int CorrectCount,
    int PartialCount,
    int IncorrectCount,
    int BlankCount,
    int UnreadableCount,
    double CorrectRate,
    double AverageScoreRate,
    double AverageScore,
    bool IsMajorityWrong,
    string AdviceGroupName,
    IReadOnlyList<ReportStudentMark> WrongStudents,
    IReadOnlyList<ReportStudentMark> CorrectStudents,
    bool IsEssayQuestion,
    ReportQuestionCropSpec? CropSpec = null)
{
    /// <summary>需要重点关注或记入小分表「错误人数」的未全对人数（错误 + 部分对 + 空白）。</summary>
    public int WrongTotalCount => IncorrectCount + PartialCount + BlankCount;
}

/// <summary>普通试卷讲义数据模型（对齐图 3 + 要讲题目与错题名单）。</summary>
public sealed record PaperHandoutData(
    int TotalStudents,
    int SubmittedCount,
    double SubmissionRate,
    IReadOnlyList<string> UnsubmittedNames,
    double AverageRate,
    double ExcellentRate,
    double GoodRate,
    double PassRate,
    string PassRateLabel,
    bool UsesScoreRate,
    IReadOnlyList<ReportTierGroup> StudentTiers,
    IReadOnlyList<ReportAdviceGroup> AdviceGroups,
    IReadOnlyList<ReportQuestionDetail> AllQuestions,
    IReadOnlyList<ReportQuestionDetail> SelectedLectureQuestions);

/// <summary>作文维度等级分段统计（对齐图 1–2 水平堆叠条）。</summary>
public sealed record EssayDimensionSegment(
    string TierLabel,
    string RangeText,
    int Count,
    double Ratio,
    string ColorKey);

/// <summary>作文单一评分维度全班统计。</summary>
public sealed record EssayDimensionStat(
    string Name,
    double MaxScore,
    double AverageScore,
    IReadOnlyList<EssayDimensionSegment> Segments,
    IReadOnlyList<string> TopAPlusStudents,
    IReadOnlyList<string> BottomDStudents);

/// <summary>班级作文精彩描写条目。</summary>
public sealed record EssayHighlightEntry(
    string StudentName,
    string OriginalSentence,
    string Comment,
    double StudentScore);

/// <summary>作文讲义底部成绩表学生行。</summary>
public sealed record EssayStudentScoreEntry(
    Guid StudentId,
    string DisplayName,
    string StudentNumber,
    string ShortStudentNumber,
    double EarnedScore,
    double MaxScore,
    string GradeLabel);

/// <summary>作文讲义数据模型（对齐图 1–2）。</summary>
public sealed record EssayHandoutData(
    double MaxScore,
    double AverageScore,
    double HighestScore,
    double LowestScore,
    int TotalStudents,
    int SubmittedCount,
    double SubmissionRate,
    IReadOnlyList<string> UnsubmittedNames,
    IReadOnlyList<ReportTierGroup> StudentTiers,
    string DominantGenre,
    string GenreDistributionText,
    IReadOnlyList<EssayDimensionStat> DimensionStats,
    IReadOnlyList<EssayHighlightEntry> Highlights,
    IReadOnlyList<EssayStudentScoreEntry> StudentScores);

/// <summary>小分表列头（单题）。</summary>
public sealed record ScoreSheetQuestionColumn(
    string QuestionId,
    string DisplayLabel,
    double MaxScore,
    double AverageRate,
    double AverageScore,
    int WrongCount);

/// <summary>小分表单个学生 × 单道题单元格状态。</summary>
public enum ScoreSheetCellKind
{
    NotApplicable,
    Correct,
    Incorrect,
    Partial,
    Blank,
    Unreadable,
}

/// <summary>小分表单个单元格。</summary>
public sealed record ScoreSheetCell(
    ScoreSheetCellKind Kind,
    double EarnedScore,
    double MaxScore);

/// <summary>小分表单个学生行。</summary>
public sealed record ScoreSheetStudentRow(
    Guid StudentId,
    string DisplayName,
    string StudentNumber,
    string ClassName,
    bool IsSubmitted,
    double PersonalRate,
    double TotalEarnedScore,
    double TotalMaxScore,
    IReadOnlyList<ScoreSheetCell> Cells);

/// <summary>独立小分表报告数据（对齐图 4）。</summary>
public sealed record ScoreSheetData(
    string Title,
    string ClassLabel,
    double ClassAverageRate,
    double ClassAverageScore,
    double TotalMaxScore,
    bool UsesScoreRate,
    IReadOnlyList<ScoreSheetQuestionColumn> Questions,
    IReadOnlyList<ScoreSheetStudentRow> Rows);

/// <summary>报告生成完整数据聚合结果（预览、PDF、Excel、打印唯一数据源）。</summary>
public sealed record HomeworkReportData(
    string Title,
    string DateSubtitle,
    string ClassLabel,
    IReadOnlyList<string> SourceBatchNames,
    IReadOnlyList<string> AvailableClasses,
    HomeworkReportHandoutKind DefaultHandoutKind,
    bool HasPaperData,
    bool HasEssayData,
    bool CanIncludeQuestionCrop,
    PaperHandoutData PaperHandout,
    EssayHandoutData? EssayHandout,
    ScoreSheetData ScoreSheet);

/// <summary>作业/批次报告中文文案与标签辅助。</summary>
public static class HomeworkReportText
{
    public static string HandoutKindLabel(HomeworkReportHandoutKind kind) => kind switch
    {
        HomeworkReportHandoutKind.Essay => "作文讲义",
        _ => "试卷讲义",
    };

    public static string FilterPresetLabel(ReportQuestionFilterPreset preset) => preset switch
    {
        ReportQuestionFilterPreset.MajorityWrong => "错的人占多数（错误率 > 50%）",
        ReportQuestionFilterPreset.Below60 => "重点讲评与选择性讲解（正确率 < 60%）",
        ReportQuestionFilterPreset.Below85 => "含思维点拨（正确率 < 85%）",
        _ => "全部题目",
    };

    public static string MajorityModeLabel(ReportWrongListMajorityMode mode) => mode switch
    {
        ReportWrongListMajorityMode.ShowCorrectWhenMajorityWrong => "过半答错时仅列答对学生",
        _ => "始终列出全部做错学生",
    };

    public static string CellModeLabel(ScoreSheetCellMode mode) => mode switch
    {
        ScoreSheetCellMode.Score => "实得分",
        ScoreSheetCellMode.SymbolAndScore => "符号 + 得分",
        _ => "对错符号（√ / ×）",
    };

    public static string PassRateModeLabel(ReportPassRateMode mode) => mode switch
    {
        ReportPassRateMode.Cumulative60Plus => "累计及格率（≥60%）",
        _ => "合格档占比（60%~80%）",
    };

    public static string OrientationLabel(ReportOrientation orientation) => orientation switch
    {
        ReportOrientation.Portrait => "A4 纵向",
        _ => "A4 横向",
    };

    public static string EssayTierPresetLabel(EssayTierPreset preset) => preset switch
    {
        EssayTierPreset.DetailedAPlusToD => "细分六档（A+ / A / B+ / B / C / D）",
        _ => "标准四档（A / B / C / D）",
    };

    public static string FormatPercent(double ratio)
    {
        var pct = Math.Round(Math.Clamp(ratio, 0d, 1d) * 100d, 1, MidpointRounding.AwayFromZero);
        return pct == Math.Floor(pct) ? $"{pct:0}%" : $"{pct:0.#}%";
    }
}
