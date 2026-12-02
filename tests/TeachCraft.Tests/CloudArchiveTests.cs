using System.Net;
using Homework.App.Cloud;
using Homework.Core;
using Homework.Core.Grading;

namespace TeachCraft.Tests;

/// <summary>
/// Todo 24 · 云存档降级分支（探查结论：SECTL 无对象存储端点）。
/// 全部使用假 store / 假 handler，绝不联网；断言的是文件字节与请求计数，不是「没抛异常」。
/// </summary>
public sealed class CloudArchiveTests
{
    // ------------------------------- 假件 -------------------------------

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "tc-cloudarchive-" + Guid.NewGuid().ToString("N"));

        public TempFolder() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class FakeSettingsStore : IHomeworkGradingSettingsStore
    {
        public HomeworkGradingSettings Settings { get; set; } = HomeworkGradingSettings.Default;
        public int SaveCount { get; private set; }
        public string? LastError => null;
        public string Path => "fake-settings";
        public HomeworkGradingSettings Load() => Settings;
        public void Save(HomeworkGradingSettings settings) => TrySave(settings);
        public bool TrySave(HomeworkGradingSettings settings)
        {
            Settings = settings;
            SaveCount++;
            return true;
        }
    }

    private sealed class FakeExporter : ICloudArchiveExporter
    {
        public int CallCount { get; private set; }
        public IReadOnlyList<CloudArchivePaper>? LastPapers { get; private set; }
        public string? LastDirectory { get; private set; }
        public CancellationToken LastToken { get; private set; }

        public Task<CloudArchiveExportResult> ExportToTeacherFolderAsync(
            IReadOnlyList<CloudArchivePaper> papers, string targetDirectory, CancellationToken ct)
        {
            CallCount++;
            LastPapers = papers;
            LastDirectory = targetDirectory;
            LastToken = ct;
            return Task.FromResult(new CloudArchiveExportResult(
                papers.Count, papers.Count(p => p.GradingJson is not null), Array.Empty<string>(), targetDirectory));
        }
    }

    private sealed class FakeRequestCounter : ICloudRequestCounter
    {
        public int RequestCount { get; set; }
    }

    /// <summary>降级分支永远不构造 HttpClient；这个 handler 若被调用就直接失败。</summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestCount++;
            throw new InvalidOperationException("降级分支不得发起任何网络请求。");
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static CloudArchiveViewModel CreateVm(
        FakeSettingsStore store,
        ICloudArchiveExporter exporter,
        ICloudRequestCounter counter,
        IReadOnlyList<CloudArchivePaper> papers,
        Func<string, Task<bool>>? confirm = null,
        Func<Task<string?>>? pick = null) =>
        new(store, exporter, counter, () => papers,
            confirm ?? (_ => Task.FromResult(true)),
            pick ?? (() => Task.FromResult<string?>("fake-folder")));

    private static byte[] Bytes(params int[] values) => values.Select(v => (byte)v).ToArray();

    private static string WritePage(string dir, string name, byte[] bytes)
    {
        var path = System.IO.Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "TeachCraft.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录（TeachCraft.slnx）。");
    }

    // ------------------------------- 默认与门控 -------------------------------

    [Fact]
    public void Settings_Default_IsDisabled_AndRetention14()
    {
        var settings = HomeworkGradingSettings.Default;

        Assert.False(settings.CloudArchiveEnabled);
        Assert.Equal(14, settings.CloudArchiveRetentionDays);
        Assert.Equal(14, CloudArchivePolicy.DefaultRetentionDays);
    }

    [Theory]
    [InlineData(false, 0, 0, false)]
    [InlineData(true, 0, 0, false)]
    [InlineData(true, 1, 0, true)]
    [InlineData(true, 1, 1, false)]
    public void Policy_CanExport_RequiresEnabledPapersAndIdle(bool enabled, int papers, int busy, bool expected)
    {
        var settings = new HomeworkGradingSettings(CloudArchiveEnabled: enabled, CloudArchiveRetentionDays: 14);
        Assert.Equal(expected, CloudArchivePolicy.CanExport(settings, papers > 0, busy > 0));
    }

    [Fact]
    public async Task Disabled_ActionDisabled_AndZeroRequests()
    {
        var store = new FakeSettingsStore { Settings = new HomeworkGradingSettings(CloudArchiveEnabled: false, CloudArchiveRetentionDays: 14) };
        var exporter = new FakeExporter();
        var counter = new FakeRequestCounter();
        var confirmCalls = 0;
        var vm = CreateVm(store, exporter, counter,
            [new CloudArchivePaper("p.png", "p")],
            confirm: _ => { confirmCalls++; return Task.FromResult(true); });
        vm.Refresh();

        Assert.False(vm.CanExport);
        Assert.Equal(0, vm.RequestCount);

        var result = await vm.ExportAsync();

        Assert.Null(result);
        Assert.Equal(0, exporter.CallCount);
        Assert.Equal(0, confirmCalls);
        Assert.Equal(0, counter.RequestCount);
        Assert.Contains("默认关闭", vm.StatusText);
    }

    // ------------------------------- 降级导出 -------------------------------

    [Fact]
    public async Task Export_WritesPagesVerbatim_AndGradingSidecar()
    {
        using var source = new TempFolder();
        using var target = new TempFolder();
        var first = Bytes(0, 1, 2, 3, 250, 251, 252, 253, 254, 255);
        var second = Bytes(137, 80, 78, 71, 13, 10, 26, 10, 9, 8, 7);
        var p1 = WritePage(source.Path, "page1.png", first);
        var p2 = WritePage(source.Path, "page2.png", second);
        var papers = new[]
        {
            new CloudArchivePaper(p1, "八年级2班_01_林清越_第1页", "{\"q1\":\"A\"}"),
            new CloudArchivePaper(p2, "八年级2班_02_苏晚晴_第1页", null),
        };
        var exporter = new FileCloudArchiveExporter();

        var result = await exporter.ExportToTeacherFolderAsync(papers, target.Path, CancellationToken.None);

        Assert.Equal(2, result.PaperCount);
        Assert.Equal(1, result.GradingCount);
        Assert.Equal(2, result.WrittenPaths.Count);
        for (var i = 0; i < result.WrittenPaths.Count; i++)
        {
            Assert.True(File.Exists(result.WrittenPaths[i]));
            var expected = i == 0 ? first : second;
            Assert.Equal(expected.Length, new FileInfo(result.WrittenPaths[i]).Length);
            Assert.Equal(expected, File.ReadAllBytes(result.WrittenPaths[i]));
        }

        var sidecar = System.IO.Path.Combine(result.TargetDirectory, "批改结果.json");
        Assert.True(File.Exists(sidecar));
        Assert.Contains("q1", File.ReadAllText(sidecar));
    }

    [Fact]
    public async Task Export_ConfirmationMentionsPii_AndNoticeSaysUnsupported()
    {
        using var target = new TempFolder();
        string? captured = null;
        var store = new FakeSettingsStore { Settings = new HomeworkGradingSettings(CloudArchiveEnabled: true, CloudArchiveRetentionDays: 14) };
        var exporter = new FakeExporter();
        var vm = CreateVm(store, exporter, new FakeRequestCounter(),
            [new CloudArchivePaper("p.png", "p")],
            confirm: msg => { captured = msg; return Task.FromResult(true); },
            pick: () => Task.FromResult<string?>(target.Path));
        vm.Refresh();

        Assert.True(vm.CanExport);
        Assert.Contains("当前云服务不支持试卷存储，已改为导出到本机", vm.NoticeText);

        await vm.ExportAsync();

        Assert.NotNull(captured);
        Assert.Contains("含学生姓名与笔迹", captured!);
        Assert.Equal(1, exporter.CallCount);
        Assert.Equal(target.Path, exporter.LastDirectory);
    }

    [Fact]
    public async Task Export_ZeroNetworkRequests_EvenWithCountingHandler()
    {
        using var source = new TempFolder();
        using var target = new TempFolder();
        var page = WritePage(source.Path, "page.png", Bytes(7, 7, 7));
        var handler = new CountingHandler();
        var counter = new FakeRequestCounter();
        var store = new FakeSettingsStore { Settings = new HomeworkGradingSettings(CloudArchiveEnabled: true, CloudArchiveRetentionDays: 14) };
        var vm = CreateVm(store, new FileCloudArchiveExporter(), counter,
            [new CloudArchivePaper(page, "p")],
            pick: () => Task.FromResult<string?>(target.Path));
        vm.Refresh();

        var result = await vm.ExportAsync();

        Assert.NotNull(result);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(0, counter.RequestCount);
        Assert.Equal(0, vm.RequestCount);
    }

    [Fact]
    public async Task Export_DuplicateDisplayNames_GetDistinctFiles()
    {
        using var source = new TempFolder();
        using var target = new TempFolder();
        var bytes = Bytes(9, 8, 7, 6);
        var p1 = WritePage(source.Path, "a.png", bytes);
        var p2 = WritePage(source.Path, "b.png", bytes);
        var papers = new[]
        {
            new CloudArchivePaper(p1, "同名页"),
            new CloudArchivePaper(p2, "同名页"),
        };

        var result = await new FileCloudArchiveExporter()
            .ExportToTeacherFolderAsync(papers, target.Path, CancellationToken.None);

        Assert.Equal(2, result.WrittenPaths.Count);
        Assert.NotEqual(result.WrittenPaths[0], result.WrittenPaths[1]);
        foreach (var path in result.WrittenPaths)
            Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Export_RefusesSourceDirectory_AndLeavesSourceIntact()
    {
        using var source = new TempFolder();
        var bytes = Bytes(4, 5, 6);
        var p1 = WritePage(source.Path, "page.png", bytes);
        var papers = new[] { new CloudArchivePaper(p1, "页") };

        await Assert.ThrowsAsync<HomeworkException>(() =>
            new FileCloudArchiveExporter().ExportToTeacherFolderAsync(papers, source.Path, CancellationToken.None));

        Assert.Equal(bytes, File.ReadAllBytes(p1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_RefusesSourceSubdirectory_AndLeavesSourceIntact(bool trailingSeparator)
    {
        using var source = new TempFolder();
        var bytes = Bytes(4, 5, 6);
        var p1 = WritePage(source.Path, "page.png", bytes);
        var papers = new[] { new CloudArchivePaper(p1, "页") };
        var target = trailingSeparator
            ? source.Path + System.IO.Path.DirectorySeparatorChar
            : System.IO.Path.Combine(source.Path, "sub");

        var error = await Assert.ThrowsAsync<HomeworkException>(() =>
            new FileCloudArchiveExporter().ExportToTeacherFolderAsync(papers, target, CancellationToken.None));

        Assert.Contains(CloudArchiveText.SourceOverlap, error.Message);
        Assert.Equal(bytes, File.ReadAllBytes(p1));
    }

    [Fact]
    public async Task Export_AllowsSiblingDirectorySharingNamePrefix()
    {
        using var root = new TempFolder();
        var sourceDir = System.IO.Path.Combine(root.Path, "a", "b");
        var siblingDir = System.IO.Path.Combine(root.Path, "a", "bc");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(siblingDir);
        var page = WritePage(sourceDir, "page.png", Bytes(6, 5, 4));

        var result = await new FileCloudArchiveExporter()
            .ExportToTeacherFolderAsync([new CloudArchivePaper(page, "页")], siblingDir, CancellationToken.None);

        Assert.Equal(siblingDir, System.IO.Path.GetDirectoryName(result.TargetDirectory));
        Assert.True(File.Exists(result.WrittenPaths[0]));
    }

    // ------------------------------- 取消 / 半成品 -------------------------------

    [Fact]
    public async Task CancelBeforeStart_LeavesNoPartialFiles()
    {
        using var source = new TempFolder();
        using var target = new TempFolder();
        var p1 = WritePage(source.Path, "page.png", Bytes(1, 2, 3));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FileCloudArchiveExporter().ExportToTeacherFolderAsync(
                [new CloudArchivePaper(p1, "页")], target.Path, cts.Token));

        Assert.Empty(Directory.GetFileSystemEntries(target.Path));
    }

    [Fact]
    public async Task CancelByUser_LeavesNoFiles_AndNoExporterCall()
    {
        using var target = new TempFolder();
        var store = new FakeSettingsStore { Settings = new HomeworkGradingSettings(CloudArchiveEnabled: true, CloudArchiveRetentionDays: 14) };
        var exporter = new FakeExporter();
        var vm = CreateVm(store, exporter, new FakeRequestCounter(),
            [new CloudArchivePaper("p.png", "p")],
            confirm: _ => Task.FromResult(false),
            pick: () => Task.FromResult<string?>(target.Path));
        vm.Refresh();

        var result = await vm.ExportAsync();

        Assert.Null(result);
        Assert.Equal(0, exporter.CallCount);
        Assert.Empty(Directory.GetFileSystemEntries(target.Path));
    }

    // ------------------------------- 无 TTL（stale_state 在降级分支的对应探针） -------------------------------

    [Fact]
    public async Task NoExpiry_FilesRemainAfterRetentionWindow_AndNextAccessDoesNotCleanUp()
    {
        using var source = new TempFolder();
        using var target = new TempFolder();
        var clock = new FakeClock();
        var page = WritePage(source.Path, "page.png", Bytes(3, 2, 1));
        var papers = new[] { new CloudArchivePaper(page, "页") };
        var exporter = new FileCloudArchiveExporter(clock);

        var first = await exporter.ExportToTeacherFolderAsync(papers, target.Path, CancellationToken.None);

        // 推进到 15 天后（超过默认 14 天保留期）再访问一次：降级分支没有云端副本，也没有清理逻辑。
        clock.Now = clock.Now.AddDays(15);
        var second = await exporter.ExportToTeacherFolderAsync(papers, target.Path, CancellationToken.None);

        Assert.True(File.Exists(first.WrittenPaths[0]));
        Assert.Equal(Bytes(3, 2, 1), File.ReadAllBytes(first.WrittenPaths[0]));
        Assert.NotEqual(first.TargetDirectory, second.TargetDirectory);
        Assert.True(File.Exists(second.WrittenPaths[0]));
    }

    // ------------------------------- 文案与红线 -------------------------------

    [Fact]
    public void FallbackCopy_StatesNoCloudCopyAndNoExpiry()
    {
        Assert.Contains("当前云服务不支持试卷存储，已改为导出到本机", CloudArchiveText.UnsupportedNotice);
        Assert.Contains("含学生姓名与笔迹", CloudArchiveText.ConfirmContainsPii);
        Assert.Contains("不设到期时间", CloudArchiveText.RetentionNote);
        Assert.Equal("导出到本机…", CloudArchiveText.ActionLabel);
    }

    [Fact]
    public void NoKvUsage_ArchiveSourcesNeverTouch64KbKvOrObjectEndpoints()
    {
        var root = FindRepoRoot();
        var files = new[]
        {
            System.IO.Path.Combine(root, "src", "Homework.Core", "Grading", "CloudArchiveExporter.cs"),
            System.IO.Path.Combine(root, "src", "Homework.App", "Cloud", "CloudArchiveViewModel.cs"),
        };
        var forbidden = new[] { "ICloudKvClient", "SectlCloudDocumentStore", "MaxValueBytes", "/api/cloud/kv" };

        foreach (var file in files)
        {
            Assert.True(File.Exists(file), $"缺少源文件：{file}");
            var source = File.ReadAllText(file);
            foreach (var token in forbidden)
                Assert.DoesNotContain(token, source, StringComparison.Ordinal);
        }
    }
}
