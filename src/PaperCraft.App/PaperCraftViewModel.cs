using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Grading;
using PaperCraft.Core;
using SkiaSharp;
using TeachCraft.Shared;

namespace PaperCraft.App;

public enum PaperPreviewKind
{
    StudentPaper,
    TeacherAnswers,
    AnswerCard,
}

public sealed record PaperSizeOption(ExamPaperSize Value, string Label);
public sealed record AnswerOutputModeOption(AnswerOutputMode Value, string Label);
public sealed record PrintPostLayoutOption(PrintPostLayout Value, string Label);
public sealed record ImageSizeOption(ExamImageSizePreset Value, string Label);
public sealed record HeaderAlignmentOption(ExamHeaderAlignment Value, string Label);
public sealed record AnswerCardStyleOption(ExamAnswerCardStyle Value, string Label);
public sealed record ChoiceParenthesisStyleOption(ChoiceParenthesisStyle Value, string Label);
public sealed record PdfDpiOption(int Dpi, string Label);
public sealed record TeacherPaperModeOption(TeacherEditionPaperMode Value, string Label);
public sealed record BlankPlacementOption(PostLayoutBlankPlacement Value, string Label);
public sealed record ZhixueLayoutOption(ZhixueCardLayout Value, string Label);
public sealed record ZhixueExamIdModeOption(ZhixueExamIdMode Value, string Label);
public sealed record QuestionKindOption(ParsedQuestionKind Value, string Label);

/// <summary>试题清单可编辑行。</summary>
public sealed partial class PaperQuestionRow : ObservableObject
{
    private string _id;
    private string _sectionTitle;
    private string _stem;
    private string _optionsText;
    private string _answer;
    private string _explanation;
    private double _score;
    private ParsedQuestionKind _kind;
    private readonly IReadOnlyList<byte[]>? _inlineImages;
    private readonly IReadOnlyList<ParsedExamImage>? _imageMetadata;
    private IReadOnlyList<ExamContentBlock>? _contentBlocks;

    public PaperQuestionRow(ParsedExamQuestion q)
    {
        _id = q.Id;
        _sectionTitle = q.SectionTitle;
        _stem = q.Stem;
        _optionsText = q.OptionsText ?? string.Empty;
        _answer = q.Answer ?? string.Empty;
        _explanation = q.Explanation ?? string.Empty;
        _score = q.Score;
        _kind = q.Kind;
        _inlineImages = q.InlineImages;
        _imageMetadata = q.ImageMetadata;
        _contentBlocks = q.ContentBlocks;
    }

    public string Id { get => _id; set => SetProperty(ref _id, value); }
    public string SectionTitle { get => _sectionTitle; set => SetProperty(ref _sectionTitle, value); }
    public string Stem
    {
        get => _stem;
        set
        {
            if (SetProperty(ref _stem, value))
                _contentBlocks = null;
        }
    }
    public string OptionsText { get => _optionsText; set => SetProperty(ref _optionsText, value); }
    public string Answer { get => _answer; set => SetProperty(ref _answer, value); }
    public string Explanation { get => _explanation; set => SetProperty(ref _explanation, value); }
    public double Score { get => _score; set => SetProperty(ref _score, value); }
    public ParsedQuestionKind Kind
    {
        get => _kind;
        set
        {
            if (SetProperty(ref _kind, value))
                OnPropertyChanged(nameof(KindTag));
        }
    }

    public string KindTag => _kind switch
    {
        ParsedQuestionKind.SingleChoice => "单选",
        ParsedQuestionKind.MultipleChoice => "多选",
        ParsedQuestionKind.FillBlank => "填空",
        _ => "解答",
    };

    public ParsedExamQuestion ToQuestion() =>
        new(
            string.IsNullOrWhiteSpace(Id) ? "1" : Id.Trim(),
            string.IsNullOrWhiteSpace(SectionTitle) ? "一、试题" : SectionTitle.Trim(),
            string.IsNullOrWhiteSpace(Stem) ? $"第 {Id} 题" : Stem.Trim(),
            string.IsNullOrWhiteSpace(OptionsText) ? null : OptionsText.Trim(),
            string.IsNullOrWhiteSpace(Answer) ? null : Answer.Trim(),
            string.IsNullOrWhiteSpace(Explanation) ? null : Explanation.Trim(),
            Math.Max(0, Score),
            Kind,
            _inlineImages,
            _imageMetadata,
            _contentBlocks);
}

/// <summary>
/// 「成卷 · PaperCraft」主视图模型：
/// 负责学科网官方网页调起、下载监听、Word/PDF 解析、全要素版面配置、
/// 实时渲染预览缓存、一键多格式导出，以及同步到「辑册 · 布置作业」。
/// </summary>
public sealed partial class PaperCraftViewModel : ObservableObject, IDisposable
{
    public const string ZxxkZujuanUrl = "https://zujuan.xkw.com/";
    public const string ZxxkHomeUrl = "https://www.zxxk.com/";

    private readonly IGradingTemplateStore _templateStore;
    private readonly Func<string, bool> _openUrl;
    private readonly PaperDownloadInboxWatcher _watcher = new();
    private readonly List<SKBitmap> _previewBitmaps = [];

    private string? _sourcePath;
    private string _sourceLabel = "尚未导入试卷";
    private string _mainTitle = "2026 年阶段性学业水平测试";
    private string _subtitle = string.Empty;
    private string _metaLine = string.Empty;
    private string _noticeLine = ExamHeaderConfig.DefaultAnswerCardNotice;
    private bool _noticeEditedByUser;
    private string _bindingFieldsText = "学校：____________  班级：________  姓名：________  考号：____________";
    private bool _showBindingLine = true;
    private bool _showScoreTable;
    private bool _showMainTitle = true;
    private bool _showSubtitle = true;
    private bool _showMetaLine = true;
    private bool _showNoticeLine = true;
    private bool _showCandidateFields = true;
    private ExamHeaderAlignment _headerAlignment = ExamHeaderAlignment.Center;
    private bool _cleanWatermarkAndFooters = true;
    private ExamPaperSize _paperSize = ExamPaperSize.B4TwoColumn;
    private AnswerOutputMode _answerMode = AnswerOutputMode.SeparateStudentAndTeacher;
    private PrintPostLayout _postLayout = PrintPostLayout.None;
    private PostLayoutBlankPlacement _blankPlacement = PostLayoutBlankPlacement.Back;
    private ExamImageSizePreset _imageSizePreset = ExamImageSizePreset.Compact;
    private ExamAnswerCardStyle _answerCardStyle = ExamAnswerCardStyle.ByPaperOrder;
    private ChoiceParenthesisStyle _choiceParenthesisStyle = ChoiceParenthesisStyle.StandardFullwidth;
    private bool _keepAnswerSpaceOnStudentPaper;
    private bool _preventOrphanLastPage = true;
    private TeacherEditionPaperMode _teacherPaperMode = TeacherEditionPaperMode.CompactA4Single;
    private ZhixueCardLayout _zhixueLayout = ZhixueCardLayout.TwoColumnB4;
    private ZhixueExamIdMode _zhixueExamIdMode = ZhixueExamIdMode.FillInGrid;
    private int _zhixueExamIdDigits = 8;
    private bool _zhixueEnableForbiddenZone = true;
    private bool _zhixueShowTopReportBannerAndQr = true;
    private bool _zhixueShowPageFooter = true;
    private bool _zhixueSplitSingleAndMultipleChoice;
    private bool _zhixueSyncExamIdGridToHomework = true;
    private int _pdfDpi = 600;
    private int _postLayoutDpi = 600;
    private double _titleFontSizePt = 17.5d;
    private double _bodyFontSizePt = 10.5d;
    private double _lineSpacing = 1.48d;
    private bool _generateAnswerCard = true;
    private bool _exportDocx = true;
    private bool _exportPdf = true;
    private bool _syncAsAnswerCardMode = true;

    private bool _watchDownloadsEnabled;
    private string _watchFolderPath;
    private PaperPreviewKind _previewKind = PaperPreviewKind.StudentPaper;
    private int _previewPageIndex;
    private PaperQuestionRow? _selectedQuestion;
    private bool _isBusy;
    private string _statusText = "可先点右上「打开学科网组卷系统」登录选题并下载，或直接导入本地 Word (.docx) / PDF 试卷。";
    private byte[]? _currentPreviewPng;
    private bool _isAgentActive;
    private string _agentStatusText = string.Empty;
    private int _previewSuspendDepth;
    private bool _previewDirty;
    private readonly List<PaperCraftUndoSnapshot> _undoStack = [];
    private const int MaxUndoDepth = 30;

    private sealed record PaperCraftUndoSnapshot(
        string Description,
        string? SourcePath,
        string SourceLabel,
        IReadOnlyList<ParsedExamQuestion> Questions,
        ExamTypesetSettings Settings,
        bool NoticeEditedByUser,
        bool SyncAsAnswerCardMode,
        PaperPreviewKind PreviewKind,
        int PreviewPageIndex,
        string? SelectedQuestionId);

    private const double MinZoomPercent = 5d;
    private double _zoomPercent = 100d;
    private int _previewPixelWidth;
    private int _previewPixelHeight;
    private double _previewViewportWidth;
    private double _previewViewportHeight;
    private bool _autoFitPending = true;

    public PaperCraftViewModel(
        IGradingTemplateStore? templateStore = null,
        Func<string, bool>? openUrl = null)
    {
        _templateStore = templateStore ?? new FileGradingTemplateStore();
        _openUrl = openUrl ?? LaunchSystemBrowser;
        _watchFolderPath = PaperDownloadInboxWatcher.DefaultDownloadsFolder();
        Questions.CollectionChanged += (_, _) => RaiseSummaryProperties();
        _watcher.PaperFileArrived += path => DownloadedPaperArrived?.Invoke(path);
    }

    private static bool LaunchSystemBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public event Action<string>? DownloadedPaperArrived;
    public event Action<Guid>? SyncedToHomeworkTemplate;

    public ObservableCollection<PaperQuestionRow> Questions { get; } = [];

    public IReadOnlyList<PaperSizeOption> PaperSizeOptions { get; } =
    [
        new(ExamPaperSize.B4TwoColumn, "B4 / 8K 横版双栏（考试标准大卷）"),
        new(ExamPaperSize.A4Single, "A4 竖版单栏"),
        new(ExamPaperSize.A4TwoColumn, "A4 竖版双栏"),
        new(ExamPaperSize.A3ThreeColumn, "A3 横版三栏"),
        new(ExamPaperSize.SixteenKSingle, "16K 竖版单栏"),
    ];

    public IReadOnlyList<AnswerOutputModeOption> AnswerModeOptions { get; } =
    [
        new(AnswerOutputMode.SeparateStudentAndTeacher, "学生卷 + 独立教师答案解析卷"),
        new(AnswerOutputMode.StudentOnly, "仅学生考卷（剥离答案解析）"),
        new(AnswerOutputMode.CombinedWithAnswersAtEnd, "学生卷末尾附参考答案"),
    ];

    public IReadOnlyList<PrintPostLayoutOption> PostLayoutOptions { get; } =
    [
        new(PrintPostLayout.None, "常规逐页输出"),
        new(PrintPostLayout.TwoUp, "印前 2 合 1（双页并排）"),
        new(PrintPostLayout.Booklet, "印前折页小册子"),
    ];

    public IReadOnlyList<ImageSizeOption> ImageSizeOptions { get; } =
    [
        new(ExamImageSizePreset.Compact, "紧凑省纸（推荐 · 多图自动并排）"),
        new(ExamImageSizePreset.Balanced, "适中比例（保留更多原卷图幅）"),
        new(ExamImageSizePreset.Large, "清晰大图"),
    ];

    public IReadOnlyList<HeaderAlignmentOption> HeaderAlignmentOptions { get; } =
    [
        new(ExamHeaderAlignment.Center, "居中对齐（标准正卷）"),
        new(ExamHeaderAlignment.Left, "左侧对齐"),
    ];

    public IReadOnlyList<AnswerCardStyleOption> AnswerCardStyleOptions { get; } =
    [
        new(ExamAnswerCardStyle.ByPaperOrder, "按原卷题序（1→N 不跳序）"),
        new(ExamAnswerCardStyle.ByQuestionType, "按题型归类（选择 / 填空 / 解答集中）"),
        new(ExamAnswerCardStyle.Zhixuewang, "智学网样式（定位黑块 · 考号格 · 5题竖列）"),
    ];

    public IReadOnlyList<ZhixueLayoutOption> ZhixueLayoutOptions { get; } =
    [
        new(ZhixueCardLayout.TwoColumnB4, "两栏（B4 / 8K / A3 横版双子页）"),
        new(ZhixueCardLayout.OneColumnA4, "一栏（A4 竖版单子页）"),
    ];

    public IReadOnlyList<ZhixueExamIdModeOption> ZhixueExamIdModeOptions { get; } =
    [
        new(ZhixueExamIdMode.FillInGrid, "准考证号填涂格（[0]–[9]）"),
        new(ZhixueExamIdMode.BarcodeBox, "条形码粘贴区"),
    ];

    public IReadOnlyList<ChoiceParenthesisStyleOption> ChoiceParenthesisStyleOptions { get; } =
    [
        new(ChoiceParenthesisStyle.StandardFullwidth, "统一为标准全角：（　　）（推荐）"),
        new(ChoiceParenthesisStyle.CompactFullwidth, "统一为紧凑全角：（　）"),
        new(ChoiceParenthesisStyle.WideFullwidth, "统一为加宽全角：（　　　）"),
        new(ChoiceParenthesisStyle.Original, "保持原卷括号样式"),
    ];

    public IReadOnlyList<PdfDpiOption> PdfDpiOptions { get; } =
    [
        new(600, "600 DPI（推荐 · 超清印刷级）"),
        new(300, "300 DPI（标准办公清晰）"),
    ];

    public IReadOnlyList<TeacherPaperModeOption> TeacherPaperModeOptions { get; } =
    [
        new(TeacherEditionPaperMode.CompactA4Single, "A4 竖版紧凑单栏（推荐省纸 · 无密封线）"),
        new(TeacherEditionPaperMode.MatchStudentPaper, "与学生卷同规格（多栏自动均衡）"),
    ];

    public IReadOnlyList<BlankPlacementOption> BlankPlacementOptions { get; } =
    [
        new(PostLayoutBlankPlacement.Back, "补白放在末页之后（默认）"),
        new(PostLayoutBlankPlacement.FrontInside, "补白放在封面内侧（作草稿留白页）"),
    ];

    public IReadOnlyList<QuestionKindOption> QuestionKindOptions { get; } =
    [
        new(ParsedQuestionKind.SingleChoice, "单选题"),
        new(ParsedQuestionKind.MultipleChoice, "多选题"),
        new(ParsedQuestionKind.FillBlank, "填空题"),
        new(ParsedQuestionKind.ShortAnswer, "解答题"),
    ];

    public string SourceLabel { get => _sourceLabel; private set => SetProperty(ref _sourceLabel, value); }
    public string MainTitle { get => _mainTitle; set { if (SetProperty(ref _mainTitle, value)) RefreshPreview(); } }
    public string Subtitle { get => _subtitle; set { if (SetProperty(ref _subtitle, value)) RefreshPreview(); } }
    public string MetaLine { get => _metaLine; set { if (SetProperty(ref _metaLine, value)) RefreshPreview(); } }
    public string NoticeLine
    {
        get => _noticeLine;
        set
        {
            if (SetProperty(ref _noticeLine, value))
            {
                _noticeEditedByUser = value != ExamHeaderConfig.DefaultAnswerCardNotice
                    && value != ExamHeaderConfig.DefaultPaperOnlyNotice;
                RefreshPreview();
            }
        }
    }
    public string BindingFieldsText { get => _bindingFieldsText; set { if (SetProperty(ref _bindingFieldsText, value)) RefreshPreview(); } }
    public bool ShowBindingLine { get => _showBindingLine; set { if (SetProperty(ref _showBindingLine, value)) RefreshPreview(); } }
    public bool ShowScoreTable { get => _showScoreTable; set { if (SetProperty(ref _showScoreTable, value)) RefreshPreview(); } }
    public bool ShowMainTitle { get => _showMainTitle; set { if (SetProperty(ref _showMainTitle, value)) RefreshPreview(); } }
    public bool ShowSubtitle { get => _showSubtitle; set { if (SetProperty(ref _showSubtitle, value)) RefreshPreview(); } }
    public bool ShowMetaLine { get => _showMetaLine; set { if (SetProperty(ref _showMetaLine, value)) RefreshPreview(); } }
    public bool ShowNoticeLine { get => _showNoticeLine; set { if (SetProperty(ref _showNoticeLine, value)) RefreshPreview(); } }
    public bool ShowCandidateFields { get => _showCandidateFields; set { if (SetProperty(ref _showCandidateFields, value)) RefreshPreview(); } }

    public ExamHeaderAlignment HeaderAlignment
    {
        get => _headerAlignment;
        set
        {
            if (SetProperty(ref _headerAlignment, value))
            {
                OnPropertyChanged(nameof(SelectedHeaderAlignmentOption));
                RefreshPreview();
            }
        }
    }

    public HeaderAlignmentOption? SelectedHeaderAlignmentOption
    {
        get => HeaderAlignmentOptions.FirstOrDefault(o => o.Value == _headerAlignment);
        set { if (value is not null) HeaderAlignment = value.Value; }
    }

    public ExamAnswerCardStyle AnswerCardStyle
    {
        get => _answerCardStyle;
        set
        {
            if (SetProperty(ref _answerCardStyle, value))
            {
                OnPropertyChanged(nameof(SelectedAnswerCardStyleOption));
                OnPropertyChanged(nameof(IsAnswerCardOrderStyle));
                OnPropertyChanged(nameof(IsAnswerCardTypeStyle));
                OnPropertyChanged(nameof(IsAnswerCardZhixueStyle));
                if (_previewKind == PaperPreviewKind.AnswerCard)
                    _autoFitPending = true;
                RefreshPreview();
            }
        }
    }

    public bool IsAnswerCardOrderStyle => _answerCardStyle == ExamAnswerCardStyle.ByPaperOrder;
    public bool IsAnswerCardTypeStyle => _answerCardStyle == ExamAnswerCardStyle.ByQuestionType;
    public bool IsAnswerCardZhixueStyle => _answerCardStyle == ExamAnswerCardStyle.Zhixuewang;

    public ZhixueCardLayout ZhixueLayout
    {
        get => _zhixueLayout;
        set
        {
            if (SetProperty(ref _zhixueLayout, value))
            {
                OnPropertyChanged(nameof(SelectedZhixueLayoutOption));
                if (_previewKind == PaperPreviewKind.AnswerCard)
                    _autoFitPending = true;
                RefreshPreview();
            }
        }
    }

    public ZhixueLayoutOption? SelectedZhixueLayoutOption
    {
        get => ZhixueLayoutOptions.FirstOrDefault(o => o.Value == _zhixueLayout);
        set { if (value is not null) ZhixueLayout = value.Value; }
    }

    public ZhixueExamIdMode ZhixueExamIdMode
    {
        get => _zhixueExamIdMode;
        set
        {
            if (SetProperty(ref _zhixueExamIdMode, value))
            {
                OnPropertyChanged(nameof(SelectedZhixueExamIdModeOption));
                OnPropertyChanged(nameof(IsZhixueFillInIdMode));
                RefreshPreview();
            }
        }
    }

    public bool IsZhixueFillInIdMode => _zhixueExamIdMode == ZhixueExamIdMode.FillInGrid;

    public ZhixueExamIdModeOption? SelectedZhixueExamIdModeOption
    {
        get => ZhixueExamIdModeOptions.FirstOrDefault(o => o.Value == _zhixueExamIdMode);
        set { if (value is not null) ZhixueExamIdMode = value.Value; }
    }

    public int ZhixueExamIdDigits
    {
        get => _zhixueExamIdDigits;
        set
        {
            var clamped = Math.Clamp(value, 4, 12);
            if (SetProperty(ref _zhixueExamIdDigits, clamped))
                RefreshPreview();
        }
    }

    public bool ZhixueEnableForbiddenZone
    {
        get => _zhixueEnableForbiddenZone;
        set { if (SetProperty(ref _zhixueEnableForbiddenZone, value)) RefreshPreview(); }
    }

    public bool ZhixueShowTopReportBannerAndQr
    {
        get => _zhixueShowTopReportBannerAndQr;
        set { if (SetProperty(ref _zhixueShowTopReportBannerAndQr, value)) RefreshPreview(); }
    }

    public bool ZhixueShowPageFooter
    {
        get => _zhixueShowPageFooter;
        set { if (SetProperty(ref _zhixueShowPageFooter, value)) RefreshPreview(); }
    }

    public bool ZhixueSplitSingleAndMultipleChoice
    {
        get => _zhixueSplitSingleAndMultipleChoice;
        set { if (SetProperty(ref _zhixueSplitSingleAndMultipleChoice, value)) RefreshPreview(); }
    }

    public bool ZhixueSyncExamIdGridToHomework
    {
        get => _zhixueSyncExamIdGridToHomework;
        set => SetProperty(ref _zhixueSyncExamIdGridToHomework, value);
    }

    public AnswerCardStyleOption? SelectedAnswerCardStyleOption
    {
        get => AnswerCardStyleOptions.FirstOrDefault(o => o.Value == _answerCardStyle);
        set { if (value is not null) AnswerCardStyle = value.Value; }
    }
    public bool CleanWatermarkAndFooters { get => _cleanWatermarkAndFooters; set => SetProperty(ref _cleanWatermarkAndFooters, value); }

    public ExamPaperSize PaperSize
    {
        get => _paperSize;
        set
        {
            if (SetProperty(ref _paperSize, value))
            {
                OnPropertyChanged(nameof(SelectedPaperSizeOption));
                _autoFitPending = true;
                RefreshPreview();
            }
        }
    }

    public PaperSizeOption? SelectedPaperSizeOption
    {
        get => PaperSizeOptions.FirstOrDefault(o => o.Value == _paperSize);
        set { if (value is not null) PaperSize = value.Value; }
    }

    public AnswerOutputMode AnswerMode
    {
        get => _answerMode;
        set
        {
            if (SetProperty(ref _answerMode, value))
            {
                OnPropertyChanged(nameof(SelectedAnswerModeOption));
                RefreshPreview();
            }
        }
    }

    public AnswerOutputModeOption? SelectedAnswerModeOption
    {
        get => AnswerModeOptions.FirstOrDefault(o => o.Value == _answerMode);
        set { if (value is not null) AnswerMode = value.Value; }
    }

    public PrintPostLayout PostLayout
    {
        get => _postLayout;
        set
        {
            if (SetProperty(ref _postLayout, value))
            {
                OnPropertyChanged(nameof(SelectedPostLayoutOption));
                OnPropertyChanged(nameof(IsPostLayoutActive));
                OnPropertyChanged(nameof(PostLayoutBlankHintText));
                OnPropertyChanged(nameof(HasPostLayoutBlankHint));
            }
        }
    }

    public bool IsPostLayoutActive => _postLayout != PrintPostLayout.None;

    public PostLayoutBlankPlacement BlankPlacement
    {
        get => _blankPlacement;
        set
        {
            if (SetProperty(ref _blankPlacement, value))
                OnPropertyChanged(nameof(SelectedBlankPlacementOption));
        }
    }

    public BlankPlacementOption? SelectedBlankPlacementOption
    {
        get => BlankPlacementOptions.FirstOrDefault(o => o.Value == _blankPlacement);
        set { if (value is not null) BlankPlacement = value.Value; }
    }

    public string PostLayoutBlankHintText
    {
        get
        {
            if (_postLayout == PrintPostLayout.None || _previewKind != PaperPreviewKind.StudentPaper || _previewBitmaps.Count == 0)
                return string.Empty;
            var pages = _previewBitmaps.Count;
            var divisor = _postLayout == PrintPostLayout.Booklet ? 4 : 2;
            var rem = pages % divisor;
            if (rem == 0) return string.Empty;
            var pad = divisor - rem;
            var modeName = _postLayout == PrintPostLayout.Booklet ? "小册子" : "2 合 1";
            return $"提示：当前学生卷共 {pages} 页，{modeName}拼版将补 {pad} 面空白（可微调字号/行距凑整 {divisor} 的倍数）。";
        }
    }

    public bool HasPostLayoutBlankHint => !string.IsNullOrEmpty(PostLayoutBlankHintText);

    public PrintPostLayoutOption? SelectedPostLayoutOption
    {
        get => PostLayoutOptions.FirstOrDefault(o => o.Value == _postLayout);
        set { if (value is not null) PostLayout = value.Value; }
    }

    public ExamImageSizePreset ImageSizePreset
    {
        get => _imageSizePreset;
        set
        {
            if (SetProperty(ref _imageSizePreset, value))
            {
                OnPropertyChanged(nameof(SelectedImageSizeOption));
                RefreshPreview();
            }
        }
    }

    public ImageSizeOption? SelectedImageSizeOption
    {
        get => ImageSizeOptions.FirstOrDefault(o => o.Value == _imageSizePreset);
        set { if (value is not null) ImageSizePreset = value.Value; }
    }

    public int PostLayoutDpi { get => _postLayoutDpi; set => SetProperty(ref _postLayoutDpi, value); }

    public int PdfDpi
    {
        get => _pdfDpi;
        set
        {
            var normalized = Math.Clamp(value, 150, 1200);
            if (SetProperty(ref _pdfDpi, normalized))
            {
                _postLayoutDpi = normalized;
                OnPropertyChanged(nameof(PostLayoutDpi));
                OnPropertyChanged(nameof(SelectedPdfDpiOption));
            }
        }
    }

    public PdfDpiOption? SelectedPdfDpiOption
    {
        get => PdfDpiOptions.FirstOrDefault(o => o.Dpi == _pdfDpi);
        set { if (value is not null) PdfDpi = value.Dpi; }
    }

    public ChoiceParenthesisStyle ChoiceParenthesisStyle
    {
        get => _choiceParenthesisStyle;
        set
        {
            if (SetProperty(ref _choiceParenthesisStyle, value))
            {
                OnPropertyChanged(nameof(SelectedChoiceParenthesisStyleOption));
                RefreshPreview();
            }
        }
    }

    public ChoiceParenthesisStyleOption? SelectedChoiceParenthesisStyleOption
    {
        get => ChoiceParenthesisStyleOptions.FirstOrDefault(o => o.Value == _choiceParenthesisStyle);
        set { if (value is not null) ChoiceParenthesisStyle = value.Value; }
    }
    public double TitleFontSizePt { get => _titleFontSizePt; set { if (SetProperty(ref _titleFontSizePt, value)) RefreshPreview(); } }
    public double BodyFontSizePt { get => _bodyFontSizePt; set { if (SetProperty(ref _bodyFontSizePt, value)) RefreshPreview(); } }
    public double LineSpacing { get => _lineSpacing; set { if (SetProperty(ref _lineSpacing, value)) RefreshPreview(); } }
    public bool GenerateAnswerCard
    {
        get => _generateAnswerCard;
        set
        {
            if (SetProperty(ref _generateAnswerCard, value))
            {
                if (!_noticeEditedByUser)
                {
                    _noticeLine = ExamHeaderConfig.DefaultNoticeFor(value);
                    OnPropertyChanged(nameof(NoticeLine));
                }
                RefreshPreview();
            }
        }
    }

    public bool KeepAnswerSpaceOnStudentPaper
    {
        get => _keepAnswerSpaceOnStudentPaper;
        set { if (SetProperty(ref _keepAnswerSpaceOnStudentPaper, value)) RefreshPreview(); }
    }

    public bool PreventOrphanLastPage
    {
        get => _preventOrphanLastPage;
        set { if (SetProperty(ref _preventOrphanLastPage, value)) RefreshPreview(); }
    }

    public TeacherEditionPaperMode TeacherPaperMode
    {
        get => _teacherPaperMode;
        set
        {
            if (SetProperty(ref _teacherPaperMode, value))
            {
                OnPropertyChanged(nameof(SelectedTeacherPaperModeOption));
                if (_previewKind == PaperPreviewKind.TeacherAnswers)
                    _autoFitPending = true;
                RefreshPreview();
            }
        }
    }

    public TeacherPaperModeOption? SelectedTeacherPaperModeOption
    {
        get => TeacherPaperModeOptions.FirstOrDefault(o => o.Value == _teacherPaperMode);
        set { if (value is not null) TeacherPaperMode = value.Value; }
    }
    public bool ExportDocx { get => _exportDocx; set => SetProperty(ref _exportDocx, value); }
    public bool ExportPdf { get => _exportPdf; set => SetProperty(ref _exportPdf, value); }
    public bool SyncAsAnswerCardMode { get => _syncAsAnswerCardMode; set => SetProperty(ref _syncAsAnswerCardMode, value); }

    public bool WatchDownloadsEnabled
    {
        get => _watchDownloadsEnabled;
        set
        {
            if (value == _watchDownloadsEnabled) return;
            if (value)
            {
                try
                {
                    _watcher.Start(_watchFolderPath);
                    _watchDownloadsEnabled = true;
                    StatusText = $"正在监听下载目录：{_watcher.WatchedFolder}（组卷网下载完成后将自动入卷排版）";
                }
                catch (Exception ex)
                {
                    _watchDownloadsEnabled = false;
                    StatusText = ErrorText.Describe(ex, "开启下载目录监听");
                }
            }
            else
            {
                _watcher.Stop();
                _watchDownloadsEnabled = false;
                StatusText = "已暂停监听下载目录。";
            }
            OnPropertyChanged();
        }
    }

    public string WatchFolderPath
    {
        get => _watchFolderPath;
        set
        {
            if (!SetProperty(ref _watchFolderPath, value)) return;
            if (_watchDownloadsEnabled && Directory.Exists(value))
                _watcher.Start(value);
        }
    }

    public PaperPreviewKind PreviewKind
    {
        get => _previewKind;
        set
        {
            if (!SetProperty(ref _previewKind, value)) return;
            _previewPageIndex = 0;
            _autoFitPending = true;
            OnPropertyChanged(nameof(IsStudentPreview));
            OnPropertyChanged(nameof(IsTeacherPreview));
            OnPropertyChanged(nameof(IsAnswerCardPreview));
            RefreshPreview();
        }
    }

    public bool IsStudentPreview => _previewKind == PaperPreviewKind.StudentPaper;
    public bool IsTeacherPreview => _previewKind == PaperPreviewKind.TeacherAnswers;
    public bool IsAnswerCardPreview => _previewKind == PaperPreviewKind.AnswerCard;

    public byte[]? CurrentPreviewPng { get => _currentPreviewPng; private set => SetProperty(ref _currentPreviewPng, value); }
    public bool HasPreview => CurrentPreviewPng is { Length: > 0 };
    public string PreviewPageLabel => _previewBitmaps.Count == 0
        ? "0 / 0 页"
        : $"第 {_previewPageIndex + 1} / {_previewBitmaps.Count} 页";

    public double ZoomPercent
    {
        get => _zoomPercent;
        set
        {
            var clamped = PreviewZoomMath.Clamp(value, MinZoomPercent);
            if (SetProperty(ref _zoomPercent, clamped))
            {
                OnPropertyChanged(nameof(ZoomText));
                OnPropertyChanged(nameof(PreviewDisplayWidth));
                OnPropertyChanged(nameof(PreviewDisplayHeight));
            }
        }
    }

    public string ZoomText => PreviewZoomMath.Format(_zoomPercent, MinZoomPercent);

    public int PreviewPixelWidth
    {
        get => _previewPixelWidth;
        private set
        {
            if (SetProperty(ref _previewPixelWidth, value))
                OnPropertyChanged(nameof(PreviewDisplayWidth));
        }
    }

    public int PreviewPixelHeight
    {
        get => _previewPixelHeight;
        private set
        {
            if (SetProperty(ref _previewPixelHeight, value))
                OnPropertyChanged(nameof(PreviewDisplayHeight));
        }
    }

    public double PreviewDisplayWidth =>
        Math.Round(PreviewPixelWidth * ZoomPercent / 100.0, MidpointRounding.AwayFromZero);

    public double PreviewDisplayHeight =>
        Math.Round(PreviewPixelHeight * ZoomPercent / 100.0, MidpointRounding.AwayFromZero);

    public double PreviewViewportWidth
    {
        get => _previewViewportWidth;
        set
        {
            if (SetProperty(ref _previewViewportWidth, value))
                ApplyPendingAutoFit();
        }
    }

    public double PreviewViewportHeight
    {
        get => _previewViewportHeight;
        set
        {
            if (SetProperty(ref _previewViewportHeight, value))
                ApplyPendingAutoFit();
        }
    }

    public void ZoomIn() => ZoomPercent = PreviewZoomMath.Step(ZoomPercent, 1, MinZoomPercent);
    public void ZoomOut() => ZoomPercent = PreviewZoomMath.Step(ZoomPercent, -1, MinZoomPercent);
    public void SetZoomPercent(double percent) => ZoomPercent = PreviewZoomMath.Clamp(percent, MinZoomPercent);

    public void ZoomToFit()
    {
        if (PreviewPixelWidth <= 0 || PreviewPixelHeight <= 0 || PreviewViewportWidth <= 0 || PreviewViewportHeight <= 0)
            return;
        ZoomPercent = PreviewZoomMath.Fit(
            PreviewPixelWidth, PreviewPixelHeight, PreviewViewportWidth, PreviewViewportHeight, MinZoomPercent);
    }

    private void ApplyPendingAutoFit()
    {
        if (!_autoFitPending) return;
        if (PreviewPixelWidth <= 0 || PreviewPixelHeight <= 0 || PreviewViewportWidth <= 0 || PreviewViewportHeight <= 0)
            return;
        ZoomToFit();
        _autoFitPending = false;
    }

    public PaperQuestionRow? SelectedQuestion
    {
        get => _selectedQuestion;
        set
        {
            if (!SetProperty(ref _selectedQuestion, value)) return;
            OnPropertyChanged(nameof(HasSelectedQuestion));
            OnPropertyChanged(nameof(SelectedQuestionKindOption));
        }
    }

    public bool HasSelectedQuestion => SelectedQuestion is not null;

    public QuestionKindOption? SelectedQuestionKindOption
    {
        get => SelectedQuestion is { } q
            ? QuestionKindOptions.FirstOrDefault(o => o.Value == q.Kind)
            : null;
        set
        {
            if (value is not null && SelectedQuestion is { } q)
            {
                q.Kind = value.Value;
                OnPropertyChanged();
                RefreshPreview();
            }
        }
    }

    public bool HasQuestions => Questions.Count > 0;
    public string SummaryBadgeText => Questions.Count == 0
        ? "尚未载入试题"
        : $"{Questions.Count} 题 · 共 {Questions.Sum(q => Math.Max(0, q.Score)):0.##} 分";

    public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string? SourcePath => _sourcePath;
    public int PreviewPageCount => _previewBitmaps.Count;
    public int CurrentPreviewPageNumber => _previewBitmaps.Count == 0 ? 0 : _previewPageIndex + 1;

    public bool IsAgentActive { get => _isAgentActive; private set => SetProperty(ref _isAgentActive, value); }
    public string AgentStatusText { get => _agentStatusText; private set => SetProperty(ref _agentStatusText, value); }

    public int UndoCount => _undoStack.Count;
    public bool CanUndo => _undoStack.Count > 0;
    public string UndoButtonText => _undoStack.Count > 0 ? $"撤销({_undoStack.Count})" : "撤销";

    public void SetAgentActivity(bool active, string? text = null)
    {
        IsAgentActive = active;
        AgentStatusText = active
            ? (string.IsNullOrWhiteSpace(text) ? "Agent 处理中…" : text.Trim())
            : string.Empty;
    }

    public void PushUndoSnapshot(string description)
    {
        var snap = new PaperCraftUndoSnapshot(
            string.IsNullOrWhiteSpace(description) ? "修改试卷" : description.Trim(),
            _sourcePath,
            _sourceLabel,
            Questions.Select(q => q.ToQuestion()).ToArray(),
            BuildSettings(),
            _noticeEditedByUser,
            _syncAsAnswerCardMode,
            _previewKind,
            _previewPageIndex,
            SelectedQuestion?.Id);
        _undoStack.Add(snap);
        if (_undoStack.Count > MaxUndoDepth)
            _undoStack.RemoveAt(0);
        RaiseUndoProperties();
    }

    public bool TryUndo(out string? undoneDescription)
    {
        if (_undoStack.Count == 0)
        {
            undoneDescription = null;
            return false;
        }

        var snap = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        undoneDescription = snap.Description;

        RunBatchUpdate(() =>
        {
            _sourcePath = snap.SourcePath;
            SourceLabel = snap.SourceLabel;
            ApplySettings(snap.Settings, preserveNoticeEditedFlag: true, noticeEditedByUser: snap.NoticeEditedByUser);
            SyncAsAnswerCardMode = snap.SyncAsAnswerCardMode;
            ApplyQuestionsAndRefresh(snap.Questions, snap.SelectedQuestionId);
            PreviewKind = snap.PreviewKind;
            _previewPageIndex = snap.PreviewPageIndex;
        });

        if (_previewBitmaps.Count > 0)
        {
            _previewPageIndex = Math.Clamp(snap.PreviewPageIndex, 0, _previewBitmaps.Count - 1);
            UpdateCurrentPreviewImage();
        }

        RaiseUndoProperties();
        StatusText = $"已撤销：{snap.Description}";
        return true;
    }

    public void RunBatchUpdate(Action update)
    {
        ArgumentNullException.ThrowIfNull(update);
        _previewSuspendDepth++;
        try
        {
            update();
        }
        finally
        {
            _previewSuspendDepth--;
            if (_previewSuspendDepth == 0 && _previewDirty)
            {
                _previewDirty = false;
                RefreshPreview();
            }
        }
    }

    public void ApplyQuestionsAndRefresh(IReadOnlyList<ParsedExamQuestion> questions, string? selectId = null)
    {
        ArgumentNullException.ThrowIfNull(questions);
        var keepId = selectId ?? SelectedQuestion?.Id;
        Questions.Clear();
        foreach (var q in questions)
        {
            var row = new PaperQuestionRow(q);
            row.PropertyChanged += (_, _) => RaiseSummaryProperties();
            Questions.Add(row);
        }

        SelectedQuestion = (keepId is not null ? Questions.FirstOrDefault(r => string.Equals(r.Id, keepId, StringComparison.Ordinal)) : null)
            ?? Questions.FirstOrDefault();
        RaiseSummaryProperties();
        RefreshPreview();
    }

    public void ApplySettings(ExamTypesetSettings settings, bool preserveNoticeEditedFlag = false, bool noticeEditedByUser = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        RunBatchUpdate(() =>
        {
            var h = settings.EffectiveHeader;
            var zx = settings.EffectiveZhixueCard;
            PaperSize = settings.PaperSize;
            AnswerMode = settings.AnswerMode;
            PostLayout = settings.PostLayout;
            BlankPlacement = settings.BlankPlacement;
            ImageSizePreset = settings.ImageSizePreset;
            AnswerCardStyle = settings.AnswerCardStyle;
            ChoiceParenthesisStyle = settings.ChoiceParenthesisStyle;
            KeepAnswerSpaceOnStudentPaper = settings.KeepAnswerSpaceOnStudentPaper;
            PreventOrphanLastPage = settings.PreventOrphanLastPage;
            TeacherPaperMode = settings.TeacherPaperMode;
            TitleFontSizePt = settings.TitleFontSizePt;
            BodyFontSizePt = settings.BodyFontSizePt;
            LineSpacing = settings.LineSpacing;
            CleanWatermarkAndFooters = settings.CleanWatermarkAndFooters;
            PdfDpi = settings.PdfDpi;
            GenerateAnswerCard = settings.GenerateAnswerCard;
            ExportDocx = settings.ExportDocx;
            ExportPdf = settings.ExportPdf;

            MainTitle = h.MainTitle;
            Subtitle = h.Subtitle;
            MetaLine = h.MetaLine;
            NoticeLine = h.NoticeLine;
            if (preserveNoticeEditedFlag)
                _noticeEditedByUser = noticeEditedByUser;
            BindingFieldsText = h.BindingFieldsText;
            ShowBindingLine = h.ShowBindingLine;
            ShowScoreTable = h.ShowScoreTable;
            ShowMainTitle = h.ShowMainTitle;
            ShowSubtitle = h.ShowSubtitle;
            ShowMetaLine = h.ShowMetaLine;
            ShowNoticeLine = h.ShowNoticeLine;
            ShowCandidateFields = h.ShowCandidateFields;
            HeaderAlignment = h.HeaderAlignment;

            ZhixueLayout = zx.Layout;
            ZhixueExamIdMode = zx.ExamIdMode;
            ZhixueExamIdDigits = zx.ExamIdDigits;
            ZhixueEnableForbiddenZone = zx.EnableForbiddenZone;
            ZhixueShowTopReportBannerAndQr = zx.ShowTopReportBannerAndQr;
            ZhixueShowPageFooter = zx.ShowPageFooter;
            ZhixueSplitSingleAndMultipleChoice = zx.SplitSingleAndMultipleChoice;
            ZhixueSyncExamIdGridToHomework = zx.SyncExamIdGridToHomework;
        });
    }

    public bool SetPreviewPage(int oneBasedPage)
    {
        if (_previewBitmaps.Count == 0)
            return false;
        var clamped = Math.Clamp(oneBasedPage - 1, 0, _previewBitmaps.Count - 1);
        if (_previewPageIndex != clamped)
        {
            _previewPageIndex = clamped;
            UpdateCurrentPreviewImage();
        }
        return true;
    }

    /// <summary>纯内存编码当前或指定预览页为 PNG（按 maxEdge 等比缩放，不写任何临时文件）。</summary>
    public (byte[]? PngBytes, int PageNumber, int TotalPages, int Width, int Height) CapturePreviewPagePng(
        PaperPreviewKind? kind = null,
        int? oneBasedPage = null,
        ExamAnswerCardStyle? answerCardStyle = null,
        int maxEdge = 1600)
    {
        var needSwitchKind = kind.HasValue && kind.Value != _previewKind;
        var needSwitchStyle = answerCardStyle.HasValue && answerCardStyle.Value != _answerCardStyle;
        if (needSwitchKind || needSwitchStyle)
        {
            RunBatchUpdate(() =>
            {
                if (answerCardStyle.HasValue)
                    AnswerCardStyle = answerCardStyle.Value;
                if (kind.HasValue)
                    PreviewKind = kind.Value;
            });
        }

        if (_previewBitmaps.Count == 0 && Questions.Count > 0)
            RefreshPreview();

        if (_previewBitmaps.Count == 0)
            return (null, 0, 0, 0, 0);

        if (oneBasedPage.HasValue)
            SetPreviewPage(oneBasedPage.Value);

        var bmp = _previewBitmaps[_previewPageIndex];
        var clampedMax = Math.Clamp(maxEdge, 300, 2800);
        var longest = Math.Max(bmp.Width, bmp.Height);
        if (longest <= clampedMax)
        {
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 92);
            return (data.ToArray(), _previewPageIndex + 1, _previewBitmaps.Count, bmp.Width, bmp.Height);
        }

        var scale = clampedMax / (double)longest;
        var tw = Math.Max(1, (int)Math.Round(bmp.Width * scale));
        var th = Math.Max(1, (int)Math.Round(bmp.Height * scale));
        var info = new SKImageInfo(tw, th, bmp.ColorType, bmp.AlphaType);
        using var resized = bmp.Resize(info, new SKSamplingOptions(SKCubicResampler.Mitchell));
        var target = resized ?? bmp;
        using var rImg = SKImage.FromBitmap(target);
        using var rData = rImg.Encode(SKEncodedImageFormat.Png, 90);
        return (rData.ToArray(), _previewPageIndex + 1, _previewBitmaps.Count, target.Width, target.Height);
    }

    private void RaiseUndoProperties()
    {
        OnPropertyChanged(nameof(UndoCount));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(UndoButtonText));
    }

    public void OpenZxxkInBrowser(bool zujuan = true)
    {
        var url = zujuan ? ZxxkZujuanUrl : ZxxkHomeUrl;
        var ok = _openUrl(url);
        StatusText = ok
            ? $"已在默认浏览器打开{(zujuan ? "学科网组卷系统（zujuan.xkw.com）" : "学科网（zxxk.com）")}，请登录您的账号选题并下载 Word/PDF 后导入此处排版。"
            : $"无法自动拉起浏览器，请手动访问 {url} 下载试卷后再点「导入试卷文件…」。";
    }

    public void ImportPaperFile(string path)
    {
        var parsed = ZxxkPaperParser.ParseFile(path, _cleanWatermarkAndFooters);
        ApplyParsedPaper(parsed, Path.GetFileName(path));
    }

    public void LoadDemoPaper()
    {
        ApplyParsedPaper(ZxxkPaperParser.CreateDemoPaper(), "示例演示卷（可自由改版式预览）");
    }

    public void ApplyParsedPaper(ParsedExamPaper paper, string? sourceLabel = null)
    {
        ArgumentNullException.ThrowIfNull(paper);
        _sourcePath = paper.SourcePath;
        SourceLabel = sourceLabel ?? (paper.SourcePath is null ? "手动组卷" : Path.GetFileName(paper.SourcePath));
        _mainTitle = paper.MainTitle;
        _subtitle = string.Empty;
        _metaLine = string.Empty;

        Questions.Clear();
        foreach (var q in paper.Questions)
        {
            var row = new PaperQuestionRow(q);
            row.PropertyChanged += (_, _) => RaiseSummaryProperties();
            Questions.Add(row);
        }

        SelectedQuestion = Questions.FirstOrDefault();
        _previewPageIndex = 0;
        _autoFitPending = true;

        OnPropertyChanged(nameof(MainTitle));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(MetaLine));
        RaiseSummaryProperties();
        RefreshPreview();

        var warn = paper.Warnings.Count > 0 ? $"（提示：{paper.Warnings[0]}）" : string.Empty;
        StatusText = $"已载入《{paper.MainTitle}》，共识别 {paper.Questions.Count} 道试题 · 总分 {paper.TotalScore:0.##} 分。{warn}";
    }

    public void AddBlankQuestion()
    {
        var nextId = (Questions.Count + 1).ToString(CultureInfo.InvariantCulture);
        var section = Questions.LastOrDefault()?.SectionTitle ?? "一、综合试题";
        var row = new PaperQuestionRow(new ParsedExamQuestion(
            nextId, section, $"第 {nextId} 题题干内容", null, null, null, 5d, ParsedQuestionKind.ShortAnswer));
        row.PropertyChanged += (_, _) => RaiseSummaryProperties();
        Questions.Add(row);
        SelectedQuestion = row;
        RefreshPreview();
    }

    public void RemoveQuestion(PaperQuestionRow? row)
    {
        if (row is null || !Questions.Remove(row)) return;
        if (ReferenceEquals(SelectedQuestion, row))
            SelectedQuestion = Questions.FirstOrDefault();
        RefreshPreview();
    }

    public void PrevPreviewPage()
    {
        if (_previewPageIndex <= 0) return;
        _previewPageIndex--;
        UpdateCurrentPreviewImage();
    }

    public void NextPreviewPage()
    {
        if (_previewPageIndex + 1 >= _previewBitmaps.Count) return;
        _previewPageIndex++;
        UpdateCurrentPreviewImage();
    }

    public ExamTypesetSettings BuildSettings() => new(
        _paperSize,
        new ExamHeaderConfig(
            _mainTitle,
            _subtitle,
            _metaLine,
            _noticeLine,
            _showBindingLine,
            _showScoreTable,
            _bindingFieldsText,
            _headerAlignment,
            _showMainTitle,
            _showSubtitle,
            _showMetaLine,
            _showNoticeLine,
            _showCandidateFields),
        _titleFontSizePt,
        _bodyFontSizePt,
        _lineSpacing,
        _cleanWatermarkAndFooters,
        _answerMode,
        _postLayout,
        _postLayoutDpi,
        _generateAnswerCard,
        _exportDocx,
        _exportPdf,
        _imageSizePreset,
        _answerCardStyle,
        _pdfDpi,
        _choiceParenthesisStyle,
        _keepAnswerSpaceOnStudentPaper,
        _preventOrphanLastPage,
        _teacherPaperMode,
        _blankPlacement,
        new ZhixueAnswerCardConfig(
            _zhixueLayout,
            _zhixueExamIdMode,
            _zhixueExamIdDigits,
            _zhixueEnableForbiddenZone,
            _zhixueShowTopReportBannerAndQr,
            _zhixueShowPageFooter,
            _zhixueSplitSingleAndMultipleChoice,
            _zhixueSyncExamIdGridToHomework));

    public ParsedExamPaper BuildPaperSnapshot() => new(
        _sourcePath,
        _mainTitle,
        _subtitle,
        Questions.Select(q => q.ToQuestion()).ToArray(),
        []);

    public void RefreshPreview()
    {
        if (_previewSuspendDepth > 0)
        {
            _previewDirty = true;
            return;
        }
        _previewDirty = false;
        ClearPreviewBitmaps();
        if (Questions.Count == 0)
        {
            PreviewPixelWidth = 0;
            PreviewPixelHeight = 0;
            CurrentPreviewPng = null;
            OnPropertyChanged(nameof(HasPreview));
            OnPropertyChanged(nameof(PreviewPageLabel));
            return;
        }

        var paper = BuildPaperSnapshot();
        var settings = BuildSettings();
        IReadOnlyList<SKBitmap> rendered = _previewKind switch
        {
            PaperPreviewKind.TeacherAnswers => ExamPaperPdfRenderer.RenderPages(
                paper, settings, teacherAnswerEdition: true, dpi: ExamPaperPdfRenderer.PreviewBitmapDpi),
            PaperPreviewKind.AnswerCard => ExamAnswerCardGenerator.RenderAnswerCard(
                paper, settings.EffectiveHeader, settings.AnswerCardStyle,
                dpi: ExamPaperPdfRenderer.PreviewBitmapDpi,
                preventOrphanLastPage: settings.PreventOrphanLastPage,
                zhixueConfig: settings.EffectiveZhixueCard).Pages,
            _ => ExamPaperPdfRenderer.RenderPages(
                paper, settings, teacherAnswerEdition: false, dpi: ExamPaperPdfRenderer.PreviewBitmapDpi),
        };

        _previewBitmaps.AddRange(rendered);
        _previewPageIndex = Math.Clamp(_previewPageIndex, 0, Math.Max(0, _previewBitmaps.Count - 1));
        UpdateCurrentPreviewImage();
    }

    public PaperCraftExportResult ExportAll(string outputDirectory)
    {
        var paper = BuildPaperSnapshot();
        if (paper.Questions.Count == 0)
            throw new PaperCraftException("请先导入试卷或点击「载入演示卷」后再导出。");

        var settings = BuildSettings();
        var result = PaperCraftExportService.ExportAll(paper, settings, outputDirectory);
        var parts = new List<string>();
        if (result.StudentPdfPath is not null) parts.Add("考卷PDF");
        if (result.StudentDocxPath is not null) parts.Add("考卷Word");
        if (result.TeacherAnswerPdfPath is not null || result.TeacherAnswerDocxPath is not null) parts.Add("教师答案卷");
        if (result.AnswerCardPdfPath is not null) parts.Add("配套答题卡");
        if (result.PostLayoutPdfPath is not null) parts.Add("印前拼版PDF");
        StatusText = $"导出成功（{string.Join(" · ", parts)}），共 {paper.Questions.Count} 题，输出至：{outputDirectory}";
        return result;
    }

    public GradingTemplate SyncToHomework()
    {
        var template = PaperCraftExportService.SyncToHomeworkAssignment(
            BuildPaperSnapshot(), BuildSettings(), _templateStore, _syncAsAnswerCardMode);
        StatusText = $"已保存至「辑册 · 布置作业」：「{template.Name}」（{(template.WorkMode == GradingWorkMode.AnswerCard ? "答题卡模式·已预填题框" : "原卷作答")}，{template.Questions.Count} 题）。";
        SyncedToHomeworkTemplate?.Invoke(template.Id);
        return template;
    }

    private void UpdateCurrentPreviewImage()
    {
        if (_previewBitmaps.Count == 0 || _previewPageIndex < 0 || _previewPageIndex >= _previewBitmaps.Count)
        {
            PreviewPixelWidth = 0;
            PreviewPixelHeight = 0;
            CurrentPreviewPng = null;
        }
        else
        {
            var pageBmp = _previewBitmaps[_previewPageIndex];
            PreviewPixelWidth = pageBmp.Width;
            PreviewPixelHeight = pageBmp.Height;
            using var img = SKImage.FromBitmap(pageBmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 90);
            CurrentPreviewPng = data.ToArray();
            ApplyPendingAutoFit();
        }
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(PreviewPageLabel));
        OnPropertyChanged(nameof(PostLayoutBlankHintText));
        OnPropertyChanged(nameof(HasPostLayoutBlankHint));
    }

    private void ClearPreviewBitmaps()
    {
        foreach (var b in _previewBitmaps) b.Dispose();
        _previewBitmaps.Clear();
    }

    private void RaiseSummaryProperties()
    {
        OnPropertyChanged(nameof(HasQuestions));
        OnPropertyChanged(nameof(SummaryBadgeText));
    }

    public void Dispose()
    {
        _watcher.Dispose();
        ClearPreviewBitmaps();
    }
}
