using System.Text.Json;
using System.Text.Json.Serialization;

namespace Homework.Core.Grading;

/// <summary>作文评价页打印/留痕载体模式（对齐图 5「原卷背面留痕」与图 6「空白纸打印评价」）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EssayPrintMode
{
    /// <summary>原卷背面留痕：按原卷末页尺寸生成评价页，适合奇数页试卷/答题卡双面套打直印背面。</summary>
    OriginalPaperBack,

    /// <summary>空白纸打印评价：按选定白纸尺寸独立打印评价单，支持自然多页不截断。</summary>
    BlankPaper,
}

/// <summary>空白纸打印评价时的纸张规格选择。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EssayBlankPaperSize
{
    /// <summary>自动匹配学生原卷物理/像素尺寸。</summary>
    MatchOriginal,
    A3,
    A4,
    K8,
    K16,
}

/// <summary>作文评价页评分展示形式（等级 / 分值 / 分值+等级）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EssayScoreDisplayMode
{
    Grade,
    Score,
    ScoreAndGrade,
}

/// <summary>作文评价页排版密度（标准 / 紧凑省页）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EssayLayoutDensity
{
    Standard,
    Compact,
}

/// <summary>作文单项维度评分（如内容切题 / 中心立意 / 语言表达等，含 1–5 星）。</summary>
public sealed record EssayDimensionRating(
    string Name,
    double Score,
    double MaxScore,
    int Stars);

/// <summary>带简短语义标签的优点或修改建议条目。</summary>
public sealed record EssayHighlightPoint(
    string Tag,
    string Detail);

/// <summary>字词 / 拼写 / 词形纠错条目。</summary>
public sealed record EssayWordCorrection(
    string Original,
    string Correction,
    string Note);

/// <summary>旁批评点条目（佳句赏析 / 提升建议 / 病句修改）。</summary>
public sealed record EssayMarginNote(
    string OriginalSentence,
    string Comment,
    string? RevisedSentence = null);

/// <summary>
/// AI 一次生成的完整结构化作文评阅报告。
/// 随 <see cref="GradingResult"/> 保存；老师后续在弹窗或「留痕设置」中开关评价项、切背面/空白纸
/// 或换纸张尺寸时完全基于本对象在本机实时重排重绘，绝不重复调用 AI。
/// </summary>
public sealed record EssayEvaluationReport(
    EssaySubject Subject,
    double EarnedScore,
    double MaxScore,
    string? GradeLabel = null,
    string? DetectedGenre = null,
    int? DetectedWordCount = null,
    string? DetectedTitle = null,
    string? TranscribedText = null,
    IReadOnlyList<EssayDimensionRating>? Dimensions = null,
    string? OverallComment = null,
    IReadOnlyList<EssayHighlightPoint>? Strengths = null,
    IReadOnlyList<EssayHighlightPoint>? RevisionSuggestions = null,
    IReadOnlyList<EssayWordCorrection>? WordCorrections = null,
    IReadOnlyList<EssayMarginNote>? GoodSentences = null,
    IReadOnlyList<EssayMarginNote>? UpgradeSuggestions = null,
    IReadOnlyList<EssayMarginNote>? SentenceFixes = null,
    string? PolishedEssay = null,
    string? CustomRequirementFeedback = null)
{
    /// <summary>按实得分与满分换算有效等级标签（优先用模型返回的等级，缺失时按标准百分位回落）。</summary>
    public string ResolveGradeLabel(GradingMarkStyle? style = null)
    {
        if (!string.IsNullOrWhiteSpace(GradeLabel))
            return GradeLabel.Trim();
        var ratio = MaxScore > 0d ? Math.Clamp(EarnedScore / MaxScore, 0d, 1d) : 0d;
        if (style is not null)
            return style.ResolveGradeLabel(ratio);
        return ratio switch
        {
            >= 0.90d => "A+",
            >= 0.85d => "A",
            >= 0.75d => "B+",
            >= 0.65d => "B",
            >= 0.55d => "C",
            _ => "D",
        };
    }

    /// <summary>构造简洁单行摘要（用于原卷右侧复核列表与日志提示）。</summary>
    public string BuildHeadlineSummary()
    {
        var scoreText = MaxScore > 0d ? $"{EarnedScore:0.##}/{MaxScore:0.##}分" : $"{EarnedScore:0.##}分";
        var grade = ResolveGradeLabel();
        var wordUnit = Subject == EssaySubject.English ? "词" : "字";
        var wordPart = DetectedWordCount is > 0 ? $" · 约{DetectedWordCount.Value}{wordUnit}" : string.Empty;
        return $"{scoreText}（{grade}）{wordPart}";
    }

    public static IReadOnlyList<EssayDimensionRating> DefaultDimensions(EssaySubject subject, double ratio, double maxScore)
    {
        var names = subject == EssaySubject.English
            ? new[] { "内容要点", "词汇运用", "语法准确", "篇章连贯", "表达亮点" }
            : new[] { "内容切题", "中心立意", "文本选材", "谋篇布局", "语言表达" };
        var clampedRatio = Math.Clamp(ratio, 0d, 1d);
        var stars = Math.Clamp((int)Math.Round(clampedRatio * 5d, MidpointRounding.AwayFromZero), 1, 5);
        var eachMax = maxScore > 0d ? Math.Round(maxScore / names.Length, 1) : 10d;
        var eachScore = Math.Round(eachMax * clampedRatio, 1);
        return names.Select(n => new EssayDimensionRating(n, eachScore, eachMax, stars)).ToArray();
    }
}

/// <summary>
/// 作文评价留痕与打印设置（对齐图 5「原卷背面留痕」与图 6「空白纸打印评价」全部可配置项）。
/// </summary>
public sealed record EssayEvaluationTraceSettings(
    EssayPrintMode PrintMode = EssayPrintMode.OriginalPaperBack,
    EssayBlankPaperSize BlankPaperSize = EssayBlankPaperSize.A4,
    EssayScoreDisplayMode ScoreDisplayMode = EssayScoreDisplayMode.ScoreAndGrade,
    EssayLayoutDensity Density = EssayLayoutDensity.Standard,
    bool ShowOverallComment = true,
    bool ShowDimensions = true,
    bool ShowStrengths = true,
    bool ShowRevisionSuggestions = true,
    bool ShowWordCorrections = true,
    bool ShowGoodSentences = true,
    bool ShowUpgradeSuggestions = true,
    bool ShowSentenceFixes = true,
    bool ShowPolishedEssay = false,
    bool ShowWordCountAndGenre = true,
    bool ShowPrintDate = true,
    bool ShowCustomRequirements = true,
    bool ShowTeacherNote = true,
    string? CustomRequirementNote = null)
{
    public static EssayEvaluationTraceSettings DefaultForBack { get; } = new(
        PrintMode: EssayPrintMode.OriginalPaperBack,
        BlankPaperSize: EssayBlankPaperSize.MatchOriginal,
        ScoreDisplayMode: EssayScoreDisplayMode.ScoreAndGrade,
        Density: EssayLayoutDensity.Standard,
        ShowPolishedEssay: false);

    public static EssayEvaluationTraceSettings DefaultForBlankPaper { get; } = new(
        PrintMode: EssayPrintMode.BlankPaper,
        BlankPaperSize: EssayBlankPaperSize.A4,
        ScoreDisplayMode: EssayScoreDisplayMode.ScoreAndGrade,
        Density: EssayLayoutDensity.Standard,
        ShowPolishedEssay: true);

    /// <summary>当前至少勾选了一项评价内容（空选时界面与渲染仍展示基础评分与页眉）。</summary>
    [JsonIgnore]
    public bool HasAnySectionEnabled =>
        ShowOverallComment || ShowDimensions || ShowStrengths || ShowRevisionSuggestions
        || ShowWordCorrections || ShowGoodSentences || ShowUpgradeSuggestions || ShowSentenceFixes
        || ShowPolishedEssay || ShowCustomRequirements || ShowTeacherNote;

    public string Summary()
    {
        var mode = PrintMode == EssayPrintMode.OriginalPaperBack
            ? "原卷背面留痕"
            : $"空白纸评价（{EssayEvaluationText.BlankPaperLabel(BlankPaperSize)}）";
        var score = ScoreDisplayMode switch
        {
            EssayScoreDisplayMode.Grade => "等级",
            EssayScoreDisplayMode.Score => "分值",
            _ => "分值+等级",
        };
        var items = new List<string>();
        if (ShowOverallComment) items.Add("总评");
        if (ShowDimensions) items.Add("多维评分");
        if (ShowStrengths) items.Add("优点");
        if (ShowRevisionSuggestions) items.Add("修改建议");
        if (ShowWordCorrections) items.Add("字词纠错");
        if (ShowGoodSentences) items.Add("佳句赏析");
        if (ShowUpgradeSuggestions) items.Add("提升建议");
        if (ShowSentenceFixes) items.Add("病句修改");
        if (ShowPolishedEssay) items.Add("全文润色");
        var content = items.Count > 0 ? string.Join("、", items.Take(5)) + (items.Count > 5 ? $" 等{items.Count}项" : "") : "仅评分";
        return $"{mode} · {score} · {content}";
    }
}

/// <summary>插入批次主界面的作文评价页元数据。</summary>
public sealed record EssayEvaluationPageMeta(
    string SourceQuestionId,
    int SheetPageIndex,
    int SheetPageCount,
    EssayPrintMode PrintMode,
    bool IsOverflow,
    string PaperSizeLabel,
    bool IsBlankPlaceholder = false);

/// <summary>批量插入或原地替换学生作文评价页时的单页规格。</summary>
public sealed record EssayInsertedPageSpec(
    string SourcePath,
    int PixelWidth,
    int PixelHeight,
    string ContentHash,
    EssayEvaluationPageMeta Meta);

/// <summary>作文评价留痕相关的中文文案辅助。</summary>
public static class EssayEvaluationText
{
    public static string PrintModeLabel(EssayPrintMode mode) => mode switch
    {
        EssayPrintMode.OriginalPaperBack => "原卷背面留痕",
        EssayPrintMode.BlankPaper => "空白纸打印评价",
        _ => "原卷背面留痕",
    };

    public static string BlankPaperLabel(EssayBlankPaperSize size) => size switch
    {
        EssayBlankPaperSize.MatchOriginal => "匹配原卷尺寸",
        EssayBlankPaperSize.A3 => "A3",
        EssayBlankPaperSize.A4 => "A4",
        EssayBlankPaperSize.K8 => "8K",
        EssayBlankPaperSize.K16 => "16K",
        _ => "A4",
    };

    public static string ScoreDisplayLabel(EssayScoreDisplayMode mode) => mode switch
    {
        EssayScoreDisplayMode.Grade => "等级",
        EssayScoreDisplayMode.Score => "分值",
        _ => "分值 + 等级",
    };

    public static string DensityLabel(EssayLayoutDensity density) => density switch
    {
        EssayLayoutDensity.Compact => "紧凑省页",
        _ => "标准排版",
    };
}

/// <summary>
/// 作文题自动识别与科目推断（纯静态规则）：
/// 支持显式标记（<see cref="GradingQuestion.IsEssay"/>）、整卷 <see cref="GradingWorkMode.Essay"/>
/// 以及题干静态启发式（书面表达 / 作文 / 写作 / Composition / Essay）。
/// </summary>
public static class GradingQuestionEssayClassifier
{
    private static readonly string[] ChineseEssayKeywords =
    [
        "书面表达", "英语作文", "语文作文", "作文", "大作文", "小作文", "命题作文",
        "半命题作文", "话题作文", "材料作文", "看图写作", "短文写作", "应用文写作",
        "写作题", "读后续写", "概要写作", "微写作",
    ];

    private static readonly string[] EnglishEssayKeywords =
    [
        "composition", "essay", "written expression", "write a passage",
        "write an email", "write a letter", "write a speech", "write an article",
        "write a composition", "writing task",
    ];

    private static readonly string[] EnglishContextHints =
    [
        "书面表达", "英语", "english", "words", "write ", "dear ", "speech", "passage",
        "letter", "email", "musician", "favourite", "favorite", "词左右", "不少于80词", "不少于 80 词",
    ];

    /// <summary>题目是否在模板上被明确指定为作文精批题。</summary>
    public static bool IsExplicitEssay(GradingTemplate? template, GradingQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (question.IsEssay == false) return false;
        if (question.IsEssay == true) return true;
        return template?.WorkMode == GradingWorkMode.Essay;
    }

    /// <summary>
    /// 在 <see cref="GradingQuestion.IsEssay"/> 为 null（自动识别）时，依据题干、细则或整卷背景静态判断是否应直接走深度作文精批。
    /// 明确设为 false 的题永不命中。
    /// </summary>
    public static bool ShouldGradeAsEssayUpfront(GradingTemplate? template, GradingQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (question.IsEssay == false) return false;
        if (question.IsEssay == true) return true;
        if (template?.WorkMode == GradingWorkMode.Essay) return true;
        if (template?.WorkMode == GradingWorkMode.Dictation) return false;

        return LooksLikeEssayText(question.Label, question.Rubric, question.Answer, question.Score);
    }

    public static bool LooksLikeEssayText(string? label, string? rubric = null, string? answer = null, double score = 0d)
    {
        var combined = $"{label} {rubric}".Trim();
        if (combined.Length == 0) return false;

        foreach (var kw in ChineseEssayKeywords)
        {
            if (combined.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                // 避免「语文阅读理解关于作文的一道选择题」误判：有短客观答案且分值很低时不按作文处理。
                if (IsShortObjectiveKey(answer) && score is > 0d and < 8d)
                    return false;
                return true;
            }
        }

        foreach (var kw in EnglishEssayKeywords)
        {
            if (combined.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                if (IsShortObjectiveKey(answer) && score is > 0d and < 8d)
                    return false;
                return true;
            }
        }

        return false;
    }

    /// <summary>解析该作文题最终使用的 <see cref="EssayGradingConfig"/>（题级优先，回落模板级，再自动推断科目与满分）。</summary>
    public static EssayGradingConfig ResolveEssayConfig(GradingTemplate? template, GradingQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (question.EssayConfig is { } qCfg)
        {
            return qCfg.TotalScore > 0d
                ? qCfg
                : qCfg with { TotalScore = question.Score > 0d ? question.Score : (qCfg.Subject == EssaySubject.English ? 15d : 50d) };
        }

        if (template?.EssayConfig is { } tCfg)
        {
            var total = question.Score > 0d ? question.Score : (tCfg.TotalScore > 0d ? tCfg.TotalScore : 50d);
            return tCfg with { TotalScore = total };
        }

        var subject = InferSubject(question, template);
        var defaultTotal = question.Score > 0d ? question.Score : (subject == EssaySubject.English ? 15d : 50d);
        return new EssayGradingConfig(
            Subject: subject,
            Genre: null,
            Strictness: EssayGradingStrictness.Strict,
            TotalScore: defaultTotal,
            Requirements: string.IsNullOrWhiteSpace(question.Rubric) ? null : question.Rubric.Trim(),
            MinWordCount: null);
    }

    public static EssaySubject InferSubject(GradingQuestion question, GradingTemplate? template = null)
    {
        if (question.EssayConfig is { } qCfg) return qCfg.Subject;
        if (template?.EssayConfig is { } tCfg) return tCfg.Subject;

        var blob = $"{template?.Name} {template?.PaperContext} {question.Label} {question.Rubric}";
        foreach (var hint in EnglishContextHints)
        {
            if (blob.Contains(hint, StringComparison.OrdinalIgnoreCase))
                return EssaySubject.English;
        }

        // 题干英文 ASCII 字母占比高时推断为英语作文。
        var letters = 0;
        var cjk = 0;
        foreach (var ch in question.Label ?? string.Empty)
        {
            if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) letters++;
            else if (ch is >= '\u4E00' and <= '\u9FFF') cjk++;
        }
        if (letters >= 24 && letters > cjk)
            return EssaySubject.English;

        return EssaySubject.Chinese;
    }

    private static bool IsShortObjectiveKey(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return false;
        var trimmed = answer.Trim();
        return trimmed.Length <= 4 && trimmed.All(c => c is >= 'A' and <= 'G' or >= 'a' and <= 'g' or '对' or '错' or '√' or '×');
    }
}
