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
    string NoticeLine = ExamHeaderConfig.DefaultAnswerCardNotice,
    bool ShowBindingLine = true,
    bool ShowScoreTable = false,
    string BindingFieldsText = "学校：____________  班级：________  姓名：________  考号：____________",
    ExamHeaderAlignment HeaderAlignment = ExamHeaderAlignment.Center,
    bool ShowMainTitle = true,
    bool ShowSubtitle = true,
    bool ShowMetaLine = true,
    bool ShowNoticeLine = true,
    bool ShowCandidateFields = true)
{
    public const string DefaultAnswerCardNotice =
        "注意事项：1. 答题前请先在左侧密封线内及答题卡上填写姓名、班级与考号；2. 所有答案请写在配套答题卡指定区域内，写在试卷上无效。";

    public const string DefaultPaperOnlyNotice =
        "注意事项：1. 答题前请先在左侧密封线内填写姓名、班级与考号；2. 请将答案写在试卷指定作答位置。";

    public static string DefaultNoticeFor(bool hasAnswerCard) =>
        hasAnswerCard ? DefaultAnswerCardNotice : DefaultPaperOnlyNotice;
}

/// <summary>PDF 与 Word (.docx) 共用的单一页边距与分栏间距源（单位 pt）。</summary>
public static class ExamPageMargins
{
    public const double BindingStripPt = 52d;
    public const double LeftWithBindingPt = 64d;       // 52pt 密封线 + 12pt 留白 = 1280 twips
    public const double LeftWithoutBindingPt = 38d;    // 760 twips
    public const double RightPt = 34d;                 // 680 twips
    public const double TopPt = 34d;                   // 680 twips
    public const double BottomPt = 38d;                // 760 twips
    public const double ColumnGapPt = 22d;             // 440 twips

    public static double LeftPt(bool showBindingLine) =>
        showBindingLine ? LeftWithBindingPt : LeftWithoutBindingPt;
}

/// <summary>教师参考答案解析卷纸张规格策略。</summary>
public enum TeacherEditionPaperMode
{
    /// <summary>A4 竖版紧凑单栏（推荐：避免 B4/A3 半张空白浪费）。</summary>
    CompactA4Single,

    /// <summary>与学生考卷保持相同纸张与分栏规格。</summary>
    MatchStudentPaper,
}

/// <summary>印前 2 合 1 / 小册子拼版时，凑齐偶数或 4 倍数页的空白面位置。</summary>
public enum PostLayoutBlankPlacement
{
    /// <summary>补在末页之后（默认）。</summary>
    Back,

    /// <summary>补在封面内侧（第 2 面，适合作为草稿/留白页）。</summary>
    FrontInside,
}

/// <summary>配套答题卡题目排布样式。</summary>
public enum ExamAnswerCardStyle
{
    /// <summary>按原卷题序排布（保留原卷题号顺序与大题结构，不打乱跳序）。</summary>
    ByPaperOrder,

    /// <summary>按题型归类集中（全部选择题集中涂卡 → 填空题集中作答 → 解答题集中）。</summary>
    ByQuestionType,

    /// <summary>智学网风格网阅答题卡（四角/侧边定位块、准考证号填涂格/条形码、5 题竖列客观题、3 列填空、22 格作文纸与禁止作答区）。</summary>
    Zhixuewang,
}

/// <summary>智学网样式答题卡栏数与纸张规格。</summary>
public enum ZhixueCardLayout
{
    /// <summary>一栏（A4 竖版单子页）。</summary>
    OneColumnA4,

    /// <summary>两栏（A3 / 8K / B4 横版双子页，默认）。</summary>
    TwoColumnB4,
}

/// <summary>智学网样式答题卡考号版式。</summary>
public enum ZhixueExamIdMode
{
    /// <summary>准考证号手写 + [0]–[9] 填涂格。</summary>
    FillInGrid,

    /// <summary>条形码粘贴区。</summary>
    BarcodeBox,
}

/// <summary>智学网风格答题卡全部可选项配置。</summary>
public sealed record ZhixueAnswerCardConfig(
    ZhixueCardLayout Layout = ZhixueCardLayout.TwoColumnB4,
    ZhixueExamIdMode ExamIdMode = ZhixueExamIdMode.FillInGrid,
    int ExamIdDigits = 8,
    bool EnableForbiddenZone = true,
    bool ShowTopReportBannerAndQr = true,
    bool ShowPageFooter = true,
    bool SplitSingleAndMultipleChoice = false,
    bool SyncExamIdGridToHomework = true);

/// <summary>选择题题干中填空括号（如（ ）/ ( )）的统一尺寸规格。</summary>
public enum ChoiceParenthesisStyle
{
    /// <summary>保持原卷括号样式与宽度（不做统一替换）。</summary>
    Original,

    /// <summary>紧凑全角括号：（　）（约 1 个汉字宽）。</summary>
    CompactFullwidth,

    /// <summary>标准全角括号：（　　）（推荐 · 约 2 个汉字宽）。</summary>
    StandardFullwidth,

    /// <summary>加宽全角括号：（　　　）（约 3 个汉字宽）。</summary>
    WideFullwidth,
}

/// <summary>专业试卷排版配置。</summary>
public sealed record ExamTypesetSettings(
    ExamPaperSize PaperSize = ExamPaperSize.B4TwoColumn,
    ExamHeaderConfig? Header = null,
    double TitleFontSizePt = 17.5d,
    double BodyFontSizePt = 10.5d,
    double LineSpacing = 1.48d,
    bool CleanWatermarkAndFooters = true,
    AnswerOutputMode AnswerMode = AnswerOutputMode.SeparateStudentAndTeacher,
    PrintPostLayout PostLayout = PrintPostLayout.None,
    int PostLayoutDpi = 600,
    bool GenerateAnswerCard = true,
    bool ExportDocx = true,
    bool ExportPdf = true,
    ExamImageSizePreset ImageSizePreset = ExamImageSizePreset.Compact,
    ExamAnswerCardStyle AnswerCardStyle = ExamAnswerCardStyle.ByPaperOrder,
    int PdfDpi = 600,
    ChoiceParenthesisStyle ChoiceParenthesisStyle = ChoiceParenthesisStyle.StandardFullwidth,
    bool KeepAnswerSpaceOnStudentPaper = false,
    bool PreventOrphanLastPage = true,
    TeacherEditionPaperMode TeacherPaperMode = TeacherEditionPaperMode.CompactA4Single,
    PostLayoutBlankPlacement BlankPlacement = PostLayoutBlankPlacement.Back,
    ZhixueAnswerCardConfig? ZhixueCard = null)
{
    public ExamHeaderConfig EffectiveHeader => Header ?? new ExamHeaderConfig();
    public ZhixueAnswerCardConfig EffectiveZhixueCard => ZhixueCard ?? new ZhixueAnswerCardConfig();

    /// <summary>启用配套答题卡且未显式勾选「学生卷保留作答空白」时，学生卷使用紧凑题距。</summary>
    public bool CompactStudentGaps => GenerateAnswerCard && !KeepAnswerSpaceOnStudentPaper;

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
