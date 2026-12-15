using System.Collections.ObjectModel;
using Avalonia.Media;
using ClosedXML.Excel;
using CommunityToolkit.Mvvm.ComponentModel;
using MeetRoster.Core.Export;
using MeetRoster.Core.Import;
using MeetRoster.Core.Models;
using MeetRoster.Core.Scheduling;
using TeachCraft.Shared;

namespace MeetRoster.App;

public sealed partial class MeetRosterViewModel : ObservableObject
{
    private static readonly IBrush SuccessBrush = MeetRosterPalette.Success;
    private static readonly IBrush NeutralBrush = MeetRosterPalette.Neutral;
    private static readonly IBrush ErrorBrush = MeetRosterPalette.Error;

    private MeetProject _project = new();
    private readonly Dictionary<string, List<RegistrationIssue>> _importIssues = new(StringComparer.Ordinal);

    /// <summary>名单导入的状况/失败原因存这个键：与班级无关，任何选中班级下都显示。</summary>
    private const string RosterIssueKey = "__roster__";
    private readonly List<RosterEntry> _roster = [];
    private bool _isDemo = true;
    private bool _scheduleImported;
    private string _scheduleFilterKey = "all";

    public MeetProject Project => _project;

    /// <summary>当前载入的是合成示例数据；首次真实导入会整体替换示例班。</summary>
    public bool IsDemo => _isDemo;

    public ObservableCollection<ClassItemViewModel> AllClasses { get; } = [];
    public ObservableCollection<ClassItemViewModel> VisibleClasses { get; } = [];
    public ObservableCollection<EventStatItem> EventStats { get; } = [];
    public ObservableCollection<ValidationIssueItem> ValidationIssues { get; } = [];
    public ObservableCollection<ValidationIssueItem> ImportNotices { get; } = [];
    public ObservableCollection<ScheduleDayItemViewModel> ScheduleDays { get; } = [];
    public ObservableCollection<ScheduleCategoryItemViewModel> ScheduleCategories { get; } = [];
    public ObservableCollection<ScheduleCategoryStatItem> ScheduleBreakdown { get; } = [];
    public ObservableCollection<ScheduleGroupViewModel> ScheduleGroups { get; } = [];

    public IReadOnlyList<string> IndividualEventNames => MeetCatalog.IndividualEvents;
    public IReadOnlyList<string> TeamEventNames => MeetCatalog.TeamEvents;

    public string ProjectTitle => _project.Title;
    public string ProjectMeta => _isDemo
        ? "示例数据 · 预览"
        : !HasAnyData
            ? "尚未导入数据"
            : HasRegistrationData
                ? _project.Days.Count > 0 ? "已导入报名与赛程" : "已导入报名表"
                : "已导入赛程";
    public string ProjectNote => _project.Note;
    public string DataModeHint => _isDemo
        ? "示例数据 · 报名与赛程预览"
        : HasAnyData
            ? "导入数据 · 本机处理"
            : "本机处理 · 尚未导入";
    public string RegistrationBadge => _isDemo
        ? "示例数据"
        : HasRegistrationData
            ? "已导入"
            : "待导入";
    public string DataSourceHint => _isDemo
        ? "名单来自合成示例，可随意点选与修改。"
        : !HasRegistrationData
            ? "从右上角导入班级报名表开始；文件仅在本机处理。"
            : "导入的数据仅在本机处理。";

    public bool HasAnyData => AllClasses.Count > 0 || _project.Days.Count > 0;
    public bool HasRegistrationData => _isDemo ||
                                      AllClasses.Any(c =>
                                          !string.IsNullOrWhiteSpace(c.Source.SourcePath) ||
                                          c.AthleteCount > 0);
    public bool ShowValidationPanel => HasSelectedClass && HasRegistrationData;
    public bool HasImportNotices => ImportNotices.Count > 0;
    public string ImportNoticeSummary => $"导入提示（{ImportNotices.Count} 条）";
    public bool HasValidationIssues => ValidationIssues.Count > 0;
    public string ValidationOkText => "没有发现超限、重复或性别不符的项目。";
    public bool CanExport => !IsBusy && AllClasses.Any(c =>
        !string.IsNullOrWhiteSpace(c.Source.SourcePath));

    /// <summary>导出参赛手册：有班级就能导出（秩序册导入的工程没有逐班原文件，但名单齐全）。</summary>
    public bool CanExportHandBook => !IsBusy && AllClasses.Count > 0;

    /// <summary>是否有未保存的改动（任何名单/单位信息编辑都会置位）。</summary>
    [ObservableProperty] private bool _isDirty;

    public bool CanSave => IsDirty && !IsBusy && AllClasses.Any(c =>
        !string.IsNullOrWhiteSpace(c.Source.SourcePath));

    public string ClassCountLabel => $"{AllClasses.Count:00}";
    public string AthleteTotalLabel => AllClasses.Sum(c => c.AthleteCount).ToString("00");
    public string EntryTotalLabel => AllClasses.Sum(c => c.EntryTotal).ToString("00");

    public string RegistrationSummary => !HasRegistrationData
        ? "尚未导入报名表"
        : $"{AllClasses.Count} 个班 · {AllClasses.Sum(c => c.AthleteCount)} 名运动员 · {AllClasses.Sum(c => c.EntryTotal)} 项次";

    public string RegistrationTabMeta => !HasRegistrationData
        ? "待导入"
        : $"{AllClasses.Count} 班 · {AllClasses.Sum(c => c.AthleteCount)} 人";

    public string ScheduleTabMeta => _project.Days.Count == 0
        ? "待导入"
        : $"{_project.Days.Count} 天 · {_project.Days.Sum(d => d.Slots.Count)} 项";

    public string ScheduleBadge => _project.Days.Count == 0
        ? "未导入"
        : _scheduleImported
            ? "往届赛程"
            : "示例排程";

    public bool HasScheduleDays => _project.Days.Count > 0;

    public string ScheduleEmptyTitle => _project.Days.Count == 0
        ? "尚未导入赛程"
        : "没有符合条件的项目";

    public string ScheduleTotalDaysLabel => _project.Days.Count.ToString("00");
    public string ScheduleTotalSlotsLabel => _project.Days.Sum(d => d.Slots.Count).ToString("00");

    /// <summary>左侧「赛程日期」徽标：只数真实比赛日，不含合成的「全部」项。</summary>
    public string ScheduleDayCountLabel => _project.Days.Count.ToString("00");

    /// <summary>右侧分类统计标题：单日说「今日项目」，「全部」说「全部项目」。</summary>
    public string ScheduleBreakdownTitle =>
        SelectedDay?.IsAllDays == true ? "全部项目" : "今日项目";
    public string ScheduleTotalEntriesLabel => _project.Days.Sum(d => d.Slots.Sum(s => s.Entries.Count)).ToString();
    public string ScheduleClassCountLabel => AllClasses.Count.ToString("00");
    public string ClassCountText => AllClasses.Count.ToString();

    public string ClassListSummary => string.IsNullOrWhiteSpace(ClassSearchText)
        ? $"共 {AllClasses.Count} 个参赛班级"
        : $"筛选出 {VisibleClasses.Count} 个班级";

    public bool HasVisibleClasses => VisibleClasses.Count > 0;

    public bool HasSelectedClass => SelectedClass is not null;

    public string SelectedClassFooter => SelectedClass is null
        ? "请先导入班级报名表"
        : $"共 {SelectedClass.RowCount} 行 · {SelectedClass.MaleCount} 男 · {SelectedClass.FemaleCount} 女 · {SelectedClass.EntryTotal} 项次";

    public string ValidationSummary => ValidationIssues.Count == 0
        ? "结构完整"
        : $"{ValidationIssues.Count(i => i.IsError)} 项需处理";

    [ObservableProperty] private string _classSearchText = string.Empty;
    [ObservableProperty] private ClassItemViewModel? _selectedClass;
    [ObservableProperty] private string _statusText = "尚未导入数据 · 从右上角开始";
    [ObservableProperty] private string _statusDetail = "尚未导入数据 · 从右上角开始";
    [ObservableProperty] private IBrush _statusBrush = NeutralBrush;
    [ObservableProperty] private bool _isBusy;

    /// <summary>
    /// 忙碌提示的标题 / 副标题。长任务（整本秩序册、全年级导出）会持续几秒，
    /// 没有可见反馈时老师会以为程序卡死并强关；遮罩要写清在做什么、大概要多久。
    /// </summary>
    [ObservableProperty] private string _busyTitle = "正在处理…";
    [ObservableProperty] private string _busyDetail = "文件只在本机解析，不会上传。";

    /// <summary>超过这个时长才弹遮罩：几百毫秒的小文件不该闪一下。</summary>
    private static readonly TimeSpan BusyOverlayDelay = TimeSpan.FromMilliseconds(400);

    private CancellationTokenSource? _busyCts;

    [ObservableProperty] private bool _showBusyOverlay;

    /// <summary>遮罩上的「取消」是否已经点过：点过就置灰，避免重复点。</summary>
    [ObservableProperty] private bool _cancelRequested;

    /// <summary>
    /// 开始一段可能较长的操作：先占住 IsBusy，400ms 后仍未结束才把遮罩亮出来。
    /// 返回的令牌交给长任务；<see cref="EndBusy"/> 负责收尾。
    /// </summary>
    private CancellationToken BeginBusy(string title, string detail)
    {
        BusyTitle = title;
        BusyDetail = detail;
        IsBusy = true;
        CancelRequested = false;

        _busyCts?.Cancel();
        var cts = new CancellationTokenSource();
        _busyCts = cts;

        _ = Task.Delay(BusyOverlayDelay, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!cts.IsCancellationRequested) ShowBusyOverlay = true;
            });
        }, TaskScheduler.Default);

        return cts.Token;
    }

    /// <summary>
    /// 忙碌遮罩上的「取消」入口（审计 P2-9）。旧实现遮罩只有一句「处理期间请勿关闭窗口」，
    /// 选错文件只能等完或强关——而强关正是那句注释自己承认会丢正在写出的文件。
    /// 长任务在各自的检查点停下：导入 / 导出在下一个文件或下一页之前，秩序册在下一个班块之前。
    /// </summary>
    public void CancelBusy()
    {
        var cts = _busyCts;
        if (cts is null || cts.IsCancellationRequested) return;
        CancelRequested = true;
        BusyDetail = "正在取消…当前这一步完成后停止。";
        cts.Cancel();
    }

    private void EndBusy()
    {
        _busyCts?.Cancel();
        _busyCts = null;
        ShowBusyOverlay = false;
        CancelRequested = false;
        IsBusy = false;
    }

    [ObservableProperty] private bool _isRegistrationView = true;

    /// <summary>窄窗口下收起右侧概览，把宽度让给报名表（1120 最小尺寸时尤其重要）。</summary>
    [ObservableProperty] private bool _isCompact;
    public double OverviewWidth => IsCompact ? 0 : 284;
    public bool ShowOverview => !IsCompact;
    [ObservableProperty] private ScheduleDayItemViewModel? _selectedDay;
    [ObservableProperty] private string _scheduleDayTitle = string.Empty;
    [ObservableProperty] private string _scheduleDaySummary = string.Empty;
    [ObservableProperty] private string _scheduleEmptyText = string.Empty;
    [ObservableProperty] private bool _hasScheduleSlots;
    [ObservableProperty] private ClassItemViewModel? _scheduleHighlightClass;
    [ObservableProperty] private string _scheduleSourceName = "示例排程";
    [ObservableProperty] private string _scheduleHighlightSummary = "未选择高亮班级";
    [ObservableProperty] private bool _hasScheduleHighlight;

    /// <summary>赛程只看该班：勾上后隐藏其他班级的条目，只留选中班级的选手。</summary>
    [ObservableProperty] private bool _onlyHighlightedClassEntries;

    public bool IsScheduleView => !IsRegistrationView;

    public MeetRosterViewModel()
    {
        var empty = new MeetProject
        {
            Title = "运动会报名",
            Venue = "田径场",
            Note = "导入班级报名表开始；每班每个单项最多男女各报 2 人，每人限报 2 个单项；团体项目最多报 3 项。",
        };
        LoadProject(empty, isDemo: false, scheduleImported: false);
    }

    /// <summary>仅用于设计走查与截图；正常使用不会自动载入示例数据。</summary>
    public void LoadDemoData()
    {
        LoadProject(MeetSamples.CreateDemo(), isDemo: true, scheduleImported: false);
        SetStatus("已载入合成示例数据 · 仅用于界面走查");
    }

    /// <summary>班级搜索是否已排入一次筛选；连续输入只做最后一次（Plan ⑥ / P1-13）。</summary>
    private bool _classFilterQueued;

    partial void OnClassSearchTextChanged(string value)
    {
        // 输入路径防抖：筛选本身很轻，但重建 VisibleClasses 可能连带重置选中班级。
        if (_classFilterQueued) return;
        _classFilterQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _classFilterQueued = false;
            ApplyClassFilter();
            OnPropertyChanged(nameof(ClassListSummary));
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanExportHandBook));
    }

    partial void OnIsDirtyChanged(bool value) => OnPropertyChanged(nameof(CanSave));

    partial void OnIsCompactChanged(bool value)
    {
        OnPropertyChanged(nameof(OverviewWidth));
        OnPropertyChanged(nameof(ShowOverview));
    }

    partial void OnSelectedClassChanged(ClassItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedClass));
        OnPropertyChanged(nameof(SelectedClassFooter));
        OnPropertyChanged(nameof(ShowValidationPanel));
        RebuildEventStats();
        RebuildValidationIssues();
        RebuildImportNotices();

        if (value is not null && IsRegistrationView)
            SetStatus($"正在查看 {value.Name} 的报名表");
    }

    partial void OnIsRegistrationViewChanged(bool value) =>
        OnPropertyChanged(nameof(IsScheduleView));

    partial void OnSelectedDayChanged(ScheduleDayItemViewModel? value)
    {
        if (value is null) return;

        foreach (var day in ScheduleDays)
            day.IsSelected = ReferenceEquals(day, value);

        RefreshScheduleCategories();
        RefreshSchedule();
        RefreshScheduleSummary();
        OnPropertyChanged(nameof(ScheduleBreakdownTitle));
    }

    partial void OnScheduleHighlightClassChanged(ClassItemViewModel? value)
    {
        HasScheduleHighlight = value is not null;
        if (value is null) OnlyHighlightedClassEntries = false;
        OnPropertyChanged(nameof(CanOnlyShowClass));
        RefreshHighlightSummary();

        // 「仅显示该班」要增删条目，必须重建；
        // 但如果只是换高亮班级（条目集合不变），就地改颜色即可——
        // 重建整棵树在 2000+ 条目上是整屏重画，而老师只是想看另一个班。
        if (OnlyHighlightedClassEntries) RefreshSchedule();
        else ApplyHighlightInPlace(value?.Name);
    }

    /// <summary>
    /// 就地切换高亮：遍历已有的赛程 VM，逐个 <c>ApplyHighlight</c>。
    /// 不增删任何条目，因此集合与展开状态都保持原样。
    /// <para>
    /// 时段级派生状态（卡片底色 <c>HasClassHighlight</c>、「N 条高亮」标签）也必须在
    /// 这里一并更新——它们原先只在构造时算一次，只改条目会让卡片底色停在旧班级上。
    /// </para>
    /// </summary>
    private void ApplyHighlightInPlace(string? highlightName)
    {
        foreach (var group in ScheduleGroups)
        {
            foreach (var slot in group.Slots)
                slot.ApplyHighlight(highlightName);
        }
    }

    partial void OnOnlyHighlightedClassEntriesChanged(bool value)
    {
        RefreshHighlightSummary();
        RefreshSchedule();
    }

    /// <summary>只有选中了班级才谈得上「仅显示该班」。</summary>
    public bool CanOnlyShowClass => ScheduleHighlightClass is not null;

    public void SelectSection(string section)
    {
        var showSchedule = string.Equals(section, "schedule", StringComparison.Ordinal);
        IsRegistrationView = !showSchedule;

        if (showSchedule)
        {
            if (!_scheduleImported && _project.Days.Count > 0)
            {
                MeetScheduleBuilder.RefreshEntries(_project);
                foreach (var day in ScheduleDays)
                    day.RefreshMeta();
            }

            RefreshScheduleCategories();
            RefreshSchedule();
            RefreshScheduleSummary();
            SetStatus(ScheduleSourceName + " · 赛程浏览");
            return;
        }

        SetStatus(SelectedClass is null ? "尚未导入报名表" : $"正在查看 {SelectedClass.Name} 的报名表");
    }

    public void SelectDay(ScheduleDayItemViewModel day)
    {
        SelectedDay = day;
        SetStatus(day.IsAllDays
            ? $"全部比赛日 · {day.Source.Slots.Count} 个项目"
            : $"{day.Name} · {day.DateText} 的赛程");
    }

    public void SelectScheduleCategory(ScheduleCategoryItemViewModel category)
    {
        _scheduleFilterKey = category.Key;

        foreach (var item in ScheduleCategories)
            item.IsActive = item.Key == category.Key;

        RefreshSchedule();
        SetStatus($"赛程筛选 · {category.Name}");
    }

    public void ClearScheduleHighlight()
    {
        ScheduleHighlightClass = null;
        SetStatus("已清除班级高亮");
    }

    public void AddAthlete()
    {
        if (SelectedClass is null)
        {
            SetStatus("先导入或选择一个班级，再添加运动员");
            return;
        }

        // 末尾已经有空白行时不再叠加，避免连点生成一串空行。
        var last = SelectedClass.Athletes.LastOrDefault();
        if (last is not null && string.IsNullOrWhiteSpace(last.Name) &&
            string.IsNullOrWhiteSpace(last.RawEvent(AthleteRowViewModel.SlotTeam1)) &&
            string.IsNullOrWhiteSpace(last.RawEvent(AthleteRowViewModel.SlotIndividual1)))
        {
            SetStatus("末尾已有一行空白，直接填写即可");
            return;
        }

        SelectedClass.AddAthlete();
        OnPropertyChanged(nameof(SelectedClassFooter));
        SetStatus($"已为 {SelectedClass.Name} 添加一行"
                  + (HasRoster ? string.Empty : "（导入名单后可点「添加运动员」从名单挑选）"));
    }

    public void RemoveAthlete(AthleteRowViewModel row)
    {
        if (SelectedClass is null) return;
        SelectedClass.RemoveAthlete(row);
        OnPropertyChanged(nameof(SelectedClassFooter));
        SetStatus($"已从 {SelectedClass.Name} 移除 1 行");
    }

    public async Task ImportRegistrationFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;

        var token = BeginBusy($"正在导入 {paths.Count} 份报名表…", "逐个读取 Excel 模板，文件只在本机解析。");
        SetStatus($"正在导入 {paths.Count} 份报名表…");
        try
        {

            var errors = new List<string>();
            var results = new List<RegistrationImportResult>();
            await Task.Run(() =>
            {
                // 并行导入（Plan 4.1）：ClosedXML 载入占大头，限流并发 + (index, result) 按原文件顺序回填，
                // 保住"同批次同名班级取最后一份"的既有语义。
                var resultsBag = new System.Collections.Concurrent.ConcurrentBag<(int Index, RegistrationImportResult Result)>();
                var errorBag = new System.Collections.Concurrent.ConcurrentBag<(int Index, string Error)>();
                Parallel.ForEach(Enumerable.Range(0, paths.Count),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Environment.ProcessorCount,
                        CancellationToken = token,
                    },
                    i =>
                    {
                        try
                        {
                            resultsBag.Add((i, RegistrationWorkbookImporter.Import(paths[i])));
                        }
                        catch (OperationCanceledException)
                        {
                            // 取消不是「这一份读失败」：交给外层统一收口，不能被记进逐份失败原因。
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // ErrorText 透传业务校验的中文消息，意外异常也给可执行的中文提示。
                            var reason = ErrorText.Describe(ex, "读取报名表");
                            errorBag.Add((i, $"{Path.GetFileName(paths[i])}：{reason}"));
                        }
                    });
                results.AddRange(resultsBag.OrderBy(t => t.Index).Select(t => t.Result));
                errors.AddRange(errorBag.OrderBy(t => t.Index).Select(t => t.Error));
            }, token);

            if (results.Count == 0)
            {
                // 全部失败是最痛的一种：老师选的 30 份一份都没读进来，逐份原因必须留在
                // 看得见的地方，而不是只闪在 560px 宽的状态栏里（审计 P3-16）。
                // 与下方「部分成功」分支共用同一个面板槽位与重建入口。
                var failureReason = errors.FirstOrDefault() ?? "没有可读取的文件";
                _importIssues[RosterIssueKey] = errors.Count > 0
                    ? errors.Select(e => new RegistrationIssue(e, true)).ToList()
                    : [new RegistrationIssue("没有可读取的文件。", true)];
                RebuildImportNotices();
                SetStatus("报名表导入失败：" + failureReason, true);
                return;
            }

            var duplicates = results
                .GroupBy(r => r.Class.Name, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();

            var imported = results
                .GroupBy(r => r.Class.Name, StringComparer.Ordinal)
                .Select(g => g.Last())
                .ToList();

            _importIssues.Clear();
            foreach (var result in imported)
            {
                _importIssues[result.Class.Name] = result.Issues.ToList();
            }

            var project = new MeetProject
            {
                Title = results.Select(r => r.Title).FirstOrDefault(t => t.Length > 0) ?? "运动会报名",
                Venue = _isDemo ? "田径场" : _project.Venue,
                Note = _isDemo
                    ? "每班每个单项最多男女各报 2 人，每人限报 2 个单项；团体项目最多报 3 项。"
                    : _project.Note,
                // 报名表工程没有单一原工作簿，「原表高亮」会如实提示改用软件整理样式。
                SourcePath = _isDemo ? null : _project.SourcePath,
            };

            // 合并导入：同名班整体替换、旧班原样保留、新班按导入顺序追加。
            // 示例数据模式除外——首次导入把示例班整体换掉。
            if (!_isDemo)
            {
                var importedByName = imported.ToDictionary(r => r.Class.Name, r => r, StringComparer.Ordinal);
                var added = new HashSet<string>(StringComparer.Ordinal);
                foreach (var existing in _project.Classes)
                {
                    if (importedByName.TryGetValue(existing.Name, out var replacement))
                    {
                        project.Classes.Add(replacement.Class);
                        added.Add(existing.Name);
                    }
                    else
                    {
                        project.Classes.Add(existing);
                    }
                }

                foreach (var result in imported)
                {
                    if (added.Contains(result.Class.Name)) continue;
                    project.Classes.Add(result.Class);
                }
            }
            else
            {
                foreach (var result in imported)
                    project.Classes.Add(result.Class);
            }

            if (!_isDemo)
            {
                foreach (var day in _project.Days)
                    project.Days.Add(day);
            }

            LoadProject(project, isDemo: false, scheduleImported: !_isDemo && _scheduleImported,
                preferredClassName: imported[0].Class.Name);
            if (project.Days.Count == 0) _scheduleImported = false;

            // 报名表接管了工程：秩序册来源不再代表当前数据，导出时也就不该再拿它挡路径。
            _orderBookSources.Clear();

            // 报名表里有团体项目勾选，赛程里那些「4x100 接力队」占位可以换成真实队员。
            // 只补团体条目，不整表重算——秩序册带来的组次 / 道次必须保留。
            var refreshedTeams = 0;
            if (_project.Days.Count > 0)
            {
                refreshedTeams = MeetScheduleBuilder.ApplyTeamMembers(_project);
                foreach (var day in ScheduleDays)
                    day.RefreshMeta();
                RefreshSchedule();
            }

            IsDirty = false;
            var issueCount = imported.Sum(r => r.Issues.Count(i => i.IsError));
            var message = $"已导入 {imported.Count} 个班 · {imported.Sum(r => r.Class.Athletes.Count)} 名运动员";
            if (issueCount > 0) message += $" · {issueCount} 项违规";
            if (duplicates.Count > 0) message += $" · {duplicates.Count} 个同名班（取最后一份）";
            if (refreshedTeams > 0) message += $" · 赛程已补上 {refreshedTeams} 条团体队员";
            if (errors.Count > 0) message += $" · {errors.Count} 份失败";

            var detail = errors.Count > 0
                ? string.Join(Environment.NewLine, errors)
                : string.Empty;

            // 逐份失败原因进「导入提示」面板：与名单导入的处理一致。
            // 状态栏只有 560px 宽、明细藏在悬浮提示里，老师根本不会悬停（P3-17）。
            if (errors.Count > 0)
            {
                _importIssues[RosterIssueKey] =
                    errors.Select(e => new RegistrationIssue(e, true)).ToList();
                RebuildImportNotices();
            }

            SetStatus(message, errors.Count > 0, detail, success: errors.Count == 0);
    
        }
        catch (OperationCanceledException)
        {
            // 取消发生在合并之前：当前工程一个字节都没改。
            SetStatus("已取消导入报名表，当前数据未改动。");
        }
        finally
        {
            EndBusy();
        }
}

    /// <summary>
    /// 导入秩序册（一份工作簿里同时有代表队名单、竞赛日程与项目分组表）。
    /// 与逐班导入报名表互斥：秩序册自带全校名单，直接整体替换当前工程。
    /// </summary>
    public Task ImportOrderBookAsync(string path) =>
        ImportOrderBookCoreAsync(path, token => OrderBookImporter.Import(path, token));

    /// <summary>
    /// 用一份**已经打开**的工作簿导入秩序册。顶栏「导入秩序册」先用
    /// <see cref="OrderBookImporter.DetectKind(XLWorkbook)"/> 判断类型，再把同一个实例交到这里，
    /// 整份文件只解析一次。工作簿归调用方所有：这里只读，不释放。
    /// </summary>
    public Task ImportOrderBookAsync(string path, XLWorkbook workbook)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        return ImportOrderBookCoreAsync(path, token => OrderBookImporter.Import(path, workbook, token));
    }

    private async Task ImportOrderBookCoreAsync(
        string path, Func<CancellationToken, OrderBookImportResult> read)
    {
        var token = BeginBusy(
            "正在读取秩序册…", "整本秩序册要解析名单、日程与分组表，通常几秒；文件只在本机处理。");
        SetStatus("正在读取秩序册…");

        OrderBookImportResult result;
        try
        {
            result = await Task.Run(() => read(token), token);
        }
        catch (OperationCanceledException)
        {
            EndBusy();
            SetStatus("已取消读取秩序册，当前数据未改动。");
            return;
        }
        catch (InvalidDataException ex)
        {
            EndBusy();
            SetStatus(ErrorText.Describe(ex, "读取秩序册"), true);
            return;
        }
        catch (Exception ex)
        {
            EndBusy();
            SetStatus(ErrorText.Describe(ex, "读取秩序册"), true);
            return;
        }

        // 提示文案在 try 之前声明：finally 之后的 SetStatus 要用它，
        // 而重建阶段真的抛异常时 finally 已收掉遮罩，异常会照常上抛、这条 SetStatus 根本不会执行。
        var message = string.Empty;
        try
        {
            _importIssues.Clear();
            foreach (var meetClass in result.Project.Classes)
            {
                var issues = result.Issues
                    .Where(i => i.Message.Contains(meetClass.Name, StringComparison.Ordinal))
                    .ToList();
                if (issues.Count > 0) _importIssues[meetClass.Name] = issues;
            }

            _orderBookSources.Add(result.SourcePath!);
            ScheduleSourceName = result.HasSchedule
                ? DisplayFileName(path)
                : "未导入赛程";

            // 秩序册不点名团体项目队员。如果这份工程之前导入过报名表，就把那些勾选带过来，
            // 让赛程里显示真实上场的人，而不是「4x100 接力队」这种占位。
            var carried = CarryOverTeamMembers(result.Project);

            LoadProject(result.Project, isDemo: false, scheduleImported: result.HasSchedule,
                preferredClassName: SelectedClass?.Name);

            // 沿用过来的团体勾选要落到赛程条目上，否则界面上还是「4x100 接力队」占位。
            if (carried > 0 && _project.Days.Count > 0)
            {
                MeetScheduleBuilder.ApplyTeamMembers(_project);
                RefreshSchedule();
            }

            IsDirty = false;
            message = $"已导入秩序册 · {result.Project.Classes.Count} 个班 · {result.AthleteCount} 名运动员"
                      + (result.HasSchedule
                          ? $" · {result.Project.Days.Count} 天赛程"
                          : " · 没有找到竞赛日程");
            if (carried > 0) message += $" · 沿用报名表的 {carried} 条团体报名";
            var notices = result.Issues.Count(i => !i.IsError);
            if (notices > 0) message += $" · {notices} 条提醒";
        }
        finally
        {
            EndBusy();
        }
        SetStatus(message, success: true,
            detail: string.Join(Environment.NewLine, result.Issues.Select(i => i.Message)));
    }

    /// <summary>
    /// 把旧工程里（来自报名表的）团体项目勾选搬到新导入的班级上。
    /// 只按姓名匹配，匹配不到就跳过——宁可少认，也不把项目挂到错的人头上。
    /// 返回搬过来的运动员条目数。
    /// </summary>
    private int CarryOverTeamMembers(MeetProject project)
    {
        if (_project.Classes.Count == 0 || ReferenceEquals(_project, project)) return 0;

        var carried = 0;
        foreach (var meetClass in project.Classes)
        {
            var old = _project.Classes.FirstOrDefault(c =>
                string.Equals(c.Name, meetClass.Name, StringComparison.Ordinal));
            if (old is null) continue;

            // 班级层面的团体项目：并集，不覆盖秩序册已有的。
            foreach (var eventName in old.TeamEvents)
            {
                if (!meetClass.TeamEvents.Contains(eventName)) meetClass.TeamEvents.Add(eventName);
            }

            // 个人层面的团体勾选：按姓名对齐。
            var byName = old.Athletes
                .Where(a => !string.IsNullOrWhiteSpace(a.Name))
                .GroupBy(a => a.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var athlete in meetClass.Athletes)
            {
                if (!byName.TryGetValue(athlete.Name, out var previous)) continue;
                if (!HasTeamSlot(previous)) continue;

                athlete.TeamEvent1 = previous.TeamEvent1;
                athlete.TeamEvent2 = previous.TeamEvent2;
                athlete.TeamEvent3 = previous.TeamEvent3;
                carried++;
            }
        }

        return carried;
    }

    private static bool HasTeamSlot(Athlete athlete) =>
        !string.IsNullOrWhiteSpace(athlete.TeamEvent1) ||
        !string.IsNullOrWhiteSpace(athlete.TeamEvent2) ||
        !string.IsNullOrWhiteSpace(athlete.TeamEvent3);

    /// <summary>导入过的秩序册来源：导出时用来拒绝覆盖原件。</summary>
    private readonly List<string> _orderBookSources = [];

    /// <summary>当前工程来自秩序册：这类工程不能按模板回写报名表（没有逐班原文件）。</summary>
    public bool IsFromOrderBook => _orderBookSources.Count > 0;

    public string OrderBookHint => IsFromOrderBook
        ? $"名单与赛程来自秩序册：{Path.GetFileName(_orderBookSources[^1])}"
        : string.Empty;

    /// <summary>
    /// 导出参赛手册（Excel 或 PDF）到指定路径。写入在后台线程完成，成功后把路径写进状态栏。
    /// 返回是否真的写出去了：关窗「先导出留档」必须靠这个信号判断，
    /// 只看状态栏文字或沿用上一次的路径会把「取消了保存框」误判成「已留档」（审计 P2-16）。
    /// </summary>
    public async Task<bool> ExportHandBookAsync(MeetExportRequest request, string path)
    {
        if (AllClasses.Count == 0)
        {
            SetStatus("还没有导入任何班级，无法导出。", true);
            return false;
        }

        var token = BeginBusy(
            request.Format == MeetExportFormat.Pdf ? "正在导出 PDF…" : "正在导出 Excel…",
            "整本秩序册导出要排版数十页，通常十几秒；文件只写在本机。");
        SetStatus(request.Format == MeetExportFormat.Pdf ? "正在导出 PDF…" : "正在导出 Excel…");
        try
        {
            var project = _project;
            var options = request.Options;
            await Task.Run(() =>
            {
                if (request.Format == MeetExportFormat.Pdf)
                    return MeetPdfExporter.Export(project, options, path, token);
                return options.ExcelStyle == MeetExcelStyle.OriginalHighlight
                    ? MeetOriginalWorkbookHighlighter.Export(project, options, path, token)
                    : MeetWorkbookExporter.Export(project, options, path, token);
            }, token);

            EndBusy();
            SetStatus($"已导出 {Path.GetFileName(path)}", success: true, detail: path);
            return true;
        }
        catch (OperationCanceledException)
        {
            // 三条导出路径都在落盘前最后检查一次令牌：取消后一个字节都不写。
            EndBusy();
            SetStatus("已取消导出，没有写出文件。");
            return false;
        }
        catch (Exception ex)
        {
            EndBusy();
            SetStatus(ErrorText.Describe(ex, "导出参赛手册"), true);
            return false;
        }
    }

    /// <summary>导出路径不得覆盖任何一份导入来源（报名表、秩序册或只含赛程的工作簿）。</summary>
    public bool IsExportPathBlocked(string path) =>
        _orderBookSources.Any(source => SamePath(path, source)) ||
        (!string.IsNullOrWhiteSpace(_project.SourcePath) && SamePath(path, _project.SourcePath!)) ||
        AllClasses.Any(c => !string.IsNullOrWhiteSpace(c.Source.SourcePath) &&
                            SamePath(path, c.Source.SourcePath!));

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public Task ImportScheduleFileAsync(string path) =>
        ImportScheduleFileCoreAsync(path, _ => ScheduleWorkbookImporter.Import(path));

    /// <summary>
    /// 用一份**已经打开**的工作簿导入赛程。与秩序册同理：顶栏判断类型时打开的那一个实例直接复用，
    /// 不再重新读一遍文件。工作簿归调用方所有：这里只读，不释放。
    /// </summary>
    public Task ImportScheduleFileAsync(string path, XLWorkbook workbook)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        return ImportScheduleFileCoreAsync(path, _ => ScheduleWorkbookImporter.Import(path, workbook));
    }

    private async Task ImportScheduleFileCoreAsync(
        string path, Func<CancellationToken, ScheduleImportResult> read)
    {
        var token = BeginBusy("正在导入赛程…", "读取竞赛日程与项目分组表；文件只在本机处理。");
        SetStatus("正在导入赛程工作簿…");

        ScheduleImportResult result;
        try
        {
            result = await Task.Run(() => read(token), token);
        }
        catch (OperationCanceledException)
        {
            EndBusy();
            SetStatus("已取消导入赛程，当前数据未改动。");
            return;
        }
        catch (InvalidDataException ex)
        {
            EndBusy();
            SetStatus(ErrorText.Describe(ex, "导入赛程"), true);
            return;
        }
        catch (Exception ex)
        {
            EndBusy();
            SetStatus(ErrorText.Describe(ex, "导入赛程"), true);
            return;
        }

        // 与秩序册导入同理：message 要在 try 之前声明，finally 之后的 SetStatus 才用得到。
        var message = string.Empty;
        try
        {
            var project = new MeetProject
            {
                Title = _isDemo ? "运动会赛程" : _project.Title,
                Venue = _isDemo ? "田径场" : _project.Venue,
                Note = _project.Note,
                // 赛程工作簿同样可以作为「原表高亮」的底板。
                SourcePath = Path.GetFullPath(path),
            };

            if (!_isDemo)
            {
                foreach (var meetClass in _project.Classes)
                    project.Classes.Add(meetClass);
            }

            var existing = project.Classes.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var className in result.ClassNames)
            {
                if (existing.Contains(className)) continue;
                project.Classes.Add(new MeetClass
                {
                    Name = className,
                    Group = GroupFromClassName(className),
                });
                existing.Add(className);
            }

            foreach (var day in result.Days)
                project.Days.Add(day);

            _scheduleImported = true;
            ScheduleSourceName = DisplayFileName(path);
            LoadProject(project, isDemo: false, scheduleImported: true,
                preferredClassName: SelectedClass?.Name);

            var entryCount = result.Days.Sum(d => d.Slots.Sum(s => s.Entries.Count));
            message = $"已导入赛程 · {result.Days.Count} 天 · {result.Days.Sum(d => d.Slots.Count)} 个项目 · {entryCount} 条记录";
            if (result.Issues.Count > 0) message += $" · {result.Issues.Count} 条提醒";
        }
        finally
        {
            EndBusy();
        }
        SetStatus(message, success: true);
    }

    internal Func<MeetClass, string, string> RegistrationExporter { get; set; } = RegistrationWorkbookExporter.Export;
    internal Func<MeetClass, string> RegistrationSaver { get; set; } = RegistrationWorkbookExporter.Save;

    /// <summary>
    /// 按模板把每个班回写到指定文件夹。
    /// <paramref name="skipClassNames"/> 是「目标就是导入原件」的班级：调用方已经
    /// 在确认弹窗里把它们排除在覆盖计数之外并承诺跳过，这里必须真的不写——
    /// 否则「另有 M 份将跳过」是一句空话（审计 P2-15）。
    /// </summary>
    public async Task ExportRegistrationFilesAsync(
        string outputDirectory, IReadOnlyCollection<string>? skipClassNames = null)
    {
        var skip = skipClassNames is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(skipClassNames, StringComparer.Ordinal);

        var classes = AllClasses
            .Select(c => c.Source)
            .Where(c => !string.IsNullOrWhiteSpace(c.SourcePath))
            .Where(c => !skip.Contains(c.Name))
            .ToList();
        if (classes.Count == 0)
        {
            SetStatus(skip.Count > 0
                ? "要导出的班级都在原件所在文件夹里，没有可写出的文件。请另选一个文件夹。"
                : "当前班级没有原始报名表，无法按模板回写。", true);
            return;
        }

        var token = BeginBusy($"正在导出 {classes.Count} 份报名表…", "按模板逐份回写，文件只写在本机。");
        // 计数声明在 try 之前：取消分支要如实报「已写出几份」。
        var exported = 0;
        try
        {
            SetStatus($"正在导出 {classes.Count} 份报名表…");
            var errors = new List<string>();
            await Task.Run(() =>
            {
                foreach (var meetClass in classes)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        RegistrationExporter(meetClass, outputDirectory);
                        exported++;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{meetClass.Name}：{ErrorText.Describe(ex, "导出")}");
                    }
                }
            }, token);

            if (exported == 0)
            {
                SetStatus("导出失败：" + (errors.FirstOrDefault() ?? "没有可导出的班级"), true);
                return;
            }

            FinishWriteBack("已导出", exported, classes.Count, errors,
                successTail: skip.Count > 0
                    ? $"到 {outputDirectory}（另有 {skip.Count} 份目标就是导入原件，已跳过）"
                    : $"到 {outputDirectory}",
                successTailDetail: string.Empty);
        }
        catch (OperationCanceledException)
        {
            // 已写出的那几份是完整文件，留在目标文件夹里；没写的一份都不写。
            SetStatus($"已取消导出：已写出 {exported} 份报名表，其余未写出。");
        }
        catch (Exception ex)
        {
            SetStatus(ErrorText.Describe(ex, "导出报名表"), true);
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>把当前名单写回各自的原始报名表（先备份 .bak 再替换）。</summary>
    public async Task SaveToSourceAsync()
    {
        var classes = AllClasses
            .Select(c => c.Source)
            .Where(c => !string.IsNullOrWhiteSpace(c.SourcePath))
            .ToList();

        if (classes.Count == 0)
        {
            SetStatus(DescribeUnsavableClasses(), true);
            return;
        }

        var token = BeginBusy($"正在保存 {classes.Count} 份报名表…", "先备份为 .bak 再替换原文件。");
        var saved = 0;
        try
        {
            SetStatus($"正在保存 {classes.Count} 份报名表…");

            var errors = new List<string>();
            await Task.Run(() =>
            {
                foreach (var meetClass in classes)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        RegistrationSaver(meetClass);
                        saved++;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{meetClass.Name}：{ErrorText.Describe(ex, "导出")}");
                    }
                }
            }, token);

            if (saved == 0)
            {
                SetStatus("保存失败：" + (errors.FirstOrDefault() ?? "没有可保存的班级"), true,
                    string.Join(Environment.NewLine, errors));
                return;
            }

            FinishWriteBack("已保存", saved, classes.Count, errors,
                successTail: "到原文件 · 原文件备份为 .bak",
                successTailDetail: string.Empty);
        }
        catch (OperationCanceledException)
        {
            SetStatus($"已取消保存：已保存 {saved} 份报名表，其余未保存。");
        }
        catch (Exception ex)
        {
            SetStatus(ErrorText.Describe(ex, "保存报名表"), true);
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>
    /// 保存 / 另存为的统一收尾（Plan 1.2 + 1.3）：只有"全部目标班级都成功写入、
    /// 且没有有数据但没被写出去的班"才允许清未保存标记，否则保留脏标记并点名。
    /// </summary>
    private void FinishWriteBack(string verbPrefix, int written, int total,
        IReadOnlyList<string> errors, string successTail, string successTailDetail)
    {
        var missingSource = ClassesWithoutSource();

        if (errors.Count == 0 && written == total && missingSource.Count == 0)
        {
            IsDirty = false;
            SetStatus($"{verbPrefix} {written} 份报名表 {successTail}", success: true,
                detail: successTailDetail.Length > 0 ? successTailDetail : null);
            return;
        }

        // 有失败或有班级没被写入：保留 IsDirty，逐项说明。
        var parts = new List<string> { $"{verbPrefix} {written}/{total} 份报名表" };
        if (errors.Count > 0)
            parts.Add($"{errors.Count} 份失败（这些班级的改动尚未保存）");
        if (missingSource.Count > 0)
            parts.Add($"{missingSource.Count} 个班没有原始报名表未写入");
        var message = string.Join(" · ", parts);
        if (missingSource.Count > 0)
            message += $"（{string.Join("、", missingSource)}）";
        SetStatus(message, error: true,
            detail: string.Join(Environment.NewLine,
                errors.Concat(missingSource.Select(n => $"{n}：没有原始报名表，本次未写入"))));
    }

    /// <summary>有报名数据但没有原始报名表的班级：保存 / 另存为都不会写入它们。</summary>
    private List<string> ClassesWithoutSource() => AllClasses
        .Where(c => c.AthleteCount > 0 && string.IsNullOrWhiteSpace(c.Source.SourcePath))
        .Select(c => c.Name)
        .ToList();

    /// <summary>Ctrl+S 按下但找不到任何可写目标时的点名提示。</summary>
    public string DescribeUnsavableClasses()
    {
        var missing = ClassesWithoutSource();
        if (missing.Count == 0)
            return "当前没有可保存的原始报名表";
        // 秩序册工程的「另存为」是灰的（没有逐班原文件可写），不能把用不了的路指给老师；
        // 它的留档出路是「导出参赛手册」，关窗守卫会提（审计 P3-21 / 上轮 T23）。
        if (IsFromOrderBook)
            return $"以下班级没有原始报名表，无法直接保存：{string.Join("、", missing)}。"
                   + "可在 Excel 中按模板为它们新建报名表后重新导入。";
        return $"以下班级没有原始报名表，无法直接保存：{string.Join("、", missing)}。"
               + "可在 Excel 中按模板为它们新建报名表后重新导入；「另存为」也只会导出有原始报名表的班级。";
    }

    public void ClearClassSearch()
    {
        ClassSearchText = string.Empty;
        SetStatus("已清除班级筛选");
    }

    // ---------- 名单（添加运动员时按名单挑选） ----------

    /// <summary>是否已导入学生名单；有名单时「添加运动员」改为从名单挑选。</summary>
    public bool HasRoster => _roster.Count > 0;

    public int RosterCount => _roster.Count;

    /// <summary>顶栏「导入名单」的悬停提示：明确当前是否已导入、多少人。</summary>
    public string RosterStatusHint => HasRoster
        ? $"已导入名单 {_roster.Count} 人（{DistinctRosterClasses()}）\n重新导入同一班级会替换该班名单"
        : "导入学生名单：含「姓名」表头，或像“学号 + 姓名”这样两列直接排数据";

    /// <summary>名单覆盖的班级摘要（“八年级3班”或“5 个班”）；没有班级标记时给“未标班级”。</summary>
    private string DistinctRosterClasses()
    {
        var classes = _roster
            .Select(e => e.ClassName)
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (classes.Count == 0) return "未标班级";
        return classes.Count == 1 ? classes[0] : $"{classes.Count} 个班";
    }

    /// <summary>当前班级可挑选的名单候选（名单里带其他班标记的会按班级过滤）。</summary>
    public IReadOnlyList<RosterCandidateViewModel> BuildRosterCandidates()
    {
        if (SelectedClass is null) return [];

        var existing = SelectedClass.Athletes
            .Select(a => a.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.Ordinal);

        // 名单若有班级列：只显示本班或未标班级的学生；本班一个都没有时不筛（避免名单与班级命名不一致时空白）。
        var forClass = _roster
            .Where(e => e.ClassName.Length == 0 || string.Equals(e.ClassName, SelectedClass.Name, StringComparison.Ordinal))
            .ToList();
        var effective = forClass.Count > 0 ? forClass : _roster;

        return effective
            .Select(e => new RosterCandidateViewModel(e, existing.Contains(e.Name)))
            .ToList();
    }

    /// <summary>把名单里选中的学生加入当前班级；已在表内的同名跳过。返回实际加入的姓名（按名单顺序）。</summary>
    public IReadOnlyList<string> AddAthletesFromRoster(IReadOnlyList<RosterEntry> picks)
    {
        if (SelectedClass is null || picks.Count == 0) return [];

        var existing = SelectedClass.Athletes
            .Select(a => a.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.Ordinal);

        var added = new List<string>();
        var missingGender = 0;
        foreach (var entry in picks)
        {
            if (!existing.Add(entry.Name)) continue;
            var gender = string.IsNullOrEmpty(entry.Gender) ? "男子" : entry.Gender;
            if (string.IsNullOrEmpty(entry.Gender)) missingGender++;
            SelectedClass.AddAthlete(entry.Name, gender);
            added.Add(entry.Name);
        }

        OnPropertyChanged(nameof(SelectedClassFooter));
        if (added.Count == 0)
            SetStatus("选中的学生都已在当前班级的报名表里");
        else
        {
            var message = $"已从名单加入 {added.Count} 名运动员到 {SelectedClass.Name}";
            if (missingGender > 0) message += $" · {missingGender} 人名单没有性别，已按男子录入";
            SetStatus(message, success: true);
        }

        return added;
    }

    /// <summary>读取学生名单（花名册），供「添加运动员」时挑选。
    /// 成功与否都会写进「导入时的提示」面板：状况摘要、失败原因一目了然。</summary>
    public async Task ImportRosterFileAsync(string path)
    {
        var token = BeginBusy("正在读取名单…", "识别姓名 / 性别列；文件只在本机处理。");
        SetStatus("正在读取名单…");

        RosterImportResult result;
        try
        {
            result = await Task.Run(() => RosterNameImporter.Import(path), token);
        }
        catch (OperationCanceledException)
        {
            EndBusy();
            SetStatus("已取消读取名单。");
            return;
        }
        catch (InvalidDataException ex)
        {
            EndBusy();
            FailRosterImport(ErrorText.Describe(ex, "读取名单"));
            return;
        }
        catch (Exception ex)
        {
            EndBusy();
            FailRosterImport(ErrorText.Describe(ex, "读取名单"));
            return;
        }

        if (result.Entries.Count == 0)
        {
            EndBusy();
            FailRosterImport("名单里没有读到学生：请确认「姓名」列下方有数据");
            return;
        }

        try
        {
            // 归班：条目自带班级优先；否则用标题/文件名推断的班级（如“七年级1班花名册”）。
            var entries = result.Entries
                .Select(e => e.ClassName.Length > 0 || result.InferredClassName.Length == 0
                    ? e
                    : e with { ClassName = result.InferredClassName })
                .ToList();

            // 按班替换：同一份花名册重复导入不会叠加，不同班的名单则累加（支持一班一个文件）。
            var classes = entries.Select(e => e.ClassName).Distinct(StringComparer.Ordinal).ToList();
            foreach (var cls in classes)
                _roster.RemoveAll(e => string.Equals(e.ClassName, cls, StringComparison.Ordinal));
            _roster.AddRange(entries);

            OnPropertyChanged(nameof(HasRoster));
            OnPropertyChanged(nameof(RosterCount));
            OnPropertyChanged(nameof(RosterStatusHint));

            var message = $"已导入名单 · {entries.Count} 人";
            var labeled = entries.Select(e => e.ClassName).Where(c => c.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            if (labeled.Count == 1 && labeled[0] == result.InferredClassName && result.InferredClassName.Length > 0)
                message += $"（{result.InferredClassName}，按标题/文件名识别）";
            else if (labeled.Count == 1)
                message += $"（{labeled[0]}）";
            if (_roster.Count > entries.Count) message += $" · 名单累计 {_roster.Count} 人";
            if (result.Issues.Count > 0) message += $" · {result.Issues.Count} 条提示";
            SetStatus(message + "；点「添加运动员」即可从名单挑选", success: true);

            // 导入状况进「导入时的提示」面板：摘要 + 全部问题（可点“知道了”收起）。
            var notices = new List<RegistrationIssue>
            {
                new($"已导入名单 {entries.Count} 人（{DistinctRosterClasses()}）", false),
            };
            notices.AddRange(result.Issues);
            _importIssues[RosterIssueKey] = notices;
            RebuildImportNotices();
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>名单导入失败：原因写进提示面板（持久可见），状态栏同步提示。</summary>
    private void FailRosterImport(string reason)
    {
        _importIssues[RosterIssueKey] = [new RegistrationIssue($"名单导入失败：{reason}", true)];
        RebuildImportNotices();
        SetStatus($"名单导入失败：{reason}", true);
    }

    public void SetStatus(string text, bool error = false, string? detail = null, bool success = false)
    {
        StatusText = text;
        StatusBrush = error ? ErrorBrush : success ? SuccessBrush : NeutralBrush;
        StatusDetail = string.IsNullOrWhiteSpace(detail) ? text : detail;
    }

    /// <summary>
    /// 移除一个班（及其全部运动员与报名）。
    ///
    /// 「多选导入」必然带来选错的可能，而错了以前只能关窗全部重导（审计 P2-22）。
    /// 走 LoadProject 之外的最小刷新：只动这个班与列表，不重建赛程视图。
    /// 收尾（审计 P3-18）：置 IsDirty——关窗守卫必须看见这次变更；把赛程里
    /// 该班的参赛记录一并清掉并报数——界面与导出内容才不会出现「班没了、
    /// 赛程里还有它的选手」的不一致；否则改动既不可撤销（关窗守卫失明）、
    /// 导出的秩序册又会带着已删除班级的条目。
    /// </summary>
    public void RemoveClass(string className)
    {
        var target = AllClasses.FirstOrDefault(c => string.Equals(c.Name, className, StringComparison.Ordinal));
        if (target is null) return;

        _project.Classes.Remove(target.Source);

        // 赛程（项目分组表）按班列条目：班删了，它的参赛记录必须跟着删。
        var removedEntries = 0;
        foreach (var slot in _project.Days.SelectMany(d => d.Slots))
        {
            var before = slot.Entries.Count;
            var kept = slot.Entries.Where(e => e.ClassName != className).ToList();
            if (kept.Count == before) continue;
            removedEntries += before - kept.Count;
            slot.Entries.Clear();
            foreach (var entry in kept) slot.Entries.Add(entry);
        }

        LoadProject(_project, _isDemo, _scheduleImported);
        IsDirty = true;

        var message = $"已移除「{className}」及其全部报名";
        if (removedEntries > 0) message += $"，并从赛程里清掉它的 {removedEntries} 条参赛记录";
        SetStatus(message + "。");
    }

    private void LoadProject(MeetProject project, bool isDemo, bool scheduleImported,
        string? preferredClassName = null)
    {
        _project = project;
        _isDemo = isDemo;
        _scheduleImported = scheduleImported;
        _scheduleFilterKey = "all";

        AllClasses.Clear();
        foreach (var meetClass in project.Classes)
            AllClasses.Add(new ClassItemViewModel(meetClass, OnClassChanged));

        ScheduleDays.Clear();
        // 「全部」固定排在第一个：先看整本秩序册，再按天细看。
        if (project.Days.Count > 0)
            ScheduleDays.Add(ScheduleDayItemViewModel.CreateAllDays(project.Days));
        foreach (var day in project.Days)
            ScheduleDays.Add(new ScheduleDayItemViewModel(day));

        SelectedDay = ScheduleDays.FirstOrDefault();
        if (SelectedDay is null)
        {
            RefreshScheduleCategories();
            RefreshSchedule();
        }

        // 只自动补位，不覆盖调用方指定的班级（Plan 3.2：LoadProject 里 SelectedClass 只赋值一次）。
        ApplyClassFilter(autoSelect: false);
        SelectedClass = VisibleClasses.FirstOrDefault(c => c.Name == preferredClassName)
                       ?? VisibleClasses.FirstOrDefault();
        ScheduleHighlightClass = null;
        HasScheduleHighlight = false;
        RefreshHighlightSummary();
        if (_scheduleImported)
        {
            if (string.IsNullOrWhiteSpace(ScheduleSourceName))
                ScheduleSourceName = "往届赛程";
        }
        else
        {
            ScheduleSourceName = _project.Days.Count == 0 ? "未导入赛程" : "示例排程";
        }
        RefreshScheduleSummary();
        RefreshProjectProperties();
    }

    private void RefreshProjectProperties()
    {
        OnPropertyChanged(nameof(ProjectTitle));
        OnPropertyChanged(nameof(ProjectMeta));
        OnPropertyChanged(nameof(ProjectNote));
        OnPropertyChanged(nameof(DataModeHint));
        OnPropertyChanged(nameof(RegistrationBadge));
        OnPropertyChanged(nameof(DataSourceHint));
        OnPropertyChanged(nameof(HasRegistrationData));
        OnPropertyChanged(nameof(ShowValidationPanel));
        OnPropertyChanged(nameof(HasScheduleDays));
        OnPropertyChanged(nameof(ScheduleEmptyTitle));
        OnPropertyChanged(nameof(ClassCountLabel));
        OnPropertyChanged(nameof(AthleteTotalLabel));
        OnPropertyChanged(nameof(EntryTotalLabel));
        OnPropertyChanged(nameof(RegistrationSummary));
        OnPropertyChanged(nameof(RegistrationTabMeta));
        OnPropertyChanged(nameof(ClassListSummary));
        OnPropertyChanged(nameof(SelectedClassFooter));
        OnPropertyChanged(nameof(ScheduleTabMeta));
        OnPropertyChanged(nameof(ScheduleBadge));
        OnPropertyChanged(nameof(ScheduleClassCountLabel));
        OnPropertyChanged(nameof(ClassCountText));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanExportHandBook));
        OnPropertyChanged(nameof(IsFromOrderBook));
        OnPropertyChanged(nameof(OrderBookHint));
    }

    private void ApplyClassFilter(bool autoSelect = true)
    {
        var query = (ClassSearchText ?? string.Empty).Trim();
        VisibleClasses.Clear();

        foreach (var item in AllClasses)
        {
            if (query.Length == 0 || Matches(item, query))
                VisibleClasses.Add(item);
        }

        if (autoSelect && VisibleClasses.Count > 0 && (SelectedClass is null || !VisibleClasses.Contains(SelectedClass)))
            SelectedClass = VisibleClasses[0];
        else if (VisibleClasses.Count == 0)
            SelectedClass = null;

        OnPropertyChanged(nameof(HasVisibleClasses));
        OnPropertyChanged(nameof(ClassListSummary));
    }

    private static bool Matches(ClassItemViewModel item, string query) =>
        item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Group.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.LeaderContact.Contains(query, StringComparison.OrdinalIgnoreCase);

    private void OnClassChanged(ClassItemViewModel item)
    {
        IsDirty = true;

        // 名单一旦被编辑，导入时的旧提示就过期了（RebuildImportNotices 在合并队列里处理）。
        ScheduleHeavyRefresh();

        OnPropertyChanged(nameof(AthleteTotalLabel));
        OnPropertyChanged(nameof(EntryTotalLabel));
        OnPropertyChanged(nameof(RegistrationSummary));
        OnPropertyChanged(nameof(RegistrationTabMeta));
        OnPropertyChanged(nameof(ProjectMeta));
        OnPropertyChanged(nameof(DataModeHint));
        OnPropertyChanged(nameof(RegistrationBadge));
        OnPropertyChanged(nameof(DataSourceHint));
        OnPropertyChanged(nameof(HasRegistrationData));
        OnPropertyChanged(nameof(ShowValidationPanel));
        OnPropertyChanged(nameof(SelectedClassFooter));

        // 重量级重算（事件统计 / 全表校验 / 赛程刷新）合并到渲染空闲时执行（Plan 3.1 / 3.3）。
    }

    /// <summary>是否已排入一次重量级重算；连续编辑只保留最后一次。</summary>
    private bool _heavyRefreshQueued;

    /// <summary>
    /// 把每次编辑都会触发的重算合并到 Dispatcher 空闲档（Plan 3.1 / 3.3）：
    /// 事件统计、报名体检、导入提示、示例赛程的 RefreshEntries + RefreshSchedule。
    /// 轻通知（状态栏 / IsDirty / 汇总标签）已在调用点同步完成。
    /// </summary>
    private void ScheduleHeavyRefresh()
    {
        if (_heavyRefreshQueued) return;
        _heavyRefreshQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _heavyRefreshQueued = false;
            RunHeavyRefresh();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void RunHeavyRefresh()
    {
        if (SelectedClass is not null)
        {
            RebuildEventStats();
            RebuildValidationIssues();
            RebuildImportNotices();
        }

        if (!_scheduleImported && _project.Days.Count > 0)
        {
            MeetScheduleBuilder.RefreshEntries(_project);
            foreach (var day in ScheduleDays)
                day.RefreshMeta();
            RefreshSchedule();
        }
    }

    private void RefreshScheduleCategories()
    {
        ScheduleCategories.Clear();
        ScheduleBreakdown.Clear();

        if (SelectedDay is null)
        {
            HasScheduleSlots = false;
            ScheduleEmptyText = _project.Days.Count == 0
                ? "点击右上角「导入秩序册」，选择含「竞赛日程 + 项目分组表」的工作簿（只有赛程、没有名单也可以）。"
                : "当前还没有赛程。";
            return;
        }

        var slots = SelectedDay.Source.Slots;
        ScheduleCategories.Add(new ScheduleCategoryItemViewModel(
            "all", "全部", slots.Count, _scheduleFilterKey == "all"));
        ScheduleCategories.Add(new ScheduleCategoryItemViewModel(
            "track", "径赛", slots.Count(s => s.Category == MeetEventCategory.Track), _scheduleFilterKey == "track"));
        ScheduleCategories.Add(new ScheduleCategoryItemViewModel(
            "field", "田赛", slots.Count(s => s.Category == MeetEventCategory.Field), _scheduleFilterKey == "field"));
        ScheduleCategories.Add(new ScheduleCategoryItemViewModel(
            "team", "团体", slots.Count(s => s.Category is MeetEventCategory.Team or MeetEventCategory.Fun),
            _scheduleFilterKey == "team"));
        ScheduleCategories.Add(new ScheduleCategoryItemViewModel(
            "ceremony", "仪式", slots.Count(s => s.Category == MeetEventCategory.Ceremony), _scheduleFilterKey == "ceremony"));

        ScheduleBreakdown.Add(new ScheduleCategoryStatItem(
            "径赛", slots.Count(s => s.Category == MeetEventCategory.Track), ScheduleCategoryStatItem.TrackBrush));
        ScheduleBreakdown.Add(new ScheduleCategoryStatItem(
            "田赛", slots.Count(s => s.Category == MeetEventCategory.Field), ScheduleCategoryStatItem.FieldBrush));
        ScheduleBreakdown.Add(new ScheduleCategoryStatItem(
            "团体", slots.Count(s => s.Category is MeetEventCategory.Team or MeetEventCategory.Fun),
            ScheduleCategoryStatItem.TeamBrush));
        ScheduleBreakdown.Add(new ScheduleCategoryStatItem(
            "仪式", slots.Count(s => s.Category == MeetEventCategory.Ceremony), ScheduleCategoryStatItem.CeremonyBrush));
    }

    /// <summary>「全部」视图把每天各自分成上午 / 下午，所以分组单元是（比赛日, 时段）。</summary>
    private sealed record ScheduleGroupUnit(
        MeetDay Day, string Period, IReadOnlyList<MeetSlot> Slots, bool ShowDayLabel);

    private void RefreshSchedule()
    {
        ScheduleGroups.Clear();

        if (SelectedDay is null)
        {
            HasScheduleSlots = false;
            ScheduleDayTitle = "赛程表";
            ScheduleDaySummary = string.Empty;
            ScheduleEmptyText = _project.Days.Count == 0
                ? "点击右上角「导入秩序册」，选择含「竞赛日程 + 项目分组表」的工作簿（只有赛程、没有名单也可以）。"
                : "当前还没有赛程。";
            return;
        }

        var allDays = SelectedDay.IsAllDays;
        var units = allDays ? BuildAllDaysUnits() : BuildSingleDayUnits(SelectedDay.Source);
        var highlightName = ScheduleHighlightClass?.Name;
        var onlyClass = OnlyHighlightedClassEntries && highlightName is not null;

        var visibleCount = 0;
        var visibleEntries = 0;
        // 「全部」视图里统计真正显示出内容的天数：整天都被筛掉的不算。
        var visibleDays = new HashSet<string>(StringComparer.Ordinal);
        foreach (var unit in units)
        {
            // 「仅显示该班」：把别的班的条目从每个时段里摘掉；整段没有该班选手的时段直接不显示，
            // 免得老师翻一屏全是空行。项目本身仍按日程保留时段信息。
            var slots = new List<MeetSlot>();
            foreach (var slot in unit.Slots.Where(MatchesScheduleFilter))
            {
                if (!onlyClass)
                {
                    slots.Add(slot);
                    continue;
                }

                var entries = slot.Entries
                    .Where(e => string.Equals(e.ClassName, highlightName, StringComparison.Ordinal))
                    .ToList();
                if (entries.Count == 0) continue;

                slots.Add(new MeetSlot
                {
                    Time = slot.Time,
                    Period = slot.Period,
                    EventName = slot.EventName,
                    Grade = slot.Grade,
                    Gender = slot.Gender,
                    Category = slot.Category,
                    Venue = slot.Venue,
                    Stage = slot.Stage,
                    GroupCount = slot.GroupCount,
                    AdvanceCount = slot.AdvanceCount,
                    EntryCountText = slot.EntryCountText,
                    Entries = entries,
                });
            }

            if (slots.Count == 0) continue;
            visibleCount += slots.Count;
            visibleEntries += slots.Sum(s => s.Entries.Count);
            visibleDays.Add(unit.Day.Name + "|" + unit.Day.DateText);

            ScheduleGroups.Add(new ScheduleGroupViewModel
            {
                Label = unit.Period,
                English = unit.Period == "上午" ? "MORNING" : "AFTERNOON",
                TimeRange = slots.Count == 1 ? slots[0].Time : $"{slots[0].Time} – {slots[^1].Time}",
                Slots = slots.Select(s => new ScheduleSlotViewModel(s, highlightName)).ToList(),
                DayLabel = unit.ShowDayLabel ? $"{unit.Day.Name} · {unit.Day.DateText}" : string.Empty,
            });
        }

        if (allDays)
        {
            ScheduleDayTitle = "全部比赛日";
            ScheduleDaySummary = $"{visibleDays.Count} 天 · {visibleCount} 个项目 · {visibleEntries} 人次";
        }
        else
        {
            var day = SelectedDay.Source;
            ScheduleDayTitle = $"{day.Name} · {day.DateText}";
            ScheduleDaySummary = $"{visibleCount} 个项目 · {visibleEntries} 人次";
        }

        HasScheduleSlots = ScheduleGroups.Count > 0;
        ScheduleEmptyText = onlyClass
            ? allDays
                ? $"{highlightName} 在所有比赛日都没有参赛项目。"
                : $"今天没有 {highlightName} 的参赛项目。"
            : allDays
                ? "当前筛选下所有比赛日都没有项目。"
                : "当前筛选下没有项目。";
    }

    /// <summary>「全部」：每天各自一组，日期标题在每天第一组上方出现一次。</summary>
    private List<ScheduleGroupUnit> BuildAllDaysUnits()
    {
        var units = new List<ScheduleGroupUnit>();
        foreach (var day in _project.Days)
        {
            var first = true;
            foreach (var group in day.Slots
                         .GroupBy(s => s.Period)
                         .OrderBy(g => g.Key == "上午" ? 0 : 1))
            {
                units.Add(new ScheduleGroupUnit(day, group.Key, group.ToList(), ShowDayLabel: first));
                first = false;
            }
        }

        return units;
    }

    private static List<ScheduleGroupUnit> BuildSingleDayUnits(MeetDay day) =>
        day.Slots
            .GroupBy(s => s.Period)
            .OrderBy(g => g.Key == "上午" ? 0 : 1)
            .Select(g => new ScheduleGroupUnit(day, g.Key, g.ToList(), ShowDayLabel: false))
            .ToList();

    private bool MatchesScheduleFilter(MeetSlot slot) => _scheduleFilterKey switch
    {
        "track" => slot.Category == MeetEventCategory.Track,
        "field" => slot.Category == MeetEventCategory.Field,
        // 「趣味」自 1.14.1 起并入「团体」筛选，fun 键不再可达（Plan U-6）。
        "team" => slot.Category is MeetEventCategory.Team or MeetEventCategory.Fun,
        "ceremony" => slot.Category == MeetEventCategory.Ceremony,
        _ => true,
    };

    private void RefreshScheduleSummary()
    {
        OnPropertyChanged(nameof(ScheduleTabMeta));
        OnPropertyChanged(nameof(ScheduleTotalDaysLabel));
        OnPropertyChanged(nameof(ScheduleTotalSlotsLabel));
        OnPropertyChanged(nameof(ScheduleDayCountLabel));
        OnPropertyChanged(nameof(ScheduleTotalEntriesLabel));
        OnPropertyChanged(nameof(ScheduleClassCountLabel));
        OnPropertyChanged(nameof(ClassCountText));
    }

    private void RefreshHighlightSummary()
    {
        if (ScheduleHighlightClass is null)
        {
            ScheduleHighlightSummary = "未选择高亮班级";
            return;
        }

        var count = _project.Days
            .SelectMany(d => d.Slots)
            .SelectMany(s => s.Entries)
            .Count(e => e.ClassName == ScheduleHighlightClass.Name);
        ScheduleHighlightSummary = OnlyHighlightedClassEntries
            ? $"{ScheduleHighlightClass.Name} · 仅显示 {count} 条参赛记录"
            : $"{ScheduleHighlightClass.Name} · {count} 条参赛记录";
    }

    private void RebuildEventStats()
    {
        EventStats.Clear();
        if (SelectedClass is null) return;

        foreach (var eventName in MeetCatalog.IndividualEvents)
        {
            EventStats.Add(new EventStatItem(
                eventName,
                SelectedClass.CountFor("男子", eventName),
                SelectedClass.CountFor("女子", eventName),
                maleAvailable: MeetCatalog.MaleIndividualEvents.Contains(eventName),
                femaleAvailable: MeetCatalog.FemaleIndividualEvents.Contains(eventName)));
        }
    }

    private void RebuildValidationIssues()
    {
        ValidationIssues.Clear();
        OnPropertyChanged(nameof(ValidationSummary));
        OnPropertyChanged(nameof(HasValidationIssues));
        if (SelectedClass is null) return;

        var issues = RegistrationValidator.Validate(SelectedClass.Source).ToList();

        foreach (var issue in issues
                     .GroupBy(i => (i.Message, i.IsError))
                     .Select(g => g.First()))
        {
            ValidationIssues.Add(new ValidationIssueItem(issue.Message, issue.IsError));
        }

        OnPropertyChanged(nameof(ValidationSummary));
        OnPropertyChanged(nameof(HasValidationIssues));
        OnPropertyChanged(nameof(ShowValidationPanel));
    }

    private void RebuildImportNotices()
    {
        ImportNotices.Clear();

        // 名单导入的状况/失败原因：与选中班级无关，始终显示（直到“知道了”）。
        if (_importIssues.TryGetValue(RosterIssueKey, out var rosterIssues))
        {
            foreach (var issue in rosterIssues)
                ImportNotices.Add(new ValidationIssueItem(issue.Message, issue.IsError));
        }

        // 与当前体检重复的条目不再重复展示：体检是实时算的，导入时那条只是历史快照。
        var live = ValidationIssues
            .Select(i => i.Message)
            .ToHashSet(StringComparer.Ordinal);

        if (SelectedClass is not null &&
            _importIssues.TryGetValue(SelectedClass.Name, out var imported))
        {
            foreach (var issue in imported
                         .GroupBy(i => (i.Message, i.IsError))
                         .Select(g => g.First()))
            {
                if (live.Any(m => m.Length > 0 && issue.Message.Contains(m, StringComparison.Ordinal)))
                    continue;

                ImportNotices.Add(new ValidationIssueItem(issue.Message, issue.IsError));
            }
        }

        OnPropertyChanged(nameof(HasImportNotices));
        OnPropertyChanged(nameof(ImportNoticeSummary));
    }

    /// <summary>收起导入时的历史提示（不影响当前体检结果）。</summary>
    public void DismissImportNotices()
    {
        if (SelectedClass is not null) _importIssues.Remove(SelectedClass.Name);
        _importIssues.Remove(RosterIssueKey);
        RebuildImportNotices();
        SetStatus("已收起导入时的提示");
    }

    private static string GroupFromClassName(string className)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            className, @"^(?<group>[七八九]年级|高一年级|高二年级|高三年级)");
        return match.Success ? match.Groups["group"].Value : string.Empty;
    }

    private static string DisplayFileName(string path)
    {
        var name = Path.GetFileName(path);
        return System.Text.RegularExpressions.Regex.Replace(
            name,
            @"^[0-9a-fA-F-]{16,}_(?:[0-9a-fA-F-]{16,}_)?",
            string.Empty);
    }
}

/// <summary>单项人数：男、女两栏各按“每班上限 2 人”给出计数；该性别不存在的项目显示 “—”（Plan U-7）。</summary>
public sealed class EventStatItem
{
    public EventStatItem(string name, int maleCount, int femaleCount,
        bool maleAvailable = true, bool femaleAvailable = true)
    {
        Name = name;
        MaleCount = maleCount;
        FemaleCount = femaleCount;
        MaleAvailable = maleAvailable;
        FemaleAvailable = femaleAvailable;
    }

    public string Name { get; }
    public int MaleCount { get; }
    public int FemaleCount { get; }
    public bool MaleAvailable { get; }
    public bool FemaleAvailable { get; }
    public string MaleLabel => MaleAvailable ? $"{MaleCount}/2" : "—";
    public string FemaleLabel => FemaleAvailable ? $"{FemaleCount}/2" : "—";
    public IBrush MaleBrush => BrushFor(MaleCount, MaleAvailable);
    public IBrush FemaleBrush => BrushFor(FemaleCount, FemaleAvailable);
    public bool IsOverLimit => (MaleAvailable && MaleCount > 2) || (FemaleAvailable && FemaleCount > 2);

    private static IBrush BrushFor(int count, bool available) => !available
        ? MeetRosterPalette.Muted
        : count switch
        {
            <= 0 => MeetRosterPalette.Muted,
            1 => MeetRosterPalette.Accent,
            2 => MeetRosterPalette.Moss,
            _ => MeetRosterPalette.Error,
        };
}

/// <summary>报名体检中的一条提示。</summary>
public sealed class ValidationIssueItem
{
    public ValidationIssueItem(string message, bool isError)
    {
        Message = message;
        IsError = isError;
    }

    public string Message { get; }
    public bool IsError { get; }
    public IBrush Brush => IsError ? MeetRosterPalette.Error : MeetRosterPalette.Warning;
}

/// <summary>赛程今日分类统计。</summary>
public sealed class ScheduleCategoryStatItem
{
    public static readonly IBrush TrackBrush = MeetRosterPalette.Track;
    public static readonly IBrush FieldBrush = MeetRosterPalette.Field;
    public static readonly IBrush FunBrush = MeetRosterPalette.Fun;
    public static readonly IBrush TeamBrush = MeetRosterPalette.Team;
    public static readonly IBrush CeremonyBrush = MeetRosterPalette.Ceremony;

    public ScheduleCategoryStatItem(string name, int count, IBrush brush)
    {
        Name = name;
        Count = count;
        Brush = brush;
    }

    public string Name { get; }
    public int Count { get; }
    public IBrush Brush { get; }
    public string CountLabel => Count.ToString("00");
}
