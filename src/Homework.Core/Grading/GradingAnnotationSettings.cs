using System.Text.Json.Serialization;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>卷面总分 / 汇总结果展示制式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingSummaryDisplayMode
{
    /// <summary>分数制（如 85）。</summary>
    Score,

    /// <summary>得分率（如 85%）。</summary>
    Rate,

    /// <summary>等级制（优秀 / 良好 / 中等 / 及格 / 待改进）。</summary>
    Grade,

    /// <summary>不展示总分，仅保留每题对错。</summary>
    None,
}

/// <summary>批阅笔迹颜色。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingMarkColor
{
    Red,
    Coral,
    Green,
    Blue,
}

/// <summary>正确标记笔迹样式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CorrectMarkStroke
{
    ClassicCheck,
    SoftCheck,
    CrispCheck,
}

/// <summary>半对标记笔迹样式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PartialMarkStroke
{
    CheckSlash,
    SlashOnly,
    HalfCheck,
}

/// <summary>错误标记笔迹样式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum IncorrectMarkStroke
{
    Cross,
    Circle,
    Backslash,
}

/// <summary>答题卡选择题留痕样式：直接在原填涂选项上印色块框，或沿用手写勾叉。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingChoiceMarkMode
{
    /// <summary>色块框选：在学生填涂的原选项框上叠加半透明彩色框（对绿/错红/待审橙），清晰不遮字。</summary>
    ColorBox,

    /// <summary>手写勾叉：按传统 ✓ / ✕ 笔迹标记。</summary>
    PenStroke,
}

/// <summary>解答题批改策略。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingSubjectiveStrategy
{
    /// <summary>按步骤批：逐步骤审查并按关键步骤给分。</summary>
    ByStep,

    /// <summary>按答案批：主要依据最终答案判定。</summary>
    ByAnswer,
}

/// <summary>客观题错题标记方式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingObjectiveWrongMark
{
    /// <summary>仅批对错。</summary>
    VerdictOnly,

    /// <summary>在错题旁标注正确答案。</summary>
    ShowCorrectAnswer,
}

/// <summary>解答题错题标记方式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingSubjectiveWrongMark
{
    /// <summary>仅批对错。</summary>
    VerdictOnly,

    /// <summary>在错题旁标错因分析。</summary>
    ShowErrorReason,

    /// <summary>在错题旁标步骤得分明细。</summary>
    ShowStepScoreBreakdown,

    /// <summary>在错题旁标正确答案。</summary>
    ShowCorrectAnswer,
}

/// <summary>留痕给分显示方式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingScoreCalloutMode
{
    /// <summary>不标单题分数。</summary>
    None,

    /// <summary>强调得分（如 +5）。</summary>
    EarnedPoints,

    /// <summary>强调扣分（如 -2）。</summary>
    DeductedPoints,
}

/// <summary>
/// 批改配置（决定 AI 与老师如何判分以及重点输出什么反馈）。
/// 随模板保存，也可存为本机常用默认设置；并供 WorkBuddy Skill / MCP 协同询问与传递。
/// </summary>
public sealed record GradingPolicy(
    GradingSubjectiveStrategy SubjectiveStrategy = GradingSubjectiveStrategy.ByStep,
    GradingObjectiveWrongMark ObjectiveWrongMark = GradingObjectiveWrongMark.VerdictOnly,
    GradingSubjectiveWrongMark SubjectiveWrongMark = GradingSubjectiveWrongMark.ShowErrorReason,
    GradingScoreCalloutMode ScoreCalloutMode = GradingScoreCalloutMode.None)
{
    public static GradingPolicy Default { get; } = new();

    /// <summary>将批改配置中的标记策略同步投影到留痕样式。</summary>
    public GradingMarkStyle ApplyTo(GradingMarkStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return style with
        {
            ShowObjectiveCorrectAnswer = ObjectiveWrongMark == GradingObjectiveWrongMark.ShowCorrectAnswer,
            ShowSubjectiveErrorReason = SubjectiveWrongMark == GradingSubjectiveWrongMark.ShowErrorReason,
            ShowStepScores = SubjectiveWrongMark == GradingSubjectiveWrongMark.ShowStepScoreBreakdown,
            ShowSubjectiveCorrectAnswer = SubjectiveWrongMark == GradingSubjectiveWrongMark.ShowCorrectAnswer,
            ScoreCalloutMode = ScoreCalloutMode,
        };
    }

    public string Summary()
    {
        var subj = GradingAnnotationText.SubjectiveStrategyLabel(SubjectiveStrategy);
        var obj = GradingAnnotationText.ObjectiveWrongMarkLabel(ObjectiveWrongMark);
        var subjWrong = GradingAnnotationText.SubjectiveWrongMarkLabel(SubjectiveWrongMark);
        var callout = GradingAnnotationText.ScoreCalloutLabel(ScoreCalloutMode);
        return $"{subj} · 客观题{obj} · 解答题{subjWrong} · {callout}";
    }

    /// <summary>生成给 AI 批改提示词附加的中文策略指令。</summary>
    public string BuildPromptInstructions()
    {
        var strategyText = SubjectiveStrategy == GradingSubjectiveStrategy.ByStep
            ? "按步骤批（关注关键推理与计算步骤，部分正确判 partial 并在 reason/step_breakdown 写明步骤得失分）"
            : "按答案批（主要依据最终结论判定正误，仍需简述核心依据）";

        var objWrongText = ObjectiveWrongMark == GradingObjectiveWrongMark.ShowCorrectAnswer
            ? "客观题做错时必须在 correct_answer 中给出明确正确答案，以便卷面标注"
            : "客观题仅批对错（仍照常回填 correct_answer 便于核对）";

        var subjWrongText = SubjectiveWrongMark switch
        {
            GradingSubjectiveWrongMark.VerdictOnly => "解答题仅批对错，reason 保持一句话简述",
            GradingSubjectiveWrongMark.ShowStepScoreBreakdown => "解答题做错或部分正确时，必须在 step_breakdown 中给出简明步骤得分明细（如“列式+2，计算-1”）",
            GradingSubjectiveWrongMark.ShowCorrectAnswer => "解答题做错或部分正确时，必须在 correct_answer 中给出完整简洁的正确答案",
            _ => "解答题做错或部分正确时，必须在 reason 中写清具体错因分析（如公式误用、符号错误、单位漏写、漏答小问）",
        };

        var calloutText = ScoreCalloutMode switch
        {
            GradingScoreCalloutMode.EarnedPoints => "留痕给分偏好：强调得分（如 +5）；请在 step_breakdown 或 reason 中清晰给出建议得分",
            GradingScoreCalloutMode.DeductedPoints => "留痕给分偏好：强调扣分（如 -2）；请在 step_breakdown 或 reason 中清晰说明扣分点",
            _ => "留痕给分偏好：不单独强调单题加减分",
        };

        return $"批改策略要求：\n- 解答题批改：{strategyText}\n- 客观题错题标记：{objWrongText}\n- 解答题错题标记：{subjWrongText}\n- {calloutText}";
    }
}

/// <summary>学生基础信息印章内容（用于正面统一位置绘制姓名 / 学号）。</summary>
public sealed record GradingStudentStampInfo(
    string? Name = null,
    string? Number = null);

/// <summary>等级制阈值项：得分率达到 <see cref="MinPercent"/>（0–100）时映射为 <see cref="Label"/>。</summary>
public sealed record GradingGradeThreshold(string Label, double MinPercent)
{
    public static readonly IReadOnlyList<GradingGradeThreshold> DefaultSet =
    [
        new("优秀", 90d),
        new("良好", 80d),
        new("中等", 70d),
        new("及格", 60d),
        new("待改进", 0d),
    ];
}

/// <summary>
/// 卷面留痕样式设置：总分/汇总多选展示、学生基础信息（姓名/学号/打印日期）、
/// 对/半对/错笔迹形状与墨色、过程批改框/错因、大题/小题得分与等级阈值。
/// 默认墨色与既有 <see cref="GradingMarkRenderer"/> 一致（正确绿 / 半对暖橙 / 错误红），
/// 保证未自定义时渲染行为完全向后兼容。
/// </summary>
public sealed record GradingMarkStyle(
    GradingSummaryDisplayMode SummaryDisplayMode = GradingSummaryDisplayMode.Score,
    CorrectMarkStroke CorrectStroke = CorrectMarkStroke.ClassicCheck,
    GradingMarkColor CorrectColor = GradingMarkColor.Green,
    PartialMarkStroke PartialStroke = PartialMarkStroke.CheckSlash,
    GradingMarkColor PartialColor = GradingMarkColor.Coral,
    IncorrectMarkStroke IncorrectStroke = IncorrectMarkStroke.Cross,
    GradingMarkColor IncorrectColor = GradingMarkColor.Red,
    bool ShowObjectiveCorrectAnswer = false,
    bool ShowSubjectiveErrorReason = true,
    bool ShowStepScores = false,
    bool ShowSubjectiveCorrectAnswer = false,
    GradingScoreCalloutMode ScoreCalloutMode = GradingScoreCalloutMode.None,
    bool ShowGradedDate = false,
    double? SummaryAnchorX = null,
    double? SummaryAnchorY = null,
    bool ShowStudentName = false,
    bool ShowStudentNumber = false,
    double? StudentInfoAnchorX = null,
    double? StudentInfoAnchorY = null,
    bool ShowSummaryScore = false,
    bool ShowSummaryGrade = false,
    bool ShowSummaryWrongCount = false,
    bool ShowSummaryAccuracyRate = false,
    bool ShowSummaryScoreRate = false,
    bool ShowProcessGradingFrame = false,
    bool ShowMainQuestionScore = false,
    bool ShowSubQuestionScore = false,
    IReadOnlyList<GradingGradeThreshold>? GradeThresholds = null,
    double? SummaryScale = null,
    double? StudentInfoScale = null,
    GradingChoiceMarkMode ChoiceMarkMode = GradingChoiceMarkMode.ColorBox)
{
    public const double MinBadgeScale = 0.5d;
    public const double MaxBadgeScale = 2.5d;

    public static GradingMarkStyle Default { get; } = new();

    /// <summary>生效的统一汇总角标缩放倍率（0.5–2.5，默认 1.0）。</summary>
    [JsonIgnore]
    public double EffectiveSummaryScale =>
        SummaryScale is double s && double.IsFinite(s)
            ? Math.Clamp(s, MinBadgeScale, MaxBadgeScale)
            : 1.0d;

    /// <summary>生效的统一学生基础信息角标缩放倍率（0.5–2.5，默认 1.0）。</summary>
    [JsonIgnore]
    public double EffectiveStudentInfoScale =>
        StudentInfoScale is double s && double.IsFinite(s)
            ? Math.Clamp(s, MinBadgeScale, MaxBadgeScale)
            : 1.0d;

    /// <summary>是否有自定义统一汇总角标位置（分数制 / 得分率 / 等级制 / 汇总信息共用）。</summary>
    [JsonIgnore]
    public bool HasCustomSummaryAnchor =>
        SummaryAnchorX is double ax && double.IsFinite(ax) &&
        SummaryAnchorY is double ay && double.IsFinite(ay);

    /// <summary>是否有自定义统一学生基础信息位置（姓名 / 学号 / 打印日期共用）。</summary>
    [JsonIgnore]
    public bool HasCustomStudentInfoAnchor =>
        StudentInfoAnchorX is double ax && double.IsFinite(ax) &&
        StudentInfoAnchorY is double ay && double.IsFinite(ay);

    /// <summary>是否启用了多选式作业汇总信息项。</summary>
    [JsonIgnore]
    public bool HasCustomSummaryItems =>
        ShowSummaryScore || ShowSummaryGrade || ShowSummaryWrongCount ||
        ShowSummaryAccuracyRate || ShowSummaryScoreRate;

    /// <summary>是否启用了任意学生基础信息项（姓名 / 学号；打印日期单独归属或随同显示）。</summary>
    [JsonIgnore]
    public bool HasStudentIdentityItems => ShowStudentName || ShowStudentNumber;

    /// <summary>生效的等级制阈值列表（按门槛从高到低排序）。</summary>
    [JsonIgnore]
    public IReadOnlyList<GradingGradeThreshold> EffectiveGradeThresholds
    {
        get
        {
            if (GradeThresholds is not { Count: > 0 })
                return GradingGradeThreshold.DefaultSet;
            var cleaned = GradeThresholds
                .Where(t => !string.IsNullOrWhiteSpace(t.Label) && double.IsFinite(t.MinPercent))
                .Select(t => t with { Label = t.Label.Trim(), MinPercent = Math.Clamp(t.MinPercent, 0d, 100d) })
                .OrderByDescending(t => t.MinPercent)
                .ToList();
            return cleaned.Count > 0 ? cleaned : GradingGradeThreshold.DefaultSet;
        }
    }

    /// <summary>写入并钳制归一化汇总角标中心坐标（0–1），供预览与导出统一读取。</summary>
    public GradingMarkStyle WithSummaryAnchor(double? anchorX, double? anchorY)
    {
        if (anchorX is not double ax || !double.IsFinite(ax) ||
            anchorY is not double ay || !double.IsFinite(ay))
        {
            return this with { SummaryAnchorX = null, SummaryAnchorY = null };
        }
        return this with
        {
            SummaryAnchorX = Math.Clamp(ax, 0d, 1d),
            SummaryAnchorY = Math.Clamp(ay, 0d, 1d),
        };
    }

    /// <summary>写入并钳制归一化学生基础信息角标中心坐标（0–1），供预览与导出统一读取。</summary>
    public GradingMarkStyle WithStudentInfoAnchor(double? anchorX, double? anchorY)
    {
        if (anchorX is not double ax || !double.IsFinite(ax) ||
            anchorY is not double ay || !double.IsFinite(ay))
        {
            return this with { StudentInfoAnchorX = null, StudentInfoAnchorY = null };
        }
        return this with
        {
            StudentInfoAnchorX = Math.Clamp(ax, 0d, 1d),
            StudentInfoAnchorY = Math.Clamp(ay, 0d, 1d),
        };
    }

    /// <summary>写入并钳制统一汇总角标缩放倍率（0.5–2.5；传 null 或非有限值恢复默认 1.0）。</summary>
    public GradingMarkStyle WithSummaryScale(double? scale) =>
        this with
        {
            SummaryScale = scale is double s && double.IsFinite(s)
                ? Math.Round(Math.Clamp(s, MinBadgeScale, MaxBadgeScale), 3)
                : null,
        };

    /// <summary>同时写入统一汇总角标中心坐标与缩放倍率。</summary>
    public GradingMarkStyle WithSummaryPlacement(double? anchorX, double? anchorY, double? scale) =>
        WithSummaryAnchor(anchorX, anchorY).WithSummaryScale(scale);

    /// <summary>写入并钳制统一学生基础信息角标缩放倍率（0.5–2.5；传 null 或非有限值恢复默认 1.0）。</summary>
    public GradingMarkStyle WithStudentInfoScale(double? scale) =>
        this with
        {
            StudentInfoScale = scale is double s && double.IsFinite(s)
                ? Math.Round(Math.Clamp(s, MinBadgeScale, MaxBadgeScale), 3)
                : null,
        };

    /// <summary>同时写入统一学生基础信息角标中心坐标与缩放倍率。</summary>
    public GradingMarkStyle WithStudentInfoPlacement(double? anchorX, double? anchorY, double? scale) =>
        WithStudentInfoAnchor(anchorX, anchorY).WithStudentInfoScale(scale);

    public string ResolveGradeLabel(double ratio)
    {
        var percent = Math.Clamp(ratio * 100d, 0d, 999d);
        var tiers = EffectiveGradeThresholds;
        foreach (var tier in tiers)
        {
            if (percent >= tier.MinPercent)
                return tier.Label;
        }
        return tiers[^1].Label;
    }

    /// <summary>中国教师传统红笔全朱红方案。</summary>
    public static GradingMarkStyle ClassicRed { get; } = new(
        SummaryDisplayMode: GradingSummaryDisplayMode.Score,
        CorrectStroke: CorrectMarkStroke.ClassicCheck,
        CorrectColor: GradingMarkColor.Red,
        PartialStroke: PartialMarkStroke.CheckSlash,
        PartialColor: GradingMarkColor.Red,
        IncorrectStroke: IncorrectMarkStroke.Cross,
        IncorrectColor: GradingMarkColor.Red,
        ShowObjectiveCorrectAnswer: true,
        ShowSubjectiveErrorReason: true,
        ScoreCalloutMode: GradingScoreCalloutMode.DeductedPoints,
        ShowGradedDate: true);

    public bool ShouldDrawSingleScorePill =>
        ScoreCalloutMode != GradingScoreCalloutMode.None && SummaryDisplayMode == GradingSummaryDisplayMode.Score;

    public GradingMarkStyle WithPalette(string? paletteName) => paletteName?.Trim().ToLowerInvariant() switch
    {
        "classicred" or "red" => this with
        {
            CorrectColor = GradingMarkColor.Red,
            PartialColor = GradingMarkColor.Red,
            IncorrectColor = GradingMarkColor.Red,
        },
        "warmcoral" or "coral" => this with
        {
            CorrectColor = GradingMarkColor.Coral,
            PartialColor = GradingMarkColor.Coral,
            IncorrectColor = GradingMarkColor.Coral,
        },
        "forestgreen" or "green" => this with
        {
            CorrectColor = GradingMarkColor.Green,
            PartialColor = GradingMarkColor.Coral,
            IncorrectColor = GradingMarkColor.Red,
        },
        "teacherblue" or "blue" => this with
        {
            CorrectColor = GradingMarkColor.Blue,
            PartialColor = GradingMarkColor.Blue,
            IncorrectColor = GradingMarkColor.Blue,
        },
        _ => this,
    };

    public static SKColor ResolveColor(GradingMarkColor color) => color switch
    {
        GradingMarkColor.Red => new SKColor(200, 60, 50),
        GradingMarkColor.Coral => new SKColor(217, 119, 87),
        GradingMarkColor.Green => new SKColor(46, 160, 67),
        GradingMarkColor.Blue => new SKColor(59, 111, 216),
        _ => new SKColor(200, 60, 50),
    };

    public static string GradeLabel(double ratio) => ratio switch
    {
        >= 0.90d => "优秀",
        >= 0.80d => "良好",
        >= 0.70d => "中等",
        >= 0.60d => "及格",
        _ => "待改进",
    };

    public string FormatSummaryText(double earned, double total)
    {
        return SummaryDisplayMode switch
        {
            GradingSummaryDisplayMode.Score => $"{earned:0.##}",
            GradingSummaryDisplayMode.Rate => total > 0d ? $"{Math.Clamp(earned / total * 100d, 0d, 999d):0}%" : "—",
            GradingSummaryDisplayMode.Grade => total > 0d ? ResolveGradeLabel(earned / total) : "—",
            _ => string.Empty,
        };
    }

    public string Summary()
    {
        var parts = new List<string>();
        if (ShowStudentName) parts.Add("姓名");
        if (ShowStudentNumber) parts.Add("学号");
        if (HasCustomSummaryItems)
        {
            if (ShowSummaryScore) parts.Add("总分");
            if (ShowSummaryGrade) parts.Add("等级");
            if (ShowSummaryWrongCount) parts.Add("错误作答数");
            if (ShowSummaryAccuracyRate) parts.Add("正确率");
            if (ShowSummaryScoreRate) parts.Add("得分率");
        }
        else
        {
            parts.Add(GradingAnnotationText.SummaryDisplayLabel(SummaryDisplayMode));
        }
        if (ShowProcessGradingFrame) parts.Add("过程批改框");
        if (ShowObjectiveCorrectAnswer) parts.Add("客观题标答案");
        if (ShowSubjectiveErrorReason) parts.Add("错因分析");
        if (ShowStepScores) parts.Add("步骤得分");
        if (ShowSubjectiveCorrectAnswer) parts.Add("解答题标答案");
        if (ShowMainQuestionScore) parts.Add("大题得分");
        if (ShowSubQuestionScore) parts.Add("小题得分");
        if (ScoreCalloutMode != GradingScoreCalloutMode.None)
            parts.Add(GradingAnnotationText.ScoreCalloutLabel(ScoreCalloutMode));
        if (ShowGradedDate) parts.Add("打印日期");
        if (ChoiceMarkMode == GradingChoiceMarkMode.ColorBox) parts.Add("答题卡色块框选");
        return string.Join(" · ", parts);
    }
}

/// <summary>留痕与批改配置共用的中文显示名。</summary>
public static class GradingAnnotationText
{
    public static string SummaryDisplayLabel(GradingSummaryDisplayMode mode) => mode switch
    {
        GradingSummaryDisplayMode.Score => "分数制",
        GradingSummaryDisplayMode.Rate => "得分率",
        GradingSummaryDisplayMode.Grade => "等级制",
        GradingSummaryDisplayMode.None => "不展示",
        _ => "分数制",
    };

    public static string MarkColorLabel(GradingMarkColor color) => color switch
    {
        GradingMarkColor.Red => "朱红",
        GradingMarkColor.Coral => "暖橙",
        GradingMarkColor.Green => "翠绿",
        GradingMarkColor.Blue => "批阅蓝",
        _ => "朱红",
    };

    public static string CorrectStrokeLabel(CorrectMarkStroke stroke) => stroke switch
    {
        CorrectMarkStroke.ClassicCheck => "经典笔锋",
        CorrectMarkStroke.SoftCheck => "圆润轻勾",
        CorrectMarkStroke.CrispCheck => "利落窄勾",
        _ => "经典笔锋",
    };

    public static string PartialStrokeLabel(PartialMarkStroke stroke) => stroke switch
    {
        PartialMarkStroke.CheckSlash => "对勾斜撇",
        PartialMarkStroke.SlashOnly => "单斜撇",
        PartialMarkStroke.HalfCheck => "折角半勾",
        _ => "对勾斜撇",
    };

    public static string IncorrectStrokeLabel(IncorrectMarkStroke stroke) => stroke switch
    {
        IncorrectMarkStroke.Cross => "手写斜叉",
        IncorrectMarkStroke.Circle => "圈出",
        IncorrectMarkStroke.Backslash => "短斜杠",
        _ => "手写斜叉",
    };

    public static string SubjectiveStrategyLabel(GradingSubjectiveStrategy strategy) => strategy switch
    {
        GradingSubjectiveStrategy.ByStep => "按步骤批",
        GradingSubjectiveStrategy.ByAnswer => "按答案批",
        _ => "按步骤批",
    };

    public static string ObjectiveWrongMarkLabel(GradingObjectiveWrongMark mode) => mode switch
    {
        GradingObjectiveWrongMark.VerdictOnly => "仅批对错",
        GradingObjectiveWrongMark.ShowCorrectAnswer => "标正确答案",
        _ => "仅批对错",
    };

    public static string SubjectiveWrongMarkLabel(GradingSubjectiveWrongMark mode) => mode switch
    {
        GradingSubjectiveWrongMark.VerdictOnly => "仅批对错",
        GradingSubjectiveWrongMark.ShowErrorReason => "标错因分析",
        GradingSubjectiveWrongMark.ShowStepScoreBreakdown => "标步骤得分明细",
        GradingSubjectiveWrongMark.ShowCorrectAnswer => "标正确答案",
        _ => "标错因分析",
    };

    public static string ScoreCalloutLabel(GradingScoreCalloutMode mode) => mode switch
    {
        GradingScoreCalloutMode.None => "不标分数",
        GradingScoreCalloutMode.EarnedPoints => "强调得分（+N）",
        GradingScoreCalloutMode.DeductedPoints => "强调扣分（-N）",
        _ => "不标分数",
    };

    public static string ChoiceMarkModeLabel(GradingChoiceMarkMode mode) => mode switch
    {
        GradingChoiceMarkMode.PenStroke => "手写勾叉",
        _ => "色块框选",
    };
}
