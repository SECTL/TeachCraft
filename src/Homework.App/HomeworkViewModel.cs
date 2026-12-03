using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Persistence;

namespace Homework.App;

/// <summary>辑册窗口外壳：首页批次列表与单个批次工作区之间导航，
/// 并持有长任务的忙碌状态与关窗守卫；持有本机归档存储，
/// 工作区内容变化经 2 秒防抖写入归档，启动时恢复历史批次。</summary>
public sealed partial class HomeworkViewModel : ObservableObject
{
    private BatchWorkspaceViewModel? _workspace;
    private bool _isWorkspaceOpen;
    private bool _isHomeVisible = true;
    private string _statusText = string.Empty;
    private bool _isBusy;
    private string _busyText = string.Empty;
    private bool _cancelRequested;
    private HomeworkGradingSettings _gradingSettings = HomeworkGradingSettings.Default;
    private IReadOnlyList<GradingTemplate> _gradingTemplates = Array.Empty<GradingTemplate>();
    private IHomeworkBatchStore _batchStore = new NoopHomeworkBatchStore();
    private DispatcherTimer? _autosaveTimer;
    private readonly HashSet<Guid> _dirtyBatchIds = [];
    private bool _historyLoaded;
    private BatchWorkspaceViewModel? _contentWorkspace;

    public ObservableCollection<BatchSummaryViewModel> Batches { get; } = [];

    public bool HasBatches => Batches.Count > 0;
    public bool IsHomeEmpty => !HasBatches;

    public BatchWorkspaceViewModel? Workspace
    {
        get => _workspace;
        private set => SetProperty(ref _workspace, value);
    }

    public bool IsWorkspaceOpen
    {
        get => _isWorkspaceOpen;
        private set => SetProperty(ref _isWorkspaceOpen, value);
    }

    public bool IsHomeVisible
    {
        get => _isHomeVisible;
        private set => SetProperty(ref _isHomeVisible, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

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
        var summary = new BatchSummaryViewModel(batch);
        Batches.Insert(0, summary); // 归档列表按最近在前；新建批次同样排到顶部。
        OnPropertyChanged(nameof(HasBatches));
        OnPropertyChanged(nameof(IsHomeEmpty));
        OpenWorkspace(batch, summary);
        StatusText = $"已创建 {batch.Name}，可以导入名单与作业页了。";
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
        // 回首页前把工作区里的改动同步到卡片，避免首页数字停留在进入时的旧值。
        foreach (var summary in Batches)
            if (Workspace is not null && ReferenceEquals(summary.Batch, Workspace.Batch))
                summary.Refresh();

        // 防抖还没到点的改动在这里落盘，不能等到关窗才写。
        FlushAutosave();

        // 工作区即将被丢弃：先退订内容事件，别让它之后再往脏表里登记任何批次。
        if (_contentWorkspace is { } leaving)
        {
            leaving.ContentChanged -= OnWorkspaceContentChanged;
            _contentWorkspace = null;
        }

        Workspace = null;
        IsWorkspaceOpen = false;
        IsHomeVisible = true;
        StatusText = "已返回批次列表。";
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
        foreach (var snapshot in snapshots)
        {
            try
            {
                Batches.Add(new BatchSummaryViewModel(HomeworkBatch.Restore(snapshot)));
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

        var text = restored > 0 ? $"已从本机恢复 {restored} 份作业归档。" : string.Empty;
        if (skipped > 0) text += $"{skipped} 份归档无法读取，已跳过。";
        if (text.Length > 0) StatusText = text.Trim();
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

            if (_batchStore.Save(summary.Batch.Snapshot(DateTimeOffset.Now)))
            {
                _dirtyBatchIds.Remove(summary.Batch.Id);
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

    /// <summary>
    /// 删除一份作业归档：只删本机归档 JSON，不动任何源文件。
    /// 删的是当前打开的批次时先回首页；存储删除失败时如实提示。
    /// </summary>
    public void DeleteBatch(BatchSummaryViewModel summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        _dirtyBatchIds.Remove(summary.Batch.Id);
        if (Workspace is not null && ReferenceEquals(Workspace.Batch, summary.Batch))
            BackToHome();

        Batches.Remove(summary);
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
        Workspace?.ConfigureGrading(settings, templates);
    }

    private void OpenWorkspace(HomeworkBatch batch, BatchSummaryViewModel summary)
    {
        if (_contentWorkspace is { } previous)
            previous.ContentChanged -= OnWorkspaceContentChanged;

        var workspace = new BatchWorkspaceViewModel(batch);
        workspace.ContentChanged += OnWorkspaceContentChanged;
        _contentWorkspace = workspace;
        workspace.ConfigureGrading(_gradingSettings, _gradingTemplates);
        workspace.AbandonRequested += (_, _) => BackToHome();
        Workspace = workspace;
        IsWorkspaceOpen = true;
        IsHomeVisible = false;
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

        _autosaveTimer?.Stop();
        _autosaveTimer?.Start();
    }
}
