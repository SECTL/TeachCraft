using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using TeachCraft.Shared;

namespace Homework.App.Grading;

/// <summary>答案来源下拉的一行（枚举值 + 中文显示）。</summary>
public sealed record GradingAnswerSourceOption(GradingAnswerSource Value, string Label);

/// <summary>答案卷形态下拉的一行（枚举值 + 中文显示）。</summary>
public sealed record GradingAnswerSheetFormOption(GradingAnswerSheetForm Value, string Label);

/// <summary>默写 / 听写清单可编辑行。</summary>
public sealed partial class DictationItemRow : ObservableObject
{
    private string _id;
    private string _prompt;
    private string _answer;
    private double _score;

    public DictationItemRow(string id, string? prompt, string answer, double score = 1d)
    {
        _id = id;
        _prompt = prompt ?? string.Empty;
        _answer = answer;
        _score = score;
    }

    public string Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }

    public string Prompt
    {
        get => _prompt;
        set => SetProperty(ref _prompt, value);
    }

    public string Answer
    {
        get => _answer;
        set => SetProperty(ref _answer, value);
    }

    public double Score
    {
        get => _score;
        set => SetProperty(ref _score, value);
    }

    public DictationItem ToItem() =>
        new(string.IsNullOrWhiteSpace(Id) ? "1" : Id.Trim(),
            string.IsNullOrWhiteSpace(Prompt) ? null : Prompt.Trim(),
            Answer.Trim(),
            Math.Max(0, Score));

    public static DictationItemRow FromItem(DictationItem item) =>
        new(item.Id, item.Prompt, item.Answer, item.Score);
}

/// <summary>
/// 右侧题目表的一行：题号 / 题面 / 答案 / 分值 / 区域。答案可直接编辑，
/// 空答案在写回 Core 时归一成 null，让「老师来源必须有答案」的校验只认真实内容。
/// </summary>
public sealed partial class GradingQuestionRow : ObservableObject
{
    private string _id;
    private string _label;
    private string _answer;
    private double _score;
    private string _rubric;
    private NormalizedRect _rect;
    private int? _pageNumber;
    private int? _referencePageNumber;
    private int? _referencePageEnd;
    private bool _isSelected;

    public GradingQuestionRow(
        string id, string label, NormalizedRect rect, string? answer, double score,
        string? rubric = null, int? pageNumber = null, int? referencePageNumber = null, int? referencePageEnd = null)
    {
        _id = id;
        _label = label;
        _rect = rect;
        _answer = answer ?? string.Empty;
        _score = score;
        _rubric = rubric ?? string.Empty;
        _pageNumber = pageNumber;
        _referencePageNumber = referencePageNumber;
        _referencePageEnd = referencePageEnd;
    }

    public string Id
    {
        get => _id;
        set
        {
            if (SetProperty(ref _id, value))
            {
                // 题号带不带点决定列表缩进，改号要同步刷新，缩进才跟着分组走。
                OnPropertyChanged(nameof(IsSubQuestion));
                OnPropertyChanged(nameof(ListIndent));
            }
        }
    }

    public string Label
    {
        get => _label;
        set => SetProperty(ref _label, value);
    }

    public string Answer
    {
        get => _answer;
        set => SetProperty(ref _answer, value);
    }

    public double Score
    {
        get => _score;
        set => SetProperty(ref _score, value);
    }

    public string Rubric
    {
        get => _rubric;
        set => SetProperty(ref _rubric, value);
    }

    public NormalizedRect Rect
    {
        get => _rect;
        set => SetProperty(ref _rect, value);
    }

    /// <summary>选中态只驱动画布高亮，不进模板序列化。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>题号带点即小问；题目列表用它缩进并归到大题之下。</summary>
    public bool IsSubQuestion => Id.Contains('.');

    /// <summary>小问在题目列表里缩进一格，视觉上落在大题之下。</summary>
    public Thickness ListIndent => IsSubQuestion ? new Thickness(14, 0, 0, 0) : default;

    public int? PageNumber
    {
        get => _pageNumber;
        set => SetProperty(ref _pageNumber, value);
    }

    public int? ReferencePageNumber
    {
        get => _referencePageNumber;
        set => SetProperty(ref _referencePageNumber, value);
    }

    public int? ReferencePageEnd
    {
        get => _referencePageEnd;
        set => SetProperty(ref _referencePageEnd, value);
    }

    public GradingQuestion ToQuestion() =>
        new(
            Id.Trim(),
            Label,
            Rect,
            string.IsNullOrWhiteSpace(Answer) ? null : Answer,
            Score,
            string.IsNullOrWhiteSpace(Rubric) ? null : Rubric.Trim(),
            PageNumber,
            ReferencePageNumber,
            ReferencePageEnd);

    public static GradingQuestionRow FromQuestion(GradingQuestion question) =>
        new(question.Id, question.Label, question.Rect, question.Answer, question.Score,
            question.Rubric, question.PageNumber, question.ReferencePageNumber, question.ReferencePageEnd);
}

/// <summary>原卷或答案卷的预览页条目（内存 JPEG 或本机路径），供缩略图与画布预览共用。</summary>
public sealed record ReferencePreviewItem(
    int PageNumber,
    string Label,
    string CacheKey,
    byte[]? JpegBytes = null,
    string? FilePath = null);

/// <summary>画布当前预览来源。</summary>
public enum TemplateCanvasPreviewKind
{
    Sample,
    ReferencePaper,
    AnswerSheet,
}

/// <summary>答案卷确认列表的一行：题号 / 题面 / 可编辑答案 / 可编辑分值 / 读取状态。</summary>
public sealed partial class GradingImportRow : ObservableObject
{
    private string _answer;
    private string _scoreText;

    public GradingImportRow(string questionId, string label, string? answer, bool isRead, double? score = null)
    {
        QuestionId = questionId;
        Label = label;
        _answer = answer ?? string.Empty;
        IsRead = isRead;
        _scoreText = score is > 0 ? score.Value.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty;
    }

    public string QuestionId { get; }

    public string Label { get; }

    /// <summary>导入器读到的答案；老师可在确认前直接改写，留空等于这道题不写入。</summary>
    public string Answer
    {
        get => _answer;
        set => SetProperty(ref _answer, value);
    }

    /// <summary>导入器读到的分值（可编辑；留空表示保持原有分值）。</summary>
    public string ScoreText
    {
        get => _scoreText;
        set => SetProperty(ref _scoreText, value);
    }

    public double? TryParseScore()
    {
        if (string.IsNullOrWhiteSpace(_scoreText)) return null;
        return double.TryParse(_scoreText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)
               && s > 0 && double.IsFinite(s)
            ? s
            : null;
    }

    public bool IsRead { get; }

    public string StatusText => IsRead ? "已读到" : "未读到";
}

/// <summary>
/// 批改模板编辑器状态。三段式窗口（步骤条 / 样例页画布 / 右侧题目表）全部绑定本类，
/// 窗口只负责选文件与触发导入回调。模板读写只走注入的 <see cref="IGradingTemplateStore"/>，
/// 不联网、不碰本机真实模板目录（走查注入 Noop 实现）。
/// </summary>
public sealed partial class GradingTemplateViewModel : ObservableObject
{
    private readonly IGradingTemplateStore _store;
    private Guid _id;
    private string _name;
    private int _pageWidth;
    private int _pageHeight;
    private GradingAnswerSource _answerSource;
    private GradingAnswerSheetForm _answerSheetForm;
    private GradingScoreMode _scoreMode;
    private GradingWorkMode _workMode;
    private string _paperContext = string.Empty;
    private string _referencePaperName = string.Empty;
    private IReadOnlyList<string> _referencePaperPages = [];
    private IReadOnlyList<byte[]>? _pendingReferencePageImages;
    private IReadOnlyList<string> _answerSheetPages = [];
    private IReadOnlyList<byte[]>? _pendingAnswerSheetPageImages;
    private string _answerSheetName = string.Empty;
    private bool _isReferencePaperBusy;
    private string _referencePaperFeedbackText = string.Empty;
    private bool _isAnswerSheetBusy;
    private string _answerSheetFeedbackText = string.Empty;
    private bool _isAutoDetectBusy;
    private TemplateCanvasPreviewKind _activePreviewKind = TemplateCanvasPreviewKind.Sample;
    private ReferencePreviewItem? _activePreviewItem;
    private string _statusText = string.Empty;
    private GradingQuestionRow? _selectedQuestion;
    private NormalizedRect? _draftRect;
    private bool _isSelectingRegion;
    private string _pendingRegionId = string.Empty;
    private IReadOnlyList<GradingTemplate> _templates = Array.Empty<GradingTemplate>();
    private GradingTemplate? _selectedTemplate;
    private int _currentStep = 1;
    private Func<Task>? _importAnswerSheetAsync;
    private Func<Task>? _importReferencePaperAsync;
    private Func<Task>? _autoDetectRegionsAsync;
    private Func<Task>? _generateDictationAsync;
    private readonly Dictionary<string, ExtractedReferenceQuestion> _extractedByQuestionId = new(StringComparer.Ordinal);
    private EssaySubject _essaySubject = EssaySubject.Chinese;
    private string _essayGenre = "记叙文";
    private EssayGradingStrictness _essayStrictness = EssayGradingStrictness.Strict;
    private double _essayTotalScore = 50d;
    private int _essayMinWordCount = 600;
    private string _essayRequirements = string.Empty;
    private DictationSubject _dictationSubject = DictationSubject.Chinese;
    private DictationStrictness _dictationStrictness = DictationStrictness.ExactCharacter;
    private DictationCreationMethod _dictationCreationMethod = DictationCreationMethod.ManualList;
    private string _dictationTopic = string.Empty;
    private string _dictationGuidance = string.Empty;
    private string _dictationInputText = string.Empty;
    private bool _isDictationBusy;
    private GradingPolicy? _policy;
    private GradingMarkStyle? _markStyle;

    private static readonly NormalizedRect FullPageWritingRect = new(0.05d, 0.08d, 0.90d, 0.86d);

    public GradingTemplateViewModel(IGradingTemplateStore store, GradingSamplePage? samplePage = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        SamplePage = samplePage;
        _id = Guid.NewGuid();
        _name = "新布置作业";
        (_pageWidth, _pageHeight) = DefaultPageDims;
        _answerSource = GradingTemplate.DefaultAnswerSource;
        _answerSheetForm = GradingAnswerSheetForm.SameLayoutAsPaper;
        _scoreMode = GradingTemplate.DefaultScoreMode;
        _workMode = GradingWorkMode.Paper;
        Questions.CollectionChanged += (_, _) => RaiseSummaryProperties();
        DictationItems.CollectionChanged += (_, _) => RaiseSummaryProperties();
        PendingRegionId = NextId();
    }

    public Guid Id => _id;

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public int PageWidth
    {
        get => _pageWidth;
        set
        {
            if (!SetProperty(ref _pageWidth, value)) return;
            OnPropertyChanged(nameof(SampleCanvasHeight));
        }
    }

    public int PageHeight
    {
        get => _pageHeight;
        set
        {
            if (!SetProperty(ref _pageHeight, value)) return;
            OnPropertyChanged(nameof(SampleCanvasHeight));
        }
    }

    public GradingAnswerSource AnswerSource
    {
        get => _answerSource;
        set
        {
            if (!SetProperty(ref _answerSource, value)) return;
            // 「写在作业上」隐含同版式：形态锁死，不能靠界面或代码绕过。
            if (value == GradingAnswerSource.TeacherOnPaper)
                AnswerSheetForm = GradingAnswerSheetForm.SameLayoutAsPaper;
            RaiseDerivedProperties();
        }
    }

    // ------------------------------ 样例页 ------------------------------

    /// <summary>打开编辑器时带入的样例页（可空）；整个编辑会话不变。</summary>
    public GradingSamplePage? SamplePage { get; }

    /// <summary>有没有可用样例页决定画布形态：没有就显示空状态并禁用「开始框选」。</summary>
    public bool HasSamplePage => SamplePage is not null;

    /// <summary>「开始框选」的闸门：没有样例页老师看不到页面，框选无从谈起。</summary>
    public bool CanSelectRegion => HasSamplePage;

    public string SamplePageLabel => SamplePage?.Label ?? string.Empty;

    /// <summary>样例页预览图路径；空串时界面显示占位。</summary>
    public string SamplePageImagePath => SamplePage?.ImagePath ?? string.Empty;

    /// <summary>画布逻辑面板高：宽固定 1000，高按样例页宽高比折算，
    /// 让 Image、区域覆盖层与框选控件始终共用同一图像坐标系。</summary>
    public double SampleCanvasHeight => PageWidth > 0 ? 1000d * PageHeight / PageWidth : 1000d;

    /// <summary>新建模板时的页面尺寸：有样例页用样例页，没有则退回 A4 300 dpi。</summary>
    private (int Width, int Height) DefaultPageDims =>
        SamplePage is { PixelWidth: > 0, PixelHeight: > 0 } sample
            ? (sample.PixelWidth, sample.PixelHeight)
            : (2480, 3508);

    public GradingAnswerSheetForm AnswerSheetForm
    {
        get => _answerSheetForm;
        set
        {
            if (!CanEditAnswerSheetForm) return;
            if (!SetProperty(ref _answerSheetForm, value)) return;
            OnPropertyChanged(nameof(IsSameLayoutForm));
            OnPropertyChanged(nameof(IsSeparateForm));
            OnPropertyChanged(nameof(SelectedAnswerSheetFormOption));
        }
    }

    public GradingScoreMode ScoreMode
    {
        get => _scoreMode;
        set
        {
            if (!SetProperty(ref _scoreMode, value)) return;
            OnPropertyChanged(nameof(IsCorrectnessMode));
            OnPropertyChanged(nameof(IsPointsMode));
        }
    }

    public GradingWorkMode WorkMode
    {
        get => _workMode;
        set
        {
            if (!SetProperty(ref _workMode, value)) return;
            OnPropertyChanged(nameof(IsPaperMode));
            OnPropertyChanged(nameof(IsAnswerCardMode));
            OnPropertyChanged(nameof(IsEssayMode));
            OnPropertyChanged(nameof(IsDictationMode));
            OnPropertyChanged(nameof(IsPaperOrCardMode));
            OnPropertyChanged(nameof(ShowQuestionsCard));
            OnPropertyChanged(nameof(WorkModeBadgeText));
            OnPropertyChanged(nameof(CanvasTitleText));
            OnPropertyChanged(nameof(CanvasGuideText));
            OnPropertyChanged(nameof(QuestionPromptLabel));
            RaiseSummaryProperties();
        }
    }

    public EssaySubject EssaySubject
    {
        get => _essaySubject;
        set
        {
            if (!SetProperty(ref _essaySubject, value)) return;
            if (value == EssaySubject.English)
            {
                if (_essayGenre is "记叙文" or "议论文" or "说明文" or "散文随笔" or "读后感")
                    EssayGenre = "书信 / 电子邮件";
                if (Math.Abs(_essayTotalScore - 50d) < 0.01) EssayTotalScore = 15d;
                if (_essayMinWordCount == 600) EssayMinWordCount = 100;
            }
            else
            {
                if (_essayGenre is "书信 / 电子邮件" or "看图写话 / 话题作文" or "读后续写 / 概要")
                    EssayGenre = "记叙文";
                if (Math.Abs(_essayTotalScore - 15d) < 0.01) EssayTotalScore = 50d;
                if (_essayMinWordCount == 100) EssayMinWordCount = 600;
            }
            OnPropertyChanged(nameof(IsChineseEssay));
            OnPropertyChanged(nameof(IsEnglishEssay));
            OnPropertyChanged(nameof(EssayGenreOptions));
            OnPropertyChanged(nameof(EssayWordCountUnit));
            RaiseSummaryProperties();
        }
    }

    public string EssayGenre
    {
        get => _essayGenre;
        set => SetProperty(ref _essayGenre, value);
    }

    public EssayGradingStrictness EssayStrictness
    {
        get => _essayStrictness;
        set
        {
            if (!SetProperty(ref _essayStrictness, value)) return;
            OnPropertyChanged(nameof(IsEssayLenient));
            OnPropertyChanged(nameof(IsEssayStrict));
            OnPropertyChanged(nameof(EssayStrictnessHint));
        }
    }

    public double EssayTotalScore
    {
        get => _essayTotalScore;
        set
        {
            if (!SetProperty(ref _essayTotalScore, value)) return;
            RaiseSummaryProperties();
        }
    }

    public int EssayMinWordCount
    {
        get => _essayMinWordCount;
        set => SetProperty(ref _essayMinWordCount, value);
    }

    public string EssayRequirements
    {
        get => _essayRequirements;
        set => SetProperty(ref _essayRequirements, value);
    }

    public DictationSubject DictationSubject
    {
        get => _dictationSubject;
        set
        {
            if (!SetProperty(ref _dictationSubject, value)) return;
            OnPropertyChanged(nameof(IsChineseDictation));
            OnPropertyChanged(nameof(IsEnglishDictation));
        }
    }

    public DictationStrictness DictationStrictness
    {
        get => _dictationStrictness;
        set
        {
            if (!SetProperty(ref _dictationStrictness, value)) return;
            OnPropertyChanged(nameof(IsDictationExact));
            OnPropertyChanged(nameof(IsDictationRelaxed));
        }
    }

    public DictationCreationMethod DictationCreationMethod
    {
        get => _dictationCreationMethod;
        set => SetProperty(ref _dictationCreationMethod, value);
    }

    public string DictationTopic
    {
        get => _dictationTopic;
        set => SetProperty(ref _dictationTopic, value);
    }

    public string DictationGuidance
    {
        get => _dictationGuidance;
        set => SetProperty(ref _dictationGuidance, value);
    }

    public string DictationInputText
    {
        get => _dictationInputText;
        set => SetProperty(ref _dictationInputText, value);
    }

    public bool IsDictationBusy
    {
        get => _isDictationBusy;
        private set => SetProperty(ref _isDictationBusy, value);
    }

    public ObservableCollection<DictationItemRow> DictationItems { get; } = [];

    public bool HasDictationItems => DictationItems.Count > 0;

    public bool IsChineseEssay => _essaySubject == EssaySubject.Chinese;
    public bool IsEnglishEssay => _essaySubject == EssaySubject.English;
    public bool IsEssayLenient => _essayStrictness == EssayGradingStrictness.Lenient;
    public bool IsEssayStrict => _essayStrictness == EssayGradingStrictness.Strict;
    public string EssayWordCountUnit => _essaySubject == EssaySubject.English ? "最少词数（0 不限）" : "最少字数（0 不限）";
    public string EssayStrictnessHint => IsEssayLenient
        ? "宽松（鼓励模式）：肯定写作亮点与真情实感，对轻微错别字或小语法瑕疵从宽，以正向激励评语为主。"
        : "严格（考试模式）：严格对照审题立意、体裁规范、结构逻辑、错别字/语法拼写与字数下限进行扣分。";
    public IReadOnlyList<string> EssayGenreOptions => _essaySubject == EssaySubject.English
        ? ["书信 / 电子邮件", "记叙文", "议论文", "看图写话 / 话题作文", "读后续写 / 概要", "自由体裁"]
        : ["记叙文", "议论文", "说明文", "散文随笔", "读后感", "应用文 / 演讲稿", "自由体裁"];

    public bool IsChineseDictation => _dictationSubject == DictationSubject.Chinese;
    public bool IsEnglishDictation => _dictationSubject == DictationSubject.English;
    public bool IsDictationExact => _dictationStrictness == DictationStrictness.ExactCharacter;
    public bool IsDictationRelaxed => _dictationStrictness == DictationStrictness.IgnoreCaseAndPunctuation;

    public bool IsTypeStage => _currentStep == 1;
    public bool IsConfigStage => _currentStep >= 2;
    public bool IsPaperOrCardMode => _workMode is GradingWorkMode.Paper or GradingWorkMode.AnswerCard;
    public bool ShowQuestionsCard => IsPaperOrCardMode || Questions.Count > 0;

    public string PaperContext
    {
        get => _paperContext;
        set => SetProperty(ref _paperContext, value);
    }

    public string ReferencePaperName
    {
        get => _referencePaperName;
        private set
        {
            if (!SetProperty(ref _referencePaperName, value)) return;
            OnPropertyChanged(nameof(HasReferencePaper));
            OnPropertyChanged(nameof(ReferencePaperStatusText));
        }
    }

    public bool IsReferencePaperBusy
    {
        get => _isReferencePaperBusy;
        private set
        {
            if (!SetProperty(ref _isReferencePaperBusy, value)) return;
            OnPropertyChanged(nameof(ReferencePaperButtonText));
            OnPropertyChanged(nameof(CanAutoDetectRegions));
        }
    }

    public string ReferencePaperButtonText => _isReferencePaperBusy ? "AI 识读中…" : "识读原卷…";

    public string ReferencePaperFeedbackText
    {
        get => _referencePaperFeedbackText;
        set
        {
            if (SetProperty(ref _referencePaperFeedbackText, value))
                OnPropertyChanged(nameof(HasReferencePaperFeedback));
        }
    }

    public bool HasReferencePaperFeedback => !string.IsNullOrWhiteSpace(_referencePaperFeedbackText);

    public ObservableCollection<ReferencePreviewItem> ReferencePaperPreviews { get; } = [];
    public bool HasReferencePaperPreviews => ReferencePaperPreviews.Count > 0;

    public bool IsAnswerSheetBusy
    {
        get => _isAnswerSheetBusy;
        private set
        {
            if (!SetProperty(ref _isAnswerSheetBusy, value)) return;
            OnPropertyChanged(nameof(AnswerSheetButtonText));
            OnPropertyChanged(nameof(CanAutoDetectRegions));
        }
    }

    public string AnswerSheetButtonText => _isAnswerSheetBusy ? "读取中…" : "导入答案卷…";

    public string AnswerSheetFeedbackText
    {
        get => _answerSheetFeedbackText;
        set
        {
            if (SetProperty(ref _answerSheetFeedbackText, value))
                OnPropertyChanged(nameof(HasAnswerSheetFeedback));
        }
    }

    public bool HasAnswerSheetFeedback => !string.IsNullOrWhiteSpace(_answerSheetFeedbackText);

    public string AnswerSheetName
    {
        get => _answerSheetName;
        private set => SetProperty(ref _answerSheetName, value);
    }

    public ObservableCollection<ReferencePreviewItem> AnswerSheetPreviews { get; } = [];
    public bool HasAnswerSheetPreviews => AnswerSheetPreviews.Count > 0;

    public bool IsAutoDetectBusy
    {
        get => _isAutoDetectBusy;
        private set
        {
            if (!SetProperty(ref _isAutoDetectBusy, value)) return;
            OnPropertyChanged(nameof(AutoDetectButtonText));
            OnPropertyChanged(nameof(CanAutoDetectRegions));
        }
    }

    public string AutoDetectButtonText => _isAutoDetectBusy ? "AI 框选中…" : "AI 自动框选";
    public bool CanAutoDetectRegions => HasSamplePage && !_isAutoDetectBusy && !_isReferencePaperBusy && !_isAnswerSheetBusy;

    public Func<Task>? AutoDetectRegionsAsync
    {
        get => _autoDetectRegionsAsync;
        set => SetProperty(ref _autoDetectRegionsAsync, value);
    }

    public TemplateCanvasPreviewKind ActivePreviewKind
    {
        get => _activePreviewKind;
        private set
        {
            if (!SetProperty(ref _activePreviewKind, value)) return;
            OnPropertyChanged(nameof(IsViewingSampleCanvas));
            OnPropertyChanged(nameof(IsViewingReferencePreview));
            OnPropertyChanged(nameof(ActivePreviewBannerText));
        }
    }

    public ReferencePreviewItem? ActivePreviewItem
    {
        get => _activePreviewItem;
        private set
        {
            if (SetProperty(ref _activePreviewItem, value))
                OnPropertyChanged(nameof(ActivePreviewBannerText));
        }
    }

    public bool IsViewingSampleCanvas => _activePreviewKind == TemplateCanvasPreviewKind.Sample;
    public bool IsViewingReferencePreview => _activePreviewKind != TemplateCanvasPreviewKind.Sample && _activePreviewItem is not null;
    public string ActivePreviewBannerText => _activePreviewItem is null
        ? string.Empty
        : _activePreviewKind switch
        {
            TemplateCanvasPreviewKind.ReferencePaper => $"正在预览：原卷 {_activePreviewItem.Label}（点击右侧「返回样例画布」继续框选）",
            TemplateCanvasPreviewKind.AnswerSheet => $"正在预览：答案卷 {_activePreviewItem.Label}（点击右侧「返回样例画布」继续框选）",
            _ => string.Empty,
        };

    public void ShowReferencePreview(ReferencePreviewItem? item)
    {
        if (item is null) return;
        ActivePreviewItem = item;
        ActivePreviewKind = TemplateCanvasPreviewKind.ReferencePaper;
    }

    public void ShowAnswerSheetPreview(ReferencePreviewItem? item)
    {
        if (item is null) return;
        ActivePreviewItem = item;
        ActivePreviewKind = TemplateCanvasPreviewKind.AnswerSheet;
    }

    public void ShowSampleCanvas()
    {
        ActivePreviewItem = null;
        ActivePreviewKind = TemplateCanvasPreviewKind.Sample;
    }

    public bool IsPaperMode => _workMode == GradingWorkMode.Paper;
    public bool IsAnswerCardMode => _workMode == GradingWorkMode.AnswerCard;
    public bool IsEssayMode => _workMode == GradingWorkMode.Essay;
    public bool IsDictationMode => _workMode == GradingWorkMode.Dictation;
    public string WorkModeBadgeText => _workMode switch
    {
        GradingWorkMode.AnswerCard => "答题卡模式",
        GradingWorkMode.Essay => "作文批改",
        GradingWorkMode.Dictation => "默写 / 听写",
        _ => "原卷作答",
    };
    public string CanvasTitleText => _workMode switch
    {
        GradingWorkMode.AnswerCard => "答题卡样例画布",
        GradingWorkMode.Essay => "作文纸样例画布（可选框选正文区）",
        GradingWorkMode.Dictation => "默写 / 听写样例画布（可选框选各空）",
        _ => "原卷样例画布",
    };
    public string CanvasGuideText => _workMode switch
    {
        GradingWorkMode.AnswerCard => "在学生答题卡上拖动框出每道题的填涂或书写区域；右栏填写或识读原卷题目与标准答案。",
        GradingWorkMode.Essay => "可在左侧框选作文正文区域；若不单独框选，保存时会自动覆盖整页正文区域。",
        GradingWorkMode.Dictation => "右侧添加默写清单或上传参考卷即可全页逐条打勾；如需只批局部栏位也可手动框选。",
        _ => "空白处拖动框选题目；矩形内拖动可移动，八个手柄可缩放；可连续框画多题。",
    };
    public string QuestionPromptLabel => IsAnswerCardMode
        ? "原卷题面与条件（模型按此理解题意并判答题卡）"
        : "题面";

    public bool HasReferencePaper => !string.IsNullOrWhiteSpace(_referencePaperName);
    public int ReferencePaperPageCount => _pendingReferencePageImages?.Count ?? _referencePaperPages.Count;
    public string ReferencePaperStatusText
    {
        get
        {
            if (HasReferencePaper)
            {
                if (_pendingReferencePageImages is { Count: > 0 } pending)
                    return $"已识读原卷（{pending.Count} 页，保存后持久化）：{_referencePaperName}";
                if (_referencePaperPages.Count > 0)
                    return $"已保存原卷图（{_referencePaperPages.Count} 页）：{_referencePaperName}";
                return $"已识读参考卷：{_referencePaperName}";
            }
            return IsDictationMode
                ? "上传手写答案卷或空白默写卷，自动提取各条目"
                : "可导入原卷图片 / PDF，自动提取每题题干、答案并保存原卷页图";
        }
    }

    public ObservableCollection<ExtractedReferenceQuestion> UnboxedReferenceQuestions { get; } = [];
    public bool HasUnboxedReferenceQuestions => UnboxedReferenceQuestions.Count > 0;

    public string QuestionSummaryText
    {
        get
        {
            if (IsEssayMode)
            {
                var subj = IsEnglishEssay ? "英语作文" : "语文作文";
                return $"{subj} · {EssayGenre} · 共 {Math.Max(0, EssayTotalScore):0.##} 分";
            }
            if (IsDictationMode && DictationItems.Count > 0)
            {
                var dictTotal = DictationItems.Sum(i => Math.Max(0, i.Score));
                return $"{DictationItems.Count} 条 · 共 {dictTotal:0.##} 分";
            }
            if (Questions.Count == 0) return "尚未框选题目";
            var totalScore = Questions.Sum(q => Math.Max(0, q.Score));
            return $"{Questions.Count} 题 · 共 {totalScore:0.##} 分";
        }
    }

    public bool HasSelectedTemplate => SelectedTemplate is not null;

    public ObservableCollection<GradingQuestionRow> Questions { get; } = [];

    public GradingQuestionRow? SelectedQuestion
    {
        get => _selectedQuestion;
        set
        {
            if (!SetProperty(ref _selectedQuestion, value)) return;
            foreach (var question in Questions)
                question.IsSelected = ReferenceEquals(question, value);
            OnPropertyChanged(nameof(HasSelectedQuestion));
            OnPropertyChanged(nameof(CanAddSubQuestion));
        }
    }

    public bool HasSelectedQuestion => SelectedQuestion is not null;

    /// <summary>画布上正在拖拽 / 微调的草稿区域；松开后由 <see cref="ApplyDraftRegion"/> 提交。</summary>
    public NormalizedRect? DraftRect
    {
        get => _draftRect;
        set => SetProperty(ref _draftRect, value);
    }

    /// <summary>
    /// 「添加区域」使用的题号输入。开始框选时预填智能续号，添加成功后自动顺延；
    /// 空白、格式错误或与现有题号重复都会被拒绝（草稿保留，改完可直接再点）。
    /// </summary>
    public string PendingRegionId
    {
        get => _pendingRegionId;
        set => SetProperty(ref _pendingRegionId, value);
    }

    public bool IsSelectingRegion
    {
        get => _isSelectingRegion;
        private set => SetProperty(ref _isSelectingRegion, value);
    }

    public IReadOnlyList<GradingTemplate> Templates
    {
        get => _templates;
        private set => SetProperty(ref _templates, value);
    }

    public GradingTemplate? SelectedTemplate
    {
        get => _selectedTemplate;
        set
        {
            if (SetProperty(ref _selectedTemplate, value))
                OnPropertyChanged(nameof(HasSelectedTemplate));
        }
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public int CurrentStep
    {
        get => _currentStep;
        private set
        {
            if (!SetProperty(ref _currentStep, value)) return;
            OnPropertyChanged(nameof(IsStep1Active));
            OnPropertyChanged(nameof(IsStep2Active));
            OnPropertyChanged(nameof(IsStep3Active));
            OnPropertyChanged(nameof(IsTypeStage));
            OnPropertyChanged(nameof(IsConfigStage));
        }
    }

    public bool IsStep1Active => _currentStep == 1;
    public bool IsStep2Active => _currentStep == 2;
    public bool IsStep3Active => _currentStep == 3;

    public bool IsCorrectnessMode => _scoreMode == GradingScoreMode.Correctness;
    public bool IsPointsMode => _scoreMode == GradingScoreMode.Points;
    public bool IsSameLayoutForm => _answerSheetForm == GradingAnswerSheetForm.SameLayoutAsPaper;
    public bool IsSeparateForm => _answerSheetForm == GradingAnswerSheetForm.SeparateDocument;

    public GradingAnswerSourceOption? SelectedAnswerSourceOption
    {
        get => AnswerSources.FirstOrDefault(o => o.Value == _answerSource);
        set
        {
            if (value is not null) AnswerSource = value.Value;
        }
    }

    public GradingAnswerSheetFormOption? SelectedAnswerSheetFormOption
    {
        get => AnswerSheetForms.FirstOrDefault(o => o.Value == _answerSheetForm);
        set
        {
            if (value is not null) AnswerSheetForm = value.Value;
        }
    }

    /// <summary>批量设置来源时用的下拉项，与模板当前来源分开，避免误改。</summary>
    public GradingAnswerSourceOption? BulkAnswerSourceOption { get; set; }

    /// <summary>至少满足各自作业类型的最小配置才能保存。</summary>
    public bool CanSave => WorkMode switch
    {
        GradingWorkMode.Essay => true,
        GradingWorkMode.Dictation => Questions.Count > 0 || DictationItems.Count > 0,
        _ => Questions.Count > 0,
    };

    /// <summary>保存被闸住时挨着保存按钮的可见原因；可保存时留空。</summary>
    public string SaveHint => CanSave ? string.Empty : WorkMode switch
    {
        GradingWorkMode.Dictation => "先上传参考卷或录入至少一条默写内容",
        _ => "先框选至少一题才能保存",
    };

    /// <summary>SaveHint 的可见性；与 CanSave 反向，避免空文案占位。</summary>
    public bool ShowSaveHint => !CanSave;

    /// <summary>任一老师来源都给「导入答案卷…」入口；AI 解题不需要。</summary>
    public bool ShowImportAnswerSheet => _answerSource is GradingAnswerSource.TeacherOnPaper
        or GradingAnswerSource.TeacherAnswerSheet;

    /// <summary>两种老师来源都显示形态；写在作业上锁同版式且不可改，AI 解题不适用。</summary>
    public bool ShowAnswerSheetForm => _answerSource is GradingAnswerSource.TeacherOnPaper
        or GradingAnswerSource.TeacherAnswerSheet;

    public bool CanEditAnswerSheetForm => _answerSource == GradingAnswerSource.TeacherAnswerSheet;

    public string AnswerSourceHint => _answerSource switch
    {
        GradingAnswerSource.TeacherAnswerSheet => "推荐打印答案卷；样卷须与学生答卷版式、张数、内容一致。",
        GradingAnswerSource.TeacherOnPaper => "答案直接写在学生作业上，按同版式逐题读取。",
        _ => "无需答案卷，批改时由模型自行解题；仍需先框选题目并保存作业。",
    };

    public IReadOnlyList<GradingAnswerSourceOption> AnswerSources { get; } =
    [
        new(GradingAnswerSource.TeacherOnPaper, "老师写在作业上"),
        new(GradingAnswerSource.TeacherAnswerSheet, "老师答案卷"),
        new(GradingAnswerSource.AiSolved, "AI 解题"),
    ];

    public IReadOnlyList<GradingAnswerSheetFormOption> AnswerSheetForms { get; } =
    [
        new(GradingAnswerSheetForm.SameLayoutAsPaper, "同版式"),
        new(GradingAnswerSheetForm.SeparateDocument, "独立文档"),
    ];

    /// <summary>
    /// 答案卷导入入口由 todo 22 注入；未注入时只写状态提示，绝不阻塞模板编辑。
    /// </summary>
    public Func<Task>? ImportAnswerSheetAsync
    {
        get => _importAnswerSheetAsync;
        set => SetProperty(ref _importAnswerSheetAsync, value);
    }

    /// <summary>
    /// 原试卷 / 默写卷识读回调：由老师显式触发。
    /// </summary>
    public Func<Task>? ImportReferencePaperAsync
    {
        get => _importReferencePaperAsync;
        set => SetProperty(ref _importReferencePaperAsync, value);
    }

    /// <summary>默写 / 听写清单 AI 生成回调：仅在配置了 AI 时运行。</summary>
    public Func<Task>? GenerateDictationAsync
    {
        get => _generateDictationAsync;
        set => SetProperty(ref _generateDictationAsync, value);
    }

    public void SelectWorkModeAndEnterSettings(GradingWorkMode mode)
    {
        var previousMode = _workMode;
        WorkMode = mode;
        if (mode == GradingWorkMode.Essay)
        {
            AnswerSource = GradingAnswerSource.AiSolved;
            ScoreMode = GradingScoreMode.Points;
            if (_name is "新布置作业" or "未命名作业")
                Name = IsEnglishEssay ? "英语写作练习" : "语文作文练习";
        }
        else if (mode == GradingWorkMode.Dictation)
        {
            AnswerSource = GradingAnswerSource.TeacherAnswerSheet;
            ScoreMode = GradingScoreMode.Points;
            if (_name is "新布置作业" or "未命名作业")
                Name = IsEnglishDictation ? "英语听写练习" : "语文默写练习";
        }
        else if (mode == GradingWorkMode.AnswerCard)
        {
            if (previousMode != GradingWorkMode.AnswerCard)
            {
                AnswerSource = GradingAnswerSource.TeacherAnswerSheet;
                AnswerSheetForm = GradingAnswerSheetForm.SeparateDocument;
            }
        }
        else if (previousMode == GradingWorkMode.Essay)
        {
            AnswerSource = GradingTemplate.DefaultAnswerSource;
            AnswerSheetForm = GradingAnswerSheetForm.SameLayoutAsPaper;
        }
        SetStep(2);
        StatusText = mode switch
        {
            GradingWorkMode.Essay => "已进入作文批改设置：请填写科目、体裁、评分标准与写作要求。",
            GradingWorkMode.Dictation => "已进入默写/听写设置：可上传参考卷识读、输入清单或由 AI 生成默写单。",
            GradingWorkMode.AnswerCard => "已进入答题卡设置：先在画布框选答题区，再导入或填写原卷题目与答案。",
            _ => "已进入原卷设置：请在样例页框选题目并填写或导入标准答案。",
        };
    }

    public void SetStep(int step) => CurrentStep = Math.Clamp(step, 1, 3);

    // ------------------------------ 模板生命周期 ------------------------------

    public GradingPolicy? Policy
    {
        get => _policy;
        set
        {
            if (!SetProperty(ref _policy, value)) return;
            OnPropertyChanged(nameof(AnnotationSummaryText));
        }
    }

    public GradingMarkStyle? MarkStyle
    {
        get => _markStyle;
        set
        {
            if (!SetProperty(ref _markStyle, value)) return;
            OnPropertyChanged(nameof(AnnotationSummaryText));
        }
    }

    public string AnnotationSummaryText
    {
        get
        {
            var policy = _policy ?? GradingPolicy.Default;
            var style = _markStyle ?? GradingMarkStyle.Default;
            return $"{style.Summary()}  ·  {GradingAnnotationText.SubjectiveStrategyLabel(policy.SubjectiveStrategy)}";
        }
    }

    public void SetAnnotationSettings(GradingPolicy? policy, GradingMarkStyle? markStyle)
    {
        _policy = policy;
        _markStyle = markStyle;
        OnPropertyChanged(nameof(Policy));
        OnPropertyChanged(nameof(MarkStyle));
        OnPropertyChanged(nameof(AnnotationSummaryText));
    }

    public void NewTemplate()
    {
        _id = Guid.NewGuid();
        _name = "新布置作业";
        (_pageWidth, _pageHeight) = DefaultPageDims;
        _answerSource = GradingTemplate.DefaultAnswerSource;
        _answerSheetForm = GradingAnswerSheetForm.SameLayoutAsPaper;
        _scoreMode = GradingTemplate.DefaultScoreMode;
        _workMode = GradingWorkMode.Paper;
        _paperContext = string.Empty;
        _referencePaperName = string.Empty;
        _referencePaperPages = [];
        _pendingReferencePageImages = null;
        _answerSheetPages = [];
        _pendingAnswerSheetPageImages = null;
        _answerSheetName = string.Empty;
        _referencePaperFeedbackText = string.Empty;
        _answerSheetFeedbackText = string.Empty;
        ReferencePaperPreviews.Clear();
        AnswerSheetPreviews.Clear();
        ShowSampleCanvas();
        _extractedByQuestionId.Clear();
        UnboxedReferenceQuestions.Clear();
        _essaySubject = EssaySubject.Chinese;
        _essayGenre = "记叙文";
        _essayStrictness = EssayGradingStrictness.Strict;
        _essayTotalScore = 50d;
        _essayMinWordCount = 600;
        _essayRequirements = string.Empty;
        _dictationSubject = DictationSubject.Chinese;
        _dictationStrictness = DictationStrictness.ExactCharacter;
        _dictationCreationMethod = DictationCreationMethod.ManualList;
        _dictationTopic = string.Empty;
        _dictationGuidance = string.Empty;
        _dictationInputText = string.Empty;
        _policy = null;
        _markStyle = null;
        DictationItems.Clear();
        Questions.Clear();
        SelectedQuestion = null;
        DraftRect = null;
        IsSelectingRegion = false;
        PendingRegionId = NextId();
        CurrentStep = 1;
        RaiseAllProperties();
        OnPropertyChanged(nameof(Id));
        StatusText = "请先选择本次作业的批改类型，再进入详细设置。";
    }

    public void LoadTemplates()
    {
        Templates = _store.List();
        var active = Templates.FirstOrDefault(t => t.Id == _id);
        if (active is not null)
            SelectedTemplate = active;
        else if (SelectedTemplate is not null && !Templates.Any(t => t.Id == SelectedTemplate.Id))
            SelectedTemplate = null;
        StatusText = Templates.Count == 0
            ? "本机还没有保存过已布置的作业。"
            : $"本机已有 {Templates.Count} 份已布置作业。";
    }

    public bool OpenTemplate(Guid id)
    {
        var template = _store.Load(id);
        if (template is null)
        {
            StatusText = "找不到该作业信息，可能已被删除。";
            return false;
        }

        ApplyTemplate(template);
        StatusText = $"已打开作业「{template.Name}」。";
        return true;
    }

    /// <summary>另存为会换 Id 与名称，原作业信息保持不动。</summary>
    public bool SaveAsTemplate(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            StatusText = "请填写作业名称。";
            return false;
        }

        var previousId = _id;
        var previousName = _name;
        var previousPages = _referencePaperPages;
        var previousPending = _pendingReferencePageImages;
        var previousAnsPages = _answerSheetPages;
        var previousAnsPending = _pendingAnswerSheetPageImages;
        _name = name.Trim();
        _id = Guid.NewGuid();
        if (_pendingReferencePageImages is null && previousPages.Count > 0)
        {
            var prevTemplate = _store.Load(previousId);
            if (prevTemplate is not null)
            {
                var existingImgs = _store.LoadReferencePageImages(prevTemplate);
                if (existingImgs.Count > 0)
                    _pendingReferencePageImages = existingImgs.Select(p => p.JpegBytes).ToArray();
            }
            _referencePaperPages = [];
        }
        if (_pendingAnswerSheetPageImages is null && previousAnsPages.Count > 0)
        {
            var prevTemplate = _store.Load(previousId);
            if (prevTemplate is not null)
            {
                var existingAns = _store.LoadAnswerSheetPageImages(prevTemplate);
                if (existingAns.Count > 0)
                    _pendingAnswerSheetPageImages = existingAns.Select(p => p.JpegBytes).ToArray();
            }
            _answerSheetPages = [];
        }
        if (!SaveTemplate())
        {
            _id = previousId;
            _name = previousName;
            _referencePaperPages = previousPages;
            _pendingReferencePageImages = previousPending;
            _answerSheetPages = previousAnsPages;
            _pendingAnswerSheetPageImages = previousAnsPending;
            return false;
        }
        return true;
    }

    public bool SaveTemplate()
    {
        if (!TryBuildTemplate(out var template, out var error))
        {
            StatusText = error ?? "保存失败，请检查作业信息。";
            return false;
        }

        if (_pendingReferencePageImages is { Count: > 0 } pendingImages)
        {
            var savedPages = _store.SaveReferencePages(_id, pendingImages);
            if (!string.IsNullOrEmpty(_store.LastError))
            {
                StatusText = _store.LastError;
                return false;
            }
            if (savedPages.Count > 0)
            {
                _referencePaperPages = savedPages;
                template = template! with { ReferencePaperPages = savedPages };
            }
        }

        if (_pendingAnswerSheetPageImages is { Count: > 0 } pendingAnsImages)
        {
            var savedAnsPages = _store.SaveAnswerSheetPages(_id, pendingAnsImages);
            if (!string.IsNullOrEmpty(_store.LastError))
            {
                StatusText = _store.LastError;
                return false;
            }
            if (savedAnsPages.Count > 0)
            {
                _answerSheetPages = savedAnsPages;
                template = template! with { AnswerSheetPages = savedAnsPages };
            }
        }

        _store.Save(template!);
        if (!string.IsNullOrEmpty(_store.LastError))
        {
            StatusText = _store.LastError;
            return false;
        }

        _pendingReferencePageImages = null;
        _pendingAnswerSheetPageImages = null;
        OnPropertyChanged(nameof(ReferencePaperPageCount));
        OnPropertyChanged(nameof(ReferencePaperStatusText));

        var missingAnswerNote = string.Empty;
        if (template!.WorkMode != GradingWorkMode.Essay && template.AnswerSource != GradingAnswerSource.AiSolved)
        {
            var blankIds = template.Questions
                .Where(q => string.IsNullOrWhiteSpace(q.Answer))
                .Select(q => q.Id)
                .ToArray();
            if (blankIds.Length > 0)
                missingAnswerNote = $"（注意：第 {string.Join("、", blankIds)} 题未填答案，批改时将由模型自行解题）";
        }

        StatusText = $"已保存作业「{template.Name}」（{template.Questions.Count} 题）。{missingAnswerNote}";
        LoadTemplates();
        return true;
    }

    public bool DeleteTemplate(Guid id)
    {
        _store.Delete(id);
        if (!string.IsNullOrEmpty(_store.LastError))
        {
            StatusText = _store.LastError;
            return false;
        }

        if (id == _id) NewTemplate();
        LoadTemplates();
        StatusText = "已删除该作业。";
        return true;
    }

    /// <summary>
    /// 纯校验 + 组装：不写盘，测试可直接断言错误文案。顺序是「有题 → 题号唯一 →
    /// 老师来源有答案 → Core 的题号 / 区域不变量」，前两条给出比 Core 更可操作的中文提示。
    /// </summary>
    public bool TryBuildTemplate(out GradingTemplate? template, out string? error) =>
        TryBuild(out template, out error, requireTeacherAnswers: true);

    /// <summary>
    /// 导入答案卷前的草稿物化：答案允许全空（导入正是为了补答案），
    /// 但题号格式、区域可用性与唯一性仍走与保存相同的校验。
    /// </summary>
    public bool TryBuildTemplateForImport(out GradingTemplate? template, out string? error) =>
        TryBuild(out template, out error, requireTeacherAnswers: false);

    private bool TryBuild(out GradingTemplate? template, out string? error, bool requireTeacherAnswers)
    {
        template = null;
        var dictationItems = DictationItems
            .Select(i => i.ToItem())
            .Where(i => !string.IsNullOrWhiteSpace(i.Answer))
            .ToArray();

        if (_workMode == GradingWorkMode.Dictation && Questions.Count == 0 && dictationItems.Length == 0)
        {
            error = "请先上传练习卷、生成或录入至少一条默写/听写内容后再保存。";
            return false;
        }

        if (_workMode is GradingWorkMode.Paper or GradingWorkMode.AnswerCard && Questions.Count == 0)
        {
            error = "请至少框选一道题后再保存。";
            return false;
        }

        var essayConfig = _workMode == GradingWorkMode.Essay
            ? new EssayGradingConfig(
                _essaySubject,
                string.IsNullOrWhiteSpace(_essayGenre) ? null : _essayGenre.Trim(),
                _essayStrictness,
                Math.Max(1d, _essayTotalScore),
                string.IsNullOrWhiteSpace(_essayRequirements) ? null : _essayRequirements.Trim(),
                _essayMinWordCount > 0 ? _essayMinWordCount : null)
            : null;

        var dictationConfig = _workMode == GradingWorkMode.Dictation
            ? new DictationGradingConfig(
                _dictationSubject,
                _dictationStrictness,
                _dictationCreationMethod,
                string.IsNullOrWhiteSpace(_dictationTopic) ? null : _dictationTopic.Trim(),
                string.IsNullOrWhiteSpace(_dictationGuidance) ? null : _dictationGuidance.Trim(),
                dictationItems)
            : null;

        var questions = Questions.Select(q => q.ToQuestion()).ToArray();
        if (_workMode == GradingWorkMode.Essay)
        {
            if (questions.Length == 0)
            {
                var essayTitle = string.IsNullOrWhiteSpace(_name) ? "作文正文" : _name.Trim();
                var essayScore = Math.Max(1d, _essayTotalScore);
                questions =
                [
                    new GradingQuestion("1", essayTitle, FullPageWritingRect, null, essayScore,
                        string.IsNullOrWhiteSpace(_essayRequirements) ? null : _essayRequirements.Trim()),
                ];
            }
            else if (questions.Length == 1)
            {
                questions[0] = questions[0] with
                {
                    Score = Math.Max(1d, _essayTotalScore),
                    Rubric = string.IsNullOrWhiteSpace(_essayRequirements) ? questions[0].Rubric : _essayRequirements.Trim(),
                };
            }
        }
        else if (_workMode == GradingWorkMode.Dictation && questions.Length == 0 && dictationItems.Length > 0)
        {
            var dictTitle = string.IsNullOrWhiteSpace(_dictationTopic) ? "默写 / 听写全卷" : _dictationTopic.Trim();
            var dictScore = dictationItems.Sum(i => Math.Max(0, i.Score));
            questions =
            [
                new GradingQuestion("1", dictTitle, FullPageWritingRect,
                    GradingDictationListHelper.FormatConsolidatedAnswer(dictationItems),
                    dictScore > 0 ? dictScore : dictationItems.Length,
                    string.IsNullOrWhiteSpace(_dictationGuidance) ? null : _dictationGuidance.Trim()),
            ];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var question in questions)
        {
            if (!seen.Add(question.Id))
            {
                error = $"题号“{question.Id}”重复，题号必须全局唯一。";
                return false;
            }
        }

        if (requireTeacherAnswers
            && _workMode != GradingWorkMode.Essay
            && _answerSource != GradingAnswerSource.AiSolved
            && !questions.Any(q => q.Answer is not null))
        {
            error = "所选答案来源需要标准答案，请先导入答案卷或逐题填写答案。";
            return false;
        }

        var effectiveSource = _workMode == GradingWorkMode.Essay
            ? GradingAnswerSource.AiSolved
            : _answerSource;

        var candidate = new GradingTemplate(
            _id,
            string.IsNullOrWhiteSpace(_name) ? "未命名作业" : _name.Trim(),
            _pageWidth,
            _pageHeight,
            effectiveSource,
            effectiveSource == GradingAnswerSource.TeacherOnPaper
                ? GradingAnswerSheetForm.SameLayoutAsPaper
                : _answerSheetForm,
            _scoreMode,
            questions,
            _workMode,
            string.IsNullOrWhiteSpace(_paperContext) ? null : _paperContext.Trim(),
            string.IsNullOrWhiteSpace(_referencePaperName) ? null : _referencePaperName.Trim(),
            essayConfig,
            dictationConfig,
            _policy,
            _markStyle,
            _referencePaperPages.Count > 0 ? _referencePaperPages : null,
            _answerSheetPages.Count > 0 ? _answerSheetPages : null);

        try
        {
            candidate.Normalize(requireAnswers: requireTeacherAnswers);
        }
        catch (HomeworkException ex)
        {
            error = ex.Message;
            return false;
        }

        template = candidate;
        error = null;
        return true;
    }

    private void ApplyTemplate(GradingTemplate template)
    {
        _id = template.Id;
        _name = template.Name;
        _pageWidth = template.PageWidth;
        _pageHeight = template.PageHeight;
        _answerSource = template.AnswerSource;
        // 写在作业上 ⇒ 同版式；旧文件里若存了别的形态也在这里归一，不让它漏进界面。
        _answerSheetForm = template.ResolveLayoutMode();
        _scoreMode = template.ScoreMode;
        _workMode = template.WorkMode;
        _paperContext = template.PaperContext ?? string.Empty;
        _referencePaperName = template.ReferencePaperName ?? string.Empty;
        _referencePaperPages = template.ReferencePaperPages ?? [];
        _pendingReferencePageImages = null;
        _answerSheetPages = template.AnswerSheetPages ?? [];
        _pendingAnswerSheetPageImages = null;
        _answerSheetName = _answerSheetPages.Count > 0 ? $"已保存答案卷（{_answerSheetPages.Count} 页）" : string.Empty;
        _referencePaperFeedbackText = string.Empty;
        _answerSheetFeedbackText = string.Empty;
        ShowSampleCanvas();
        RebuildReferencePreviewsFromStore(template);
        RebuildAnswerSheetPreviewsFromStore(template);
        _extractedByQuestionId.Clear();
        UnboxedReferenceQuestions.Clear();

        var essay = template.EssayConfig;
        _essaySubject = essay?.Subject ?? EssaySubject.Chinese;
        _essayGenre = essay?.Genre ?? (_essaySubject == EssaySubject.English ? "书信 / 电子邮件" : "记叙文");
        _essayStrictness = essay?.Strictness ?? EssayGradingStrictness.Strict;
        _essayTotalScore = essay?.TotalScore ?? (template.WorkMode == GradingWorkMode.Essay && template.Questions.Count > 0 ? template.Questions.Sum(q => q.Score) : 50d);
        _essayMinWordCount = essay?.MinWordCount ?? (_essaySubject == EssaySubject.English ? 100 : 600);
        _essayRequirements = essay?.Requirements ?? (template.WorkMode == GradingWorkMode.Essay ? template.Questions.FirstOrDefault()?.Rubric ?? string.Empty : string.Empty);

        var dict = template.DictationConfig;
        _dictationSubject = dict?.Subject ?? DictationSubject.Chinese;
        _dictationStrictness = dict?.Strictness ?? DictationStrictness.ExactCharacter;
        _dictationCreationMethod = dict?.CreationMethod ?? DictationCreationMethod.ManualList;
        _dictationTopic = dict?.SourceTopic ?? string.Empty;
        _dictationGuidance = dict?.CustomGuidance ?? string.Empty;
        _dictationInputText = string.Empty;
        _policy = template.Policy;
        _markStyle = template.MarkStyle;
        DictationItems.Clear();
        if (dict?.Items is { Count: > 0 } savedItems)
        {
            foreach (var it in savedItems)
                DictationItems.Add(DictationItemRow.FromItem(it));
        }

        Questions.Clear();
        foreach (var question in template.Questions)
            Questions.Add(GradingQuestionRow.FromQuestion(question));

        SortQuestionsById();
        SelectedQuestion = null;
        DraftRect = null;
        IsSelectingRegion = false;
        PendingRegionId = NextId();
        CurrentStep = 2;
        RaiseAllProperties();
        OnPropertyChanged(nameof(Id));
    }

    // ------------------------------ 区域编辑 ------------------------------

    public void StartRegionSelection()
    {
        DraftRect = null;
        if (!IsSelectingRegion)
        {
            // 连续框选的入口只在切换进选择模式时预填一次，不覆盖老师正改着的题号。
            PendingRegionId = NextId();
            IsSelectingRegion = true;
        }
        StatusText = "在样例页上拖动框选题目区域，确认题号后点「添加区域」，可连续添加多个。";
    }

    /// <summary>退出连续框选模式；草稿一并清掉，之后的拖拽不会再新建区域。</summary>
    public void FinishRegionSelection()
    {
        DraftRect = null;
        IsSelectingRegion = false;
        StatusText = "已完成框选，可继续填写答案，或随时点「开始框选」补充题目。";
    }

    public void CancelRegionSelection()
    {
        DraftRect = null;
        IsSelectingRegion = false;
        StatusText = "已取消框选。";
    }

    public void ApplyDraftRegion()
    {
        if (DraftRect is null || !DraftRect.IsUsable)
        {
            StatusText = "请先框选一个有效的题目区域。";
            return;
        }

        if (!TryTakePendingId(out var questionId, out var error))
        {
            StatusText = error!;
            return;
        }

        var row = AddRegion(DraftRect.Clamp(), questionId);
        if (_extractedByQuestionId.TryGetValue(questionId, out var extracted))
        {
            row.Label = extracted.Label;
            if (!string.IsNullOrWhiteSpace(extracted.Answer))
                row.Answer = extracted.Answer;
            if (extracted.Score is { } sc && sc > 0)
                row.Score = sc;
            if (!string.IsNullOrWhiteSpace(extracted.Rubric))
                row.Rubric = extracted.Rubric;
            if (extracted.ReferencePageNumber is > 0)
            {
                row.ReferencePageNumber = extracted.ReferencePageNumber;
                row.ReferencePageEnd = extracted.ReferencePageEnd;
            }
            RemoveUnboxedReferenceQuestion(questionId);
        }

        DraftRect = null;
        // 连续框选：若还有待框选的原卷题目，优先自动顺延到下一个未框题号。
        var nextUnboxed = UnboxedReferenceQuestions.FirstOrDefault()?.Id;
        PendingRegionId = nextUnboxed ?? NextId();
        StatusText = $"已添加题目 {questionId}，可继续框选下一题；完成后点「完成框选」。";
    }

    /// <summary>
    /// 「添加区域」的题号闸门：格式与 Core 保存校验的题号正则同源（Core 内私有，此处镜像），
    /// 重复性在添加时就拦下，给出比保存时更可操作的中文提示。通过时返回修剪后的题号。
    /// </summary>
    private bool TryTakePendingId([NotNullWhen(true)] out string? questionId, out string? error)
    {
        var candidate = PendingRegionId.Trim();
        if (candidate.Length == 0)
        {
            questionId = null;
            error = "请先填写题号，再点「添加区域」。";
            return false;
        }

        if (!QuestionIdPattern.IsMatch(candidate))
        {
            questionId = null;
            error = $"题号“{candidate}”格式不正确：只能用数字和单个点号（如 1、1.1、2.3）。";
            return false;
        }

        if (Questions.Any(q => q.Id == candidate))
        {
            questionId = null;
            error = $"题号“{candidate}”已存在，题号必须全局唯一。";
            return false;
        }

        questionId = candidate;
        error = null;
        return true;
    }

    private static readonly Regex QuestionIdPattern = new(@"^\d+(\.\d+)?$", RegexOptions.Compiled);

    /// <summary>新增区域并选中它；未给题号时按智能续号顺延（1.3→1.4、2→3）。</summary>
    public GradingQuestionRow AddRegion(
        NormalizedRect rect, string? id = null, string? label = null, double score = 0, string? answer = null, string? rubric = null)
    {
        var questionId = id ?? NextId();
        var row = new GradingQuestionRow(questionId, label ?? "题" + questionId, rect.Clamp(), answer, score, rubric);
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(GradingQuestionRow.Score) or nameof(GradingQuestionRow.Answer))
                RaiseSummaryProperties();
        };
        Questions.Add(row);
        SortQuestionsById();
        SelectRegion(row);
        NotifySaveGate();
        RaiseSummaryProperties();
        return row;
    }

    public void SelectRegion(GradingQuestionRow? row)
    {
        foreach (var question in Questions)
            question.IsSelected = ReferenceEquals(question, row);
        SelectedQuestion = row;
    }

    /// <summary>
    /// 题目列表按题号自然排序（1、1.1、1.2、2、2.1…）：大题在前、小问紧跟、小问号按数字比
    /// （1.9 在 1.10 前）。等号保持原有先后；已排好就不动集合，不惊动列表选中态。
    /// </summary>
    private void SortQuestionsById()
    {
        var ordered = Questions.OrderBy(q => ParseNumber(q.Id)).ToArray();
        if (ordered.SequenceEqual(Questions)) return;
        for (var i = 0; i < ordered.Length; i++)
            if (!ReferenceEquals(Questions[i], ordered[i]))
                Questions.Move(Questions.IndexOf(ordered[i]), i);
    }

    public void RemoveRegion(GradingQuestionRow row)
    {
        if (!Questions.Remove(row)) return;
        if (ReferenceEquals(_selectedQuestion, row)) SelectedQuestion = null;

        if (_extractedByQuestionId.TryGetValue(row.Id, out var extracted)
            && !UnboxedReferenceQuestions.Any(q => string.Equals(q.Id, row.Id, StringComparison.Ordinal)))
        {
            UnboxedReferenceQuestions.Add(extracted);
            SortUnboxedReferenceQuestions();
            OnPropertyChanged(nameof(HasUnboxedReferenceQuestions));
        }

        if (!IsSelectingRegion)
            PendingRegionId = UnboxedReferenceQuestions.FirstOrDefault()?.Id ?? NextId();

        NotifySaveGate();
    }

    public void NormalizeQuestionIdChange(GradingQuestionRow? row)
    {
        if (row is null) return;
        var trimmed = row.Id.Trim();
        if (trimmed.Length == 0 || !QuestionIdPattern.IsMatch(trimmed))
        {
            StatusText = $"题号“{trimmed}”格式不正确：只能用数字和单个点号（如 1、1.1、2.3）。";
            return;
        }

        if (Questions.Any(q => !ReferenceEquals(q, row) && string.Equals(q.Id.Trim(), trimmed, StringComparison.Ordinal)))
        {
            StatusText = $"题号“{trimmed}”已存在，题号必须全局唯一。";
            return;
        }

        if (!string.Equals(row.Id, trimmed, StringComparison.Ordinal))
            row.Id = trimmed;
        SortQuestionsById();
        if (!IsSelectingRegion)
            PendingRegionId = UnboxedReferenceQuestions.FirstOrDefault()?.Id ?? NextId();
    }

    public void RemoveSelectedRegion()
    {
        if (SelectedQuestion is null)
        {
            StatusText = "请先选中要删除的题目。";
            return;
        }
        RemoveRegion(SelectedQuestion);
        StatusText = "已删除选中的题目区域。";
    }

    public void SetAllScores(double score)
    {
        foreach (var row in Questions) row.Score = score;
        RaiseSummaryProperties();
        StatusText = $"已把 {Questions.Count} 道题的分值统一设为 {score:0.##}。";
    }

    /// <summary>答案来源是模板级属性，批量设置即一次性作用于全部题目。</summary>
    public void SetAllAnswerSources(GradingAnswerSource source)
    {
        AnswerSource = source;
        StatusText = $"已把全部题目的答案来源设为「{AnswerSources.First(o => o.Value == source).Label}」。";
    }

    /// <summary>
    /// 智能续号：按「大题 → 是否小问 → 小问号」取最高题号——末号带点就递增小问
    /// （1.3→1.4、1.9→1.10），纯整数就递增大题（2→3），空模板从 1 起。
    /// </summary>
    private string NextId()
    {
        var highest = Questions
            .Select(q => ParseNumber(q.Id))
            .DefaultIfEmpty((0, false, 0))
            .Max();
        return highest.Item2
            ? $"{highest.Item1}.{highest.Item3 + 1}"
            : (highest.Item1 + 1).ToString();
    }

    private static (int Major, bool HasMinor, int Minor) ParseNumber(string id)
    {
        var dot = id.IndexOf('.');
        if (dot < 0) return (ParsePart(id), false, 0);
        return (ParsePart(id[..dot]), true, ParsePart(id[(dot + 1)..]));

        static int ParsePart(string part) => int.TryParse(part, out var n) ? n : 0;
    }

    /// <summary>至少选中一道题才能追加小题；按钮置灰与提示共用这一条。</summary>
    public bool CanAddSubQuestion => SelectedQuestion is not null;

    /// <summary>
    /// 在选中题所在的大题下追加小题：预填「大题.1」（已有小问则顺延到下一个）并进入框选，
    /// 让老师紧接着框出这个小题的区域。
    /// </summary>
    public void AddSubQuestion()
    {
        var selected = SelectedQuestion;
        if (selected is null)
        {
            StatusText = "请先选中一道题，再点「新增小题」。";
            return;
        }

        var major = ParseNumber(selected.Id).Major;
        var nextMinor = Questions
            .Select(q => ParseNumber(q.Id))
            .Where(n => n.Major == major && n.HasMinor)
            .Select(n => n.Minor)
            .DefaultIfEmpty(0)
            .Max() + 1;
        var subId = $"{major}.{nextMinor}";

        StartRegionSelection();
        PendingRegionId = subId;
        StatusText = $"已预填题号 {subId}，请在样例页上框选它的区域后点「添加区域」。";
    }

    // ------------------------------ 原卷识读（答题卡模式） ------------------------------

    public async Task RunImportReferencePaperAsync()
    {
        var callback = ImportReferencePaperAsync;
        if (callback is null)
        {
            const string msg = "原卷识读尚未启用；可直接填写下方「原卷背景」与每道题的原卷题面及标准答案。";
            ReferencePaperFeedbackText = msg;
            StatusText = msg;
            return;
        }

        IsReferencePaperBusy = true;
        try
        {
            var startMsg = IsDictationMode
                ? "正在识读默写 / 听写参考卷条目…"
                : "正在准备调用 AI 识读原试卷题目、答案与分值…";
            ReferencePaperFeedbackText = startMsg;
            StatusText = startMsg;
            await callback();
        }
        catch (Exception ex)
        {
            var errMsg = ErrorText.Describe(ex, "识读原卷");
            ReferencePaperFeedbackText = errMsg;
            StatusText = errMsg;
        }
        finally
        {
            IsReferencePaperBusy = false;
        }
    }

    /// <summary>触发 AI 根据当前画布样例页（及已识读的原卷题目清单）自动框选作答区域。</summary>
    public async Task RunAutoDetectRegionsAsync()
    {
        var callback = AutoDetectRegionsAsync;
        if (callback is null)
        {
            StatusText = "AI 自动框选尚未启用；请在主窗口「批改设置」开启 AI 接口，或点「开始框选」手动框选。";
            return;
        }
        if (!HasSamplePage)
        {
            StatusText = "请先在工作区选中一页样例（答题卡或试卷），再使用「AI 自动框选」。";
            return;
        }

        IsAutoDetectBusy = true;
        try
        {
            StatusText = "AI 正在分析样例页并自动框选题目区域…";
            await callback();
        }
        catch (Exception ex)
        {
            StatusText = ErrorText.Describe(ex, "AI 自动框选");
        }
        finally
        {
            IsAutoDetectBusy = false;
        }
    }

    /// <summary>
    /// 把 AI 自动框选的结果写入当前题目列表：若已存在同题号则更新区域与缺失字段，
    /// 否则新建题框并自动合并已识读原卷的完整题干 / 答案 / 分值 / 细则 / 原卷页码。
    /// </summary>
    public int ApplyAutoDetectedRegions(IReadOnlyList<DetectedQuestionRegion> detected)
    {
        ArgumentNullException.ThrowIfNull(detected);
        var count = 0;
        foreach (var item in detected)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || !QuestionIdPattern.IsMatch(item.Id.Trim()))
                continue;
            var id = item.Id.Trim();
            var rect = item.Rect.Clamp();
            if (!rect.IsUsable) continue;

            _extractedByQuestionId.TryGetValue(id, out var extracted);
            var existing = Questions.FirstOrDefault(q => string.Equals(q.Id, id, StringComparison.Ordinal));
            if (existing is not null)
            {
                existing.Rect = rect;
                if (IsDefaultQuestionLabel(existing.Label, existing.Id))
                    existing.Label = extracted?.Label ?? item.Label;
                if (string.IsNullOrWhiteSpace(existing.Answer))
                    existing.Answer = extracted?.Answer ?? item.Answer ?? string.Empty;
                if (existing.Score <= 0 && (extracted?.Score ?? item.Score) is > 0 and var sc)
                    existing.Score = sc;
                if (string.IsNullOrWhiteSpace(existing.Rubric))
                    existing.Rubric = extracted?.Rubric ?? item.Rubric ?? string.Empty;
                if (extracted?.ReferencePageNumber is > 0 && existing.ReferencePageNumber is null)
                {
                    existing.ReferencePageNumber = extracted.ReferencePageNumber;
                    existing.ReferencePageEnd = extracted.ReferencePageEnd;
                }
            }
            else
            {
                var label = extracted?.Label ?? item.Label;
                var answer = extracted?.Answer ?? item.Answer;
                var score = extracted?.Score ?? item.Score ?? 0d;
                var rubric = extracted?.Rubric ?? item.Rubric;
                var row = AddRegion(rect, id, label, Math.Max(0d, score), answer, rubric);
                if (extracted?.ReferencePageNumber is > 0)
                {
                    row.ReferencePageNumber = extracted.ReferencePageNumber;
                    row.ReferencePageEnd = extracted.ReferencePageEnd;
                }
            }
            RemoveUnboxedReferenceQuestion(id);
            count++;
        }

        SortQuestionsById();
        if (Questions.Count > 0 && SelectedQuestion is null)
            SelectRegion(Questions[0]);
        NotifySaveGate();
        RaiseSummaryProperties();
        return count;
    }

    public void ApplyAnswerSheetPreviewPages(IReadOnlyList<byte[]> jpegPages, string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(jpegPages);
        _pendingAnswerSheetPageImages = jpegPages.Count > 0 ? jpegPages.ToArray() : null;
        if (!string.IsNullOrWhiteSpace(displayName))
            AnswerSheetName = displayName.Trim();

        AnswerSheetPreviews.Clear();
        for (var i = 0; i < jpegPages.Count; i++)
        {
            var bytes = jpegPages[i];
            if (bytes is null || bytes.Length == 0) continue;
            AnswerSheetPreviews.Add(new ReferencePreviewItem(
                i + 1,
                $"第 {i + 1} 页",
                $"ans-mem-{_id:N}-{i + 1}-{bytes.Length}-{Guid.NewGuid():N}",
                JpegBytes: bytes));
        }
        OnPropertyChanged(nameof(HasAnswerSheetPreviews));
    }

    private void RebuildReferencePreviewsFromStore(GradingTemplate template)
    {
        ReferencePaperPreviews.Clear();
        var paths = _store.ResolveReferencePagePaths(template);
        for (var i = 0; i < paths.Count; i++)
        {
            ReferencePaperPreviews.Add(new ReferencePreviewItem(
                i + 1,
                $"第 {i + 1} 页",
                $"ref-file-{template.Id:N}-{i + 1}-{paths[i]}",
                FilePath: paths[i]));
        }
        OnPropertyChanged(nameof(HasReferencePaperPreviews));
    }

    private void RebuildAnswerSheetPreviewsFromStore(GradingTemplate template)
    {
        AnswerSheetPreviews.Clear();
        var paths = _store.ResolveAnswerSheetPagePaths(template);
        for (var i = 0; i < paths.Count; i++)
        {
            AnswerSheetPreviews.Add(new ReferencePreviewItem(
                i + 1,
                $"第 {i + 1} 页",
                $"ans-file-{template.Id:N}-{i + 1}-{paths[i]}",
                FilePath: paths[i]));
        }
        OnPropertyChanged(nameof(HasAnswerSheetPreviews));
    }

    /// <summary>
    /// 将原试卷识读结果合并进当前作业：已框选的题立即补齐原卷题干 / 答案 / 分值 / 细则（保留已有框区），
    /// 尚未在答题卡画布框出的题放进「待框选原卷题目」，点击题号即可在答题卡上一键框选对齐。
    /// </summary>
    public void ApplyReferenceExtraction(ReferencePaperExtraction extraction, string? referencePaperName = null)
    {
        ArgumentNullException.ThrowIfNull(extraction);

        if (!string.IsNullOrWhiteSpace(referencePaperName))
            ReferencePaperName = referencePaperName.Trim();

        if (IsDictationMode)
        {
            if (!string.IsNullOrWhiteSpace(extraction.PaperSummary) && string.IsNullOrWhiteSpace(DictationTopic))
                DictationTopic = extraction.PaperSummary;
            DictationCreationMethod = DictationCreationMethod.ReferencePaper;
            ApplyDictationItems(extraction.Questions.Select(q =>
                new DictationItem(q.Id, q.Label, q.Answer ?? string.Empty, q.Score ?? 1d)).ToArray());
            StatusText = $"已从参考卷识别 {extraction.Questions.Count} 条默写 / 听写内容，可在右侧直接核对或补充。";
            return;
        }

        if (!string.IsNullOrWhiteSpace(extraction.PaperSummary))
        {
            var incomingSummary = extraction.PaperSummary.Trim();
            if (string.IsNullOrWhiteSpace(PaperContext))
                PaperContext = incomingSummary;
            else if (!PaperContext.Contains(incomingSummary, StringComparison.Ordinal))
                PaperContext = $"{PaperContext.TrimEnd()}\n{incomingSummary}";
        }

        if (extraction.ReferencePageJpegs is { Count: > 0 } pageJpegs)
        {
            _pendingReferencePageImages = pageJpegs.ToArray();
            ReferencePaperPreviews.Clear();
            for (var i = 0; i < pageJpegs.Count; i++)
            {
                var bytes = pageJpegs[i];
                if (bytes is null || bytes.Length == 0) continue;
                ReferencePaperPreviews.Add(new ReferencePreviewItem(
                    i + 1,
                    $"第 {i + 1} 页",
                    $"ref-mem-{_id:N}-{i + 1}-{bytes.Length}-{Guid.NewGuid():N}",
                    JpegBytes: bytes));
            }
            OnPropertyChanged(nameof(HasReferencePaperPreviews));
        }
        OnPropertyChanged(nameof(ReferencePaperPageCount));
        OnPropertyChanged(nameof(ReferencePaperStatusText));

        var matchedCount = 0;

        foreach (var q in extraction.Questions)
        {
            _extractedByQuestionId[q.Id] = q;
            var existing = Questions.FirstOrDefault(row => string.Equals(row.Id, q.Id, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (IsDefaultQuestionLabel(existing.Label, existing.Id))
                    existing.Label = q.Label;
                if (!string.IsNullOrWhiteSpace(q.Answer))
                    existing.Answer = q.Answer;
                if (q.Score is { } sc && sc > 0 && existing.Score <= 0)
                    existing.Score = sc;
                if (!string.IsNullOrWhiteSpace(q.Rubric))
                    existing.Rubric = q.Rubric;
                if (q.ReferencePageNumber is > 0)
                {
                    existing.ReferencePageNumber = q.ReferencePageNumber;
                    existing.ReferencePageEnd = q.ReferencePageEnd;
                }
                RemoveUnboxedReferenceQuestion(q.Id);
                matchedCount++;
            }
            else
            {
                RemoveUnboxedReferenceQuestion(q.Id);
                UnboxedReferenceQuestions.Add(q);
            }
        }

        SortUnboxedReferenceQuestions();
        OnPropertyChanged(nameof(HasUnboxedReferenceQuestions));
        RaiseSummaryProperties();

        if (UnboxedReferenceQuestions.Count > 0 && Questions.Count == 0 && !IsSelectingRegion)
            PendingRegionId = UnboxedReferenceQuestions[0].Id;

        var extras = new List<string>(2);
        if (extraction.SkippedPageCount > 0)
            extras.Add($"超出 {GradingReferencePaperImporter.MaxPagesPerImport} 页上限，已跳过 {extraction.SkippedPageCount} 页，可分批继续识读");
        if (extraction.SkippedQuestionCount > 0)
            extras.Add($"跳过 {extraction.SkippedQuestionCount} 个非标准或重复题号");
        var extraText = extras.Count == 0 ? string.Empty : $"（{string.Join("；", extras)}）";

        StatusText = UnboxedReferenceQuestions.Count > 0
            ? $"已从原卷提取 {extraction.Questions.Count} 题（对齐 {matchedCount} 题）；点下方待框选题号芯片即可在答题卡框区。{extraText}"
            : $"已从原卷提取并同步 {matchedCount} 道题的题面、标准答案与细则。{extraText}";
    }

    public void DismissUnboxedReferenceQuestion(ExtractedReferenceQuestion? question)
    {
        if (question is null) return;
        _extractedByQuestionId.Remove(question.Id);
        RemoveUnboxedReferenceQuestion(question.Id);
        if (!IsSelectingRegion)
            PendingRegionId = UnboxedReferenceQuestions.FirstOrDefault()?.Id ?? NextId();
    }

    private static bool IsDefaultQuestionLabel(string? label, string id)
    {
        if (string.IsNullOrWhiteSpace(label)) return true;
        var trimmed = label.Trim();
        return string.Equals(trimmed, $"题{id}", StringComparison.Ordinal)
            || string.Equals(trimmed, $"第 {id} 题", StringComparison.Ordinal)
            || string.Equals(trimmed, $"第{id}题", StringComparison.Ordinal);
    }

    private void SortUnboxedReferenceQuestions()
    {
        var ordered = UnboxedReferenceQuestions.OrderBy(q => ParseNumber(q.Id)).ToArray();
        if (ordered.SequenceEqual(UnboxedReferenceQuestions)) return;
        for (var i = 0; i < ordered.Length; i++)
        {
            if (!ReferenceEquals(UnboxedReferenceQuestions[i], ordered[i]))
                UnboxedReferenceQuestions.Move(UnboxedReferenceQuestions.IndexOf(ordered[i]), i);
        }
    }

    public void BeginBoxReferenceQuestion(ExtractedReferenceQuestion? question)
    {
        if (question is null) return;
        _extractedByQuestionId[question.Id] = question;
        if (HasSamplePage)
            StartRegionSelection();
        PendingRegionId = question.Id;
        StatusText = HasSamplePage
            ? $"已预填第 {question.Id} 题原卷信息，请在答题卡画布拖动框出作答区后点「添加区域」。"
            : $"待框选第 {question.Id} 题：请先从批次打开一页答题卡作样例。";
    }

    private void RemoveUnboxedReferenceQuestion(string questionId)
    {
        for (var i = UnboxedReferenceQuestions.Count - 1; i >= 0; i--)
        {
            if (string.Equals(UnboxedReferenceQuestions[i].Id, questionId, StringComparison.Ordinal))
                UnboxedReferenceQuestions.RemoveAt(i);
        }
        OnPropertyChanged(nameof(HasUnboxedReferenceQuestions));
    }

    // ------------------------------ 作文 & 默写辅助 ------------------------------

    public void EnsureWholePageEssayRegion()
    {
        if (Questions.Count > 0)
        {
            SelectRegion(Questions[0]);
            StatusText = "已选中第 1 题写作区，可在左侧拖动边框调整范围。";
            return;
        }
        var title = string.IsNullOrWhiteSpace(_name) ? "作文正文" : _name.Trim();
        AddRegion(FullPageWritingRect, "1", title, Math.Max(1d, _essayTotalScore), null,
            string.IsNullOrWhiteSpace(_essayRequirements) ? null : _essayRequirements.Trim());
        StatusText = "已添加整页作文正文区域，可根据作文纸版面微调边框。";
    }

    public void ParseDictationInputLines()
    {
        var items = GradingDictationListHelper.ParseTextLines(DictationInputText);
        if (items.Count == 0)
        {
            StatusText = "请先在下方输入或粘贴默写/听写条目（每行一条，支持「提示 -> 标准答案」）。";
            return;
        }
        DictationCreationMethod = DictationCreationMethod.ManualList;
        ApplyDictationItems(items);
        StatusText = $"已解析并写入 {items.Count} 条默写 / 听写标准答案。";
    }

    public void AddBlankDictationItem()
    {
        var next = (DictationItems.Count + 1).ToString();
        DictationItems.Add(new DictationItemRow(next, string.Empty, string.Empty, 1d));
        OnPropertyChanged(nameof(HasDictationItems));
        RaiseSummaryProperties();
    }

    public void RemoveDictationItem(DictationItemRow? row)
    {
        if (row is null || !DictationItems.Remove(row)) return;
        OnPropertyChanged(nameof(HasDictationItems));
        RaiseSummaryProperties();
    }

    public void ApplyDictationItems(IReadOnlyList<DictationItem> items)
    {
        DictationItems.Clear();
        foreach (var item in items)
            DictationItems.Add(DictationItemRow.FromItem(item));
        OnPropertyChanged(nameof(HasDictationItems));
        RaiseSummaryProperties();
    }

    public async Task RunGenerateDictationAsync()
    {
        var callback = GenerateDictationAsync;
        if (callback is null)
        {
            StatusText = "尚未开启 AI 生成或接口未配置；可在上方直接逐行输入或上传手写标准卷。";
            return;
        }
        if (string.IsNullOrWhiteSpace(DictationInputText) && string.IsNullOrWhiteSpace(DictationTopic))
        {
            StatusText = "请先填写课文标题、古诗文名篇或词汇范围后再点「AI 生成默写单」。";
            return;
        }

        IsDictationBusy = true;
        try
        {
            StatusText = "正在由 AI 生成标准默写 / 听写清单…";
            await callback();
        }
        catch (Exception ex)
        {
            StatusText = ErrorText.Describe(ex, "生成默写清单");
        }
        finally
        {
            IsDictationBusy = false;
        }
    }

    private void RaiseSummaryProperties()
    {
        OnPropertyChanged(nameof(QuestionSummaryText));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveHint));
        OnPropertyChanged(nameof(ShowSaveHint));
        OnPropertyChanged(nameof(ShowQuestionsCard));
    }

    // ------------------------------ 答案卷导入 ------------------------------

    public async Task RunImportAnswerSheetAsync()
    {
        var callback = ImportAnswerSheetAsync;
        if (callback is null)
        {
            const string msg = "答案卷导入尚未启用；请先逐题填写答案，或选择「老师写在作业上」。";
            AnswerSheetFeedbackText = msg;
            StatusText = msg;
            return;
        }

        IsAnswerSheetBusy = true;
        try
        {
            AnswerSheetFeedbackText = "正在准备导入答案卷…";
            await callback();
        }
        catch (Exception ex)
        {
            var errMsg = ErrorText.Describe(ex, "导入答案卷");
            AnswerSheetFeedbackText = errMsg;
            StatusText = errMsg;
        }
        finally
        {
            IsAnswerSheetBusy = false;
        }
    }

    private TaskCompletionSource<bool>? _importConfirmation;

    /// <summary>导入后的确认列表；老师逐题核对 / 改写后点「写入模板」，或取消。</summary>
    public ObservableCollection<GradingImportRow> ImportRows { get; } = [];

    public bool HasImportRows => ImportRows.Count > 0;

    /// <summary>把导入器的确认行放进列表并停在「等老师确认」上；宿主流程 await 等待结果。</summary>
    public void BeginImportConfirmation(IReadOnlyList<GradingAnswerSheetRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ImportRows.Clear();
        foreach (var row in rows)
            ImportRows.Add(new GradingImportRow(row.QuestionId, row.Label, row.Answer, row.IsRead, row.Score));
        OnPropertyChanged(nameof(HasImportRows));
        _importConfirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        StatusText = "答案卷已读取，请逐题核对或修改，确认后写入作业。";
    }

    public Task<bool> WaitForImportConfirmationAsync() =>
        _importConfirmation?.Task ?? Task.FromResult(false);

    public void ConfirmImport() => _importConfirmation?.TrySetResult(true);

    public void CancelImport() => _importConfirmation?.TrySetResult(false);

    /// <summary>确认结束（无论写入还是取消）都清掉列表，确认面板不残留。</summary>
    public void EndImportConfirmation()
    {
        ImportRows.Clear();
        OnPropertyChanged(nameof(HasImportRows));
        _importConfirmation = null;
    }

    /// <summary>老师确认 / 改写后的答案 → 题号字典；空答案等于这道题不写入。</summary>
    public IReadOnlyDictionary<string, string> CollectImportedAnswers() => ImportRows
        .Where(r => !string.IsNullOrWhiteSpace(r.Answer))
        .GroupBy(r => r.QuestionId, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First().Answer, StringComparer.Ordinal);

    /// <summary>老师确认 / 改写后的分值 → 题号字典；留空或无效值等于保持原分值。</summary>
    public IReadOnlyDictionary<string, double> CollectImportedScores() => ImportRows
        .Select(r => (r.QuestionId, Score: r.TryParseScore()))
        .Where(x => x.Score is > 0)
        .GroupBy(x => x.QuestionId, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First().Score!.Value, StringComparer.Ordinal);

    /// <summary>把 ApplyAnswers 之后的答案与分值写回草稿行；不动区域 / 题号。</summary>
    public void ApplyImportedAnswers(GradingTemplate applied)
    {
        foreach (var row in Questions)
        {
            var question = applied.Questions.FirstOrDefault(q => q.Id == row.Id);
            if (question is not null)
            {
                row.Answer = question.Answer ?? string.Empty;
                if (question.Score > 0)
                    row.Score = question.Score;
            }
        }
    }

    private void RaiseDerivedProperties()
    {
        OnPropertyChanged(nameof(ShowImportAnswerSheet));
        OnPropertyChanged(nameof(ShowAnswerSheetForm));
        OnPropertyChanged(nameof(CanEditAnswerSheetForm));
        OnPropertyChanged(nameof(AnswerSourceHint));
        OnPropertyChanged(nameof(SelectedAnswerSourceOption));
        OnPropertyChanged(nameof(IsSameLayoutForm));
        OnPropertyChanged(nameof(IsSeparateForm));
        OnPropertyChanged(nameof(IsCorrectnessMode));
        OnPropertyChanged(nameof(IsPointsMode));
    }

    /// <summary>保存闸门变化时同步刷新按钮与旁注提示。</summary>
    private void NotifySaveGate()
    {
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveHint));
        OnPropertyChanged(nameof(ShowSaveHint));
    }

    private void RaiseAllProperties()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(PageWidth));
        OnPropertyChanged(nameof(PageHeight));
        OnPropertyChanged(nameof(SampleCanvasHeight));
        OnPropertyChanged(nameof(AnswerSource));
        OnPropertyChanged(nameof(AnswerSheetForm));
        OnPropertyChanged(nameof(ScoreMode));
        OnPropertyChanged(nameof(WorkMode));
        OnPropertyChanged(nameof(IsPaperMode));
        OnPropertyChanged(nameof(IsAnswerCardMode));
        OnPropertyChanged(nameof(IsEssayMode));
        OnPropertyChanged(nameof(IsDictationMode));
        OnPropertyChanged(nameof(IsPaperOrCardMode));
        OnPropertyChanged(nameof(ShowQuestionsCard));
        OnPropertyChanged(nameof(IsTypeStage));
        OnPropertyChanged(nameof(IsConfigStage));
        OnPropertyChanged(nameof(WorkModeBadgeText));
        OnPropertyChanged(nameof(CanvasTitleText));
        OnPropertyChanged(nameof(CanvasGuideText));
        OnPropertyChanged(nameof(QuestionPromptLabel));
        OnPropertyChanged(nameof(PaperContext));
        OnPropertyChanged(nameof(ReferencePaperName));
        OnPropertyChanged(nameof(HasReferencePaper));
        OnPropertyChanged(nameof(ReferencePaperStatusText));
        OnPropertyChanged(nameof(ReferencePaperPageCount));
        OnPropertyChanged(nameof(ReferencePaperButtonText));
        OnPropertyChanged(nameof(HasReferencePaperFeedback));
        OnPropertyChanged(nameof(HasReferencePaperPreviews));
        OnPropertyChanged(nameof(AnswerSheetButtonText));
        OnPropertyChanged(nameof(HasAnswerSheetFeedback));
        OnPropertyChanged(nameof(HasAnswerSheetPreviews));
        OnPropertyChanged(nameof(AnswerSheetName));
        OnPropertyChanged(nameof(AutoDetectButtonText));
        OnPropertyChanged(nameof(CanAutoDetectRegions));
        OnPropertyChanged(nameof(IsViewingSampleCanvas));
        OnPropertyChanged(nameof(IsViewingReferencePreview));
        OnPropertyChanged(nameof(ActivePreviewBannerText));
        OnPropertyChanged(nameof(HasUnboxedReferenceQuestions));
        OnPropertyChanged(nameof(EssaySubject));
        OnPropertyChanged(nameof(IsChineseEssay));
        OnPropertyChanged(nameof(IsEnglishEssay));
        OnPropertyChanged(nameof(EssayGenre));
        OnPropertyChanged(nameof(EssayGenreOptions));
        OnPropertyChanged(nameof(EssayStrictness));
        OnPropertyChanged(nameof(IsEssayLenient));
        OnPropertyChanged(nameof(IsEssayStrict));
        OnPropertyChanged(nameof(EssayTotalScore));
        OnPropertyChanged(nameof(EssayMinWordCount));
        OnPropertyChanged(nameof(EssayWordCountUnit));
        OnPropertyChanged(nameof(EssayRequirements));
        OnPropertyChanged(nameof(EssayStrictnessHint));
        OnPropertyChanged(nameof(DictationSubject));
        OnPropertyChanged(nameof(IsChineseDictation));
        OnPropertyChanged(nameof(IsEnglishDictation));
        OnPropertyChanged(nameof(DictationStrictness));
        OnPropertyChanged(nameof(IsDictationExact));
        OnPropertyChanged(nameof(IsDictationRelaxed));
        OnPropertyChanged(nameof(DictationTopic));
        OnPropertyChanged(nameof(DictationGuidance));
        OnPropertyChanged(nameof(DictationInputText));
        OnPropertyChanged(nameof(HasDictationItems));
        OnPropertyChanged(nameof(Questions));
        OnPropertyChanged(nameof(HasSelectedTemplate));
        NotifySaveGate();
        RaiseSummaryProperties();
        RaiseDerivedProperties();
    }
}
