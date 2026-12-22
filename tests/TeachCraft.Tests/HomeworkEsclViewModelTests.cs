using Homework.App.Scanning;
using Homework.Core.Scanning;

namespace TeachCraft.Tests;

public sealed class HomeworkEsclViewModelTests
{
    [Fact]
    public void ModeSwitch_TogglesDirectEsclInboxCleanly()
    {
        var vm = CreateViewModel();

        Assert.True(vm.IsDirectMode);
        Assert.False(vm.IsEsclMode);
        Assert.False(vm.IsInboxMode);

        vm.SwitchToEscl();
        Assert.Equal(ScanTaskMode.Escl, vm.Mode);
        Assert.False(vm.IsDirectMode);
        Assert.True(vm.IsEsclMode);
        Assert.False(vm.IsInboxMode);

        vm.SwitchToInbox();
        Assert.True(vm.IsInboxMode);
        Assert.False(vm.IsEsclMode);
    }

    [Fact]
    public async Task DiscoverAndCheck_PopulateFieldsCapabilitiesAndResolutions()
    {
        var escl = new FakeEsclClient
        {
            Devices =
            [
                new EsclDiscoveredDevice(
                    "LabMfp", "192.0.2.40", 8443, "/alt/eSCL", EsclScheme.Https, "Lab MFP X", "ty=Lab MFP X"),
            ],
            Status = new EsclScannerStatus(true, "Idle", [], "ScannerAdfLoaded", 0, "<xml/>"),
            Capabilities = new EsclDeviceCapabilities(
                "2.6", "Lab MFP X", "SN1",
                [ScanSource.Flatbed, ScanSource.FeederSingle],
                [ScanColorMode.Color],
                [200, 300, 450],
                ["image/jpeg"],
                ["Document"],
                2550, 3508, "<xml/>"),
        };
        var vm = CreateViewModel(escl);

        await vm.DiscoverEsclDevicesAsync();
        Assert.Single(vm.EsclDiscoveredDevices);
        Assert.Equal("192.0.2.40", vm.EsclHost);
        Assert.Equal("8443", vm.EsclPortText);
        Assert.Equal("/alt/eSCL", vm.EsclRootPath);
        Assert.Equal(EsclScheme.Https, vm.SelectedEsclScheme?.Value);

        await vm.CheckEsclStatusAsync();
        Assert.Contains("输稿器有纸", vm.EsclConnectionStatus);
        Assert.Contains("Lab MFP X", vm.EsclCapabilitiesSummary);
        Assert.Contains(vm.EsclResolutionOptions, o => o.Value == 450);
    }

    [Fact]
    public async Task EsclScanAsync_PinsTargetBatch_AndNeverLeaksPassword()
    {
        var batchA = Guid.NewGuid();
        var batchB = Guid.NewGuid();
        var sink = new FakeSink { HasCurrentBatch = true, CurrentBatchId = batchA };
        var escl = new FakeEsclClient
        {
            OnScan = (profile, password) =>
            {
                sink.CurrentBatchId = batchB;
                Assert.Equal("top-secret-pw", password);
                Assert.Equal("192.0.2.77", profile.Host);
                return Task.FromResult(new EsclScanResult(true, false, ["page_001.jpg"], "out-dir", 1, "扫描完成：共 1 页。"));
            },
        };
        var vm = CreateViewModel(escl, sink);
        vm.EsclHost = "192.0.2.77";
        vm.EsclUsername = "teacher";
        vm.EsclPassword = "top-secret-pw";

        await vm.EsclScanAsync();

        var call = Assert.Single(sink.ReceivedCalls);
        Assert.False(call.CreateNewBatch);
        Assert.Equal(batchA, call.ExpectedBatchId);
        Assert.Contains("批次已经切换", vm.EsclScanStatus);
        Assert.DoesNotContain("top-secret-pw", vm.EsclLogText);
        Assert.Equal("page_001.jpg", vm.EsclLastOutputPath);
    }

    [Fact]
    public void TryBuildEsclProfile_ValidatesNumericAndCustomFields()
    {
        var vm = CreateViewModel();
        vm.EsclHost = "192.0.2.10";

        vm.EsclPortText = "99999";
        Assert.False(vm.TryBuildEsclProfile(out _, out var portErr));
        Assert.Contains("端口", portErr);

        vm.EsclPortText = string.Empty;
        vm.SelectedEsclResolution = vm.EsclResolutionOptions.Single(o => o.Value == -1);
        vm.EsclCustomResolutionText = "50";
        Assert.False(vm.TryBuildEsclProfile(out _, out var dpiErr));
        Assert.Contains("分辨率", dpiErr);

        vm.EsclCustomResolutionText = "360";
        vm.SelectedEsclPageSize = vm.EsclPageSizeOptions.Single(o => o.Value == EsclPageSize.Custom);
        vm.EsclCustomWidthMmText = "0";
        Assert.False(vm.TryBuildEsclProfile(out _, out var mmErr));
        Assert.Contains("自定义尺寸", mmErr);

        vm.EsclCustomWidthMmText = "180";
        vm.EsclCompressionFactorText = string.Empty;
        Assert.True(vm.TryBuildEsclProfile(out var profile, out _));
        Assert.Equal(360, profile.ResolutionDpi);
        Assert.Equal(180, profile.CustomWidthMm);
        Assert.Null(profile.Port);
        Assert.Null(profile.CompressionFactor);
    }

    [Fact]
    public void ResetEsclOptionsToDefault_PreservesConnectionAddress()
    {
        var vm = CreateViewModel();
        vm.EsclHost = "192.0.2.50";
        vm.EsclPortText = "8080";
        vm.EsclRootPath = "/custom";
        vm.EsclIncludeDocumentFormatExt = false;
        vm.SelectedEsclRotate = vm.EsclRotateOptions.Single(o => o.Value == EsclRotateMode.Rotate180);

        vm.ResetEsclOptionsToDefault();

        Assert.Equal("192.0.2.50", vm.EsclHost);
        Assert.Equal("8080", vm.EsclPortText);
        Assert.Equal("/custom", vm.EsclRootPath);
        Assert.True(vm.EsclIncludeDocumentFormatExt);
        Assert.Equal(EsclRotateMode.None, vm.SelectedEsclRotate?.Value);
    }

    private static ScanTaskViewModel CreateViewModel(FakeEsclClient? escl = null, FakeSink? sink = null) =>
        new(
            new FakeScanner(),
            sink ?? new FakeSink(),
            new ScanTaskPreferences { InboxFolder = Path.Combine(Path.GetTempPath(), "hw-escl-vm") },
            esclClient: escl ?? new FakeEsclClient());

    private sealed class FakeScanner : IScannerService
    {
        public bool IsSupported => true;

        public Task<IReadOnlyList<ScannerInfo>> GetScannersAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ScannerInfo>>([]);

        public Task<ScannerCapabilities> GetCapabilitiesAsync(ScannerInfo scanner, CancellationToken token) =>
            Task.FromResult(ScannerCapabilities.Unknown);

        public Task<ScanOutput> AcquireWithDriverUiAsync(CancellationToken token) =>
            Task.FromResult(new ScanOutput([], string.Empty));

        public Task<ScanOutput> ScanAsync(
            ScannerInfo scanner,
            ScanSettings settings,
            IProgress<int>? progress,
            CancellationToken token) =>
            Task.FromResult(new ScanOutput([], string.Empty));
    }

    private sealed class FakeEsclClient : IEsclScannerClient
    {
        public IReadOnlyList<EsclDiscoveredDevice> Devices { get; set; } = [];

        public EsclScannerStatus Status { get; set; } = new(true, "Idle", [], string.Empty, 0, string.Empty);

        public EsclDeviceCapabilities? Capabilities { get; set; }

        public Func<EsclScanProfile, string?, Task<EsclScanResult>>? OnScan { get; set; }

        public Task<EsclScannerStatus> GetStatusAsync(EsclScanProfile profile, string? password, CancellationToken token) =>
            Task.FromResult(Status);

        public Task<EsclDeviceCapabilities?> GetCapabilitiesAsync(EsclScanProfile profile, string? password, CancellationToken token) =>
            Task.FromResult(Capabilities);

        public Task<IReadOnlyList<EsclDiscoveredDevice>> DiscoverAsync(TimeSpan timeout, CancellationToken token) =>
            Task.FromResult(Devices);

        public Task<EsclScanResult> ScanAsync(
            EsclScanProfile profile,
            string? password,
            Action<string>? log,
            IProgress<int>? pageProgress,
            CancellationToken token)
        {
            log?.Invoke("fake-escl-scan");
            return OnScan?.Invoke(profile, password)
                   ?? Task.FromResult(new EsclScanResult(true, false, [], string.Empty, 0, "ok"));
        }
    }

    private sealed class FakeSink : IScanImportSink
    {
        public bool HasCurrentBatch { get; set; } = true;

        public Guid? CurrentBatchId { get; set; } = Guid.NewGuid();

        public List<(IReadOnlyList<string> Paths, bool CreateNewBatch, Guid? ExpectedBatchId)> ReceivedCalls { get; } = [];

        public Task<ScanImportOutcome> ImportAsync(
            IReadOnlyList<string> paths,
            bool createNewBatch,
            Guid? expectedBatchId,
            CancellationToken token)
        {
            ReceivedCalls.Add((paths, createNewBatch, expectedBatchId));
            if (expectedBatchId is Guid expected && CurrentBatchId != expected)
                return Task.FromResult(ScanImportOutcome.Failed("目标批次已经切换。"));
            return Task.FromResult(ScanImportOutcome.Ok(paths.Count, "测试批次"));
        }
    }
}
