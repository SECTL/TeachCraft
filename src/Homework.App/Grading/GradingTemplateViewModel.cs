using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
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
    private NormalizedRect _rect;
    private bool _isSelected;

    public GradingQuestionRow(string id, string label, NormalizedRect rect, string? answer, double score)
    {
        _id = id;
        _label = label;
        _rect = rect;
        _answer = answer ?? string.Empty;
        _score = score;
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

    public GradingQuestion ToQuestion() =>
        new(Id.Trim(), Label, Rect, string.IsNullOrWhiteSpace(Answer) ? null : Answer, Score);

    public static GradingQuestionRow FromQuestion(GradingQuestion question) =>
        new(question.Id, question.Label, question.Rect, question.Answer, question.Score);
}

/// <summary>答案卷确认列表的一行：题号 / 题面 / 可编辑答案 / 读取状态。</summary>
public sealed partial class GradingImportRow : ObservableObject
{
    private string _answer;

    public GradingImportRow(string questionId, string label, string? answer, bool isRead)
    {
        QuestionId = questionId;
        Label = label;
        _answer = answer ?? string.Empty;
        IsRead = isRead;
    }

    public string QuestionId { get; }

    public string Label { get; }

    /// <summary>导入器读到的答案；老师可在确认前直接改写，留空等于这道题不写入。</summary>
    public string Answer
    {
        get => _answer;
        set => SetProperty(ref _answer, value);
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
    private string _statusText = string.Empty;
    private GradingQuestionRow? _selectedQuestion;
    private NormalizedRect? _draftRect;
    private bool _isSelectingRegion;
    private string _pendingRegionId = string.Empty;
    private IReadOnlyList<GradingTemplate> _templates = Array.Empty<GradingTemplate>();
    private GradingTemplate? _selectedTemplate;
    private int _currentStep = 1;
    private Func<Task>? _importAnswerSheetAsync;

    public GradingTemplateViewModel(IGradingTemplateStore store, GradingSamplePage? samplePage = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        SamplePage = samplePage;
        _id = Guid.NewGuid();
        _name = "新批改模板";
        (_pageWidth, _pageHeight) = DefaultPageDims;
        _answerSource = GradingTemplate.DefaultAnswerSource;
        _answerSheetForm = GradingAnswerSheetForm.SameLayoutAsPaper;
        _scoreMode = GradingTemplate.DefaultScoreMode;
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
        set => SetProperty(ref _selectedTemplate, value);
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

    /// <summary>至少一道题才能保存；按钮置灰与保存校验共用这一条。</summary>
    public bool CanSave => Questions.Count > 0;

    /// <summary>保存被闸住时挨着保存按钮的可见原因；可保存时留空。</summary>
    public string SaveHint => CanSave ? string.Empty : "先框选至少一题才能保存";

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
        _ => "无需答案卷，批改时由模型自行解题；仍需先框选题目并保存模板。",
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

    public void SetStep(int step) => CurrentStep = Math.Clamp(step, 1, 3);

    // ------------------------------ 模板生命周期 ------------------------------

    public void NewTemplate()
    {
        _id = Guid.NewGuid();
        _name = "新批改模板";
        (_pageWidth, _pageHeight) = DefaultPageDims;
        _answerSource = GradingTemplate.DefaultAnswerSource;
        _answerSheetForm = GradingAnswerSheetForm.SameLayoutAsPaper;
        _scoreMode = GradingTemplate.DefaultScoreMode;
        Questions.Clear();
        SelectedQuestion = null;
        DraftRect = null;
        IsSelectingRegion = false;
        PendingRegionId = NextId();
        CurrentStep = 1;
        RaiseAllProperties();
        OnPropertyChanged(nameof(Id));
        StatusText = "已新建空白模板，请先在样例页上框选题目。";
    }

    public void LoadTemplates()
    {
        Templates = _store.List();
        if (SelectedTemplate is not null && !Templates.Any(t => t.Id == SelectedTemplate.Id))
            SelectedTemplate = null;
        StatusText = Templates.Count == 0
            ? "本机还没有保存过批改模板。"
            : $"本机已有 {Templates.Count} 份批改模板。";
    }

    public bool OpenTemplate(Guid id)
    {
        var template = _store.Load(id);
        if (template is null)
        {
            StatusText = "找不到该模板，可能已被删除。";
            return false;
        }

        ApplyTemplate(template);
        StatusText = $"已打开模板「{template.Name}」。";
        return true;
    }

    /// <summary>另存为会换 Id 与名称，原模板保持不动。</summary>
    public bool SaveAsTemplate(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            StatusText = "请填写模板名称。";
            return false;
        }

        var previousId = _id;
        var previousName = _name;
        _name = name.Trim();
        _id = Guid.NewGuid();
        if (!SaveTemplate())
        {
            _id = previousId;
            _name = previousName;
            return false;
        }
        return true;
    }

    public bool SaveTemplate()
    {
        if (!TryBuildTemplate(out var template, out var error))
        {
            StatusText = error ?? "保存失败，请检查模板内容。";
            return false;
        }

        _store.Save(template!);
        if (!string.IsNullOrEmpty(_store.LastError))
        {
            StatusText = _store.LastError;
            return false;
        }

        StatusText = $"已保存模板「{template!.Name}」（{template.Questions.Count} 题）。";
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
        StatusText = "已删除模板。";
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
        if (Questions.Count == 0)
        {
            error = "请至少框选一道题后再保存。";
            return false;
        }

        var questions = Questions.Select(q => q.ToQuestion()).ToArray();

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
            && _answerSource != GradingAnswerSource.AiSolved
            && !questions.Any(q => q.Answer is not null))
        {
            error = "所选答案来源需要标准答案，请先导入答案卷或逐题填写答案。";
            return false;
        }

        var candidate = new GradingTemplate(
            _id,
            string.IsNullOrWhiteSpace(_name) ? "未命名模板" : _name.Trim(),
            _pageWidth,
            _pageHeight,
            _answerSource,
            _answerSource == GradingAnswerSource.TeacherOnPaper
                ? GradingAnswerSheetForm.SameLayoutAsPaper
                : _answerSheetForm,
            _scoreMode,
            questions);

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

        Questions.Clear();
        foreach (var question in template.Questions)
            Questions.Add(GradingQuestionRow.FromQuestion(question));

        SortQuestionsById();
        SelectedQuestion = null;
        DraftRect = null;
        IsSelectingRegion = false;
        PendingRegionId = NextId();
        CurrentStep = 1;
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

        AddRegion(DraftRect.Clamp(), questionId);
        DraftRect = null;
        // 连续框选：保持选择模式，紧跟着画下一题；题号顺延到下一个智能编号。
        PendingRegionId = NextId();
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
        NormalizedRect rect, string? id = null, string? label = null, double score = 0, string? answer = null)
    {
        var questionId = id ?? NextId();
        var row = new GradingQuestionRow(questionId, label ?? "题" + questionId, rect.Clamp(), answer, score);
        Questions.Add(row);
        SortQuestionsById();
        SelectRegion(row);
        NotifySaveGate();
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
        NotifySaveGate();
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

    // ------------------------------ 答案卷导入 ------------------------------

    public async Task RunImportAnswerSheetAsync()
    {
        var callback = ImportAnswerSheetAsync;
        if (callback is null)
        {
            StatusText = "答案卷导入尚未启用；请先逐题填写答案，或选择「老师写在作业上」。";
            return;
        }

        try
        {
            await callback();
        }
        catch (Exception ex)
        {
            StatusText = ErrorText.Describe(ex, "导入答案卷");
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
            ImportRows.Add(new GradingImportRow(row.QuestionId, row.Label, row.Answer, row.IsRead));
        OnPropertyChanged(nameof(HasImportRows));
        _importConfirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        StatusText = "答案卷已读取，请逐题核对或修改，确认后写入模板。";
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

    /// <summary>把 ApplyAnswers 之后的答案写回草稿行；只改 Answer，不动区域 / 题号 / 分值。</summary>
    public void ApplyImportedAnswers(GradingTemplate applied)
    {
        foreach (var row in Questions)
        {
            var question = applied.Questions.FirstOrDefault(q => q.Id == row.Id);
            if (question is not null)
                row.Answer = question.Answer ?? string.Empty;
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
        OnPropertyChanged(nameof(Questions));
        NotifySaveGate();
        RaiseDerivedProperties();
    }
}
