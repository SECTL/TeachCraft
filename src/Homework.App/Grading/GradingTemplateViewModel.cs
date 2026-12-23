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
        set
        {
            var normalized = double.IsFinite(value) ? Math.Max(0d, value) : 0d;
            if (!SetProperty(ref _score, normalized)) return;
            OnPropertyChanged(nameof(ScoreValue));
            OnPropertyChanged(nameof(ScoreText));
        }
    }

    /// <summary>供 Avalonia NumericUpDown 精确双向绑定的十进制分值（避免 decimal? 与 double 隐式转换失灵）。</summary>
    public decimal? ScoreValue
    {
        get => (decimal)Math.Clamp(_score, 0d, 300d);
        set
        {
            if (value is null) return;
            Score = (double)value.Value;
        }
    }

    /// <summary>供题目列表行内直接编辑的分值文本，兼容输入纯数字或带「分」后缀。</summary>
    public string ScoreText
    {
        get => _score.ToString("0.##", CultureInfo.InvariantCulture);
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                Score = 0d;
                return;
            }
            var cleaned = value.Trim().TrimEnd('分', ' ').Trim();
            if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                && double.IsFinite(parsed) && parsed >= 0d)
            {
                Score = Math.Min(parsed, 300d);
            }
            else
            {
                OnPropertyChanged(nameof(ScoreText));
            }
        }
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
    private bool? _isEssay;
    private EssaySubject _essaySubject;
    private string _essayGenre;
    private EssayGradingStrictness _essayStrictness;
    private int _essayMinWordCount;
    private string _essayRequirements;

    public GradingQuestionRow(
        string id, string label, NormalizedRect rect, string? answer, double score,
        string? rubric = null, int? pageNumber = null, int? referencePageNumber = null, int? referencePageEnd = null,
        bool? isEssay = null, EssayGradingConfig? essayConfig = null)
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
        _isEssay = isEssay;
        _essaySubject = essayConfig?.Subject ?? EssaySubject.Chinese;
        _essayGenre = essayConfig?.Genre ?? string.Empty;
        _essayStrictness = essayConfig?.Strictness ?? EssayGradingStrictness.Strict;
        _essayMinWordCount = essayConfig?.MinWordCount ?? 0;
        _essayRequirements = essayConfig?.Requirements ?? string.Empty;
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
        set
        {
            var normalized = double.IsFinite(value) ? Math.Max(0d, value) : 0d;
            if (!SetProperty(ref _score, normalized)) return;
            OnPropertyChanged(nameof(ScoreValue));
            OnPropertyChanged(nameof(ScoreText));
        }
    }

    /// <summary>供 Avalonia NumericUpDown 精确双向绑定的十进制分值（避免 decimal? 与 double 隐式转换失灵）。</summary>
    public decimal? ScoreValue
    {
        get => (decimal)Math.Clamp(_score, 0d, 300d);
        set
        {
            if (value is null) return;
            Score = (double)value.Value;
        }
    }

    /// <summary>供题目列表行内直接编辑的分值文本，兼容输入纯数字或带「分」后缀。</summary>
    public string ScoreText
    {
        get => _score.ToString("0.##", CultureInfo.InvariantCulture);
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                Score = 0d;
                return;
            }
            var cleaned = value.Trim().TrimEnd('分', ' ').Trim();
            if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                && double.IsFinite(parsed) && parsed >= 0d)
            {
                Score = Math.Min(parsed, 300d);
            }
            else
            {
                OnPropertyChanged(nameof(ScoreText));
            }
        }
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
        set
        {
            if (!SetProperty(ref _pageNumber, value)) return;
            OnPropertyChanged(nameof(PageNumberValue));
            OnPropertyChanged(nameof(PageBadgeText));
            OnPropertyChanged(nameof(HasPageNumber));
        }
    }

    /// <summary>供 Avalonia NumericUpDown 精确双向绑定的页码值（避免 decimal? 与 int? 隐式转换失灵）。</summary>
    public decimal? PageNumberValue
    {
        get => _pageNumber is > 0 ? _pageNumber.Value : null;
        set
        {
            if (value is null)
            {
                PageNumber = null;
                return;
            }
            PageNumber = Math.Clamp((int)Math.Round(value.Value), 1, 12);
        }
    }

    public string PageBadgeText => _pageNumber is > 0 ? $"P{_pageNumber}" : string.Empty;
    public bool HasPageNumber => _pageNumber is > 0;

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

    public bool? IsEssay
    {
        get => _isEssay;
        set
        {
            if (!SetProperty(ref _isEssay, value)) return;
            OnPropertyChanged(nameof(IsEssayAuto));
            OnPropertyChanged(nameof(IsEssayExplicit));
            OnPropertyChanged(nameof(IsEssayDisabled));
            OnPropertyChanged(nameof(ShowEssayBadge));
        }
    }

    public bool IsEssayAuto => _isEssay is null;
    public bool IsEssayExplicit => _isEssay == true;
    public bool IsEssayDisabled => _isEssay == false;
    public bool ShowEssayBadge => _isEssay == true;

    public EssaySubject EssaySubject
    {
        get => _essaySubject;
        set
        {
            if (!SetProperty(ref _essaySubject, value)) return;
            OnPropertyChanged(nameof(IsQuestionChineseEssay));
            OnPropertyChanged(nameof(IsQuestionEnglishEssay));
            OnPropertyChanged(nameof(EssayWordCountLabel));
        }
    }

    public bool IsQuestionChineseEssay => _essaySubject == EssaySubject.Chinese;
    public bool IsQuestionEnglishEssay => _essaySubject == EssaySubject.English;
    public string EssayWordCountLabel => _essaySubject == EssaySubject.English ? "最少词数" : "最少字数";

    public string EssayGenre
    {
        get => _essayGenre;
        set => SetProperty(ref _essayGenre, value ?? string.Empty);
    }

    public EssayGradingStrictness EssayStrictness
    {
        get => _essayStrictness;
        set
        {
            if (!SetProperty(ref _essayStrictness, value)) return;
            OnPropertyChanged(nameof(IsQuestionEssayLenient));
            OnPropertyChanged(nameof(IsQuestionEssayStrict));
        }
    }

    public bool IsQuestionEssayLenient => _essayStrictness == EssayGradingStrictness.Lenient;
    public bool IsQuestionEssayStrict => _essayStrictness == EssayGradingStrictness.Strict;

    public int EssayMinWordCount
    {
        get => _essayMinWordCount;
        set
        {
            var clamped = Math.Clamp(value, 0, 5000);
            if (!SetProperty(ref _essayMinWordCount, clamped)) return;
            OnPropertyChanged(nameof(EssayMinWordCountValue));
        }
    }

    public decimal? EssayMinWordCountValue
    {
        get => _essayMinWordCount;
        set => EssayMinWordCount = value is null ? 0 : (int)Math.Round(value.Value);
    }

    public string EssayRequirements
    {
        get => _essayRequirements;
        set => SetProperty(ref _essayRequirements, value ?? string.Empty);
    }

    public void ApplyDetectedEssayMetadata(bool isEssay, EssaySubject? subject, string? genre, int? minWordCount)
    {
        if (!isEssay) return;
        if (_isEssay is null) IsEssay = true;
        if (subject is { } s) EssaySubject = s;
        if (!string.IsNullOrWhiteSpace(genre) && string.IsNullOrWhiteSpace(_essayGenre))
            EssayGenre = genre.Trim();
        if (minWordCount is > 0 && _essayMinWordCount <= 0)
            EssayMinWordCount = minWordCount.Value;
    }

    public GradingQuestion ToQuestion()
    {
        EssayGradingConfig? essayConfig = null;
        if (_isEssay == true)
        {
            essayConfig = new EssayGradingConfig(
                _essaySubject,
                string.IsNullOrWhiteSpace(_essayGenre) ? null : _essayGenre.Trim(),
                _essayStrictness,
                Math.Max(1d, Score > 0 ? Score : (_essaySubject == EssaySubject.English ? 15d : 50d)),
                string.IsNullOrWhiteSpace(_essayRequirements) ? null : _essayRequirements.Trim(),
                _essayMinWordCount > 0 ? _essayMinWordCount : null);
        }

        return new GradingQuestion(
            Id.Trim(),
            Label,
            Rect,
            string.IsNullOrWhiteSpace(Answer) ? null : Answer,
            Score,
            string.IsNullOrWhiteSpace(Rubric) ? null : Rubric.Trim(),
            PageNumber,
            ReferencePageNumber,
            ReferencePageEnd,
            _isEssay,
            essayConfig);
    }

    public static GradingQuestionRow FromQuestion(GradingQuestion question) =>
        new(question.Id, question.Label, question.Rect, question.Answer, question.Score,
            question.Rubric, question.PageNumber, question.ReferencePageNumber, question.ReferencePageEnd,
            question.IsEssay, question.EssayConfig);
}

/// <summary>原卷或答案卷的预览页条目（内存 JPEG 或本机路径），供缩略图与画布预览共用。</summary>
public sealed record ReferencePreviewItem(
    int PageNumber,
    string Label,
    string CacheKey,
    byte[]? JpegBytes = null,
    string? FilePath = null);

/// <summary>画布顶部「第 N 页」分页按钮条目。</summary>
public sealed record SamplePageSlotItem(int PageNumber, string Label, bool HasImage, bool IsActive);

/// <summary>导入空白答题卡时的单页图像数据。</summary>
public sealed record BlankCardPageData(int PageNumber, byte[] JpegBytes, int PixelWidth, int PixelHeight);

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
    private IReadOnlyList<string> _blankCardPages = [];
    private IReadOnlyList<byte[]>? _pendingBlankCardPageImages;
    private string _blankCardName = string.Empty;
    private bool _isBlankCardBusy;
    private int _expectedPagesPerStudent = 1;
    private int _currentSamplePageNumber = 1;
    private string _answerSheetName = string.Empty;
    private bool _isReferencePaperBusy;
    private string _referencePaperFeedbackText = string.Empty;
    private bool _isAnswerSheetBusy;
    private string _answerSheetFeedbackText = string.Empty;
    private bool _isAutoDetectBusy;
    private GradingRegionGranularity _regionGranularity = GradingRegionGranularity.WholeQuestions;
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
    private Func<Task>? _importBlankCardAsync;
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
    private EssayEvaluationTraceSettings? _essayTraceSettings;

    private static readonly NormalizedRect FullPageWritingRect = new(0.05d, 0.08d, 0.90d, 0.86d);

    public GradingTemplateViewModel(
        IGradingTemplateStore store,
        GradingSamplePage? samplePage = null,
        IReadOnlyList<GradingSamplePage>? samplePages = null,
        int expectedPagesPerStudent = 1)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _expectedPagesPerStudent = Math.Max(1, expectedPagesPerStudent);
        if (samplePages is { Count: > 0 })
        {
            foreach (var sp in samplePages)
                SamplePages.Add(sp);
        }
        else if (samplePage is not null)
        {
            SamplePages.Add(samplePage);
        }
        _id = Guid.NewGuid();
        _name = "新布置作业";
        (_pageWidth, _pageHeight) = DefaultPageDims;
        _answerSource = GradingTemplate.DefaultAnswerSource;
        _answerSheetForm = GradingAnswerSheetForm.SameLayoutAsPaper;
        _scoreMode = GradingTemplate.DefaultScoreMode;
        _workMode = GradingWorkMode.Paper;
        Questions.CollectionChanged += (_, _) =>
        {
            RebuildCurrentPageQuestions();
            RaiseSummaryProperties();
        };
        DictationItems.CollectionChanged += (_, _) => RaiseSummaryProperties();
        RebuildSamplePageSlots();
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

    // ------------------------------ 样例页与空白答题卡 ------------------------------

    /// <summary>工作区「每人应交页数」；画布分页始终至少显示这么多页槽位。</summary>
    public int ExpectedPagesPerStudent
    {
        get => _expectedPagesPerStudent;
        set
        {
            var clamped = Math.Max(1, value);
            if (!SetProperty(ref _expectedPagesPerStudent, clamped)) return;
            RebuildSamplePageSlots();
            RaiseSamplePageProperties();
        }
    }

    /// <summary>当前编辑会话可用的样例页清单（来自工作区或老师直接导入的空白答题卡）。</summary>
    public ObservableCollection<GradingSamplePage> SamplePages { get; } = [];

    /// <summary>画布顶部分页槽位（1 起，总数 = Max(每人应交页数, 已载入样例页数)）。</summary>
    public ObservableCollection<SamplePageSlotItem> SamplePageSlots { get; } = [];

    /// <summary>仅包含当前画布页应显示的题目框，避免第 2 页框画在第 1 页上。</summary>
    public ObservableCollection<GradingQuestionRow> CurrentPageQuestions { get; } = [];

    public int CurrentSamplePageNumber
    {
        get => _currentSamplePageNumber;
        set
        {
            var clamped = Math.Clamp(value, 1, Math.Max(1, TotalSamplePageCount));
            if (!SetProperty(ref _currentSamplePageNumber, clamped)) return;
            if (SamplePage is { PixelWidth: > 0, PixelHeight: > 0 } cur)
            {
                PageWidth = cur.PixelWidth;
                PageHeight = cur.PixelHeight;
            }
            DraftRect = null;
            ShowSampleCanvas();
            RebuildSamplePageSlots();
            RebuildCurrentPageQuestions();
            RaiseSamplePageProperties();
        }
    }

    public int TotalSamplePageCount => Math.Max(
        _expectedPagesPerStudent,
        Math.Max(SamplePages.Count, Questions.Select(q => q.PageNumber ?? 1).DefaultIfEmpty(1).Max()));

    public bool ShowSamplePageSwitcher => TotalSamplePageCount > 1 || HasBlankCardPages;
    public string ExpectedPagesBadgeText => $"共 {TotalSamplePageCount} 页";

    /// <summary>当前选中分页槽位对应的样例页（该页尚未提供样例或空白卡时为 null）。</summary>
    public GradingSamplePage? SamplePage =>
        _currentSamplePageNumber >= 1 && _currentSamplePageNumber <= SamplePages.Count
            ? SamplePages[_currentSamplePageNumber - 1]
            : null;

    /// <summary>绑定给左侧画布 &lt;Image&gt; 的当前样例页条目（同时兼容文件路径与内存 JPEG）。</summary>
    public ReferencePreviewItem? ActiveSamplePreviewItem => SamplePage is { } sp
        ? new ReferencePreviewItem(
            _currentSamplePageNumber,
            sp.Label,
            sp.JpegBytes is { Length: > 0 } bytes
                ? $"sample-mem-{_id:N}-{_currentSamplePageNumber}-{bytes.Length}"
                : $"sample-file-{sp.ImagePath}",
            JpegBytes: sp.JpegBytes,
            FilePath: sp.JpegBytes is { Length: > 0 } ? null : sp.ImagePath)
        : null;

    /// <summary>有没有可用样例页决定画布形态：没有就显示空状态并禁用「开始框选」。</summary>
    public bool HasSamplePage => SamplePage is not null;

    public string EmptySampleTitleText => TotalSamplePageCount > 1
        ? $"第 {_currentSamplePageNumber} 页暂无样例（共 {TotalSamplePageCount} 页）"
        : "先导入空白答题卡，或在批次里选中一页";

    public string EmptySampleHintText => TotalSamplePageCount > 1
        ? "请点上方「导入空白答题卡…」导入多页空白卡（图片或 PDF），或回工作区补充该页扫描件。"
        : "点上方「导入空白答题卡…」直接上传干净空白答题卡（推荐），也可回到工作区选中一页作业作为样例。";

    /// <summary>「开始框选」的闸门：当前页没有样例图时禁用。</summary>
    public bool CanSelectRegion => HasSamplePage;

    public string SamplePageLabel => SamplePage?.Label ?? string.Empty;

    /// <summary>样例页预览图路径；内存空白卡或空页时为空串。</summary>
    public string SamplePageImagePath => SamplePage?.ImagePath ?? string.Empty;

    public bool IsBlankCardBusy
    {
        get => _isBlankCardBusy;
        private set
        {
            if (!SetProperty(ref _isBlankCardBusy, value)) return;
            OnPropertyChanged(nameof(BlankCardButtonText));
            OnPropertyChanged(nameof(CanAutoDetectRegions));
        }
    }

    public string BlankCardButtonText => _isBlankCardBusy ? "导入中…" : "导入空白答题卡…";
    public string BlankCardName
    {
        get => _blankCardName;
        private set => SetProperty(ref _blankCardName, value);
    }
    public bool HasBlankCardPages => _pendingBlankCardPageImages is { Count: > 0 } || _blankCardPages.Count > 0;

    public Func<Task>? ImportBlankCardAsync
    {
        get => _importBlankCardAsync;
        set => SetProperty(ref _importBlankCardAsync, value);
    }

    public async Task RunImportBlankCardAsync()
    {
        var callback = ImportBlankCardAsync;
        if (callback is null)
        {
            StatusText = "当前入口不支持直接导入空白答题卡；请回到工作区导入空白卡后选中。";
            return;
        }
        IsBlankCardBusy = true;
        try
        {
            StatusText = "正在导入空白答题卡…";
            await callback();
        }
        catch (Exception ex)
        {
            StatusText = ErrorText.Describe(ex, "导入空白答题卡");
        }
        finally
        {
            IsBlankCardBusy = false;
        }
    }

    public void ApplyBlankCardPages(IReadOnlyList<BlankCardPageData> pages, string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count == 0) return;

        var sorted = pages.OrderBy(p => p.PageNumber).ToArray();
        _pendingBlankCardPageImages = sorted.Select(p => p.JpegBytes).ToArray();
        BlankCardName = string.IsNullOrWhiteSpace(displayName) ? $"空白答题卡（{sorted.Length} 页）" : displayName.Trim();

        SamplePages.Clear();
        for (var i = 0; i < sorted.Length; i++)
        {
            var p = sorted[i];
            var label = sorted.Length > 1
                ? $"空白卡 · 第 {i + 1}/{sorted.Length} 页"
                : $"空白卡 · {BlankCardName}";
            SamplePages.Add(new GradingSamplePage(string.Empty, p.PixelWidth, p.PixelHeight, label, p.JpegBytes));
        }

        _currentSamplePageNumber = 1;
        PageWidth = sorted[0].PixelWidth > 0 ? sorted[0].PixelWidth : PageWidth;
        PageHeight = sorted[0].PixelHeight > 0 ? sorted[0].PixelHeight : PageHeight;
        ShowSampleCanvas();
        RebuildSamplePageSlots();
        RebuildCurrentPageQuestions();
        RaiseSamplePageProperties();
        OnPropertyChanged(nameof(HasBlankCardPages));
        OnPropertyChanged(nameof(CanAutoDetectRegions));
        StatusText = $"已导入空白答题卡「{BlankCardName}」（共 {sorted.Length} 页）；可点「AI 自动框选」或「识读原卷…」自动对齐各页题框，保存后将保留空白卡供日后调整。";
    }

    private void RebuildSamplePageSlots()
    {
        SamplePageSlots.Clear();
        var total = TotalSamplePageCount;
        for (var p = 1; p <= total; p++)
        {
            SamplePageSlots.Add(new SamplePageSlotItem(
                p,
                $"第 {p} 页",
                HasImage: p <= SamplePages.Count,
                IsActive: p == _currentSamplePageNumber));
        }
        OnPropertyChanged(nameof(TotalSamplePageCount));
        OnPropertyChanged(nameof(ShowSamplePageSwitcher));
        OnPropertyChanged(nameof(ExpectedPagesBadgeText));
    }

    private void RebuildCurrentPageQuestions()
    {
        CurrentPageQuestions.Clear();
        var multi = TotalSamplePageCount > 1;
        foreach (var q in Questions)
        {
            if (!multi || q.PageNumber is null || q.PageNumber.Value == _currentSamplePageNumber)
                CurrentPageQuestions.Add(q);
        }
    }

    private void RaiseSamplePageProperties()
    {
        OnPropertyChanged(nameof(CurrentSamplePageNumber));
        OnPropertyChanged(nameof(TotalSamplePageCount));
        OnPropertyChanged(nameof(ShowSamplePageSwitcher));
        OnPropertyChanged(nameof(ExpectedPagesBadgeText));
        OnPropertyChanged(nameof(SamplePage));
        OnPropertyChanged(nameof(ActiveSamplePreviewItem));
        OnPropertyChanged(nameof(HasSamplePage));
        OnPropertyChanged(nameof(EmptySampleTitleText));
        OnPropertyChanged(nameof(EmptySampleHintText));
        OnPropertyChanged(nameof(CanSelectRegion));
        OnPropertyChanged(nameof(SamplePageLabel));
        OnPropertyChanged(nameof(SamplePageImagePath));
        OnPropertyChanged(nameof(SampleCanvasHeight));
        OnPropertyChanged(nameof(CanAutoDetectRegions));
    }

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
    public bool CanAutoDetectRegions => SamplePages.Count > 0 && !_isAutoDetectBusy && !_isReferencePaperBusy && !_isAnswerSheetBusy && !_isBlankCardBusy;

    public GradingRegionGranularity RegionGranularity
    {
        get => _regionGranularity;
        set
        {
            if (!SetProperty(ref _regionGranularity, value)) return;
            OnPropertyChanged(nameof(IsSplitSubQuestions));
            OnPropertyChanged(nameof(IsWholeQuestions));
        }
    }

    public bool IsSplitSubQuestions => _regionGranularity == GradingRegionGranularity.SplitSubQuestions;
    public bool IsWholeQuestions => _regionGranularity == GradingRegionGranularity.WholeQuestions;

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
        GradingWorkMode.AnswerCard => "点击已有题框可拖动移动或拖拽手柄改大小；新框题请点下方「开始框选」；右栏填写或识读原卷题目与标准答案。",
        GradingWorkMode.Essay => "可在左侧框选作文正文区域；已有框可拖动或拖拽手柄微调；若不单独框选，保存时会自动覆盖整页正文区域。",
        GradingWorkMode.Dictation => "右侧添加默写清单或上传参考卷即可全页逐条打勾；如需只批局部栏位也可手动框选或拖拽手柄调整。",
        _ => "点击已有题框可拖动移动或拖拽手柄改大小；新框题请点下方「开始框选」，矩形内可移动、八个手柄可缩放。",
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
    public bool CanExportTemplate => HasSelectedTemplate || CanSave;
    public string SuggestedExportFileName =>
        GradingTemplatePackage.SuggestExportFileName(
            !string.IsNullOrWhiteSpace(_name) ? _name : SelectedTemplate?.Name);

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
            {
                OnPropertyChanged(nameof(HasSelectedTemplate));
                OnPropertyChanged(nameof(CanExportTemplate));
            }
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

    public EssayEvaluationTraceSettings? EssayTraceSettings
    {
        get => _essayTraceSettings;
        set => SetProperty(ref _essayTraceSettings, value);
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
        _blankCardPages = [];
        _pendingBlankCardPageImages = null;
        _blankCardName = string.Empty;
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
        _essayTraceSettings = null;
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
        var previousBlankPages = _blankCardPages;
        var previousBlankPending = _pendingBlankCardPageImages;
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
        if (_pendingBlankCardPageImages is null && previousBlankPages.Count > 0)
        {
            var prevTemplate = _store.Load(previousId);
            if (prevTemplate is not null)
            {
                var existingBlank = _store.LoadBlankCardPageImages(prevTemplate);
                if (existingBlank.Count > 0)
                    _pendingBlankCardPageImages = existingBlank.Select(p => p.JpegBytes).ToArray();
            }
            _blankCardPages = [];
        }
        if (!SaveTemplate())
        {
            _id = previousId;
            _name = previousName;
            _referencePaperPages = previousPages;
            _pendingReferencePageImages = previousPending;
            _answerSheetPages = previousAnsPages;
            _pendingAnswerSheetPageImages = previousAnsPending;
            _blankCardPages = previousBlankPages;
            _pendingBlankCardPageImages = previousBlankPending;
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

        if (_pendingBlankCardPageImages is { Count: > 0 } pendingBlankImages)
        {
            var savedBlankPages = _store.SaveBlankCardPages(_id, pendingBlankImages);
            if (!string.IsNullOrEmpty(_store.LastError))
            {
                StatusText = _store.LastError;
                return false;
            }
            if (savedBlankPages.Count > 0)
            {
                _blankCardPages = savedBlankPages;
                template = template! with { BlankCardPages = savedBlankPages };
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
        _pendingBlankCardPageImages = null;
        OnPropertyChanged(nameof(ReferencePaperPageCount));
        OnPropertyChanged(nameof(ReferencePaperStatusText));

        var missingAnswerNote = string.Empty;
        if (template!.WorkMode != GradingWorkMode.Essay && template.AnswerSource != GradingAnswerSource.AiSolved)
        {
            var blankIds = template.Questions
                .Where(q => q.IsEssay != true && string.IsNullOrWhiteSpace(q.Answer))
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
    /// 导出便携共享包（.tcwork.zip）：优先导出当前正在编辑的有效草稿（含未保存的原卷/答案卷/空白卡图），
    /// 否则导出右侧下拉选中的已保存作业。
    /// </summary>
    public bool ExportTemplatePackage(string outputPath)
    {
        try
        {
            GradingTemplate target;
            IReadOnlyList<byte[]>? refOverride = null;
            IReadOnlyList<byte[]>? ansOverride = null;
            IReadOnlyList<byte[]>? blankOverride = null;

            if (TryBuildTemplateForImport(out var draft, out _) && draft is not null && draft.Questions.Count > 0)
            {
                target = draft;
                refOverride = _pendingReferencePageImages;
                ansOverride = _pendingAnswerSheetPageImages;
                blankOverride = _pendingBlankCardPageImages;
            }
            else if (SelectedTemplate is { } selected)
            {
                target = _store.Load(selected.Id) ?? selected;
            }
            else
            {
                StatusText = "请先选择已保存的作业，或先框选至少一道题后再导出。";
                return false;
            }

            var info = GradingTemplatePackage.ExportToFile(
                target, _store, outputPath, refOverride, ansOverride, blankOverride);

            var extras = new List<string>(3);
            if (info.ReferencePageCount > 0) extras.Add($"原卷 {info.ReferencePageCount} 页");
            if (info.AnswerSheetPageCount > 0) extras.Add($"答案卷 {info.AnswerSheetPageCount} 页");
            if (info.BlankCardPageCount > 0) extras.Add($"空白卡 {info.BlankCardPageCount} 页");
            var extraText = extras.Count > 0 ? $"，含 {string.Join(" / ", extras)}" : string.Empty;
            StatusText = $"已导出共享包「{Path.GetFileName(outputPath)}」（{info.QuestionCount} 题{extraText}）。";
            return true;
        }
        catch (HomeworkException ex)
        {
            StatusText = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 导入共享包（.tcwork.zip / .zip）或纯 .json 作业模板：
    /// 自动分配新 Id 防覆盖、重名自动加「（导入）」，保存附件图片后立即刷新列表并打开。
    /// </summary>
    public bool ImportTemplatePackage(string inputPath)
    {
        try
        {
            var imported = GradingTemplatePackage.ImportToStore(inputPath, _store);
            LoadTemplates();
            ApplyTemplate(imported.Template);
            SelectedTemplate = Templates.FirstOrDefault(t => t.Id == imported.Template.Id);

            var extras = new List<string>(3);
            if (imported.ReferencePageCount > 0) extras.Add($"原卷 {imported.ReferencePageCount} 页");
            if (imported.AnswerSheetPageCount > 0) extras.Add($"答案卷 {imported.AnswerSheetPageCount} 页");
            if (imported.BlankCardPageCount > 0) extras.Add($"空白卡 {imported.BlankCardPageCount} 页");
            var extraText = extras.Count > 0 ? $"，含 {string.Join(" / ", extras)}" : string.Empty;
            var renameHint = imported.RenamedForConflict ? "（因与本机重名已自动重命名）" : string.Empty;
            StatusText = $"已导入作业「{imported.Template.Name}」（{imported.Template.Questions.Count} 题{extraText}）{renameHint}。";
            return true;
        }
        catch (HomeworkException ex)
        {
            StatusText = ex.Message;
            return false;
        }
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
            && questions.Any(q => q.IsEssay != true)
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
            _answerSheetPages.Count > 0 ? _answerSheetPages : null,
            _blankCardPages.Count > 0 ? _blankCardPages : null,
            _essayTraceSettings);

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
        _blankCardPages = template.BlankCardPages ?? [];
        _pendingBlankCardPageImages = null;
        _blankCardName = _blankCardPages.Count > 0 ? $"已保存空白答题卡（{_blankCardPages.Count} 页）" : string.Empty;
        if (_blankCardPages.Count > 0)
        {
            var savedBlankImgs = _store.LoadBlankCardPageImages(template);
            if (savedBlankImgs.Count > 0)
            {
                SamplePages.Clear();
                for (var i = 0; i < savedBlankImgs.Count; i++)
                {
                    var img = savedBlankImgs[i];
                    SamplePages.Add(new GradingSamplePage(
                        string.Empty,
                        template.PageWidth,
                        template.PageHeight,
                        savedBlankImgs.Count > 1 ? $"空白卡 · 第 {i + 1}/{savedBlankImgs.Count} 页" : "空白答题卡",
                        img.JpegBytes));
                }
            }
        }
        _currentSamplePageNumber = 1;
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
        _essayTraceSettings = template.EssayTraceSettings;
        DictationItems.Clear();
        if (dict?.Items is { Count: > 0 } savedItems)
        {
            foreach (var it in savedItems)
                DictationItems.Add(DictationItemRow.FromItem(it));
        }

        Questions.Clear();
        foreach (var question in template.Questions)
        {
            var row = GradingQuestionRow.FromQuestion(question);
            AttachQuestionRow(row);
            Questions.Add(row);
        }

        SortQuestionsById();
        RebuildSamplePageSlots();
        RebuildCurrentPageQuestions();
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
            row.ApplyDetectedEssayMetadata(
                extracted.IsEssay,
                extracted.EssaySubject,
                extracted.EssayGenre,
                extracted.EssayMinWordCount);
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
        NormalizedRect rect, string? id = null, string? label = null, double score = 0, string? answer = null, string? rubric = null, int? pageNumber = null)
    {
        var questionId = id ?? NextId();
        var effectivePage = pageNumber ?? (TotalSamplePageCount > 1 ? _currentSamplePageNumber : null);
        var row = new GradingQuestionRow(questionId, label ?? "题" + questionId, rect.Clamp(), answer, score, rubric, effectivePage);
        AttachQuestionRow(row);
        Questions.Add(row);
        SortQuestionsById();
        SelectRegion(row);
        RebuildSamplePageSlots();
        RebuildCurrentPageQuestions();
        NotifySaveGate();
        RaiseSummaryProperties();
        return row;
    }

    private void AttachQuestionRow(GradingQuestionRow row)
    {
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(GradingQuestionRow.Score) or nameof(GradingQuestionRow.Answer))
                RaiseSummaryProperties();
            else if (e.PropertyName == nameof(GradingQuestionRow.PageNumber))
            {
                RebuildSamplePageSlots();
                RebuildCurrentPageQuestions();
            }
        };
    }

    public void SelectRegion(GradingQuestionRow? row)
    {
        if (row?.PageNumber is > 0 && row.PageNumber.Value != _currentSamplePageNumber && row.PageNumber.Value <= TotalSamplePageCount)
            CurrentSamplePageNumber = row.PageNumber.Value;
        foreach (var question in Questions)
            question.IsSelected = ReferenceEquals(question, row);
        SelectedQuestion = row;
    }

    /// <summary>在画布上拖拽或缩放已有题框后提交归一化区域（夹取到 0..1 并保证最小尺寸）。</summary>
    public void CommitRegionRect(GradingQuestionRow? row, NormalizedRect rect)
    {
        if (row is null) return;
        var clamped = RectSelectionMath.Clamp(rect);
        row.Rect = clamped;
        StatusText = $"已调整第 {row.Id} 题框区（{clamped.Width * 100:0.#}% × {clamped.Height * 100:0.#}%）；点「保存」生效。";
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
            StatusText = "AI 正在分栏叠加 0–1000 网格并贴合印刷边框自动框选…";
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

    private static readonly Regex MergedRangePattern = new(@"(?<!\d)(\d{1,3})\s*[-–—~至到]\s*(\d{1,3})(?!\d)", RegexOptions.Compiled);

    /// <summary>
    /// 把 AI 自动框选的结果写入当前题目列表：若已存在同题号则更新区域与缺失字段，
    /// 否则新建题框并自动合并已识读原卷的完整题干 / 答案 / 分值 / 细则 / 原卷页码；
    /// 切换「按大题 / 拆小题」重框时自动清理同题冲突的旧粒度题框并汇总其答案与分值。
    /// </summary>
    public int ApplyAutoDetectedRegions(IReadOnlyList<DetectedQuestionRegion> detected, int? pageNumber = null)
    {
        ArgumentNullException.ThrowIfNull(detected);
        var effectivePage = pageNumber ?? (TotalSamplePageCount > 1 ? _currentSamplePageNumber : null);
        var incomingIds = new HashSet<string>(
            detected.Where(d => !string.IsNullOrWhiteSpace(d.Id)).Select(d => d.Id.Trim()),
            StringComparer.Ordinal);
        var count = 0;
        foreach (var item in detected)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || !QuestionIdPattern.IsMatch(item.Id.Trim()))
                continue;
            var id = item.Id.Trim();
            var rect = item.Rect.Clamp();
            if (!rect.IsUsable) continue;

            // 若切换粒度后本次返回整道大题（如 "19"）或合框选择题（如 "1" 覆盖 "1-7"），清理冲突的旧子题并向上汇总分数与答案。
            double rolledScore = 0d;
            string? rolledAnswer = null;
            string? rolledLabel = null;
            string? rolledRubric = null;
            int? rolledRefPage = null;
            int? rolledRefPageEnd = null;
            var dotIdx = id.IndexOf('.');
            if (dotIdx < 0)
            {
                var subPrefix = id + ".";
                var staleSubs = Questions
                    .Where(q => q.Id.StartsWith(subPrefix, StringComparison.Ordinal) && !incomingIds.Contains(q.Id))
                    .ToArray();
                if (staleSubs.Length > 0)
                {
                    rolledScore += staleSubs.Sum(s => Math.Max(0d, s.Score));
                    var subAns = staleSubs.Where(s => !string.IsNullOrWhiteSpace(s.Answer))
                        .Select(s => $"{s.Id}: {s.Answer.Trim()}").ToArray();
                    if (subAns.Length > 0) rolledAnswer = string.Join("；", subAns);
                    var subLabels = staleSubs.Where(s => !IsDefaultQuestionLabel(s.Label, s.Id))
                        .Select(s => $"{s.Id}：{s.Label.Trim()}").ToArray();
                    if (subLabels.Length > 0) rolledLabel = string.Join("；", subLabels);
                    var subRubrics = staleSubs.Where(s => !string.IsNullOrWhiteSpace(s.Rubric))
                        .Select(s => s.Rubric.Trim()).Distinct(StringComparer.Ordinal).ToArray();
                    if (subRubrics.Length > 0) rolledRubric = string.Join("；", subRubrics);
                    rolledRefPage = staleSubs.Select(s => s.ReferencePageNumber).FirstOrDefault(p => p is > 0);
                    rolledRefPageEnd = staleSubs.Select(s => s.ReferencePageEnd ?? s.ReferencePageNumber).Where(p => p is > 0).DefaultIfEmpty(null).Max();
                    foreach (var stale in staleSubs)
                        RemoveStaleRegionRow(stale);
                }

                // 若当前项是合框选择题（如 "1" 且题面含 "1-7"），同时合并并清理同一页旧拆散的 "2".."7"。
                if (int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var startNum)
                    && !string.IsNullOrWhiteSpace(item.Label))
                {
                    var m = MergedRangePattern.Match(item.Label);
                    if (m.Success
                        && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rStart)
                        && int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rEnd)
                        && rStart == startNum && rEnd > rStart && rEnd - rStart <= 30)
                    {
                        var staleChoiceIds = Enumerable.Range(rStart + 1, rEnd - rStart)
                            .Select(n => n.ToString(CultureInfo.InvariantCulture))
                            .Where(cid => !incomingIds.Contains(cid))
                            .ToHashSet(StringComparer.Ordinal);
                        var staleChoices = Questions
                            .Where(q => staleChoiceIds.Contains(q.Id) && (effectivePage is null || q.PageNumber is null || q.PageNumber == effectivePage))
                            .OrderBy(q => ParseNumber(q.Id))
                            .ToArray();
                        if (staleChoices.Length > 0)
                        {
                            var headExisting = Questions.FirstOrDefault(q => string.Equals(q.Id, id, StringComparison.Ordinal));
                            var allChoices = headExisting is not null
                                ? new[] { headExisting }.Concat(staleChoices).ToArray()
                                : staleChoices;
                            rolledScore = Math.Max(rolledScore, allChoices.Sum(c => Math.Max(0d, c.Score)));
                            var cAns = allChoices.Where(c => !string.IsNullOrWhiteSpace(c.Answer))
                                .Select(c => $"{c.Id}.{c.Answer.Trim()}").ToArray();
                            if (cAns.Length > 0 && string.IsNullOrWhiteSpace(rolledAnswer))
                                rolledAnswer = string.Join(" ", cAns);
                            foreach (var sc in staleChoices)
                                RemoveStaleRegionRow(sc);
                        }
                    }
                }
            }
            else
            {
                var majorId = id[..dotIdx];
                if (!incomingIds.Contains(majorId))
                {
                    var staleMajor = Questions.FirstOrDefault(q => string.Equals(q.Id, majorId, StringComparison.Ordinal));
                    if (staleMajor is not null)
                        RemoveStaleRegionRow(staleMajor);
                }
            }

            _extractedByQuestionId.TryGetValue(id, out var extracted);
            var existing = Questions.FirstOrDefault(q => string.Equals(q.Id, id, StringComparison.Ordinal));
            if (existing is not null)
            {
                existing.Rect = rect;
                if (effectivePage is > 0) existing.PageNumber = effectivePage;
                if (IsDefaultQuestionLabel(existing.Label, existing.Id))
                    existing.Label = extracted?.Label ?? (!IsDefaultQuestionLabel(item.Label, id) ? item.Label : rolledLabel ?? item.Label);
                if (string.IsNullOrWhiteSpace(existing.Answer))
                    existing.Answer = extracted?.Answer ?? item.Answer ?? rolledAnswer ?? string.Empty;
                else if (!string.IsNullOrWhiteSpace(rolledAnswer) && rolledAnswer.Length > existing.Answer.Length)
                    existing.Answer = rolledAnswer;
                if (existing.Score <= 0 && (extracted?.Score ?? item.Score ?? (rolledScore > 0 ? rolledScore : (double?)null)) is > 0 and var sc)
                    existing.Score = sc;
                else if (rolledScore > existing.Score)
                    existing.Score = rolledScore;
                if (string.IsNullOrWhiteSpace(existing.Rubric))
                    existing.Rubric = extracted?.Rubric ?? item.Rubric ?? rolledRubric ?? string.Empty;
                if ((extracted?.ReferencePageNumber ?? rolledRefPage) is > 0 and var rp && existing.ReferencePageNumber is null)
                {
                    existing.ReferencePageNumber = rp;
                    existing.ReferencePageEnd = extracted?.ReferencePageEnd ?? (rolledRefPageEnd > rp ? rolledRefPageEnd : null);
                }
                var detectedEssay = extracted?.IsEssay == true || item.IsEssay;
                existing.ApplyDetectedEssayMetadata(
                    detectedEssay,
                    extracted?.EssaySubject ?? item.EssaySubject,
                    extracted?.EssayGenre ?? item.EssayGenre,
                    extracted?.EssayMinWordCount ?? item.EssayMinWordCount);
            }
            else
            {
                var label = extracted?.Label ?? (!IsDefaultQuestionLabel(item.Label, id) ? item.Label : rolledLabel ?? item.Label);
                var answer = extracted?.Answer ?? item.Answer ?? rolledAnswer;
                var score = extracted?.Score ?? item.Score ?? rolledScore;
                var rubric = extracted?.Rubric ?? item.Rubric ?? rolledRubric;
                var row = AddRegion(rect, id, label, Math.Max(0d, score), answer, rubric, effectivePage);
                var rp = extracted?.ReferencePageNumber ?? rolledRefPage;
                if (rp is > 0)
                {
                    row.ReferencePageNumber = rp;
                    row.ReferencePageEnd = extracted?.ReferencePageEnd ?? (rolledRefPageEnd > rp ? rolledRefPageEnd : null);
                }
                var detectedEssay = extracted?.IsEssay == true || item.IsEssay;
                row.ApplyDetectedEssayMetadata(
                    detectedEssay,
                    extracted?.EssaySubject ?? item.EssaySubject,
                    extracted?.EssayGenre ?? item.EssayGenre,
                    extracted?.EssayMinWordCount ?? item.EssayMinWordCount);
            }
            RemoveUnboxedReferenceQuestion(id);
            count++;
        }

        SortQuestionsById();
        RebuildSamplePageSlots();
        RebuildCurrentPageQuestions();
        if (Questions.Count > 0 && SelectedQuestion is null)
            SelectRegion(Questions[0]);
        NotifySaveGate();
        RaiseSummaryProperties();
        return count;
    }

    private void RemoveStaleRegionRow(GradingQuestionRow row)
    {
        if (!Questions.Remove(row)) return;
        if (ReferenceEquals(_selectedQuestion, row)) SelectedQuestion = null;
        RemoveUnboxedReferenceQuestion(row.Id);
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
                existing.ApplyDetectedEssayMetadata(q.IsEssay, q.EssaySubject, q.EssayGenre, q.EssayMinWordCount);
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
        OnPropertyChanged(nameof(CanExportTemplate));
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
        OnPropertyChanged(nameof(CanExportTemplate));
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
        OnPropertyChanged(nameof(IsSplitSubQuestions));
        OnPropertyChanged(nameof(IsWholeQuestions));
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
        OnPropertyChanged(nameof(CurrentPageQuestions));
        OnPropertyChanged(nameof(SamplePageSlots));
        OnPropertyChanged(nameof(BlankCardButtonText));
        OnPropertyChanged(nameof(BlankCardName));
        OnPropertyChanged(nameof(HasBlankCardPages));
        OnPropertyChanged(nameof(HasSelectedTemplate));
        RaiseSamplePageProperties();
        NotifySaveGate();
        RaiseSummaryProperties();
        RaiseDerivedProperties();
    }
}
