using Homework.App;
using Homework.App.Scanning;
using Homework.Core.Scanning;

namespace TeachCraft.Tests;

public sealed class HomeworkScanTargetPinTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "hw-scan-pin-" + Guid.NewGuid().ToString("N"));

    public HomeworkScanTargetPinTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task ScanAsync_PinsInitialBatch_WhenBatchSwitchesMidScan()
    {
        var batchA = Guid.NewGuid();
        var batchB = Guid.NewGuid();
        var sink = new PinTestSink { HasCurrentBatch = true, CurrentBatchId = batchA };
        var scanner = new PinTestScanner
        {
            Scanners = [new ScannerInfo("1", "Canon")],
            OnScan = _ =>
            {
                sink.CurrentBatchId = batchB;
                return Task.FromResult(new ScanOutput(["scan-1.png"], "work"));
            },
        };
        var vm = new ScanTaskViewModel(scanner, sink, Preferences(_root));
        await vm.RefreshScannersAsync();

        await vm.ScanAsync();

        var call = Assert.Single(sink.ReceivedCalls);
        Assert.False(call.CreateNewBatch);
        Assert.Equal(batchA, call.ExpectedBatchId);
        Assert.Contains("批次已经切换", vm.ScanStatus);
    }

    [Fact]
    public async Task ScanAsync_PinsInitialBatch_WhenReturningHomeMidScan_NeverFlipsToNewBatch()
    {
        var batchA = Guid.NewGuid();
        var sink = new PinTestSink { HasCurrentBatch = true, CurrentBatchId = batchA };
        ScanTaskViewModel? vm = null;
        var scanner = new PinTestScanner
        {
            Scanners = [new ScannerInfo("1", "Canon")],
            OnScan = _ =>
            {
                sink.HasCurrentBatch = false;
                sink.CurrentBatchId = null;
                vm!.RefreshCurrentBatch();
                return Task.FromResult(new ScanOutput(["scan-home.png"], "work"));
            },
        };
        vm = new ScanTaskViewModel(scanner, sink, Preferences(_root));
        await vm.RefreshScannersAsync();

        await vm.ScanAsync();

        var call = Assert.Single(sink.ReceivedCalls);
        Assert.False(call.CreateNewBatch);
        Assert.Equal(batchA, call.ExpectedBatchId);
        Assert.Contains("批次已经切换", vm.ScanStatus);
    }

    [Fact]
    public async Task AcquireWithDriverUiAsync_PinsSessionTarget_AndDoesNotContaminateNextSession()
    {
        var batchA = Guid.NewGuid();
        var batchB = Guid.NewGuid();
        var sink = new PinTestSink { HasCurrentBatch = true, CurrentBatchId = batchA };
        var callIndex = 0;
        var scanner = new PinTestScanner
        {
            OnAcquireWithDriverUi = () =>
            {
                callIndex++;
                if (callIndex == 1)
                {
                    sink.CurrentBatchId = batchB;
                    return Task.FromResult(new ScanOutput(["driver-1.png"], string.Empty));
                }

                return Task.FromResult(new ScanOutput(["driver-2.png"], string.Empty));
            },
        };
        var vm = new ScanTaskViewModel(scanner, sink, Preferences(_root));

        await vm.AcquireWithDriverUiAsync();
        await vm.AcquireWithDriverUiAsync();

        Assert.Equal(2, sink.ReceivedCalls.Count);
        Assert.False(sink.ReceivedCalls[0].CreateNewBatch);
        Assert.Equal(batchA, sink.ReceivedCalls[0].ExpectedBatchId);
        Assert.False(sink.ReceivedCalls[1].CreateNewBatch);
        Assert.Equal(batchB, sink.ReceivedCalls[1].ExpectedBatchId);
        Assert.Contains("驱动界面扫描完成", vm.ScanStatus);
    }

    [Fact]
    public async Task ImportExistingAsync_PinsTarget_AndStopsImmediatelyOnBatchMismatch()
    {
        var batchA = Guid.NewGuid();
        var batchB = Guid.NewGuid();
        var f1 = Path.Combine(_root, "01.png");
        var f2 = Path.Combine(_root, "02.png");
        var f3 = Path.Combine(_root, "03.png");
        await File.WriteAllTextAsync(f1, "a");
        File.SetCreationTimeUtc(f1, new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc));
        await File.WriteAllTextAsync(f2, "b");
        File.SetCreationTimeUtc(f2, new DateTime(2026, 1, 1, 0, 0, 2, DateTimeKind.Utc));
        await File.WriteAllTextAsync(f3, "c");
        File.SetCreationTimeUtc(f3, new DateTime(2026, 1, 1, 0, 0, 3, DateTimeKind.Utc));

        var sink = new PinTestSink { HasCurrentBatch = true, CurrentBatchId = batchA };
        sink.OnAfterSuccess = () => sink.CurrentBatchId = batchB;
        var vm = new ScanTaskViewModel(new PinTestScanner(), sink, Preferences(_root));

        await vm.ImportExistingAsync();

        Assert.Equal(2, sink.ReceivedCalls.Count);
        Assert.False(sink.ReceivedCalls[0].CreateNewBatch);
        Assert.Equal(batchA, sink.ReceivedCalls[0].ExpectedBatchId);
        Assert.False(sink.ReceivedCalls[1].CreateNewBatch);
        Assert.Equal(batchA, sink.ReceivedCalls[1].ExpectedBatchId);
        Assert.Contains("批次已经切换", vm.InboxStatus);
        Assert.DoesNotContain("已处理", vm.InboxStatus);
    }

    [Fact]
    public async Task WatchSession_PinsTargetIndependentlyFromScanAsync_AndRaisesRejectEvent()
    {
        var batchA = Guid.NewGuid();
        var batchB = Guid.NewGuid();
        var sink = new PinTestSink { HasCurrentBatch = true, CurrentBatchId = batchA };
        var scanner = new PinTestScanner
        {
            Scanners = [new ScannerInfo("1", "Canon")],
            OnScan = _ => Task.FromResult(new ScanOutput(["direct-1.png"], "work")),
        };
        var vm = new ScanTaskViewModel(scanner, sink, Preferences(_root));
        await vm.RefreshScannersAsync();

        var rejectedFiles = new List<string>();
        vm.InboxBatchMismatchRejected += path => rejectedFiles.Add(path);

        vm.SetWatching(true);
        Assert.True(vm.IsWatching);

        // 切到批次 B 后单独做一次直接扫描，不应覆盖收件夹监听钉住的批次 A。
        sink.CurrentBatchId = batchB;
        await vm.ScanAsync();

        var incomingPath = Path.Combine(_root, "inbox-1.png");
        await vm.ImportIncomingAsync(incomingPath);

        Assert.Equal(2, sink.ReceivedCalls.Count);
        Assert.False(sink.ReceivedCalls[0].CreateNewBatch);
        Assert.Equal(batchB, sink.ReceivedCalls[0].ExpectedBatchId);
        Assert.False(sink.ReceivedCalls[1].CreateNewBatch);
        Assert.Equal(batchA, sink.ReceivedCalls[1].ExpectedBatchId);

        var rejected = Assert.Single(rejectedFiles);
        Assert.Equal(incomingPath, rejected);
        Assert.False(vm.IsWatching);
        Assert.Contains("导入现有文件", vm.InboxStatus);
        Assert.Contains("开始接收", vm.InboxStatus);
    }

    [Fact]
    public async Task NewBatchMode_LocksCreatedBatchForSubsequentFiles_AndRefreshDoesNotFlipImportToCurrent()
    {
        var batchA = Guid.NewGuid();
        var batchX = Guid.NewGuid();
        var batchY = Guid.NewGuid();
        var sink = new PinTestSink
        {
            HasCurrentBatch = true,
            CurrentBatchId = batchA,
            CreatedBatchIdOnNew = batchX,
        };
        var vm = new ScanTaskViewModel(new PinTestScanner(), sink, Preferences(_root))
        {
            ImportToCurrent = false,
        };

        vm.SetWatching(true);
        vm.RefreshCurrentBatch();
        Assert.False(vm.ImportToCurrent);

        await vm.ImportIncomingAsync(Path.Combine(_root, "new-1.png"));
        vm.RefreshCurrentBatch();
        Assert.False(vm.ImportToCurrent);

        await vm.ImportIncomingAsync(Path.Combine(_root, "new-2.png"));

        sink.CurrentBatchId = batchY;
        var rejected = new List<string>();
        vm.InboxBatchMismatchRejected += p => rejected.Add(p);
        await vm.ImportIncomingAsync(Path.Combine(_root, "new-3.png"));

        Assert.Equal(3, sink.ReceivedCalls.Count);
        Assert.True(sink.ReceivedCalls[0].CreateNewBatch);
        Assert.Null(sink.ReceivedCalls[0].ExpectedBatchId);
        Assert.False(sink.ReceivedCalls[1].CreateNewBatch);
        Assert.Equal(batchX, sink.ReceivedCalls[1].ExpectedBatchId);
        Assert.False(sink.ReceivedCalls[2].CreateNewBatch);
        Assert.Equal(batchX, sink.ReceivedCalls[2].ExpectedBatchId);
        Assert.Single(rejected);
    }

    [Fact]
    public async Task RefreshCurrentBatch_DuringActiveScan_DoesNotFlipUncheckedImportToCurrent()
    {
        var batchA = Guid.NewGuid();
        var sink = new PinTestSink { HasCurrentBatch = true, CurrentBatchId = batchA };
        ScanTaskViewModel? vm = null;
        var scanner = new PinTestScanner
        {
            Scanners = [new ScannerInfo("1", "Canon")],
            OnScan = _ =>
            {
                vm!.RefreshCurrentBatch();
                Assert.False(vm.ImportToCurrent);
                return Task.FromResult(new ScanOutput(["new-batch-scan.png"], "work"));
            },
        };
        vm = new ScanTaskViewModel(scanner, sink, Preferences(_root))
        {
            ImportToCurrent = false,
        };
        await vm.RefreshScannersAsync();

        await vm.ScanAsync();

        Assert.False(vm.ImportToCurrent);
        var call = Assert.Single(sink.ReceivedCalls);
        Assert.True(call.CreateNewBatch);
        Assert.Null(call.ExpectedBatchId);
    }

    [Fact]
    public async Task ImportExistingAsync_NewBatchMode_LocksCreatedBatchAcrossFiles()
    {
        var batchA = Guid.NewGuid();
        var batchX = Guid.NewGuid();
        var batchY = Guid.NewGuid();
        var f1 = Path.Combine(_root, "nb-01.png");
        var f2 = Path.Combine(_root, "nb-02.png");
        var f3 = Path.Combine(_root, "nb-03.png");
        await File.WriteAllTextAsync(f1, "1");
        File.SetCreationTimeUtc(f1, new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc));
        await File.WriteAllTextAsync(f2, "2");
        File.SetCreationTimeUtc(f2, new DateTime(2026, 1, 1, 0, 0, 2, DateTimeKind.Utc));
        await File.WriteAllTextAsync(f3, "3");
        File.SetCreationTimeUtc(f3, new DateTime(2026, 1, 1, 0, 0, 3, DateTimeKind.Utc));

        var sink = new PinTestSink
        {
            HasCurrentBatch = true,
            CurrentBatchId = batchA,
            CreatedBatchIdOnNew = batchX,
        };
        var successCount = 0;
        sink.OnAfterSuccess = () =>
        {
            successCount++;
            if (successCount == 2) sink.CurrentBatchId = batchY;
        };
        var vm = new ScanTaskViewModel(new PinTestScanner(), sink, Preferences(_root))
        {
            ImportToCurrent = false,
        };

        await vm.ImportExistingAsync();

        Assert.Equal(3, sink.ReceivedCalls.Count);
        Assert.True(sink.ReceivedCalls[0].CreateNewBatch);
        Assert.Null(sink.ReceivedCalls[0].ExpectedBatchId);
        Assert.False(sink.ReceivedCalls[1].CreateNewBatch);
        Assert.Equal(batchX, sink.ReceivedCalls[1].ExpectedBatchId);
        Assert.False(sink.ReceivedCalls[2].CreateNewBatch);
        Assert.Equal(batchX, sink.ReceivedCalls[2].ExpectedBatchId);
        Assert.Contains("批次已经切换", vm.InboxStatus);
    }

    [Fact]
    public void GuardExpectedBatch_BlocksMismatchAndNullCurrent_AllowsMatchAndNullExpected()
    {
        var batchA = Guid.NewGuid();
        var batchB = Guid.NewGuid();

        var switched = HomeworkWindow.GuardExpectedBatch(batchA, batchB);
        Assert.NotNull(switched);
        Assert.False(switched.Success);
        Assert.Contains("批次已经切换", switched.Message);

        var home = HomeworkWindow.GuardExpectedBatch(batchA, null);
        Assert.NotNull(home);
        Assert.False(home.Success);
        Assert.Contains("批次已经切换", home.Message);

        Assert.Null(HomeworkWindow.GuardExpectedBatch(batchA, batchA));
        Assert.Null(HomeworkWindow.GuardExpectedBatch(null, batchB));
        Assert.Null(HomeworkWindow.GuardExpectedBatch(null, null));
    }

    [Fact]
    public async Task ScanInboxWatcher_Forget_AllowsRejectedFileToBeRequeuedWithoutAffectingOthers()
    {
        var f1 = Path.Combine(_root, "forget-01.png");
        var f2 = Path.Combine(_root, "forget-02.png");
        await File.WriteAllTextAsync(f1, "png-1");
        await File.WriteAllTextAsync(f2, "png-2");

        using var watcher = new ScanInboxWatcher(
            _root, TimeSpan.FromMilliseconds(35), TimeSpan.FromSeconds(3));
        var arrived = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var signal = new SemaphoreSlim(0);
        watcher.FileReady += p =>
        {
            arrived.Enqueue(Path.GetFileName(p));
            signal.Release();
        };

        watcher.EnqueueExistingFiles();
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, watcher.SeenCount);

        while (arrived.TryDequeue(out _)) { }
        watcher.EnqueueExistingFiles();
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(250)));

        watcher.Forget(f1);
        Assert.Equal(1, watcher.SeenCount);

        watcher.EnqueueExistingFiles();
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.Delay(200);

        var requeued = arrived.ToArray();
        Assert.Single(requeued);
        Assert.Equal("forget-01.png", requeued[0]);
        Assert.Equal(2, watcher.SeenCount);
    }

    [Fact]
    public void ScanImportTarget_ValueEquality_WorksAsExpected()
    {
        var id = Guid.NewGuid();
        var a = new ScanImportTarget(false, id);
        var b = new ScanImportTarget(false, id);
        var c = new ScanImportTarget(true, null);

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void HomeworkWindow_And_ScanTaskWindow_Wiring_GuardBeforeBeginNewBatch_AndForgetBeforeStop()
    {
        var hwSource = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));
        Assert.Contains("private readonly HomeworkViewModel _viewModel;", hwSource, StringComparison.Ordinal);
        Assert.Contains("public bool HasCurrentBatch => _viewModel.Workspace is not null;", hwSource, StringComparison.Ordinal);
        Assert.Contains("public Guid? CurrentBatchId => _viewModel.Workspace?.Batch.Id;", hwSource, StringComparison.Ordinal);

        var importStart = hwSource.IndexOf("public async Task<ScanImportOutcome> ImportAsync(", StringComparison.Ordinal);
        var importEnd = hwSource.IndexOf("internal static string? BuildRosterReplaceConfirmMessage(", importStart, StringComparison.Ordinal);
        Assert.True(importStart >= 0 && importEnd > importStart);
        var importBody = hwSource[importStart..importEnd];
        var guardPos = importBody.IndexOf("GuardExpectedBatch(", StringComparison.Ordinal);
        var beginNewPos = importBody.IndexOf("BeginNewBatch(", StringComparison.Ordinal);
        Assert.True(guardPos >= 0 && beginNewPos > guardPos, "GuardExpectedBatch 必须在 BeginNewBatch 之前调用。");

        var scanWinSource = RepoRoot.Read(Path.Combine("src", "Homework.App", "ScanTaskWindow.axaml.cs"));
        Assert.Contains("InboxBatchMismatchRejected += OnInboxBatchMismatchRejected;", scanWinSource, StringComparison.Ordinal);
        Assert.Contains("InboxBatchMismatchRejected -= OnInboxBatchMismatchRejected;", scanWinSource, StringComparison.Ordinal);

        var rejectStart = scanWinSource.IndexOf("private void OnInboxBatchMismatchRejected(", StringComparison.Ordinal);
        var rejectEnd = scanWinSource.IndexOf("private void StopWatcher(", rejectStart, StringComparison.Ordinal);
        Assert.True(rejectStart >= 0 && rejectEnd > rejectStart);
        var rejectBody = scanWinSource[rejectStart..rejectEnd];
        var forgetPos = rejectBody.IndexOf("_watcher?.Forget(path);", StringComparison.Ordinal);
        var stopPos = rejectBody.IndexOf("StopWatcher();", StringComparison.Ordinal);
        Assert.True(forgetPos >= 0 && stopPos > forgetPos, "拒收回调必须先调用 _watcher?.Forget(path)，再调用 StopWatcher()。");
    }

    private static ScanTaskPreferences Preferences(string inboxFolder) => new()
    {
        InboxFolder = inboxFolder,
        Source = ScanSource.FeederSingle,
        PageSize = ScanPageSize.A4,
        ResolutionDpi = 300,
        ColorMode = ScanColorMode.BlackWhite,
        PageLimit = ScanPageLimit.All,
        ImportToCurrent = true,
    };

    private sealed class PinTestScanner : IScannerService
    {
        public bool IsSupported { get; set; } = true;

        public IReadOnlyList<ScannerInfo> Scanners { get; set; } = [];

        public Func<ScanSettings, Task<ScanOutput>>? OnScan { get; set; }

        public Func<Task<ScanOutput>>? OnAcquireWithDriverUi { get; set; }

        public Task<IReadOnlyList<ScannerInfo>> GetScannersAsync(CancellationToken token) =>
            Task.FromResult(Scanners);

        public Task<ScannerCapabilities> GetCapabilitiesAsync(ScannerInfo scanner, CancellationToken token) =>
            Task.FromResult(ScannerCapabilities.All);

        public Task<ScanOutput> ScanAsync(
            ScannerInfo scanner,
            ScanSettings settings,
            IProgress<int>? progress,
            CancellationToken token) =>
            OnScan?.Invoke(settings) ?? Task.FromResult(new ScanOutput([], string.Empty));

        public Task<ScanOutput> AcquireWithDriverUiAsync(CancellationToken token) =>
            OnAcquireWithDriverUi?.Invoke() ?? Task.FromResult(new ScanOutput(["driver-ui.png"], string.Empty));
    }

    private sealed class PinTestSink : IScanImportSink
    {
        public bool HasCurrentBatch { get; set; } = true;

        public Guid? CurrentBatchId { get; set; }

        public Guid? CreatedBatchIdOnNew { get; set; }

        public Action? OnAfterSuccess { get; set; }

        public List<(IReadOnlyList<string> Paths, bool CreateNewBatch, Guid? ExpectedBatchId)> ReceivedCalls { get; } = [];

        public Task<ScanImportOutcome> ImportAsync(
            IReadOnlyList<string> paths,
            bool createNewBatch,
            Guid? expectedBatchId,
            CancellationToken token)
        {
            ReceivedCalls.Add((paths, createNewBatch, expectedBatchId));

            if (HomeworkWindow.GuardExpectedBatch(expectedBatchId, CurrentBatchId) is { } blocked)
                return Task.FromResult(blocked);

            if (createNewBatch && CreatedBatchIdOnNew is Guid createdId)
            {
                CurrentBatchId = createdId;
                HasCurrentBatch = true;
            }

            var outcome = ScanImportOutcome.Ok(paths.Count, "目标批次");
            OnAfterSuccess?.Invoke();
            return Task.FromResult(outcome);
        }
    }
}
