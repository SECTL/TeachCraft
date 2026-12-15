using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using FormLedger.Core;
using FormLedger.Core.Export;
using FormLedger.Core.Models;
using FormLedger.Core.Persistence;
using FormLedger.Core.Roster;
using FormLedger.Core.Templates;
using TeachCraft.Roster;
using TeachCraft.Shared;

namespace FormLedger.App;

/// <summary>
/// 「制式 · FormLedger」主视图模型：模板库、班级名单、每张模板的设置，
/// 以及由这三者生成的表格（xlsx / PDF / 预览共用同一份 <see cref="FormSheet"/>）。
///
/// 刻意不引用任何 Avalonia 控件类型，测试里可以直接 new。
/// 表格内容不进来：成品导出后由老师自己在 Excel 里维护，这里不承诺回读。
/// </summary>
public sealed class FormLedgerViewModel : ObservableObject
{
    public const double DipPerPoint = 96d / 72d;

    private readonly IFormWorkspaceStore _store;
    private readonly Func<DateOnly> _today;
    private readonly IRosterLibraryStore? _library;
    private readonly Dictionary<string, FormTemplateSettings> _settings = new(StringComparer.Ordinal);

    private FormTemplate _selectedTemplate;
    private FormRoster _roster = FormRoster.Empty;
    private RosterLink? _rosterLink;
    private string _rosterUpgradeHint = string.Empty;
    private bool _canUpgradeRoster;
    private FormSheet? _sheet;
    private FormPdfPlan? _plan;
    private int _revision;
    private int _customColumnSeed;

    /// <summary>
    /// <paramref name="library"/> 为 null 时完全不碰名单库（走查与测试就是这样）；
    /// 传了才登记「制式引用了哪份名单的哪一版」，并允许界面提示有新版可升级。
    /// </summary>
    public FormLedgerViewModel(
        IFormWorkspaceStore? store = null,
        Func<DateOnly>? today = null,
        IRosterLibraryStore? library = null)
    {
        _store = store ?? new FileFormWorkspaceStore();
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
        _library = library;

        var loaded = _store.Load();
        foreach (var pair in loaded.Workspace.Settings)
            _settings[pair.Key] = pair.Value;

        _roster = new FormRoster(
            loaded.Workspace.ClassName,
            loaded.Workspace.Students,
            loaded.Workspace.RosterSourcePath);
        _rosterLink = loaded.Workspace.LinkedRoster;

        _selectedTemplate = FormTemplateCatalog.Find(loaded.Workspace.SelectedTemplateId)
                           ?? FormTemplateCatalog.All[0];
        _className = _roster.ClassName;
        LoadSettingsIntoFields(_selectedTemplate);
        Rebuild();
        ReportLink();
        RefreshRosterLinkState();

        if (loaded.Error is not null) SetStatus(loaded.Error, error: true);
    }

    /// <summary>表格或分页变了，界面需要重新取预览图。</summary>
    public event Action? PreviewInvalidated;

    // ----------------------------- 模板库 -----------------------------

    public IReadOnlyList<FormTemplate> Templates => FormTemplateCatalog.All;

    public FormTemplate SelectedTemplate
    {
        get => _selectedTemplate;
        set
        {
            if (value is null || ReferenceEquals(value, _selectedTemplate)) return;
            SaveCurrentSettings();
            _selectedTemplate = value;
            LoadSettingsIntoFields(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowSpanSettings));
            OnPropertyChanged(nameof(ShowDateSettings));
            OnPropertyChanged(nameof(ShowRowCount));
            OnPropertyChanged(nameof(ShowRowLabels));
            OnPropertyChanged(nameof(ShowBlankRows));
            OnPropertyChanged(nameof(ShowGroupColumnButton));
            OnPropertyChanged(nameof(SpanUnitLabel));
            OnPropertyChanged(nameof(RowLabelsHint));
            OnPropertyChanged(nameof(RowCountHint));
            Rebuild();
        }
    }

    public bool ShowSpanSettings => _selectedTemplate.HasSpan;

    public bool ShowDateSettings => _selectedTemplate.HasDateSpan;

    public bool ShowRowCount => _selectedTemplate.UsesRowCount;

    public bool ShowRowLabels => _selectedTemplate.UsesRowLabels;

    public bool ShowBlankRows => _selectedTemplate.UsesBlankRows;

    public bool ShowGroupColumnButton => _selectedTemplate.Rows == FormRowSource.Roster;

    public string SpanUnitLabel => _selectedTemplate.HasDateSpan
        ? "日期列数"
        : $"{(string.IsNullOrWhiteSpace(_selectedTemplate.SpanUnit) ? "次" : _selectedTemplate.SpanUnit)}数";

    public string RowLabelsHint =>
        $"每行一个{(_selectedTemplate.Rows == FormRowSource.Labels ? "岗位" : "项目")}，空行不计。";

    public string RowCountHint => _selectedTemplate.Rows == FormRowSource.Groups
        ? "名单里有小组时按小组分行；没有小组才按这个行数生成「第 N 组」。"
        : "这张表整表空白，行数决定印出来有多少行。";

    // ----------------------------- 名单 -----------------------------

    private string _className = string.Empty;

    public string ClassName
    {
        get => _className;
        set
        {
            if (!SetProperty(ref _className, value)) return;
            _roster = _roster with { ClassName = value.Trim() };
            Rebuild();
        }
    }

    public bool HasRoster => _roster.HasStudents;

    public int StudentCount => _roster.Students.Count;

    /// <summary>当前名单里的学生，与表格逐行对应。</summary>
    public IReadOnlyList<FormStudent> Students => _roster.Students;

    public string RosterSummary => HasRoster
        ? $"{StudentCount} 名学生" + (_roster.Groups.Count > 0 ? $" · {_roster.Groups.Count} 个小组" : string.Empty)
        : "还没有名单";

    public IReadOnlyList<string> RosterWarnings { get; private set; } = Array.Empty<string>();

    public bool HasRosterWarnings => RosterWarnings.Count > 0;

    public string RosterSourceName => string.IsNullOrWhiteSpace(_roster.SourcePath)
        ? string.Empty
        : Path.GetFileName(_roster.SourcePath);

    // ----------------------------- 名单库 -----------------------------

    /// <summary>制式接的名单库；没接（走查 / 测试）时为 null，界面与视图模型都不碰名单库文件。</summary>
    public IRosterLibraryStore? Library => _library;

    /// <summary>当前名单引用的名单库版本；null 表示名单不是从名单库来的。</summary>
    public RosterLink? RosterLink => _rosterLink;

    public bool HasRosterLink => _rosterLink is not null;

    public string RosterLinkSummary => _rosterLink is null
        ? string.Empty
        : $"名单库「{_rosterLink.RosterName}」第 {_rosterLink.Revision} 版";

    /// <summary>名单库里确实有比当前引用更新的版本，可以升级。</summary>
    public bool CanUpgradeRoster => _canUpgradeRoster;

    public string RosterUpgradeHint => _rosterUpgradeHint;

    public bool HasRosterUpgradeHint => _rosterUpgradeHint.Length > 0;

    /// <summary>
    /// 套用名单库里的某个版本：名单整体换掉，并记下引用的是哪一版。
    /// 名单库里的版本是空的时不改动任何东西——绝不悄悄把现有名单清空。
    /// 返回 false 表示保存失败：名单、引用与引用登记都已整次回滚，界面不得报告成功。
    /// </summary>
    public bool ApplyLibraryRoster(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.Entries.Count == 0)
        {
            SetStatus("名单库里这份名单是空的，没有套用。");
            return false;
        }

        var roster = FormRosterLibrary.ToRoster(snapshot);
        // 名单库版本自带的班级名优先：取用哪份名单，班级名就跟着哪份名单走，
        // 不能把「八年级2班」的学生塞进当前工作区的「八年级1班」里。
        var className = string.IsNullOrWhiteSpace(roster.ClassName) ? _className : roster.ClassName;

        return TryCommitRosterChange(() =>
        {
            _className = className;
            _roster = roster with { ClassName = _className.Trim() };
            RosterWarnings = FormRosterLibrary.DroppedFieldsWarning(snapshot.Entries) is { } warning
                ? new[] { warning }
                : Array.Empty<string>();

            SetLink(snapshot.ToLink());
            NotifyRosterChanged();
        });
    }

    /// <summary>
    /// 把当前名单存入名单库之后调用：名单本身不变，只把引用改到刚存下的那一版。
    /// 返回 false 表示保存失败，引用已回滚到原来那一版。
    /// </summary>
    public bool LinkLibraryRoster(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (!HasRoster)
        {
            SetStatus("当前没有名单，没有可存入名单库的内容。");
            return false;
        }

        return TryCommitRosterChange(() => SetLink(snapshot.ToLink()), rebuild: false);
    }

    /// <summary>
    /// 套用老师确认过的升级方案：延续的学生保留原有身份，移除的连同映射一起删掉，新增的补进来。
    /// 方案不完整（没覆盖到每一位学生）时整份拒绝，当前名单保持原样。
    /// 返回 false 表示保存失败：名单与引用都已整次回滚。
    /// </summary>
    public bool ApplyRosterUpgrade(RosterSnapshot target, RosterUpgradePlan plan)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(plan);

        if (_rosterLink is null || !_rosterLink.IsSameRoster(target.RosterId))
            throw new FormLedgerException("当前名单不是从名单库的这份名单来的，没有升级。");

        // 先在副本上算好：方案不完整时抛异常，内存里一个字段都不改。
        var upgraded = FormRosterLibrary.ApplyUpgrade(_roster, target, plan);

        return TryCommitRosterChange(() =>
        {
            _roster = upgraded;
            RosterWarnings = Array.Empty<string>();
            SetLink(target.ToLink());
            NotifyRosterChanged();
        });
    }

    /// <summary>解除与名单库的引用关系（名单本身不变）。保存失败时引用回滚。</summary>
    public bool ClearRosterLink()
    {
        if (_rosterLink is null) return false;

        return TryCommitRosterChange(() => SetLink(null), rebuild: false);
    }

    /// <summary>
    /// 名单库相关的改动是一次事务：先改内存，再落盘；保存失败时名单、引用与引用登记整次回滚，
    /// 磁盘上本来就还是旧状态。返回 false 时界面不得报告成功。
    /// </summary>
    private bool TryCommitRosterChange(Action change, bool rebuild = true)
    {
        var roster = _roster;
        var link = _rosterLink;
        var warnings = RosterWarnings;
        var className = _className;

        change();
        if (rebuild) Rebuild();
        else Persist();

        if (!HasSaveError)
        {
            RefreshRosterLinkState();
            return true;
        }

        _roster = roster;
        RosterWarnings = warnings;
        _className = className;
        SetLink(link);
        NotifyRosterChanged();
        if (rebuild) Rebuild();
        else Persist();

        SetStatus("保存工作区失败，名单与名单库引用都没有改动。", error: true);
        return false;
    }

    /// <summary>
    /// 重新看一眼名单库：有没有更新的版本、这份名单还在不在。只读，不写任何文件。
    /// </summary>
    public void RefreshRosterLinkState()
    {
        var hint = string.Empty;
        var canUpgrade = false;

        if (_library is not null && _rosterLink is not null)
        {
            try
            {
                if (_library.IsMissing(_rosterLink))
                {
                    hint = "名单库里已经没有这份名单；当前名单不受影响，只是不能再升级。";
                }
                else if (_library.HasNewerRevision(_rosterLink))
                {
                    canUpgrade = true;
                    hint = "名单库里有更新的版本，可以升级。";
                }
            }
            catch (Exception)
            {
                // 读名单库失败不影响当前名单：不给提示，也不假装能升级。
                hint = string.Empty;
                canUpgrade = false;
            }
        }

        if (!string.Equals(_rosterUpgradeHint, hint, StringComparison.Ordinal))
        {
            _rosterUpgradeHint = hint;
            OnPropertyChanged(nameof(RosterUpgradeHint));
            OnPropertyChanged(nameof(HasRosterUpgradeHint));
        }

        if (_canUpgradeRoster != canUpgrade)
        {
            _canUpgradeRoster = canUpgrade;
            OnPropertyChanged(nameof(CanUpgradeRoster));
        }
    }

    private void SetLink(RosterLink? link)
    {
        var previous = _rosterLink;
        _rosterLink = link;

        if (_library is not null)
        {
            if (previous is not null && (link is null || !previous.IsSameRoster(link.RosterId)))
                _library.ClearReference(FormRosterLibrary.AppKey, previous.RosterId);
            if (link is not null)
                _library.ReportReference(link, FormRosterLibrary.AppKey);
        }

        NotifyLinkChanged();
    }

    private void ReportLink()
    {
        if (_library is not null && _rosterLink is not null)
            _library.ReportReference(_rosterLink, FormRosterLibrary.AppKey);
    }

    private void NotifyLinkChanged()
    {
        OnPropertyChanged(nameof(RosterLink));
        OnPropertyChanged(nameof(HasRosterLink));
        OnPropertyChanged(nameof(RosterLinkSummary));
    }

    /// <summary>导入 / 粘贴 / 清空名单之后调用。名单一换，所有表按新名单重新生成。</summary>
    public void ApplyRoster(FormRosterImportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (string.IsNullOrWhiteSpace(ClassName))
            _className = result.Roster.ClassName;

        _roster = result.Roster with { ClassName = _className.Trim() };
        RosterWarnings = result.Warnings;
        // 文件 / 粘贴导入的名单不再对应名单库里的任何一版：引用必须解除。
        SetLink(null);
        NotifyRosterChanged();
        Rebuild();
        RefreshRosterLinkState();
    }

    public void ClearRoster()
    {
        _roster = FormRoster.Empty with { ClassName = ClassName.Trim() };
        RosterWarnings = Array.Empty<string>();
        SetLink(null);
        NotifyRosterChanged();
        Rebuild();
        RefreshRosterLinkState();
    }

    private void NotifyRosterChanged()
    {
        OnPropertyChanged(nameof(HasRoster));
        OnPropertyChanged(nameof(StudentCount));
        OnPropertyChanged(nameof(RosterSummary));
        OnPropertyChanged(nameof(RosterWarnings));
        OnPropertyChanged(nameof(HasRosterWarnings));
        OnPropertyChanged(nameof(RosterSourceName));
        OnPropertyChanged(nameof(ClassName));
    }

    // ----------------------------- 设置 -----------------------------

    private string _title = string.Empty;

    /// <summary>自定义标题；留空则用「班级 + 模板名」。</summary>
    public string Title
    {
        get => _title;
        set { if (SetProperty(ref _title, value)) Rebuild(); }
    }

    private decimal? _spanCount;

    public decimal? SpanCount
    {
        get => _spanCount;
        set { if (SetProperty(ref _spanCount, value)) Rebuild(); }
    }

    private DateTimeOffset? _spanStart;

    public DateTimeOffset? SpanStart
    {
        get => _spanStart;
        set { if (SetProperty(ref _spanStart, value)) Rebuild(); }
    }

    private decimal? _spanStepDays;

    public decimal? SpanStepDays
    {
        get => _spanStepDays;
        set { if (SetProperty(ref _spanStepDays, value)) Rebuild(); }
    }

    private bool _skipWeekends;

    public bool SkipWeekends
    {
        get => _skipWeekends;
        set { if (SetProperty(ref _skipWeekends, value)) Rebuild(); }
    }

    private decimal? _rowCount;

    public decimal? RowCount
    {
        get => _rowCount;
        set { if (SetProperty(ref _rowCount, value)) Rebuild(); }
    }

    private string _rowLabelsText = string.Empty;

    public string RowLabelsText
    {
        get => _rowLabelsText;
        set { if (SetProperty(ref _rowLabelsText, value)) Rebuild(); }
    }

    private decimal? _blankRows;

    public decimal? BlankRows
    {
        get => _blankRows;
        set { if (SetProperty(ref _blankRows, value)) Rebuild(); }
    }

    public ObservableCollection<FormColumnViewModel> Columns { get; } = new();

    public void AddBlankColumn()
    {
        AppendColumn(new FormColumn(NextCustomKey(), "备注", FormColumnKind.Blank, 14));
    }

    /// <summary>名单里的「小组」列：只在按名单逐人排行的模板上有意义。</summary>
    public void AddGroupColumn()
    {
        if (Columns.Any(column => column.Column.Kind == FormColumnKind.RosterField
                                  && column.Column.RosterField == FormColumn.GroupField))
        {
            SetStatus("这张表已经有「小组」列了。");
            return;
        }

        AppendColumn(new FormColumn(NextCustomKey(), "小组", FormColumnKind.RosterField, 10, FormColumn.GroupField));
    }

    public void RemoveColumn(FormColumnViewModel column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (!column.CanRemove) return;

        Columns.Remove(column);
        Rebuild();
    }

    /// <summary>恢复这张模板的默认列：只还列，不动老师填过的标题、日期与行数。</summary>
    public void ResetColumns()
    {
        Columns.Clear();
        foreach (var column in _selectedTemplate.Columns)
            Columns.Add(new FormColumnViewModel(column, Rebuild));
        Rebuild();
    }

    private void AppendColumn(FormColumn column)
    {
        Columns.Add(new FormColumnViewModel(column, Rebuild));
        Rebuild();
    }

    private string NextCustomKey()
    {
        while (Columns.Any(column => column.Key == $"custom{_customColumnSeed}"))
            _customColumnSeed++;
        return $"custom{_customColumnSeed++}";
    }

    private void LoadSettingsIntoFields(FormTemplate template)
    {
        var settings = _settings.TryGetValue(template.Id, out var saved)
            ? saved
            : FormSheetBuilder.CreateDefault(template, _today());

        _title = settings.Title ?? string.Empty;
        _spanCount = settings.SpanCount > 0 ? settings.SpanCount : template.DefaultSpanCount;
        _spanStart = new DateTimeOffset(settings.SpanStart.ToDateTime(TimeOnly.MinValue));
        _spanStepDays = settings.SpanStepDays > 0 ? settings.SpanStepDays : 1;
        _skipWeekends = settings.SkipWeekends;
        _rowCount = settings.RowCount > 0 ? settings.RowCount : template.DefaultRowCount;
        _rowLabelsText = string.Join(Environment.NewLine, settings.RowLabels);
        _blankRows = settings.BlankRows;

        Columns.Clear();
        var columns = settings.Columns.Count > 0 ? settings.Columns : template.Columns;
        foreach (var column in columns)
            Columns.Add(new FormColumnViewModel(column, Rebuild));

        // 这些字段由代码直接赋值，必须手动通知界面。
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SpanCount));
        OnPropertyChanged(nameof(SpanStart));
        OnPropertyChanged(nameof(SpanStepDays));
        OnPropertyChanged(nameof(SkipWeekends));
        OnPropertyChanged(nameof(RowCount));
        OnPropertyChanged(nameof(RowLabelsText));
        OnPropertyChanged(nameof(BlankRows));
    }

    private FormTemplateSettings CurrentSettings() => new()
    {
        Title = string.IsNullOrWhiteSpace(Title) ? null : Title.Trim(),
        Columns = Columns.Select(column => column.ToColumn()).ToArray(),
        SpanCount = ToInt(SpanCount, _selectedTemplate.DefaultSpanCount),
        SpanStart = SpanStart is { } start
            ? DateOnly.FromDateTime(start.DateTime)
            : _today(),
        SpanStepDays = ToInt(SpanStepDays, 1),
        SkipWeekends = SkipWeekends,
        RowCount = ToInt(RowCount, _selectedTemplate.DefaultRowCount),
        RowLabels = SplitLines(RowLabelsText),
        BlankRows = ToInt(BlankRows, 0),
    };

    private void SaveCurrentSettings() => _settings[_selectedTemplate.Id] = CurrentSettings();

    private static int ToInt(decimal? value, int fallback) =>
        value is null ? fallback : (int)Math.Round(value.Value);

    private static string[] SplitLines(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? Array.Empty<string>()
            : text.Replace("\r\n", "\n").Replace('\r', '\n')
                .Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();

    // ----------------------------- 表格与预览 -----------------------------

    public FormSheet? Sheet => _sheet;

    public FormPdfPlan? Plan => _plan;

    public bool CanExport => _sheet is not null && _plan is not null;

    public bool HasSheet => _sheet is not null;

    /// <summary>当前表格排不出来时的原因（例如还没有名单）；排得出来时为 null。</summary>
    public string? PreviewError { get; private set; }

    private byte[]? _previewPng;

    public byte[]? PreviewPng
    {
        get => _previewPng;
        private set
        {
            if (SetProperty(ref _previewPng, value)) OnPropertyChanged(nameof(HasPreview));
        }
    }

    public bool HasPreview => _previewPng is not null;

    private bool _isRendering;

    public bool IsRendering
    {
        get => _isRendering;
        private set => SetProperty(ref _isRendering, value);
    }

    private int _previewPageIndex;

    public int PreviewPageIndex
    {
        get => _previewPageIndex;
        set
        {
            var max = _plan is null ? 0 : _plan.PageCount - 1;
            var clamped = Math.Clamp(value, 0, Math.Max(0, max));
            if (SetProperty(ref _previewPageIndex, clamped))
            {
                OnPropertyChanged(nameof(PreviewPageLabel));
                PreviewInvalidated?.Invoke();
            }
        }
    }

    public string PreviewPageLabel => _plan is null
        ? "—"
        : $"第 {_previewPageIndex + 1} / {_plan.PageCount} 页";

    public bool CanTurnPage => _plan is not null && _plan.PageCount > 1;

    public string SheetSummary => _sheet is null || _plan is null
        ? "尚未生成表格"
        : $"{_sheet.RowCount} 行 × {_sheet.ColumnCount} 列 · {_plan.Describe()}";

    /// <summary>预览视口尺寸（DIP），由窗口在 SizeChanged 时写入。0 表示还不知道。</summary>
    public double ViewportWidth { get; set; }

    public double ViewportHeight { get; set; }

    private double _previewZoom;

    /// <summary>0 = 适应窗口；否则为相对原始尺寸的倍率。</summary>
    public double PreviewZoom
    {
        get => _previewZoom;
        set
        {
            if (!SetProperty(ref _previewZoom, value)) return;
            OnPropertyChanged(nameof(ZoomText));
            NotifyPreviewSize();
            PreviewInvalidated?.Invoke();
        }
    }

    /// <summary>缩放读数。适应窗口时为空——旁边就是「适应」按钮，不该再并排写一遍。</summary>
    public string ZoomText => _previewZoom <= 0
        ? string.Empty
        : (_previewZoom * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

    public double PreviewDisplayWidth => _plan is null ? 0 : _plan.PageWidthPt * DipPerPoint * EffectiveZoom();

    public double PreviewDisplayHeight => _plan is null ? 0 : _plan.PageHeightPt * DipPerPoint * EffectiveZoom();

    private double EffectiveZoom()
    {
        if (_previewZoom > 0) return _previewZoom;
        if (_plan is null || ViewportWidth <= 0 || ViewportHeight <= 0) return 1;

        var fit = Math.Min(
            (ViewportWidth - 48) / (_plan.PageWidthPt * DipPerPoint),
            (ViewportHeight - 48) / (_plan.PageHeightPt * DipPerPoint));
        return Math.Clamp(fit, 0.2, 3);
    }

    /// <summary>
    /// 预览图的像素密度：让位图宽度略高于显示宽度即可，不按打印清晰度渲染——
    /// 打印那份由导出按 200 DPI 重新画。
    /// </summary>
    public double PreviewRenderScale
    {
        get
        {
            if (_plan is null) return 1;
            var scale = PreviewDisplayWidth * 72d / (96d * _plan.PageWidthPt);
            return Math.Clamp(scale, 0.25, 1.25);
        }
    }

    /// <summary>
    /// 窗口把预览视口的实际尺寸报进来。「适应」模式下缩放会跟着变，
    /// 变了才请求重新渲染——尺寸没变时不发事件，避免布局与渲染互相触发。
    /// </summary>
    public void SetViewport(double width, double height)
    {
        if (width <= 0 || height <= 0) return;

        var before = EffectiveZoom();
        ViewportWidth = width;
        ViewportHeight = height;
        if (Math.Abs(EffectiveZoom() - before) < 0.0005) return;

        NotifyPreviewSize();
        PreviewInvalidated?.Invoke();
    }

    public void NotifyPreviewSize()
    {
        OnPropertyChanged(nameof(PreviewDisplayWidth));
        OnPropertyChanged(nameof(PreviewDisplayHeight));
        OnPropertyChanged(nameof(PreviewRenderScale));
    }

    /// <summary>
    /// 按当前模板、设置与名单重建表格与分页。排不出来（缺名单、参数越界）时
    /// 清空表格并把原因写进 <see cref="PreviewError"/>，绝不悄悄产出一张空表。
    /// 缺名单是预期状态：给中性提示；参数越界才是错误，状态栏标红。
    /// </summary>
    public void Rebuild()
    {
        SaveCurrentSettings();
        _revision++;

        if (FormSheetBuilder.RequiresRoster(_selectedTemplate, _roster))
        {
            _sheet = null;
            _plan = null;
            PreviewError = FormSheetBuilder.RosterRequiredMessage;
            SetStatus(FormSheetBuilder.RosterRequiredMessage);
        }
        else
        {
            try
            {
                var sheet = FormSheetBuilder.Build(_selectedTemplate, CurrentSettings(), _roster, _today());
                var plan = FormPdfRenderer.Plan(sheet);
                _sheet = sheet;
                _plan = plan;
                PreviewError = null;

                if (_previewPageIndex >= plan.PageCount) _previewPageIndex = plan.PageCount - 1;
                SetStatus($"已生成「{sheet.Title}」· {sheet.RowCount} 行 × {sheet.ColumnCount} 列 · {plan.Describe()}");
            }
            catch (FormLedgerException ex)
            {
                var reason = ErrorText.Describe(ex, "生成表格");
                _sheet = null;
                _plan = null;
                PreviewError = reason;
                SetStatus(reason, error: true);
            }
        }

        // 上一张预览图留到新图渲染好再换，避免每敲一个字预览就闪一下；
        // 只有排不出表格时才清空，免得留着一张与当前设置无关的旧图。
        if (_sheet is null) PreviewPng = null;
        NotifySheetChanged();
        Persist();
        PreviewInvalidated?.Invoke();
    }

    private void NotifySheetChanged()
    {
        OnPropertyChanged(nameof(Sheet));
        OnPropertyChanged(nameof(Plan));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(HasSheet));
        OnPropertyChanged(nameof(PreviewError));
        OnPropertyChanged(nameof(PreviewPageLabel));
        OnPropertyChanged(nameof(CanTurnPage));
        OnPropertyChanged(nameof(SheetSummary));
        NotifyPreviewSize();
    }

    /// <summary>在后台线程渲染当前页预览；期间表格又变了就丢弃这次结果。</summary>
    public async Task RenderPreviewAsync()
    {
        var sheet = _sheet;
        var plan = _plan;
        if (sheet is null || plan is null)
        {
            PreviewPng = null;
            return;
        }

        var page = Math.Clamp(_previewPageIndex, 0, plan.PageCount - 1);
        var revision = _revision;
        var scale = PreviewRenderScale;
        IsRendering = true;

        try
        {
            var png = await Task.Run(() => FormPdfRenderer.RenderPagePng(sheet, plan, page, scale))
                .ConfigureAwait(true);
            if (revision != _revision) return;
            PreviewPng = png;
        }
        catch (FormLedgerException ex)
        {
            if (revision != _revision) return;
            var reason = ErrorText.Describe(ex, "生成预览");
            PreviewPng = null;
            PreviewError = reason;
            OnPropertyChanged(nameof(PreviewError));
        }
        catch (Exception)
        {
            if (revision != _revision) return;
            PreviewPng = null;
        }
        finally
        {
            if (revision == _revision) IsRendering = false;
        }
    }

    // ----------------------------- 导出 -----------------------------

    private bool _isBusy;

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    /// <summary>导出不得覆盖导入的名单文件：UI 的保存框可能漏判，Core 里还会再挡一次。</summary>
    private IEnumerable<string>? ProtectedSources() =>
        string.IsNullOrWhiteSpace(_roster.SourcePath) ? null : new[] { _roster.SourcePath! };

    /// <summary>两个导出方法都不写状态栏：它们在后台线程里跑，状态由窗口回到 UI 线程后再写。</summary>
    public string ExportXlsx(string path)
    {
        var sheet = RequireSheet();
        FormExcelExporter.Export(sheet, path, ProtectedSources());
        return Path.GetFullPath(path);
    }

    public string ExportPdf(string path)
    {
        var sheet = RequireSheet();
        return FormPdfRenderer.Export(sheet, path, ProtectedSources());
    }

    public void ZoomIn() => PreviewZoom = Math.Clamp((PreviewZoom > 0 ? PreviewZoom : EffectiveZoom()) * 1.25, 0.2, 3);

    public void ZoomOut() => PreviewZoom = Math.Clamp((PreviewZoom > 0 ? PreviewZoom : EffectiveZoom()) / 1.25, 0.2, 3);

    public void ZoomFit() => PreviewZoom = 0;

    private FormSheet RequireSheet() =>
        _sheet ?? throw new FormLedgerException(PreviewError ?? "现在还没有可导出的表格。");

    public string SuggestedFileName(string extension)
    {
        var title = _sheet?.Title ?? _selectedTemplate.Name;
        foreach (var invalid in Path.GetInvalidFileNameChars())
            title = title.Replace(invalid, '-');
        title = title.Trim().TrimEnd('.');
        if (title.Length == 0) title = _selectedTemplate.Name;
        return title + extension;
    }

    // ----------------------------- 状态 -----------------------------

    private string _statusText = string.Empty;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private bool _statusIsError;

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    /// <summary>工作区没存上时的原因；存上了为 null。界面必须显示它，不能静默丢数据。</summary>
    public string? SaveError { get; private set; }

    public bool HasSaveError => SaveError is not null;

    public void SetStatus(string text, bool error = false)
    {
        StatusText = text;
        StatusIsError = error;
    }

    private void Persist()
    {
        var workspace = new FormWorkspace(
            FormWorkspace.CurrentSchemaVersion,
            _roster.ClassName,
            _roster.SourcePath,
            _roster.Students,
            _selectedTemplate.Id,
            new Dictionary<string, FormTemplateSettings>(_settings, StringComparer.Ordinal),
            DateTimeOffset.Now)
        {
            LinkedRoster = _rosterLink,
        };

        var saved = _store.Save(workspace);
        var error = saved ? null : _store.LastError ?? "保存工作区失败。";
        if (SaveError != error)
        {
            SaveError = error;
            OnPropertyChanged(nameof(SaveError));
            OnPropertyChanged(nameof(HasSaveError));
        }
    }

    /// <summary>走查取证用的一行状态。ready 表示表格排出来了，hint 表示当前只有中性提示。</summary>
    public string DescribeState() =>
        $"templates={Templates.Count}; selected={_selectedTemplate.Id}; students={StudentCount}; " +
        $"rows={_sheet?.RowCount ?? 0}; columns={_sheet?.ColumnCount ?? 0}; " +
        $"pages={_plan?.PageCount ?? 0}; preview={HasPreview}; ready={HasSheet}; " +
        $"hint={PreviewError is not null}; statusError={StatusIsError}";
}
