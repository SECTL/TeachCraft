using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Persistence;
using TeachCraft.Roster;

namespace Homework.App;

/// <summary>辑册外层视图层级：作业管理（默认首页）→ 批次管理 → 批次主界面（布置作业为第 2 步弹窗）。</summary>
public enum HomeworkShellView
{
    Assignments,
    Batches,
    Workspace,
}

/// <summary>辑册窗口外壳：在「作业管理 → 批次管理 → 批次主界面」之间导航，
/// 并持有长任务的忙碌状态与关窗守卫；持有本机归档存储，
/// 工作区内容变化经 2 秒防抖写入归档，启动时恢复历史批次。</summary>
public sealed partial class HomeworkViewModel : ObservableObject
{
    private BatchWorkspaceViewModel? _workspace;
    private HomeworkShellView _currentView = HomeworkShellView.Assignments;
    private GradingTemplate? _selectedAssignment;
    private bool _isShowingUnassignedBatches;
    private string _statusText = string.Empty;
    private bool _isBusy;
    private string _busyText = string.Empty;
    private bool _cancelRequested;
    private HomeworkGradingSettings _gradingSettings = HomeworkGradingSettings.Default;
    private IReadOnlyList<GradingTemplate> _gradingTemplates = Array.Empty<GradingTemplate>();
    private IHomeworkBatchStore _batchStore = new NoopHomeworkBatchStore();
    private IRosterLibraryStore? _library;
    private DispatcherTimer? _autosaveTimer;
    private FileSystemWatcher? _externalWatcher;
    private DispatcherTimer? _externalSyncDebounce;
    private DateTimeOffset? _lastProcessedSignalAt;
    private readonly Dictionary<Guid, DateTimeOffset> _lastDiskTimestamps = [];
    private readonly HashSet<Guid> _dirtyBatchIds = [];
    private readonly Dictionary<Guid, HomeworkBatchSnapshot> _pendingExternalConflicts = [];
    private readonly Dictionary<Guid, PageThumbnailCache> _batchCaches = [];
    private bool _historyLoaded;
    private BatchWorkspaceViewModel? _contentWorkspace;

    public HomeworkViewModel()
    {
        Batches.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasBatches));
            OnPropertyChanged(nameof(IsHomeEmpty));
            RebuildAssignmentAndBatchViews();
        };
    }

    public ObservableCollection<BatchSummaryViewModel> Batches { get; } = [];
    public ObservableCollection<AssignmentSummaryViewModel> Assignments { get; } = [];
    public ObservableCollection<BatchSummaryViewModel> FilteredBatches { get; } = [];
    public ObservableCollection<GradingTemplate> AvailableAssignments { get; } = [];

    public bool HasBatches => Batches.Count > 0;
    public bool IsHomeEmpty => !HasBatches;
    public bool HasAssignments => Assignments.Count > 0;
    public bool IsAssignmentsEmpty => !HasAssignments;
    public bool HasFilteredBatches => FilteredBatches.Count > 0;
    public bool IsBatchListEmpty => !HasFilteredBatches;
    public bool HasAvailableAssignments => AvailableAssignments.Count > 0;
    public bool CanBulkAssignUnassigned => _isShowingUnassignedBatches && FilteredBatches.Count > 0;

    public int UnassignedBatchCount { get; private set; }
    public bool HasUnassignedBatches => UnassignedBatchCount > 0;
    public string UnassignedBatchesText => $"未归类历史批次（{UnassignedBatchCount} 份）";

    public HomeworkShellView CurrentView
    {
        get => _currentView;
        private set
        {
            if (!SetProperty(ref _currentView, value)) return;
            RaiseViewVisibility();
        }
    }

    public GradingTemplate? SelectedAssignment
    {
        get => _selectedAssignment;
        private set
        {
            if (!SetProperty(ref _selectedAssignment, value)) return;
            RaiseViewVisibility();
        }
    }

    public bool IsShowingUnassignedBatches
    {
        get => _isShowingUnassignedBatches;
        private set
        {
            if (!SetProperty(ref _isShowingUnassignedBatches, value)) return;
            RaiseViewVisibility();
        }
    }

    public AssignmentSummaryViewModel? SelectedAssignmentSummary =>
        _selectedAssignment is { } active
            ? Assignments.FirstOrDefault(a => a.Id == active.Id)
            : null;

    public bool HasSelectedAssignment => _selectedAssignment is not null;

    public BatchWorkspaceViewModel? Workspace
    {
        get => _workspace;
        private set => SetProperty(ref _workspace, value);
    }

    public bool IsAssignmentsViewVisible => _currentView == HomeworkShellView.Assignments;
    public bool IsBatchListVisible => _currentView == HomeworkShellView.Batches;
    public bool IsWorkspaceOpen => _currentView == HomeworkShellView.Workspace;
    public bool IsHomeVisible => _currentView != HomeworkShellView.Workspace;

    public string TopBarTitle => _currentView switch
    {
        HomeworkShellView.Assignments => "作业管理",
        HomeworkShellView.Batches => _selectedAssignment?.Name ?? (_isShowingUnassignedBatches ? "未归类历史批次" : "批次管理"),
        _ => Workspace?.Title ?? "批次主界面",
    };

    public string TopBarSubtitle => _currentView switch
    {
        HomeworkShellView.Assignments => "先布置或选择作业，再进入批次管理",
        HomeworkShellView.Batches => _selectedAssignment is not null ? "批次管理" : "历史批次",
        _ => "批次主界面",
    };

    public string BatchListHeaderTitle =>
        _selectedAssignment?.Name ?? (_isShowingUnassignedBatches ? "未归类历史批次" : "全部批次");

    public string BatchListSubtitle => _selectedAssignment is not null
        ? "这份作业下的所有批次；新建批次会自动关联该作业，也可点「更换作业…」调整归类。"
        : "尚未关联作业的历史批次（或所属作业已删除）；可点卡片右侧「关联作业…」重新归类，或照常打开查看。";

    public string BatchListEmptyTitle => _isShowingUnassignedBatches ? "所有批次都已归类" : "还没有批次";

    public string BatchListEmptyDescription => _isShowingUnassignedBatches
        ? "当前没有未关联作业的历史批次；返回作业管理即可按作业查看、管理与继续批改。"
        : "新建一个批次，导入扫描的作业页与班级名单，再进入批次主界面匹配与批改。";

    public string WorkspaceBackButtonText =>
        _selectedAssignment is not null || _isShowingUnassignedBatches
            ? "‹ 返回批次管理"
            : "‹ 返回作业管理";

    private void RaiseViewVisibility()
    {
        OnPropertyChanged(nameof(IsAssignmentsViewVisible));
        OnPropertyChanged(nameof(IsBatchListVisible));
        OnPropertyChanged(nameof(IsWorkspaceOpen));
        OnPropertyChanged(nameof(IsHomeVisible));
        OnPropertyChanged(nameof(HasSelectedAssignment));
        OnPropertyChanged(nameof(SelectedAssignmentSummary));
        OnPropertyChanged(nameof(TopBarTitle));
        OnPropertyChanged(nameof(TopBarSubtitle));
        OnPropertyChanged(nameof(BatchListHeaderTitle));
        OnPropertyChanged(nameof(BatchListSubtitle));
        OnPropertyChanged(nameof(BatchListEmptyTitle));
        OnPropertyChanged(nameof(BatchListEmptyDescription));
        OnPropertyChanged(nameof(CanBulkAssignUnassigned));
        OnPropertyChanged(nameof(HasAvailableAssignments));
        OnPropertyChanged(nameof(WorkspaceBackButtonText));
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public void SetStatus(string text) => StatusText = text;

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public string BusyText
    {
        get => _busyText;
        private set => SetProperty(ref _busyText, value);
    }

    public bool CancelRequested
    {
        get => _cancelRequested;
        private set => SetProperty(ref _cancelRequested, value);
    }

    public void BeginNewBatch()
    {
        var batch = HomeworkBatch.Create(NewBatchName());
        if (_selectedAssignment is { } active)
            batch.SetTemplateId(active.Id);
        var summary = new BatchSummaryViewModel(batch);
        Batches.Insert(0, summary); // 归档列表按最近在前；新建批次同样排到顶部。
        OnPropertyChanged(nameof(HasBatches));
        OnPropertyChanged(nameof(IsHomeEmpty));
        OpenWorkspace(batch, summary);
        StatusText = _selectedAssignment is { } tpl
            ? $"已为「{tpl.Name}」创建 {batch.Name}，可以导入名单与作业页了。"
            : $"已创建 {batch.Name}，可以导入名单与作业页了。";
    }

    /// <summary>从「作业管理」进入指定作业的「批次管理」列表。</summary>
    public void OpenAssignmentBatches(GradingTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        FlushAutosave();
        LeaveActiveWorkspaceIfAny();
        _selectedAssignment = _gradingTemplates.FirstOrDefault(t => t.Id == template.Id) ?? template;
        _isShowingUnassignedBatches = false;
        RebuildAssignmentAndBatchViews();
        CurrentView = HomeworkShellView.Batches;
        RaiseViewVisibility();
        StatusText = $"已进入「{_selectedAssignment.Name}」的批次管理。";
    }

    /// <summary>从「作业管理」查看未关联作业的历史批次（或所属作业已被删除的批次）。</summary>
    public void OpenUnassignedBatches()
    {
        FlushAutosave();
        LeaveActiveWorkspaceIfAny();
        _selectedAssignment = null;
        _isShowingUnassignedBatches = true;
        RebuildAssignmentAndBatchViews();
        CurrentView = HomeworkShellView.Batches;
        RaiseViewVisibility();
        StatusText = "正在查看未归类历史批次。";
    }

    /// <summary>从「批次管理」返回「作业管理」首页。</summary>
    public void BackToAssignments()
    {
        FlushAutosave();
        LeaveActiveWorkspaceIfAny();
        _selectedAssignment = null;
        _isShowingUnassignedBatches = false;
        RebuildAssignmentAndBatchViews();
        CurrentView = HomeworkShellView.Assignments;
        RaiseViewVisibility();
        StatusText = "已返回作业管理。";
    }

    /// <summary>批次名按序号递增并避开现存名称；删除过批次后也不会撞名。</summary>
    private string NewBatchName()
    {
        var taken = new HashSet<string>(Batches.Select(b => b.Title), StringComparer.Ordinal);
        for (var i = 1; ; i++)
        {
            var candidate = $"批次{i}";
            if (taken.Add(candidate)) return candidate;
        }
    }

    public void OpenBatch(BatchSummaryViewModel summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        OpenWorkspace(summary.Batch, summary);
        StatusText = $"已打开 {summary.Title}。";
    }

    public void BackToHome()
    {
        // 回上一级前把工作区里的改动同步到卡片，避免数字停留在进入时的旧值。
        foreach (var summary in Batches)
            if (Workspace is not null && ReferenceEquals(summary.Batch, Workspace.Batch))
                summary.Refresh();

        // 防抖还没到点的改动在这里落盘，不能等到关窗才写。
        FlushAutosave();
        LeaveActiveWorkspaceIfAny();
        RebuildAssignmentAndBatchViews();

        if (_selectedAssignment is not null || _isShowingUnassignedBatches)
        {
            CurrentView = HomeworkShellView.Batches;
            StatusText = "已返回批次管理。";
        }
        else
        {
            CurrentView = HomeworkShellView.Assignments;
            StatusText = "已返回作业管理。";
        }
        RaiseViewVisibility();
    }

    private void LeaveActiveWorkspaceIfAny()
    {
        // 工作区即将被丢弃：先停止后台预览/补图渲染并退订内容事件，别让它之后再往脏表里登记任何批次。
        if (_contentWorkspace is { } leaving)
        {
            leaving.CancelBackgroundWork();
            leaving.ContentChanged -= OnWorkspaceContentChanged;
            _contentWorkspace = null;
        }
        Workspace = null;
    }

    /// <summary>获取或创建指定批次共用的缩略图 / 高清预览缓存；同一批次在窗口会话内始终复用同一目录。</summary>
    public PageThumbnailCache GetOrCreateCache(Guid batchId)
    {
        if (!_batchCaches.TryGetValue(batchId, out var cache))
        {
            cache = new PageThumbnailCache();
            _batchCaches[batchId] = cache;
        }
        return cache;
    }

    /// <summary>窗口关闭时统一释放所有批次的缩略图临时目录与外部同步监听。</summary>
    public void DisposeCaches()
    {
        StopExternalSyncWatcher();
        _contentWorkspace?.CancelBackgroundWork();
        foreach (var cache in _batchCaches.Values)
            cache.Dispose();
        _batchCaches.Clear();
    }

    public void BeginBusy(string text)
    {
        BusyText = text;
        CancelRequested = false;
        IsBusy = true;
    }

    public void EndBusy()
    {
        IsBusy = false;
        BusyText = string.Empty;
        CancelRequested = false;
    }

    /// <summary>忙碌遮罩上的「取消」按钮入口；Core 导入器会在下一个检查点停下。</summary>
    public void RequestCancel()
    {
        if (!IsBusy || CancelRequested) return;
        CancelRequested = true;
        BusyText = string.IsNullOrEmpty(BusyText) ? "正在取消…" : BusyText + "（正在取消…）";
    }

    /// <summary>任意未提交且含页的批次（包括已返回首页的）在关窗前都要确认。</summary>
    public bool ShouldConfirmClose() =>
        Batches.Any(summary => summary.Batch.State == HomeworkBatchState.Editing
                               && summary.Batch.Pages.Count > 0);

    /// <summary>注入本机归档存储并恢复历史批次（按更新时间降序）。
    /// 已恢复过或列表里已有批次（走查演示）时不重复读取；走查注入的 Noop 存储读不到任何归档。</summary>
    public void AttachStore(IHomeworkBatchStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _batchStore = store;

        // 自动保存计时器只在有 Avalonia 应用时存在；单元测试里没有定时器，靠 FlushAutosave 直调。
        if (Application.Current is not null && _autosaveTimer is null)
        {
            _autosaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _autosaveTimer.Tick += (_, _) => FlushAutosave();
            _autosaveTimer.Start();
        }

        if (_historyLoaded || Batches.Count > 0) return;
        _historyLoaded = true;

        IReadOnlyList<HomeworkBatchSnapshot> snapshots;
        try
        {
            snapshots = store.List();
        }
        catch (Exception)
        {
            // 归档根整个读不出来（权限 / 损坏）时按「没有历史」处理：窗口照常打开，如实提示，不崩启动。
            StatusText = "读取本机归档失败：请检查存储权限。";
            return;
        }

        var restored = 0;
        var skipped = 0;
        ExternalBatchSyncSignal? currentSignal = null;
        if (store is FileHomeworkBatchStore fileBatchStore)
        {
            currentSignal = new ExternalBatchSyncSignalStore(fileBatchStore.RootDirectory).TryRead();
            if (currentSignal is not null && DateTimeOffset.UtcNow - currentSignal.UpdatedAtUtc > TimeSpan.FromMinutes(10))
                currentSignal = null;
        }
        foreach (var snapshot in snapshots)
        {
            try
            {
                var summary = new BatchSummaryViewModel(HomeworkBatch.Restore(snapshot));
                summary.ApplyExternalSignal(currentSignal);
                Batches.Add(summary);
                _lastDiskTimestamps[snapshot.Id] = snapshot.UpdatedAt;
                restored++;
            }
            catch (HomeworkException)
            {
                // 单份归档损坏或版本不符只跳过，不连累其它归档。
                skipped++;
            }
        }

        OnPropertyChanged(nameof(HasBatches));
        OnPropertyChanged(nameof(IsHomeEmpty));
        RebuildAssignmentAndBatchViews();

        var text = restored > 0 ? $"已从本机恢复 {restored} 份作业归档。" : string.Empty;
        if (skipped > 0) text += $"{skipped} 份归档无法读取，已跳过。";
        if (text.Length > 0) StatusText = text.Trim();
    }

    /// <summary>
    /// 监听本机归档目录，实时接收来自 TeachCraft.Mcp / WorkBuddy 的外部写入或进度信号。
    /// 仅在桌面运行态（非走查/非单元测试）由窗口启用，并在关闭时释放。
    /// </summary>
    public void StartExternalSyncWatcher()
    {
        if (_externalWatcher is not null || _batchStore is not FileHomeworkBatchStore fileStore)
            return;

        try
        {
            Directory.CreateDirectory(fileStore.RootDirectory);
            var watcher = new FileSystemWatcher(fileStore.RootDirectory)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                EnableRaisingEvents = true,
            };

            void OnFsChanged(object sender, FileSystemEventArgs args)
            {
                var name = args.Name ?? string.Empty;
                if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return;
                if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, ExternalBatchSyncSignalStore.SignalFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (_externalWatcher is null) return;
                    _externalSyncDebounce ??= BuildSyncDebounceTimer();
                    _externalSyncDebounce.Stop();
                    _externalSyncDebounce.Start();
                });
            }

            watcher.Changed += OnFsChanged;
            watcher.Created += OnFsChanged;
            watcher.Renamed += (s, e) => OnFsChanged(s, e);
            _externalWatcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // 监听创建失败时退化为手动打开/切换时加载，不影响正常使用。
        }
    }

    public void StopExternalSyncWatcher()
    {
        _externalSyncDebounce?.Stop();
        _externalSyncDebounce = null;
        if (_externalWatcher is { } watcher)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
            _externalWatcher = null;
        }
    }

    private DispatcherTimer BuildSyncDebounceTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            TrySyncExternalChanges();
        };
        return timer;
    }

    /// <summary>
    /// 检查本机存储中是否有比当前内存更新的批次写入或外部进度信号，若有则无损热刷新界面与工作区。
    /// </summary>
    public bool TrySyncExternalChanges(Guid? batchIdHint = null)
    {
        if (_batchStore is NoopHomeworkBatchStore) return false;

        ExternalBatchSyncSignal? signal = null;
        var hasNewSignal = false;
        if (_batchStore is FileHomeworkBatchStore fileStore)
        {
            signal = new ExternalBatchSyncSignalStore(fileStore.RootDirectory).TryRead();
            if (signal is not null && (!_lastProcessedSignalAt.HasValue || signal.UpdatedAtUtc > _lastProcessedSignalAt.Value))
            {
                _lastProcessedSignalAt = signal.UpdatedAtUtc;
                hasNewSignal = true;
                if (signal.Action is "match-progress" or "grade-progress" or "tool-progress" or "tool-done" &&
                    Workspace is { } liveWs && liveWs.Batch.Id == signal.BatchId)
                {
                    liveWs.ApplyExternalProgressSignal(signal);
                }
            }
        }

        IReadOnlyList<HomeworkBatchSnapshot> snapshots;
        if (batchIdHint is { } targetId)
        {
            var single = _batchStore.Load(targetId);
            snapshots = single is not null ? [single] : Array.Empty<HomeworkBatchSnapshot>();
        }
        else if (signal is { } sig && sig.BatchId != Guid.Empty)
        {
            var single = _batchStore.Load(sig.BatchId);
            snapshots = single is not null ? [single] : Array.Empty<HomeworkBatchSnapshot>();
        }
        else
        {
            snapshots = _batchStore.List();
        }

        var synced = false;
        foreach (var snapshot in snapshots)
        {
            var existing = Batches.FirstOrDefault(b => b.Batch.Id == snapshot.Id);
            if (existing is null)
            {
                try
                {
                    var created = new BatchSummaryViewModel(HomeworkBatch.Restore(snapshot));
                    created.ApplyExternalSignal(signal);
                    Batches.Insert(0, created);
                    _lastDiskTimestamps[snapshot.Id] = snapshot.UpdatedAt;
                    OnPropertyChanged(nameof(HasBatches));
                    OnPropertyChanged(nameof(IsHomeEmpty));
                    synced = true;
                }
                catch (HomeworkException) { }
                continue;
            }

            if (!IsDiskSnapshotNewer(existing.Batch, snapshot))
            {
                if (hasNewSignal && signal is { Action: "match" or "grade" } &&
                    signal.BatchId == snapshot.Id && Workspace is { } sameWs && sameWs.Batch.Id == snapshot.Id)
                {
                    sameWs.RefreshFromExternalSnapshot(snapshot, signal);
                    synced = true;
                }
                continue;
            }

            // 本窗口有未保存的修改，磁盘上却是别的程序写的新版本：不能整份替换（审计 P1-1）。
            // 旧实现直接 ApplyExternalSnapshot 并清掉脏标记——老师刚改的那一页无提示消失，
            // 自动保存也不会再把它写回去。现在停在冲突上，由老师决定载入外部版本还是保留自己的修改。
            if (_dirtyBatchIds.Contains(snapshot.Id))
            {
                var sameAsPending = _pendingExternalConflicts.TryGetValue(snapshot.Id, out var pending)
                                    && pending.Revision == snapshot.Revision
                                    && pending.UpdatedAt == snapshot.UpdatedAt;
                _pendingExternalConflicts[snapshot.Id] = snapshot;
                if (!sameAsPending)
                {
                    StatusText = $"「{existing.Title}」刚被其他程序修改；这里还有未保存的修改，未自动载入外部版本。";
                    ExternalConflictDetected?.Invoke(this, new ExternalBatchConflictEventArgs(snapshot.Id, existing.Title));
                }
                continue;
            }

            try
            {
                existing.Batch.ApplyExternalSnapshot(snapshot);
                existing.Refresh();
                _dirtyBatchIds.Remove(snapshot.Id);
                _pendingExternalConflicts.Remove(snapshot.Id);
                _lastDiskTimestamps[snapshot.Id] = snapshot.UpdatedAt;

                var matchingSignal = signal is not null && signal.BatchId == snapshot.Id ? signal : null;
                if (Workspace is { } openWs && openWs.Batch.Id == snapshot.Id)
                    openWs.RefreshFromExternalSnapshot(snapshot, matchingSignal);

                if (matchingSignal is not null)
                    StatusText = matchingSignal.SummaryText;
                else
                    StatusText = $"已实时同步「{existing.Title}」的外部变更。";
                synced = true;
            }
            catch (HomeworkException) { }
        }

        if (hasNewSignal && signal is not null)
        {
            foreach (var b in Batches)
                b.ApplyExternalSignal(signal);
        }

        return synced;
    }

    /// <summary>
    /// 磁盘上的这一份是不是比内存里的新。
    /// 归档版本号是精确依据：两处写入落在同一个时钟节拍里（时间戳相同）时，
    /// 旧的「UpdatedAt &lt;= known 就跳过」会把外部写入当成没有发生。旧格式归档（两边都没有版本号）才退回时间戳。
    /// </summary>
    private bool IsDiskSnapshotNewer(HomeworkBatch batch, HomeworkBatchSnapshot snapshot)
    {
        if (snapshot.Revision > 0 || batch.Revision > 0)
            return snapshot.Revision > batch.Revision;

        return !_lastDiskTimestamps.TryGetValue(snapshot.Id, out var known) || snapshot.UpdatedAt > known;
    }

    /// <summary>
    /// 本窗口有未保存的修改、磁盘上却出现了别的程序写入的新版本（审计 P1-1）。
    /// 窗口订阅后弹确认框；没人订阅时只写状态栏，冲突留在 <see cref="ResolveExternalConflict"/> 里等老师决定。
    /// </summary>
    public event EventHandler<ExternalBatchConflictEventArgs>? ExternalConflictDetected;

    public bool HasExternalConflict(Guid batchId) => _pendingExternalConflicts.ContainsKey(batchId);

    /// <summary>老师选「载入外部版本」：放弃本窗口未保存的修改，整份换成磁盘上的新版本。</summary>
    public bool ResolveExternalConflict(Guid batchId, ExternalConflictResolution resolution)
    {
        if (!_pendingExternalConflicts.TryGetValue(batchId, out var external)) return false;
        var existing = Batches.FirstOrDefault(b => b.Batch.Id == batchId);
        if (existing is null)
        {
            _pendingExternalConflicts.Remove(batchId);
            return false;
        }

        if (resolution == ExternalConflictResolution.LoadExternal)
        {
            try
            {
                existing.Batch.ApplyExternalSnapshot(external);
            }
            catch (HomeworkException)
            {
                StatusText = "外部版本无法载入（数据已变化），请重新打开这个批次。";
                return false;
            }

            existing.Refresh();
            _dirtyBatchIds.Remove(batchId);
            _lastDiskTimestamps[batchId] = external.UpdatedAt;
            if (Workspace is { } openWs && openWs.Batch.Id == batchId)
                openWs.RefreshFromExternalSnapshot(external);
            _pendingExternalConflicts.Remove(batchId);
            StatusText = $"已载入「{existing.Title}」的外部版本，本窗口未保存的修改已放弃。";
            return true;
        }

        // 保留本窗口的修改：盖到外部版本之上（磁盘版本 + 1），这是老师明确选的方向。
        var local = existing.Batch.Snapshot(DateTimeOffset.Now);
        var disk = _batchStore.Load(batchId);
        var forced = disk is null ? local : local with { Revision = disk.Revision + 1 };
        if (!_batchStore.Save(forced))
        {
            StatusText = _batchStore.LastError ?? "覆盖外部版本失败：请检查本机存储权限。";
            return false;
        }

        existing.Batch.MarkSaved(forced.Revision);
        _dirtyBatchIds.Remove(batchId);
        _lastDiskTimestamps[batchId] = forced.UpdatedAt;
        _pendingExternalConflicts.Remove(batchId);
        existing.Refresh();
        StatusText = $"已用本窗口的修改覆盖「{existing.Title}」的外部版本。";
        return true;
    }

    /// <summary>
    /// 把登记为脏的批次写进本机归档：只写有页的批次，空批次不落盘。
    /// 2 秒防抖计时器到点、返回首页与关窗前都会调用；失败时保留脏标记，
    /// 状态栏如实提示，等待下一次内容变化或再次落盘。
    /// </summary>
    public void FlushAutosave()
    {
        _autosaveTimer?.Stop();
        if (_dirtyBatchIds.Count == 0) return;
        if (_batchStore is NoopHomeworkBatchStore || !_historyLoaded) return;

        var saved = false;
        var failed = false;
        foreach (var summary in Batches)
        {
            if (!_dirtyBatchIds.Contains(summary.Batch.Id)) continue;
            if (summary.Batch.Pages.Count == 0)
            {
                _dirtyBatchIds.Remove(summary.Batch.Id);
                continue;
            }

            var snapshot = summary.Batch.Snapshot(DateTimeOffset.Now);
            if (_batchStore.Save(snapshot))
            {
                // 写盘成功：内存版本跟上磁盘版本，下一次快照才是「磁盘版本 + 1」。
                summary.Batch.MarkSaved(snapshot.Revision);
                _dirtyBatchIds.Remove(summary.Batch.Id);
                _lastDiskTimestamps[summary.Batch.Id] = snapshot.UpdatedAt;
                // Snapshot 写入了新的 UpdatedAt，卡片上的「更新于」要刷新一次才不会停在旧时间。
                summary.Refresh();
                saved = true;
            }
            else
            {
                failed = true;
            }
        }

        if (failed)
            StatusText = _batchStore.LastError ?? "自动保存失败：请检查本机存储权限。";
        else if (saved)
            StatusText = $"自动保存 · {DateTimeOffset.Now:HH:mm:ss}";
    }

    /// <summary>打开指定 ID 或名称的批次（优先复用当前已打开工作区，同步磁盘外部更新后切换）。</summary>
    public BatchWorkspaceViewModel? OpenBatchByIdOrName(Guid? batchId, string? batchName = null)
    {
        FlushAutosave();
        TrySyncExternalChanges(batchId);

        if (Workspace is { } current)
        {
            var sameById = batchId is { } targetId && current.Batch.Id == targetId;
            var sameByName = !batchId.HasValue
                && !string.IsNullOrWhiteSpace(batchName)
                && string.Equals(current.Batch.Name, batchName.Trim(), StringComparison.OrdinalIgnoreCase);
            var sameLatest = !batchId.HasValue && string.IsNullOrWhiteSpace(batchName);
            if (sameById || sameByName || sameLatest)
                return current;
        }

        BatchSummaryViewModel? target = null;
        if (batchId is { } id)
            target = Batches.FirstOrDefault(b => b.Batch.Id == id);

        if (target is null && !string.IsNullOrWhiteSpace(batchName))
        {
            var trimmed = batchName.Trim();
            target = Batches.FirstOrDefault(b => string.Equals(b.Title, trimmed, StringComparison.OrdinalIgnoreCase))
                ?? Batches.FirstOrDefault(b => b.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
        }

        if (target is null && !batchId.HasValue && string.IsNullOrWhiteSpace(batchName))
            target = Batches.FirstOrDefault();

        if (target is null)
            return null;

        OpenBatch(target);
        return Workspace;
    }

    /// <summary>记录当前内存批次已由外部 Live 通道同步落盘的时间戳，防止监听防抖重复刷新。</summary>
    public void RecordDiskSyncTimestamp(Guid batchId, DateTimeOffset updatedAt, ExternalBatchSyncSignal? signal = null)
    {
        _dirtyBatchIds.Remove(batchId);
        _lastDiskTimestamps[batchId] = updatedAt;
        if (signal is not null)
            _lastProcessedSignalAt = signal.UpdatedAtUtc;
        foreach (var summary in Batches)
        {
            if (summary.Batch.Id == batchId)
            {
                summary.Refresh();
                if (signal is not null)
                    summary.ApplyExternalSignal(signal);
            }
        }
    }

    /// <summary>立刻持久化外部 Live 变更并同步首页摘要与时间戳（失败时保留脏标记以待重试）。</summary>
    public bool SaveBatchSnapshotImmediate(HomeworkBatch batch, ExternalBatchSyncSignal? signal = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (_batchStore is NoopHomeworkBatchStore || batch.Pages.Count == 0)
            return true;

        var snapshot = batch.Snapshot(DateTimeOffset.Now);
        if (!_batchStore.Save(snapshot))
            return false;

        batch.MarkSaved(snapshot.Revision);
        RecordDiskSyncTimestamp(snapshot.Id, snapshot.UpdatedAt, signal);
        return true;
    }

    /// <summary>
    /// 删除一份作业归档：只删本机归档 JSON，不动任何源文件。
    /// 删的是当前打开的批次时先回首页；存储删除失败时如实提示。
    /// </summary>
    public void DeleteBatch(BatchSummaryViewModel summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        _dirtyBatchIds.Remove(summary.Batch.Id);
        _pendingExternalConflicts.Remove(summary.Batch.Id);
        if (Workspace is not null && ReferenceEquals(Workspace.Batch, summary.Batch))
            BackToHome();

        Batches.Remove(summary);
        if (_batchCaches.Remove(summary.Batch.Id, out var removedCache))
            removedCache.Dispose();
        new FileEssayEvaluationSheetStore().DeleteBatchSheets(summary.Batch.Id);
        var deleted = _batchStore.Delete(summary.Batch.Id);
        OnPropertyChanged(nameof(HasBatches));
        OnPropertyChanged(nameof(IsHomeEmpty));
        StatusText = deleted
            ? $"已删除「{summary.Title}」的本机归档；源文件不会被删除。"
            : _batchStore.LastError ?? "删除归档失败：请检查本机存储权限。";
    }

    /// <summary>批改开关与模板列表属于整个窗口而非单个批次；新开的批次沿用同一份选择。</summary>
    public void ConfigureGrading(HomeworkGradingSettings settings, IReadOnlyList<GradingTemplate> templates)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(templates);
        _gradingSettings = settings;
        _gradingTemplates = templates;
        if (_selectedAssignment is { } current)
        {
            _selectedAssignment = templates.FirstOrDefault(t => t.Id == current.Id);
            if (_selectedAssignment is null && _currentView == HomeworkShellView.Batches && !_isShowingUnassignedBatches)
                _isShowingUnassignedBatches = true;
        }
        Workspace?.ConfigureGrading(settings, templates);
        RebuildAssignmentAndBatchViews();
        RaiseViewVisibility();
    }

    /// <summary>重命名指定批次（包括已提交的历史批次），并立即持久化到本机归档。</summary>
    public bool RenameBatch(BatchSummaryViewModel summary, string newName)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var trimmed = (newName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            StatusText = "批次名称不能为空。";
            return false;
        }
        if (trimmed.Length > 80)
        {
            StatusText = "批次名称过长（最多 80 个字）。";
            return false;
        }

        var previousName = summary.Batch.Name;
        if (string.Equals(previousName, trimmed, StringComparison.Ordinal))
        {
            StatusText = $"批次名称未变化，仍为「{trimmed}」。";
            return true;
        }

        summary.Batch.Rename(trimmed);
        if (!PersistBatchMetadata(summary))
        {
            summary.Batch.Rename(previousName);
            return false;
        }

        summary.Refresh();
        if (Workspace is { } ws && ReferenceEquals(ws.Batch, summary.Batch))
            ws.RefreshTitle();
        OnPropertyChanged(nameof(TopBarTitle));
        StatusText = $"已将「{previousName}」重命名为「{trimmed}」。";
        return true;
    }

    /// <summary>将指定批次关联（或重新归类 / 解除关联）到某份作业，并立即持久化归档元数据。</summary>
    public bool AssignBatchToAssignment(BatchSummaryViewModel summary, GradingTemplate? template)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var previousId = summary.Batch.TemplateId;
        var nextId = template?.Id;
        if (previousId == nextId)
        {
            StatusText = template is not null
                ? $"「{summary.Title}」已关联到作业「{template.Name}」。"
                : $"「{summary.Title}」当前已是未关联状态。";
            return true;
        }

        summary.Batch.SetTemplateId(nextId);
        if (!PersistBatchMetadata(summary))
        {
            summary.Batch.SetTemplateId(previousId);
            return false;
        }

        summary.Refresh();
        RebuildAssignmentAndBatchViews();
        RaiseViewVisibility();
        StatusText = template is not null
            ? $"已将「{summary.Title}」关联到作业「{template.Name}」。"
            : $"已解除「{summary.Title}」的作业关联，已移入未归类历史批次。";
        return true;
    }

    /// <summary>将多份未归类批次一次性关联到指定作业（逐份持久化，遇失败立即回滚失败项）。</summary>
    public int AssignBatchesToAssignment(IReadOnlyList<BatchSummaryViewModel> summaries, GradingTemplate template)
    {
        ArgumentNullException.ThrowIfNull(summaries);
        ArgumentNullException.ThrowIfNull(template);

        var moved = 0;
        var failed = 0;
        foreach (var summary in summaries)
        {
            var previousId = summary.Batch.TemplateId;
            if (previousId == template.Id) continue;

            summary.Batch.SetTemplateId(template.Id);
            if (!PersistBatchMetadata(summary))
            {
                summary.Batch.SetTemplateId(previousId);
                failed++;
                continue;
            }
            summary.Refresh();
            moved++;
        }

        RebuildAssignmentAndBatchViews();
        RaiseViewVisibility();
        StatusText = failed > 0
            ? $"已关联 {moved} 份批次到「{template.Name}」，{failed} 份写入归档失败。"
            : $"已将 {moved} 份批次全部关联到作业「{template.Name}」。";
        return moved;
    }

    private bool PersistBatchMetadata(BatchSummaryViewModel summary)
    {
        if (_batchStore is NoopHomeworkBatchStore || summary.Batch.Pages.Count == 0)
            return true;

        var snapshot = summary.Batch.Snapshot(DateTimeOffset.Now);
        if (!_batchStore.Save(snapshot))
        {
            StatusText = _batchStore.LastError ?? "保存批次信息失败：请检查本机存储权限。";
            return false;
        }

        summary.Batch.MarkSaved(snapshot.Revision);
        _dirtyBatchIds.Remove(summary.Batch.Id);
        _lastDiskTimestamps[summary.Batch.Id] = snapshot.UpdatedAt;
        return true;
    }

    private void RebuildAssignmentAndBatchViews()
    {
        var templateIds = _gradingTemplates.Select(t => t.Id).ToHashSet();

        AvailableAssignments.Clear();
        Assignments.Clear();
        foreach (var template in _gradingTemplates)
        {
            AvailableAssignments.Add(template);
            var matched = Batches.Where(b => b.Batch.TemplateId == template.Id).ToList();
            Assignments.Add(new AssignmentSummaryViewModel(template, matched));
        }

        foreach (var batch in Batches)
            batch.SetTemplateLink(batch.Batch.TemplateId is { } tid && templateIds.Contains(tid));

        UnassignedBatchCount = Batches.Count(b => b.Batch.TemplateId is not { } tid || !templateIds.Contains(tid));
        OnPropertyChanged(nameof(HasAssignments));
        OnPropertyChanged(nameof(IsAssignmentsEmpty));
        OnPropertyChanged(nameof(HasAvailableAssignments));
        OnPropertyChanged(nameof(UnassignedBatchCount));
        OnPropertyChanged(nameof(HasUnassignedBatches));
        OnPropertyChanged(nameof(UnassignedBatchesText));
        OnPropertyChanged(nameof(SelectedAssignmentSummary));

        FilteredBatches.Clear();
        IEnumerable<BatchSummaryViewModel> viewBatches;
        if (_selectedAssignment is { } active)
            viewBatches = Batches.Where(b => b.Batch.TemplateId == active.Id);
        else if (_isShowingUnassignedBatches)
            viewBatches = Batches.Where(b => b.Batch.TemplateId is not { } tid || !templateIds.Contains(tid));
        else
            viewBatches = Batches;

        foreach (var b in viewBatches)
            FilteredBatches.Add(b);

        OnPropertyChanged(nameof(HasFilteredBatches));
        OnPropertyChanged(nameof(IsBatchListEmpty));
        OnPropertyChanged(nameof(CanBulkAssignUnassigned));
    }

    /// <summary>
    /// 注入本机名单库：工作区据此登记「辑册引用了哪份名单的哪一版」，并提示名单库里有新版可升级。
    /// 传 null（走查 / 测试）时完全不碰名单库文件。
    /// </summary>
    public void AttachLibrary(IRosterLibraryStore? library) => _library = library;

    private void OpenWorkspace(HomeworkBatch batch, BatchSummaryViewModel summary)
    {
        if (_contentWorkspace is { } previous)
            previous.ContentChanged -= OnWorkspaceContentChanged;

        var workspace = new BatchWorkspaceViewModel(batch, library: _library);
        workspace.ContentChanged += OnWorkspaceContentChanged;
        _contentWorkspace = workspace;
        workspace.ConfigureGrading(_gradingSettings, _gradingTemplates);
        var preferredTemplateId = batch.TemplateId ?? _selectedAssignment?.Id;
        if (preferredTemplateId is { } tid &&
            workspace.GradingTemplates.FirstOrDefault(t => t.Id == tid) is { } matchedTemplate)
        {
            workspace.SelectedGradingTemplate = matchedTemplate;
        }
        workspace.AbandonRequested += (_, _) => BackToHome();

        // 重开或从归档恢复已有页的批次时：
        // 1) 若待处理页已清空（如批改完成后返回重进），切到「全部」列表与胶片条；
        // 2) 自动选中第一张可见页并挂载批次缓存（复用已有缩略图 / 后台从本机原图补渲），
        //    全过程不改写批次实体也不触发 ContentChanged。
        if (batch.Pages.Count > 0)
        {
            if (workspace.PendingPages.Count == 0 && !workspace.ShowAllPages)
                workspace.ShowAllPages = true;
            if (workspace.SelectedPage is null && workspace.VisiblePages.FirstOrDefault() is { } firstPage)
                workspace.SelectPage(firstPage);
            workspace.AttachThumbnailCache(GetOrCreateCache(batch.Id));
        }

        Workspace = workspace;
        CurrentView = HomeworkShellView.Workspace;
        RaiseViewVisibility();
        summary.Refresh();
    }

    /// <summary>工作区内容变化：登记脏批次、刷新首页卡片并重启 2 秒防抖计时器。</summary>
    private void OnWorkspaceContentChanged(object? sender, EventArgs e)
    {
        if (sender is not BatchWorkspaceViewModel workspace) return;

        _dirtyBatchIds.Add(workspace.Batch.Id);
        foreach (var summary in Batches)
            if (ReferenceEquals(summary.Batch, workspace.Batch))
                summary.Refresh();
        RebuildAssignmentAndBatchViews();

        _autosaveTimer?.Stop();
        _autosaveTimer?.Start();
    }
}
