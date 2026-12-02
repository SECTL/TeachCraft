using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Grading;
using TeachCraft.Shared;

namespace Homework.App.Cloud;

/// <summary>
/// 云端请求计数源。降级分支永不产生请求；测试用假件把计数钉死为 0，
/// 证明「关闭时零请求」不是一句文案而是可观测事实。
/// </summary>
public interface ICloudRequestCounter
{
    int RequestCount { get; }
}

/// <summary>降级分支唯一的生产实现：没有 HttpClient，计数恒为 0。</summary>
public sealed class ZeroCloudRequestCounter : ICloudRequestCounter
{
    public int RequestCount => 0;
}

/// <summary>
/// 云存档窗口的视图模型。前置探查结论为「SECTL 没有对象存储端点」，因此这里只有一条本机导出路径：
/// 不构造 HttpClient、不碰 64 KB KV、不装定时器；开关默认关闭，关闭时连确认弹窗都不弹。
/// </summary>
public sealed class CloudArchiveViewModel : ObservableObject
{
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly ICloudArchiveExporter _exporter;
    private readonly ICloudRequestCounter _requestCounter;
    private readonly Func<IReadOnlyList<CloudArchivePaper>> _papersProvider;
    private readonly Func<string, Task<bool>> _confirmAsync;
    private readonly Func<Task<string?>> _pickDirectoryAsync;

    private HomeworkGradingSettings _settings = HomeworkGradingSettings.Default;
    private IReadOnlyList<CloudArchivePaper> _papers = Array.Empty<CloudArchivePaper>();
    private bool _isBusy;
    private string _statusText = CloudArchiveText.UnsupportedNotice;

    public CloudArchiveViewModel(
        IHomeworkGradingSettingsStore settingsStore,
        ICloudArchiveExporter exporter,
        ICloudRequestCounter requestCounter,
        Func<IReadOnlyList<CloudArchivePaper>> papersProvider,
        Func<string, Task<bool>> confirmAsync,
        Func<Task<string?>> pickDirectoryAsync)
    {
        _settingsStore = settingsStore;
        _exporter = exporter;
        _requestCounter = requestCounter;
        _papersProvider = papersProvider;
        _confirmAsync = confirmAsync;
        _pickDirectoryAsync = pickDirectoryAsync;
    }

    public bool CloudArchiveEnabled => _settings.CloudArchiveEnabled;
    public int CloudArchiveRetentionDays => _settings.CloudArchiveRetentionDays;
    public int PaperCount => _papers.Count;
    public int GradingCount => _papers.Count(p => !string.IsNullOrWhiteSpace(p.GradingJson));
    public bool HasPapers => _papers.Count > 0;
    public bool IsBusy => _isBusy;
    public bool CanExport => CloudArchivePolicy.CanExport(_settings, HasPapers, _isBusy);
    public int RequestCount => _requestCounter.RequestCount;

    public string NoticeText => CloudArchiveText.UnsupportedNotice;
    public string ActionLabel => CloudArchiveText.ActionLabel;
    public string ConfirmationText => CloudArchiveText.ConfirmContainsPii;
    public string RetentionNote => CloudArchiveText.RetentionNote;
    public string DisabledHint => CloudArchiveText.DisabledHint;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>打开窗口 / 批次变化时重读设置与页清单；不触发任何网络请求。</summary>
    public void Refresh()
    {
        _settings = CloudArchivePolicy.Normalize(_settingsStore.Load());
        _papers = _papersProvider() ?? Array.Empty<CloudArchivePaper>();
        StatusText = !_settings.CloudArchiveEnabled
            ? CloudArchiveText.DisabledHint
            : !HasPapers
                ? CloudArchiveText.NoPapers
                : CloudArchiveText.UnsupportedNotice;
        OnPropertyChanged(nameof(CloudArchiveEnabled));
        OnPropertyChanged(nameof(CloudArchiveRetentionDays));
        OnPropertyChanged(nameof(PaperCount));
        OnPropertyChanged(nameof(GradingCount));
        OnPropertyChanged(nameof(HasPapers));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(RequestCount));
    }

    /// <summary>每批次手动导出：二次确认 → 选目录 → 本机落盘。全程零网络。</summary>
    public async Task<CloudArchiveExportResult?> ExportAsync(CancellationToken ct = default)
    {
        if (!CloudArchiveEnabled)
        {
            StatusText = CloudArchiveText.DisabledHint;
            return null;
        }
        if (!CanExport)
        {
            StatusText = HasPapers ? CloudArchiveText.Busy : CloudArchiveText.NoPapers;
            return null;
        }

        if (!await _confirmAsync(CloudArchiveText.ConfirmContainsPii).ConfigureAwait(false))
        {
            StatusText = CloudArchiveText.Cancelled;
            return null;
        }

        var folder = await _pickDirectoryAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(folder))
        {
            StatusText = CloudArchiveText.FolderCancelled;
            return null;
        }

        _isBusy = true;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanExport));
        try
        {
            var result = await _exporter.ExportToTeacherFolderAsync(_papers, folder!, ct)
                .ConfigureAwait(false);
            StatusText = CloudArchiveText.Success(result.PaperCount, result.GradingCount, result.TargetDirectory);
            return result;
        }
        catch (OperationCanceledException)
        {
            StatusText = CloudArchiveText.Cancelled;
            return null;
        }
        catch (Exception ex)
        {
            StatusText = ErrorText.Describe(ex, "导出到本机");
            return null;
        }
        finally
        {
            _isBusy = false;
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanExport));
            OnPropertyChanged(nameof(RequestCount));
        }
    }
}
