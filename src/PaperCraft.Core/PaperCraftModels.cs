using Homework.Core.Grading;
using Homework.Core.Recognition;
using TeachCraft.Core.Tools;

namespace PaperCraft.Core;

/// <summary>纸张与分栏规格。</summary>
public enum ExamPaperSize
{
    A4Single,
    A4TwoColumn,
    B4TwoColumn,
    A3ThreeColumn,
    SixteenKSingle,
}

/// <summary>题干与答案解析的产出形态。</summary>
public enum AnswerOutputMode
{
    /// <summary>仅学生考卷（剥离随题【答案】【解析】）。</summary>
    StudentOnly,

    /// <summary>同时生成独立学生考卷与教师参考答案解析卷。</summary>
    SeparateStudentAndTeacher,

    /// <summary>学生考卷末尾另起一页附参考答案与解析。</summary>
    CombinedWithAnswersAtEnd,
}

/// <summary>印刷拼版方式（复用试卷排版引擎）。</summary>
public enum PrintPostLayout
{
    None,
    TwoUp,
    Booklet,
}

/// <summary>试卷题目插图尺寸与紧凑排版预设。</summary>
public enum ExamImageSizePreset
{
    /// <summary>紧凑省纸（默认：单图限高限宽、多图横向并排）。</summary>
    Compact,

    /// <summary>适中比例（保留更多原卷图幅并支持多图并排）。</summary>
    Balanced,

    /// <summary>清晰大图（适合低年级阅览或课堂投影）。</summary>
    Large,
}

/// <summary>解析出的试题类型，用于自动生成答题卡框区和「布置作业」预判细则。</summary>
public enum ParsedQuestionKind
{
    SingleChoice,
    MultipleChoice,
    FillBlank,
    ShortAnswer,
}

/// <summary>单张题目插图（附带可选 Word 原始物理尺寸，单位 pt）。</summary>
public sealed record ParsedExamImage(
    byte[] Bytes,
    double? PreferredWidthPt = null,
    double? PreferredHeightPt = null);

/// <summary>试题正文内部按顺序穿插的排版块（文本段落 / 插图与图注 / 数据表格）。</summary>
public abstract record ExamContentBlock;

public sealed record ExamTextBlock(string Text) : ExamContentBlock;

public sealed record ExamImageBlock(IReadOnlyList<ParsedExamImage> Images, string? Caption = null) : ExamContentBlock;

public sealed record ExamTableBlock(IReadOnlyList<IReadOnlyList<string>> Rows) : ExamContentBlock;

/// <summary>试卷卷头标题与元信息的水平排版对齐方式。</summary>
public enum ExamHeaderAlignment
{
    /// <summary>居中对齐（传统中高考标准正卷）。</summary>
    Center,

    /// <summary>左侧对齐（左对齐精简版式）。</summary>
    Left,
}

/// <summary>卷头、装订密封线、考生信息与评分栏设置。</summary>
public sealed record ExamHeaderConfig(
    string MainTitle = "2026 年阶段性学业水平测试",
    string Subtitle = "",
    string MetaLine = "",
    string NoticeLine = "注意事项：1. 答题前请先在左侧密封线内填写姓名、班级与考号；2. 请将答案写在指定作答位置。",
    bool ShowBindingLine = true,
    bool ShowScoreTable = false,
    string BindingFieldsText = "学校：____________  班级：________  姓名：________  考号：____________",
    ExamHeaderAlignment HeaderAlignment = ExamHeaderAlignment.Center,
    bool ShowMainTitle = true,
    bool ShowSubtitle = true,
    bool ShowMetaLine = true,
    bool ShowNoticeLine = true,
    bool ShowCandidateFields = true);

/// <summary>配套答题卡题目排布样式。</summary>
public enum ExamAnswerCardStyle
{
    /// <summary>按原卷题序排布（保留原卷题号顺序与大题结构，不打乱跳序）。</summary>
    ByPaperOrder,

    /// <summary>按题型归类集中（全部选择题集中涂卡 → 填空题集中作答 → 解答题集中）。</summary>
    ByQuestionType,
}

/// <summary>专业试卷排版配置。</summary>
public sealed record ExamTypesetSettings(
    ExamPaperSize PaperSize = ExamPaperSize.B4TwoColumn,
    ExamHeaderConfig? Header = null,
    double TitleFontSizePt = 17.5d,
    double BodyFontSizePt = 10.5d,
    double LineSpacing = 1.48d,
    bool CleanWatermarkAndFooters = true,
    bool UnifyFonts = true,
    AnswerOutputMode AnswerMode = AnswerOutputMode.SeparateStudentAndTeacher,
    PrintPostLayout PostLayout = PrintPostLayout.None,
    int PostLayoutDpi = 600,
    bool GenerateAnswerCard = true,
    bool ExportDocx = true,
    bool ExportPdf = true,
    ExamImageSizePreset ImageSizePreset = ExamImageSizePreset.Compact,
    ExamAnswerCardStyle AnswerCardStyle = ExamAnswerCardStyle.ByPaperOrder)
{
    public ExamHeaderConfig EffectiveHeader => Header ?? new ExamHeaderConfig();

    public static (double WidthPt, double HeightPt, int Columns, string DisplayName) DescribePage(ExamPaperSize size) => size switch
    {
        ExamPaperSize.A4Single => (595.28, 841.89, 1, "A4 竖版单栏"),
        ExamPaperSize.A4TwoColumn => (595.28, 841.89, 2, "A4 竖版双栏"),
        ExamPaperSize.B4TwoColumn => (1000.63, 708.66, 2, "B4 / 8K 横版双栏（考试标准大卷）"),
        ExamPaperSize.A3ThreeColumn => (1190.55, 841.89, 3, "A3 横版三栏"),
        ExamPaperSize.SixteenKSingle => (521.57, 737.01, 1, "16K 竖版单栏"),
        _ => (1000.63, 708.66, 2, "B4 / 8K 横版双栏"),
    };
}

/// <summary>单道已解析试题（支持题干附图、穿插图文表顺序块、分值、标准答案、详细解析）。</summary>
public sealed record ParsedExamQuestion(
    string Id,
    string SectionTitle,
    string Stem,
    string? OptionsText,
    string? Answer,
    string? Explanation,
    double Score,
    ParsedQuestionKind Kind,
    IReadOnlyList<byte[]>? InlineImages = null,
    IReadOnlyList<ParsedExamImage>? ImageMetadata = null,
    IReadOnlyList<ExamContentBlock>? ContentBlocks = null)
{
    public IReadOnlyList<ParsedExamImage> EffectiveImages
    {
        get
        {
            if (ImageMetadata is { Count: > 0 }) return ImageMetadata;
            if (InlineImages is { Count: > 0 })
                return InlineImages.Select(b => new ParsedExamImage(b)).ToArray();
            return [];
        }
    }
}

/// <summary>整份组卷解析结果。</summary>
public sealed record ParsedExamPaper(
    string? SourcePath,
    string MainTitle,
    string Subtitle,
    IReadOnlyList<ParsedExamQuestion> Questions,
    IReadOnlyList<string> Warnings)
{
    public double TotalScore => Questions.Sum(q => Math.Max(0, q.Score));
}

/// <summary>单次排版导出产物及配套答题卡精确框区。</summary>
public sealed record PaperCraftExportResult(
    string? StudentPdfPath,
    string? StudentDocxPath,
    string? TeacherAnswerPdfPath,
    string? TeacherAnswerDocxPath,
    string? AnswerCardPdfPath,
    string? PostLayoutPdfPath,
    IReadOnlyList<GradingQuestion> AnswerCardQuestionBoxes);

/// <summary>PaperCraft 本地异常（中文、可操作，符合全仓错误信息规范）。</summary>
public sealed class PaperCraftException : Exception
{
    public PaperCraftException(string message) : base(message) { }
    public PaperCraftException(string message, Exception innerException) : base(message, innerException) { }
}
