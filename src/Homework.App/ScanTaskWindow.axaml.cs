using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Homework.App.Scanning;
using Homework.Core.Scanning;
using TeachCraft.Shared;

namespace Homework.App;

public partial class ScanTaskWindow : Window
{
    private readonly ScanTaskViewModel _viewModel;
    private readonly ScanTaskPreferencesStore _preferencesStore;
    private ScanInboxWatcher? _watcher;
    private bool _closing;

    public ScanTaskWindow() : this(CreateStandaloneViewModel())
    {
    }

    public ScanTaskWindow(ScanTaskViewModel viewModel, ScanTaskPreferencesStore? preferencesStore = null)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = viewModel;
        _preferencesStore = preferencesStore ?? new ScanTaskPreferencesStore();
        DataContext = viewModel;
        _viewModel.InboxBatchMismatchRejected += OnInboxBatchMismatchRejected;
        _viewModel.SingleIncomingRowAdded += OnSingleIncomingRowAdded;
        Opened += OnOpened;
        Activated += OnActivated;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    public ScanTaskViewModel ViewModel => _viewModel;

    private static ScanTaskViewModel CreateStandaloneViewModel()
    {
        var preferences = new ScanTaskPreferencesStore().Load();
        return new ScanTaskViewModel(
            ScannerServiceFactory.Create(),
            new NullScanImportSink(),
            preferences);
    }

    // ----------------------------- 生命周期 -----------------------------

    private async void OnOpened(object? sender, EventArgs e)
    {
        WindowFit.Clamp(this);
        _viewModel.RefreshCurrentBatch();
        if (_viewModel.IsWindows)
            await _viewModel.RefreshScannersAsync();
    }

    private void OnActivated(object? sender, EventArgs e) => _viewModel.RefreshCurrentBatch();

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closing) return;
        _closing = true;
        _viewModel.InboxBatchMismatchRejected -= OnInboxBatchMismatchRejected;
        _viewModel.SingleIncomingRowAdded -= OnSingleIncomingRowAdded;
        StopWatcher();
        _preferencesStore.TrySave(_viewModel.ToPreferences());
        _viewModel.Dispose();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _viewModel.InboxBatchMismatchRejected -= OnInboxBatchMismatchRejected;
        _viewModel.SingleIncomingRowAdded -= OnSingleIncomingRowAdded;
        StopWatcher();
        _viewModel.Dispose();
    }

    // ----------------------------- 接收记录新行 -----------------------------

    /// <summary>
    /// 单张收件到达并写入顶行：等这一拍渲染把容器真实化（ViewModel 已在连发时压成至多一次），
    /// 再对顶行容器做一次 0.14s 的轻滑入；减弱动效由 PaperEntrance 0ms 落位。
    /// </summary>
    private void OnSingleIncomingRowAdded() =>
        Dispatcher.UIThread.Post(RevealTopReceivedRow, DispatcherPriority.Render);

    private void RevealTopReceivedRow()
    {
        if (_closing || !_viewModel.IsInboxMode) return;
        if (ReceivedItems.ItemCount == 0) return;

        var top = ReceivedItems.ContainerFromIndex(0) as Control;
        if (top is null || top.Bounds.Height <= 0)
        {
            ReceivedItems.UpdateLayout();
            top = ReceivedItems.ContainerFromIndex(0) as Control;
        }
        if (top is null) return;

        PaperEntrance.RunSlideFade(top, fromX: 0, fromY: 6, responseSeconds: 0.14);
    }

    // ----------------------------- 模式 -----------------------------

    private void OnSwitchDirect(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.IsDirectMode)
        {
            PaperEntrance.CancelCascade(EsclScanSection);
            PaperEntrance.CancelCascade(InboxScanSection);
            _viewModel.SwitchToDirect();
            PaperEntrance.RunStaggeredCascade(DirectScanSection, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
        }
    }

    private void OnSwitchEscl(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.IsEsclMode)
        {
            PaperEntrance.CancelCascade(DirectScanSection);
            PaperEntrance.CancelCascade(InboxScanSection);
            _viewModel.SwitchToEscl();
            PaperEntrance.RunStaggeredCascade(EsclScanSection, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
        }
    }

    private void OnSwitchInbox(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.IsInboxMode)
        {
            PaperEntrance.CancelCascade(DirectScanSection);
            PaperEntrance.CancelCascade(EsclScanSection);
            _viewModel.SwitchToInbox();
            PaperEntrance.RunStaggeredCascade(InboxScanSection, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
        }
    }

    // ----------------------------- eSCL 网络扫描 -----------------------------

    private async void OnDiscoverEscl(object? sender, RoutedEventArgs e) =>
        await _viewModel.DiscoverEsclDevicesAsync();

    private async void OnCheckEsclStatus(object? sender, RoutedEventArgs e) =>
        await _viewModel.CheckEsclStatusAsync();

    private async void OnStartEsclScan(object? sender, RoutedEventArgs e)
    {
        _preferencesStore.TrySave(_viewModel.ToPreferences());
        await _viewModel.EsclScanAsync();
    }

    private void OnCancelEsclScan(object? sender, RoutedEventArgs e) =>
        _viewModel.CancelEsclScan();

    private void OnToggleEsclAdvanced(object? sender, RoutedEventArgs e) =>
        _viewModel.ToggleEsclAdvanced();

    private void OnResetEsclDefaults(object? sender, RoutedEventArgs e) =>
        _viewModel.ResetEsclOptionsToDefault();

    private void OnClearEsclLog(object? sender, RoutedEventArgs e) =>
        _viewModel.ClearEsclLog();

    private async void OnPickEsclOutputDir(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择 eSCL 扫描保存目录",
            AllowMultiple = false,
        });

        var folder = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (string.IsNullOrWhiteSpace(folder)) return;

        _viewModel.EsclOutputDirectory = folder;
        _preferencesStore.TrySave(_viewModel.ToPreferences());
    }

    private async void OnOpenEsclOutputDir(object? sender, RoutedEventArgs e)
    {
        var dir = string.IsNullOrWhiteSpace(_viewModel.EsclOutputDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Homework", "Scans")
            : _viewModel.EsclOutputDirectory;
        await OpenDirectoryAsync(dir);
    }

    private async void OnOpenEsclLastOutput(object? sender, RoutedEventArgs e)
    {
        var target = _viewModel.EsclLastOutputPath;
        if (string.IsNullOrWhiteSpace(target)) return;

        var dir = File.Exists(target) ? Path.GetDirectoryName(target) : target;
        if (!string.IsNullOrWhiteSpace(dir))
            await OpenDirectoryAsync(dir);
    }

    private async Task OpenDirectoryAsync(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var launcher = TopLevel.GetTopLevel(this)?.Launcher;
            if (launcher is not null)
                await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(directory));
        }
        catch (Exception ex)
        {
            _viewModel.SetStatus(ErrorText.Describe(ex, "打开文件夹"));
        }
    }

    // ----------------------------- 直接扫描 -----------------------------

    private async void OnRefreshScanners(object? sender, RoutedEventArgs e) =>
        await _viewModel.RefreshScannersAsync();

    private async void OnStartScan(object? sender, RoutedEventArgs e) =>
        await _viewModel.ScanAsync();

    private async void OnAcquireWithDriverUi(object? sender, RoutedEventArgs e) =>
        await _viewModel.AcquireWithDriverUiAsync();

    private void OnCancelScan(object? sender, RoutedEventArgs e) => _viewModel.CancelScan();

    // ----------------------------- 收件文件夹 -----------------------------

    private async void OnPickFolder(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择扫描收件文件夹",
            AllowMultiple = false,
        });

        var folder = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (string.IsNullOrWhiteSpace(folder)) return;

        var wasWatching = _viewModel.IsWatching;
        StopWatcher();
        _viewModel.SetInboxFolder(folder);
        if (wasWatching) StartWatcher();
        _preferencesStore.TrySave(_viewModel.ToPreferences());
    }

    private async void OnOpenFolder(object? sender, RoutedEventArgs e)
    {
        var folder = _viewModel.InboxFolder;
        if (string.IsNullOrWhiteSpace(folder)) return;

        try
        {
            Directory.CreateDirectory(folder);
            var launcher = TopLevel.GetTopLevel(this)?.Launcher;
            if (launcher is not null)
                await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder));
        }
        catch (Exception ex)
        {
            _viewModel.AddIncomingFailure(folder, ErrorText.Describe(ex, "打开文件夹"));
        }
    }

    private async void OnCopyFolder(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        try
        {
            await clipboard.SetValueAsync(DataFormat.Text, _viewModel.InboxFolder);
            _viewModel.SetStatus("收件文件夹路径已复制。");
        }
        catch (Exception ex)
        {
            _viewModel.SetStatus(ErrorText.Describe(ex, "复制路径"));
        }
    }

    private void OnToggleWatch(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.IsWatching) StopWatcher();
        else StartWatcher();
    }

    private void StartWatcher()
    {
        if (_watcher is not null) return;

        var folder = _viewModel.InboxFolder;
        if (string.IsNullOrWhiteSpace(folder)) return;

        ScanInboxWatcher? watcher = null;
        try
        {
            Directory.CreateDirectory(folder);
            watcher = new ScanInboxWatcher(folder);
            watcher.FileReady += OnFileReady;
            watcher.FileFailed += OnFileFailed;
            _watcher = watcher;
            _viewModel.SetWatching(true);
            watcher.Start();
            _preferencesStore.TrySave(_viewModel.ToPreferences());
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_watcher, watcher))
                _watcher = null;
            if (watcher is not null)
            {
                watcher.FileReady -= OnFileReady;
                watcher.FileFailed -= OnFileFailed;
                watcher.Dispose();
            }
            if (_viewModel.IsWatching)
                _viewModel.SetWatching(false);
            _viewModel.AddIncomingFailure(folder, ErrorText.Describe(ex, "开始接收"));
        }
    }

    private void OnInboxBatchMismatchRejected(string path)
    {
        _watcher?.Forget(path);
        StopWatcher();
    }

    private void StopWatcher()
    {
        var watcher = _watcher;
        _watcher = null;
        if (watcher is not null)
        {
            watcher.FileReady -= OnFileReady;
            watcher.FileFailed -= OnFileFailed;
            watcher.Dispose();
        }

        if (_viewModel.IsWatching)
            _viewModel.SetWatching(false);
    }

    private void OnFileReady(string path)
    {
        var activeWatcher = _watcher;
        Dispatcher.UIThread.Post(async () =>
        {
            if (_closing || activeWatcher is null || !ReferenceEquals(_watcher, activeWatcher) || !_viewModel.IsWatching)
                return;
            try
            {
                await _viewModel.ImportIncomingAsync(path);
            }
            catch (Exception ex)
            {
                _viewModel.AddIncomingFailure(path, ErrorText.Describe(ex, "导入扫描件"));
            }
        });
    }

    private void OnFileFailed(string path, string reason) =>
        Dispatcher.UIThread.Post(() => _viewModel.AddIncomingFailure(path, reason));

    private async void OnImportExisting(object? sender, RoutedEventArgs e) =>
        await _viewModel.ImportExistingAsync();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private sealed class NullScanImportSink : IScanImportSink
    {
        public bool HasCurrentBatch => false;

        public Guid? CurrentBatchId => null;

        public Task<ScanImportOutcome> ImportAsync(
            IReadOnlyList<string> paths,
            bool createNewBatch,
            Guid? expectedBatchId,
            CancellationToken token) =>
            Task.FromResult(ScanImportOutcome.Failed("扫描窗口没有连接到辑册。"));
    }
}
