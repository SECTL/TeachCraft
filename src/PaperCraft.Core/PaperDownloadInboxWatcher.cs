namespace PaperCraft.Core;

/// <summary>
/// 浏览器下载目录监听器（如用户从学科网/组卷网下载试卷到 Downloads 文件夹）：
/// 过滤临时文件与未写完的文件，文件大小稳定且可读后才通知 UI 自动导入，绝不循环轮询定时器空耗资源。
/// </summary>
public sealed class PaperDownloadInboxWatcher : IDisposable
{
    private static readonly string[] IgnoredTempSuffixes =
        [".tmp", ".crdownload", ".part", ".opdownload", ".download"];

    private FileSystemWatcher? _watcher;
    private readonly HashSet<string> _seenFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private CancellationTokenSource? _disposeCts;

    public bool IsWatching => _watcher is not null;
    public string WatchedFolder { get; private set; } = string.Empty;

    public event Action<string>? PaperFileArrived;

    public static bool IsSupportedDownloadFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var name = Path.GetFileName(path);
        if (name.StartsWith("~$", StringComparison.Ordinal) || name.StartsWith('.'))
            return false;
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (IgnoredTempSuffixes.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return false;
        return ext is ".docx" or ".pdf";
    }

    public static string DefaultDownloadsFolder()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(userProfile, "Downloads");
        return Directory.Exists(downloads) ? downloads : userProfile;
    }

    public void Start(string folderPath)
    {
        Stop();
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            throw new PaperCraftException("请选择一个有效的下载监听目录。");

        var full = Path.GetFullPath(folderPath);
        lock (_gate)
        {
            _seenFiles.Clear();
            foreach (var existing in Directory.EnumerateFiles(full))
                _seenFiles.Add(Path.GetFullPath(existing));
        }

        _disposeCts = new CancellationTokenSource();
        var watcher = new FileSystemWatcher(full)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        watcher.Created += OnFsEvent;
        watcher.Renamed += OnRenamedEvent;
        _watcher = watcher;
        WatchedFolder = full;
    }

    public void Stop()
    {
        _disposeCts?.Cancel();
        _disposeCts?.Dispose();
        _disposeCts = null;

        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFsEvent;
            _watcher.Renamed -= OnRenamedEvent;
            _watcher.Dispose();
            _watcher = null;
        }
        WatchedFolder = string.Empty;
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) =>
        EnqueueCandidate(e.FullPath);

    private void OnRenamedEvent(object sender, RenamedEventArgs e) =>
        EnqueueCandidate(e.FullPath);

    private void EnqueueCandidate(string path)
    {
        if (!IsSupportedDownloadFile(path)) return;
        var ct = _disposeCts?.Token ?? CancellationToken.None;
        _ = Task.Run(() => WaitUntilStableAndNotifyAsync(Path.GetFullPath(path), ct), ct);
    }

    private async Task WaitUntilStableAndNotifyAsync(string fullPath, CancellationToken token)
    {
        try
        {
            long prevLen = -1;
            var stableRounds = 0;
            for (var i = 0; i < 20; i++)
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(350, token).ConfigureAwait(false);
                if (!File.Exists(fullPath) || !IsSupportedDownloadFile(fullPath)) continue;

                var info = new FileInfo(fullPath);
                if (info.Length == 0) continue;

                var canRead = false;
                try
                {
                    using var s = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    canRead = s.Length > 0;
                }
                catch (IOException) { canRead = false; }

                if (canRead && info.Length == prevLen)
                {
                    stableRounds++;
                    if (stableRounds >= 2)
                    {
                        lock (_gate)
                        {
                            if (!_seenFiles.Add(fullPath)) return;
                        }
                        PaperFileArrived?.Invoke(fullPath);
                        return;
                    }
                }
                else
                {
                    stableRounds = 0;
                }
                prevLen = info.Length;
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose() => Stop();
}
