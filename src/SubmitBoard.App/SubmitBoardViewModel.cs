using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.Core.Classroom;
using TeachCraft.Shared;

namespace SubmitBoard.App;

/// <summary>单张学生作业提交卡（复用 SeatGrid 卡片视觉语法）。</summary>
public sealed partial class SubmissionCardViewModel : ObservableObject
{
    private static readonly IBrush MossFill = new ImmutableSolidColorBrush(Color.Parse("#EEF4EC"));
    private static readonly IBrush MossLine = new ImmutableSolidColorBrush(Color.Parse("#C4D7BE"));
    private static readonly IBrush MossInk = new ImmutableSolidColorBrush(Color.Parse("#466439"));
    private static readonly IBrush PendingFill = new ImmutableSolidColorBrush(Color.Parse("#FAF2E4"));
    private static readonly IBrush PendingLine = new ImmutableSolidColorBrush(Color.Parse("#E4CEAA"));
    private static readonly IBrush PendingInk = new ImmutableSolidColorBrush(Color.Parse("#8D6424"));
    private static readonly IBrush MissingFill = new ImmutableSolidColorBrush(Color.Parse("#FAECE8"));
    private static readonly IBrush MissingLine = new ImmutableSolidColorBrush(Color.Parse("#E5C0B4"));
    private static readonly IBrush MissingInk = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    public SubmissionCardViewModel(string studentName, string studentNumber, string state, DateTimeOffset? recordedAtUtc)
    {
        StudentName = studentName;
        StudentNumber = studentNumber;
        _state = NormalizeState(state);
        _recordedAtUtc = recordedAtUtc;
    }

    public string StudentName { get; }
    public string StudentNumber { get; }

    [ObservableProperty] private string _state;
    [ObservableProperty] private DateTimeOffset? _recordedAtUtc;

    public string NumberText => string.IsNullOrWhiteSpace(StudentNumber) ? "—" : StudentNumber.PadLeft(2, '0');
    public bool IsSubmitted => State == "submitted";
    public bool IsPending => State == "pending";
    public bool IsMissing => !IsSubmitted && !IsPending;

    public string StateLabel => State switch
    {
        "submitted" => "已交",
        "pending" => "待登记",
        _ => "未交",
    };

    public string RecordedText => RecordedAtUtc is { } dt
        ? dt.ToLocalTime().ToString("HH:mm")
        : (IsMissing ? "未登记" : "—");

    public IBrush CardBackground => IsSubmitted ? MossFill : IsPending ? PendingFill : MissingFill;
    public IBrush CardBorderBrush => IsSubmitted ? MossLine : IsPending ? PendingLine : MissingLine;
    public IBrush StateBrush => IsSubmitted ? MossInk : IsPending ? PendingInk : MissingInk;

    public void CycleState(DateTimeOffset now)
    {
        State = State switch
        {
            "missing" => "submitted",
            "submitted" => "pending",
            _ => "missing",
        };
        RecordedAtUtc = State == "missing" ? null : now;
    }

    public ClassroomHomeworkEntry ToEntry() => new(StudentName, StudentNumber, State, RecordedAtUtc);

    partial void OnStateChanged(string value) => NotifyVisuals();
    partial void OnRecordedAtUtcChanged(DateTimeOffset? value) => OnPropertyChanged(nameof(RecordedText));

    private void NotifyVisuals()
    {
        OnPropertyChanged(nameof(IsSubmitted));
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsMissing));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(RecordedText));
        OnPropertyChanged(nameof(CardBackground));
        OnPropertyChanged(nameof(CardBorderBrush));
        OnPropertyChanged(nameof(StateBrush));
    }

    private static string NormalizeState(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "submitted" => "submitted",
        "pending" => "pending",
        _ => "missing",
    };
}

public sealed record SubjectPillItem(string Name, bool IsSelected);

/// <summary>交册 · SubmitBoard 视图模型：集中查看与整理各科作业提交状态（复用 SeatGrid 的界面控制模型）。</summary>
public sealed partial class SubmitBoardViewModel : ObservableObject
{
    private readonly List<SubmissionCardViewModel> _allCards = new();
    private readonly Dictionary<string, List<SubmissionCardViewModel>> _subjectBuckets = new(StringComparer.Ordinal);
    private readonly IClassroomLanClient _lan;
    private readonly Func<Task<ClassroomHomeworkBoardSnapshot?>>? _pullCloud;
    private readonly Func<ClassroomHomeworkBoardSnapshot, Task<string>>? _publishCloud;
    private readonly Func<bool>? _canUseCloud;
    private readonly Func<bool>? _isLanEnabled;
    private readonly Action<bool>? _setLanEnabled;
    private readonly Action? _openSettings;

    public SubmitBoardViewModel(
        IClassroomLanClient? lanClient = null,
        Func<bool>? canUseCloud = null,
        Func<Task<ClassroomHomeworkBoardSnapshot?>>? pullFromCloud = null,
        Func<ClassroomHomeworkBoardSnapshot, Task<string>>? publishToCloud = null,
        Func<bool>? isLanEnabled = null,
        Action<bool>? setLanEnabled = null,
        Action? openLinkSettings = null)
    {
        _lan = lanClient ?? new ClassroomLanClient();
        _canUseCloud = canUseCloud;
        _pullCloud = pullFromCloud;
        _publishCloud = publishToCloud;
        _isLanEnabled = isLanEnabled;
        _setLanEnabled = setLanEnabled;
        _openSettings = openLinkSettings;
        _lanEnabled = _isLanEnabled?.Invoke() ?? false;
    }

    public ObservableCollection<SubmissionCardViewModel> VisibleCards { get; } = new();
    public ObservableCollection<SubjectPillItem> SubjectPills { get; } = new();
    public ObservableCollection<DiscoveredClassroomDisplay> Devices { get; } = new();
    public ObservableCollection<string> LanSubjects { get; } = new();

    [ObservableProperty] private string _sourceTab = "cloud";
    [ObservableProperty] private string _stateFilter = "all";
    [ObservableProperty] private string _sortMode = "number";
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _className = "尚未载入班级";
    [ObservableProperty] private string _boardDate = DateTime.Today.ToString("yyyy-MM-dd");
    [ObservableProperty] private string _activeSubject = string.Empty;
    [ObservableProperty] private bool _isDemo;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "就绪 · 可从官方云、局域网或 JSON 快照载入作业提交情况";
    [ObservableProperty] private string _errorText = string.Empty;

    [ObservableProperty] private bool _lanEnabled;
    [ObservableProperty] private string _manualEndpoint = string.Empty;
    [ObservableProperty] private string _pairingCode = string.Empty;
    [ObservableProperty] private DiscoveredClassroomDisplay? _selectedDevice;
    [ObservableProperty] private string? _selectedLanSubject;

    [ObservableProperty] private int _submittedCount;
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private int _missingCount;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _submittedPct;

    public bool IsCloudSource => SourceTab == "cloud";
    public bool IsLanSource => SourceTab == "lan";
    public bool IsLocalSource => SourceTab == "local";

    public bool IsFilterAll => StateFilter == "all";
    public bool IsFilterSubmitted => StateFilter == "submitted";
    public bool IsFilterPending => StateFilter == "pending";
    public bool IsFilterMissing => StateFilter == "missing";

    public bool IsSortNumber => SortMode == "number";
    public bool IsSortName => SortMode == "name";
    public bool IsSortMissingFirst => SortMode == "missing";

    public bool HasData => _allCards.Count > 0;
    public bool ShowEmptyState => !HasData;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool CanExport => HasData;
    public bool CanUseCloud => _canUseCloud?.Invoke() ?? false;
    public string CompletionText => TotalCount > 0 ? $"{SubmittedPct}%" : "—";
    public string BoardHeadline => string.IsNullOrWhiteSpace(ActiveSubject) ? ClassName : $"{ClassName} · {ActiveSubject}";
    public string SummaryLine => HasData
        ? $"已交 {SubmittedCount} · 待登记 {PendingCount} · 未交 {MissingCount} · 共 {TotalCount} 人"
        : "尚未载入作业提交记录";
    public string CloudHintText => CanUseCloud
        ? "官方 SECTL 云同步已就绪，点击即可拉取或回传。"
        : "未登录或未开启官方云同步；可在「设置 → 集控与设备」配置。";

    partial void OnSourceTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsCloudSource));
        OnPropertyChanged(nameof(IsLanSource));
        OnPropertyChanged(nameof(IsLocalSource));
        OnPropertyChanged(nameof(CanUseCloud));
        OnPropertyChanged(nameof(CloudHintText));
    }

    partial void OnStateFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterSubmitted));
        OnPropertyChanged(nameof(IsFilterPending));
        OnPropertyChanged(nameof(IsFilterMissing));
        RebuildVisible();
    }

    partial void OnSortModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsSortNumber));
        OnPropertyChanged(nameof(IsSortName));
        OnPropertyChanged(nameof(IsSortMissingFirst));
        RebuildVisible();
    }

    partial void OnSearchTextChanged(string value) => RebuildVisible();
    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));
    partial void OnActiveSubjectChanged(string value) => OnPropertyChanged(nameof(BoardHeadline));
    partial void OnClassNameChanged(string value) => OnPropertyChanged(nameof(BoardHeadline));

    partial void OnLanEnabledChanged(bool value)
    {
        _setLanEnabled?.Invoke(value);
        if (!value)
        {
            Devices.Clear();
            LanSubjects.Clear();
            StatusText = "局域网直连已关闭，不发送任何请求。";
        }
    }

    public void SetSourceTab(string tab) => SourceTab = tab is "lan" or "local" ? tab : "cloud";
    public void SetStateFilter(string filter) => StateFilter = filter is "submitted" or "pending" or "missing" ? filter : "all";
    public void SetSortMode(string sort) => SortMode = sort is "name" or "missing" ? sort : "number";

    public void OpenLinkSettings() => _openSettings?.Invoke();

    public void SyncLanState(bool enabled, string endpoint, string pairingCode)
    {
        LanEnabled = enabled;
        ManualEndpoint = endpoint;
        PairingCode = pairingCode;
    }

    public void ToggleCard(SubmissionCardViewModel card)
    {
        card.CycleState(DateTimeOffset.UtcNow);
        RecountAndRefresh();
    }

    public void ApplyBoardResult(LanBoardResult board, bool isDemo = false)
    {
        ClassName = string.IsNullOrWhiteSpace(board.ClassName) ? "未命名班级" : board.ClassName;
        BoardDate = string.IsNullOrWhiteSpace(board.Date) ? DateTime.Today.ToString("yyyy-MM-dd") : board.Date;
        IsDemo = isDemo;
        var list = board.Entries
            .Select(e => new SubmissionCardViewModel(e.StudentName, e.StudentNumber, e.State, e.RecordedAtUtc))
            .ToList();
        _subjectBuckets[board.Subject] = list;
        SwitchSubject(board.Subject);
        StatusText = $"已载入：{ClassName} · {board.Subject}（{list.Count} 人）";
        ErrorText = string.Empty;
    }

    public void ApplyHomeworkSnapshot(ClassroomHomeworkBoardSnapshot snapshot, bool isDemo = false)
    {
        ClassName = string.IsNullOrWhiteSpace(snapshot.ClassName) ? "未命名班级" : snapshot.ClassName;
        BoardDate = string.IsNullOrWhiteSpace(snapshot.Date) ? DateTime.Today.ToString("yyyy-MM-dd") : snapshot.Date;
        IsDemo = isDemo;
        _subjectBuckets.Clear();
        foreach (var subj in snapshot.Subjects)
        {
            _subjectBuckets[subj.Subject] = subj.Entries
                .Select(e => new SubmissionCardViewModel(e.StudentName, e.StudentNumber, e.State, e.RecordedAtUtc))
                .ToList();
        }
        var active = !string.IsNullOrWhiteSpace(snapshot.ActiveSubject) && _subjectBuckets.ContainsKey(snapshot.ActiveSubject)
            ? snapshot.ActiveSubject
            : _subjectBuckets.Keys.FirstOrDefault() ?? string.Empty;
        SwitchSubject(active);
        StatusText = $"已载入：{ClassName}（{_subjectBuckets.Count} 个科目）";
        ErrorText = string.Empty;
    }

    public void SwitchSubject(string subject)
    {
        ActiveSubject = subject;
        _allCards.Clear();
        if (_subjectBuckets.TryGetValue(subject, out var list))
            _allCards.AddRange(list);

        SubjectPills.Clear();
        foreach (var key in _subjectBuckets.Keys)
            SubjectPills.Add(new SubjectPillItem(key, string.Equals(key, subject, StringComparison.Ordinal)));

        RecountAndRefresh();
    }

    public LanBoardResult? BuildCurrentBoardResult()
    {
        if (_allCards.Count == 0) return null;
        return new LanBoardResult(
            ClassName,
            BoardDate,
            string.IsNullOrWhiteSpace(ActiveSubject) ? "未指定科目" : ActiveSubject,
            DateTimeOffset.UtcNow,
            _allCards.Select(c => c.ToEntry()).ToArray());
    }

    public ClassroomHomeworkBoardSnapshot BuildHomeworkSnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        var subjects = _subjectBuckets.Select(kv => new ClassroomHomeworkSubject(
            kv.Key,
            kv.Value.Select(c => c.ToEntry()).ToArray(),
            now)).ToArray();
        return new ClassroomHomeworkBoardSnapshot(ClassName, BoardDate, ActiveSubject, now, subjects);
    }

    public async Task PullFromCloudAsync(CancellationToken ct = default)
    {
        if (_pullCloud is null || !CanUseCloud)
        {
            ErrorText = CloudHintText;
            return;
        }
        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var snap = await _pullCloud().ConfigureAwait(true);
            if (snap is null || snap.Subjects.Count == 0)
            {
                StatusText = "官方云端暂无教室端发布的作业提交快照。";
                return;
            }
            ApplyHomeworkSnapshot(snap, isDemo: false);
            StatusText = $"已从官方 SECTL 云拉取：{snap.ClassName}（{snap.Subjects.Count} 个科目）";
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "拉取云端作业快照");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task PublishToCloudAsync(CancellationToken ct = default)
    {
        if (!HasData)
        {
            ErrorText = "请先载入或加载演示数据。";
            return;
        }
        if (_publishCloud is null || !CanUseCloud)
        {
            ErrorText = CloudHintText;
            return;
        }
        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var msg = await _publishCloud(BuildHomeworkSnapshot()).ConfigureAwait(true);
            StatusText = msg;
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "发布作业快照");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task DiscoverLanAsync(CancellationToken ct = default)
    {
        if (!LanEnabled)
        {
            ErrorText = "请先开启局域网直连开关。";
            return;
        }
        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var found = await _lan.DiscoverAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(true);
            Devices.Clear();
            foreach (var d in found) Devices.Add(d);
            SelectedDevice = Devices.FirstOrDefault();
            if (SelectedDevice is not null) ManualEndpoint = SelectedDevice.Endpoint;
            StatusText = Devices.Count > 0 ? $"发现 {Devices.Count} 台教室端" : "未发现教室端，请手填 IP:53921";
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "发现教室端");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task PairAndFetchSubjectsAsync(CancellationToken ct = default)
    {
        if (!LanEnabled)
        {
            ErrorText = "请先开启局域网直连开关。";
            return;
        }
        var raw = !string.IsNullOrWhiteSpace(ManualEndpoint) ? ManualEndpoint : SelectedDevice?.Endpoint;
        if (!ClassroomLanEndpoint.TryParse(raw, out var host, out var port))
        {
            ErrorText = "请输入教室端 IP:端口（如 192.168.1.20:53921）。";
            return;
        }
        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var res = await _lan.FetchSubjectsAsync(host, port, PairingCode, ct).ConfigureAwait(true);
            LanSubjects.Clear();
            foreach (var s in res.Subjects) LanSubjects.Add(s);
            SelectedLanSubject = LanSubjects.FirstOrDefault();
            StatusText = $"配对成功 · 读取到 {LanSubjects.Count} 个科目";
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "配对并读取科目");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task FetchLanBoardAsync(CancellationToken ct = default)
    {
        if (!LanEnabled)
        {
            ErrorText = "请先开启局域网直连开关。";
            return;
        }
        var raw = !string.IsNullOrWhiteSpace(ManualEndpoint) ? ManualEndpoint : SelectedDevice?.Endpoint;
        if (!ClassroomLanEndpoint.TryParse(raw, out var host, out var port))
        {
            ErrorText = "请输入教室端地址。";
            return;
        }
        if (string.IsNullOrWhiteSpace(SelectedLanSubject))
        {
            ErrorText = "请先选择科目。";
            return;
        }
        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var board = await _lan.FetchBoardAsync(host, port, PairingCode, SelectedLanSubject!, null, ct).ConfigureAwait(true);
            ApplyBoardResult(board, isDemo: false);
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "拉取局域网作业板");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public bool LoadJsonFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ErrorText = "文件不存在。";
            return false;
        }
        var text = File.ReadAllText(path);
        var snap = ClassroomSnapshotJson.Deserialize<ClassroomHomeworkBoardSnapshot>(text);
        if (snap is { Subjects.Count: > 0 })
        {
            ApplyHomeworkSnapshot(snap, isDemo: false);
            return true;
        }
        ErrorText = "快照 JSON 格式不匹配（需包含 subjects 数组）。";
        return false;
    }

    public void LoadDemoData() => ApplyHomeworkSnapshot(CreateDemoSnapshot(), isDemo: true);

    public static ClassroomHomeworkBoardSnapshot CreateDemoSnapshot()
    {
        string[] names =
        [
            "苏晚晴", "陈屿", "许砚", "沈青禾", "陆明川", "叶临溪", "陈行舟", "许子衿",
            "沈云舒", "叶清和", "顾修远", "林屿", "程星遥", "周听澜", "宋照野", "温临溪",
            "贺予安", "江令仪", "秦砚", "方书白", "苏映雪", "陈晚晴", "许行舟", "沈子衿",
            "陆云舒", "叶明川", "顾清和", "林修远", "程屿", "周星遥", "宋听澜", "温照野",
            "贺临溪", "江予安", "秦令仪", "方砚", "苏向南", "陈映雪", "许晚晴", "沈行舟",
            "陆子衿", "叶云舒", "顾明川", "林清和", "程修远",
        ];
        var now = DateTimeOffset.UtcNow;

        ClassroomHomeworkEntry[] BuildEntries(int submitted, int pending) =>
            names.Select((n, i) =>
            {
                var state = i < submitted ? "submitted" : i < submitted + pending ? "pending" : "missing";
                var ts = state == "missing" ? (DateTimeOffset?)null : now.AddMinutes(-(names.Length - i));
                return new ClassroomHomeworkEntry(n, $"{i + 1:00}", state, ts);
            }).ToArray();

        return new ClassroomHomeworkBoardSnapshot(
            "八年级(3)班",
            DateTime.Today.ToString("yyyy-MM-dd"),
            "数学",
            now,
            new[]
            {
                new ClassroomHomeworkSubject("语文", BuildEntries(41, 2), now),
                new ClassroomHomeworkSubject("数学", BuildEntries(38, 3), now),
                new ClassroomHomeworkSubject("英语", BuildEntries(36, 4), now),
            });
    }

    private void RecountAndRefresh()
    {
        TotalCount = _allCards.Count;
        SubmittedCount = _allCards.Count(c => c.IsSubmitted);
        PendingCount = _allCards.Count(c => c.IsPending);
        MissingCount = _allCards.Count(c => c.IsMissing);
        SubmittedPct = TotalCount > 0 ? (int)Math.Round(SubmittedCount * 100.0 / TotalCount) : 0;

        OnPropertyChanged(nameof(HasData));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CompletionText));
        OnPropertyChanged(nameof(SummaryLine));
        OnPropertyChanged(nameof(CloudHintText));
        OnPropertyChanged(nameof(CanUseCloud));
        RebuildVisible();
    }

    private void RebuildVisible()
    {
        var q = SearchText.Trim();
        IEnumerable<SubmissionCardViewModel> query = _allCards;

        if (StateFilter == "submitted") query = query.Where(c => c.IsSubmitted);
        else if (StateFilter == "pending") query = query.Where(c => c.IsPending);
        else if (StateFilter == "missing") query = query.Where(c => c.IsMissing);

        if (q.Length > 0)
            query = query.Where(c => c.StudentName.Contains(q, StringComparison.OrdinalIgnoreCase)
                                     || c.StudentNumber.Contains(q, StringComparison.OrdinalIgnoreCase));

        query = SortMode switch
        {
            "name" => query.OrderBy(c => c.StudentName, StringComparer.Ordinal),
            "missing" => query.OrderBy(c => c.IsMissing ? 0 : c.IsPending ? 1 : 2)
                .ThenBy(c => c.NumberText, StringComparer.Ordinal),
            _ => query.OrderBy(c => c.NumberText, StringComparer.Ordinal),
        };

        VisibleCards.Clear();
        foreach (var item in query) VisibleCards.Add(item);
    }

    private static string ErrorTextDescribe(Exception ex, string action) =>
        TeachCraft.Shared.ErrorText.Describe(ex, action);
}
