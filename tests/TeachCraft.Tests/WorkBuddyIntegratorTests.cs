using System.Text;
using System.Text.Json.Nodes;
using Homework.Core.Persistence;
using TeachCraft.App.ViewModels;
using TeachCraft.Core.Integrations;

namespace TeachCraft.Tests;

/// <summary>
/// WorkBuddy 一键本机接入与跳转到客户端回归测试。
/// 全程使用临时目录、假探测器和 Noop 启动器，绝不读写当前用户的真实 ~/.workbuddy 或启动外部程序。
/// </summary>
public sealed class WorkBuddyIntegratorTests : IDisposable
{
    private readonly string _root;

    public WorkBuddyIntegratorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "teachcraft-workbuddy-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (Exception) { }
    }

    [Fact]
    public void EmbeddedSkillResource_LoadsCleanly_AndMatchesRepoTemplate()
    {
        var embedded = WorkBuddyIntegrator.ReadEmbeddedSkillMarkdown();
        Assert.Contains("name: teachcraft-assistant", embedded, StringComparison.Ordinal);
        Assert.Contains("homework_list_batches", embedded, StringComparison.Ordinal);
        Assert.Contains("姓名匹配", embedded, StringComparison.Ordinal);
        Assert.Contains("AI 批改", embedded, StringComparison.Ordinal);
        Assert.Contains("最多子代理", embedded, StringComparison.Ordinal);
        Assert.Contains("确认是否继续", embedded, StringComparison.Ordinal);
        Assert.Contains("WorkBuddy 设置", embedded, StringComparison.Ordinal);
        Assert.Contains("智能体团队管理", embedded, StringComparison.Ordinal);

        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var diskTemplate = Path.Combine(repoRoot, "integrations", "workbuddy", "teachcraft-assistant", "SKILL.md");
        if (File.Exists(diskTemplate))
        {
            var onDisk = File.ReadAllText(diskTemplate, Encoding.UTF8);
            Assert.Equal(onDisk.Replace("\r\n", "\n"), embedded.Replace("\r\n", "\n"));
        }
    }

    [Fact]
    public void Install_MergesMcpJsonWithoutClobberingExistingServers_AndInstallsSkill()
    {
        var configDir = Path.Combine(_root, "wb-merge");
        Directory.CreateDirectory(configDir);
        var mcpPath = Path.Combine(configDir, "mcp.json");
        File.WriteAllText(mcpPath, """
        {
          "customSetting": "keep-me",
          "mcpServers": {
            "other-tool": {
              "command": "other.exe",
              "args": ["--stdio"]
            }
          }
        }
        """, Encoding.UTF8);

        var fakeCommand = Path.Combine(_root, "TeachCraft.exe");
        var integrator = new WorkBuddyIntegrator(
            configRootOverride: configDir,
            teachCraftCommandOverride: fakeCommand,
            detectorOverride: () => new WorkBuddyInstallProbe(false, false, null),
            launcher: new NoopWorkBuddyLauncher());

        var outcome = integrator.Install();

        Assert.True(outcome.Success, outcome.Message);
        Assert.False(outcome.Launched);
        Assert.True(outcome.Status.IsMcpConfigured);
        Assert.False(outcome.Status.IsConfiguredCommandStale);
        Assert.True(outcome.Status.IsSkillInstalled);
        Assert.True(outcome.Status.IsFullyConfigured);
        Assert.True(File.Exists(outcome.Status.SkillPath));

        var parsed = JsonNode.Parse(File.ReadAllText(mcpPath, Encoding.UTF8))!.AsObject();
        Assert.Equal("keep-me", parsed["customSetting"]?.GetValue<string>());
        var servers = parsed["mcpServers"]!.AsObject();
        Assert.NotNull(servers["other-tool"]);
        var tc = servers[WorkBuddyIntegrator.ServerKey]!.AsObject();
        Assert.Equal(fakeCommand, tc["command"]?.GetValue<string>());
        Assert.Equal("--mcp", tc["args"]![0]?.GetValue<string>());
    }

    [Fact]
    public void Install_RefusesOverwrite_WhenExistingMcpJsonIsMalformed()
    {
        var configDir = Path.Combine(_root, "wb-broken");
        Directory.CreateDirectory(configDir);
        var mcpPath = Path.Combine(configDir, "mcp.json");
        const string brokenContent = "{ not-valid-json ";
        File.WriteAllText(mcpPath, brokenContent, Encoding.UTF8);

        var integrator = new WorkBuddyIntegrator(
            configRootOverride: configDir,
            teachCraftCommandOverride: Path.Combine(_root, "TeachCraft.exe"),
            detectorOverride: () => new WorkBuddyInstallProbe(false, false, null),
            launcher: new NoopWorkBuddyLauncher());

        var outcome = integrator.Install();

        Assert.False(outcome.Success);
        Assert.Equal(brokenContent, File.ReadAllText(mcpPath, Encoding.UTF8));
        Assert.False(File.Exists(outcome.Status.SkillPath));
        Assert.NotNull(outcome.Status.ConfigReadWarning);
    }

    [Fact]
    public void InspectStatus_DetectsStaleCommand_AndInstallUpdatesIt()
    {
        var configDir = Path.Combine(_root, "wb-stale");
        Directory.CreateDirectory(configDir);
        var oldCommand = Path.Combine(_root, "old", "TeachCraft.exe");
        var newCommand = Path.Combine(_root, "new", "TeachCraft.exe");

        File.WriteAllText(Path.Combine(configDir, "mcp.json"), $$"""
        {
          "mcpServers": {
            "teachcraft": {
              "command": "{{oldCommand.Replace("\\", "\\\\")}}",
              "args": ["--mcp"]
            }
          }
        }
        """, Encoding.UTF8);

        var integrator = new WorkBuddyIntegrator(
            configRootOverride: configDir,
            teachCraftCommandOverride: newCommand,
            detectorOverride: () => new WorkBuddyInstallProbe(false, false, null),
            launcher: new NoopWorkBuddyLauncher());

        var before = integrator.InspectStatus();
        Assert.True(before.IsMcpConfigured);
        Assert.True(before.IsConfiguredCommandStale);
        Assert.False(before.IsFullyConfigured);

        var updated = integrator.Install();
        Assert.True(updated.Success);
        Assert.True(updated.Status.IsMcpConfigured);
        Assert.False(updated.Status.IsConfiguredCommandStale);
        Assert.Equal(newCommand, updated.Status.ConfiguredCommand);
        Assert.True(updated.Status.IsSkillInstalled);
        Assert.True(updated.Status.IsFullyConfigured);
    }

    [Fact]
    public void Remove_DeletesOnlyTeachCraftAndSkill_PreservingSiblingServers()
    {
        var configDir = Path.Combine(_root, "wb-remove");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "mcp.json"), """
        {
          "mcpServers": {
            "keep-sibling": { "command": "foo.exe", "args": [] }
          }
        }
        """, Encoding.UTF8);

        var integrator = new WorkBuddyIntegrator(
            configRootOverride: configDir,
            teachCraftCommandOverride: Path.Combine(_root, "TeachCraft.exe"),
            detectorOverride: () => new WorkBuddyInstallProbe(false, false, null),
            launcher: new NoopWorkBuddyLauncher());

        Assert.True(integrator.Install().Success);
        var removed = integrator.Remove();

        Assert.True(removed.Success, removed.Message);
        Assert.False(removed.Status.IsMcpConfigured);
        Assert.False(removed.Status.IsSkillInstalled);
        Assert.False(File.Exists(removed.Status.SkillPath));

        var parsed = JsonNode.Parse(File.ReadAllText(removed.Status.McpJsonPath, Encoding.UTF8))!.AsObject();
        var servers = parsed["mcpServers"]!.AsObject();
        Assert.Null(servers[WorkBuddyIntegrator.ServerKey]);
        Assert.NotNull(servers["keep-sibling"]);
    }

    [Fact]
    public void InstallAndLaunch_LaunchesOnlyWhenClientDetected()
    {
        var configDir = Path.Combine(_root, "wb-launch");
        var detectedLauncher = new NoopWorkBuddyLauncher();
        var detectedIntegrator = new WorkBuddyIntegrator(
            configRootOverride: configDir,
            teachCraftCommandOverride: Path.Combine(_root, "TeachCraft.exe"),
            detectorOverride: () => new WorkBuddyInstallProbe(true, true, @"C:\Synthetic\WorkBuddy.exe"),
            launcher: detectedLauncher);

        var launchOutcome = detectedIntegrator.InstallAndLaunch();
        Assert.True(launchOutcome.Success, launchOutcome.Message);
        Assert.True(launchOutcome.Launched);
        Assert.Equal(1, detectedLauncher.LaunchCalls);

        var absentDir = Path.Combine(_root, "wb-no-client");
        var absentLauncher = new NoopWorkBuddyLauncher();
        var absentIntegrator = new WorkBuddyIntegrator(
            configRootOverride: absentDir,
            teachCraftCommandOverride: Path.Combine(_root, "TeachCraft.exe"),
            detectorOverride: () => new WorkBuddyInstallProbe(false, false, null),
            launcher: absentLauncher);

        var configOnlyOutcome = absentIntegrator.InstallAndLaunch();
        Assert.True(configOnlyOutcome.Success, configOnlyOutcome.Message);
        Assert.False(configOnlyOutcome.Launched);
        Assert.Equal(0, absentLauncher.LaunchCalls);
        Assert.True(configOnlyOutcome.Status.IsFullyConfigured);
    }

    [Fact]
    public void MainViewModel_OpenWorkBuddyPanel_IsMutuallyExclusive_AndPerformsNoWritesOrLaunches()
    {
        var configDir = Path.Combine(_root, "wb-vm");
        var launcher = new NoopWorkBuddyLauncher();
        var integrator = new WorkBuddyIntegrator(
            configRootOverride: configDir,
            teachCraftCommandOverride: Path.Combine(_root, "TeachCraft.exe"),
            detectorOverride: () => new WorkBuddyInstallProbe(true, true, @"C:\Synthetic\WorkBuddy.exe"),
            launcher: launcher);

        var vm = new MainViewModel(showOobe: false, workBuddyIntegrator: integrator);

        Assert.False(vm.IsWorkBuddyPanelOpen);
        Assert.False(Directory.Exists(configDir));
        Assert.Equal(0, launcher.LaunchCalls);

        vm.OpenWorkBuddyPanel();

        Assert.True(vm.IsWorkBuddyPanelOpen);
        Assert.True(vm.IsPanelOpen);
        Assert.False(vm.IsToolPanelOpen);
        Assert.False(vm.IsProjectPanelOpen);
        Assert.False(vm.IsUpdatePanelOpen);
        Assert.False(vm.IsAccountPanelOpen);
        Assert.False(vm.IsControlPanelOpen);
        Assert.False(Directory.Exists(configDir));
        Assert.Equal(0, launcher.LaunchCalls);

        vm.OpenControlPanel();
        Assert.False(vm.IsWorkBuddyPanelOpen);
        Assert.True(vm.IsControlPanelOpen);

        vm.OpenWorkBuddyPanel();
        Assert.True(vm.IsWorkBuddyPanelOpen);
        Assert.False(vm.IsControlPanelOpen);

        vm.ClosePanels();
        Assert.False(vm.IsWorkBuddyPanelOpen);
        Assert.False(vm.IsPanelOpen);
    }

    [Fact]
    public void InspectStatus_DetectsOutdatedSkill_AndInstallUpgradesIt()
    {
        var configDir = Path.Combine(_root, "wb-outdated-skill");
        var fakeCommand = Path.Combine(_root, "TeachCraft.exe");
        var integrator = new WorkBuddyIntegrator(
            configRootOverride: configDir,
            teachCraftCommandOverride: fakeCommand,
            detectorOverride: () => new WorkBuddyInstallProbe(true, false, @"C:\Synthetic\WorkBuddy.exe"),
            launcher: new NoopWorkBuddyLauncher());

        Assert.True(integrator.Install().Success);
        var installed = integrator.InspectStatus();
        Assert.True(installed.IsFullyConfigured);
        Assert.False(installed.IsSkillOutdated);

        File.WriteAllText(installed.SkillPath, "# old skill without subagent rule", Encoding.UTF8);

        var stale = integrator.InspectStatus();
        Assert.True(stale.IsSkillInstalled);
        Assert.True(stale.IsSkillOutdated);
        Assert.False(stale.IsFullyConfigured);

        var vm = new WorkBuddyViewModel(integrator);
        vm.Refresh();
        Assert.Contains("可更新", vm.SkillStatusText);
        Assert.Contains("更新教学技能", vm.PrimaryActionText);

        var upgraded = integrator.Install();
        Assert.True(upgraded.Success);
        Assert.False(upgraded.Status.IsSkillOutdated);
        Assert.True(upgraded.Status.IsFullyConfigured);
    }

    [Fact]
    public void WorkBuddyViewModel_LiveActivity_TracksTimelineProgressAndDismissal()
    {
        var batchesDir = Path.Combine(_root, "batches");
        Directory.CreateDirectory(batchesDir);
        var signalStore = new ExternalBatchSyncSignalStore(batchesDir);
        var integrator = new WorkBuddyIntegrator(
            configRootOverride: Path.Combine(_root, "wb"),
            teachCraftCommandOverride: Path.Combine(_root, "TeachCraft.exe"),
            detectorOverride: () => new WorkBuddyInstallProbe(true, true, @"C:\Synthetic\WorkBuddy.exe"),
            launcher: new NoopWorkBuddyLauncher());

        var vm = new WorkBuddyViewModel(integrator, activityStoreOverride: signalStore);
        Assert.False(vm.HasLiveActivity);
        Assert.Equal("一键", vm.SidebarBadgeText);

        var batchId = Guid.NewGuid();
        var t1 = DateTimeOffset.UtcNow;
        var running = new ExternalBatchSyncSignal(
            BatchId: batchId,
            Source: "workbuddy-mcp",
            Action: "match-progress",
            UpdatedAtUtc: t1,
            SummaryText: "正在并发视觉识别，已识别 4/8 页",
            CompletedCount: 4,
            TotalCount: 8,
            MatchedCount: 3,
            SuggestedCount: 1,
            UnmatchedCount: 4,
            Phase: "matching",
            ParallelAgentCount: 8,
            CurrentStepTitle: "WorkBuddy 8 个子代理并行匹配中",
            CurrentFocusLabel: "物理周测 · 第 4 页",
            ToolName: "homework_report_external_progress",
            IsRunning: true,
            RecentEntries:
            [
                new("14:20:10", "AI建议", "第4页 → 陈屿", "末笔较轻，建议确认", "warning"),
                new("14:20:08", "匹配", "第3页 → 苏晚晴", "精确匹配", "success"),
            ]);
        Assert.True(signalStore.TryWrite(running));
        vm.TryRefreshLiveActivity();

        Assert.True(vm.HasLiveActivity);
        Assert.True(vm.IsAgentRunning);
        Assert.Equal(50, vm.AgentProgressPercent);
        Assert.Equal("4 / 8 · 50%", vm.AgentProgressText);
        Assert.Equal("8 路子代理并行", vm.AgentParallelBadge);
        Assert.True(vm.HasParallelBadge);
        Assert.Equal("WorkBuddy 8 个子代理并行匹配中", vm.AgentStepTitle);
        Assert.Equal("物理周测 · 第 4 页", vm.AgentFocusLabel);
        Assert.Equal("运行中", vm.SidebarBadgeText);
        Assert.True(vm.AgentHasHomeworkBatch);
        Assert.Equal(2, vm.AgentTimeline.Count);
        Assert.Equal(2, vm.CompactAgentTimeline.Count);
        Assert.True(vm.HasAgentStages);
        Assert.Equal(4, vm.AgentStages.Count);
        Assert.True(vm.AgentStages[0].IsDone);
        Assert.True(vm.AgentStages[1].IsDone);
        Assert.True(vm.AgentStages[2].IsActive);
        Assert.True(vm.HasAgentWorkers);
        Assert.Equal(4, vm.AgentWorkers.Count);
        Assert.True(vm.HasAgentBreakdownBar);
        Assert.Equal(3, vm.AgentBarCorrectCount);
        Assert.Equal(1, vm.AgentBarPartialCount);
        Assert.Contains("直接匹配 3 · 待确认 1 · 未匹配 4", vm.AgentBreakdownSummary);

        var t2 = t1.AddSeconds(2);
        Assert.True(signalStore.TryWrite(running with
        {
            Action = "match",
            UpdatedAtUtc = t2,
            CompletedCount = 8,
            TotalCount = 8,
            IsRunning = false,
            Phase = "done",
            CurrentStepTitle = "WorkBuddy AI 匹配已实时同步",
            SummaryText = "直接匹配 7 页 · 待确认 1 页",
        }));
        vm.TryRefreshLiveActivity();

        Assert.False(vm.IsAgentRunning);
        Assert.Equal(100, vm.AgentProgressPercent);
        Assert.Equal("实时", vm.SidebarBadgeText);
        Assert.All(vm.AgentStages, stage => Assert.True(stage.IsDone));

        vm.DismissLiveActivity();
        Assert.False(vm.HasLiveActivity);
        Assert.False(vm.IsAgentRunning);
        Assert.Equal("一键", vm.SidebarBadgeText);
        Assert.Empty(vm.AgentTimeline);
        Assert.Empty(vm.AgentStages);
        Assert.Empty(vm.AgentWorkers);
        Assert.False(vm.HasAgentBreakdownBar);

        // 同一条旧信号不会在关闭后重新弹出，只有更新的时间戳才会重新展示。
        vm.TryRefreshLiveActivity();
        Assert.False(vm.HasLiveActivity);

        Assert.True(signalStore.TryWrite(running with
        {
            UpdatedAtUtc = t2.AddSeconds(1),
            IsRunning = true,
            CurrentStepTitle = "新一轮 AI 批改开始",
        }));
        vm.TryRefreshLiveActivity();
        Assert.True(vm.HasLiveActivity);
        Assert.True(vm.IsAgentRunning);
    }

    [Fact]
    public void ShadowHostStaging_AvoidsLockingSourceOutput_AndTracksSourceRebuilds()
    {
        var sourceDir = Path.Combine(_root, "source-bin-debug");
        var shadowRoot = Path.Combine(_root, "shadow-mcp-host");
        var configDir = Path.Combine(_root, "wb-shadow");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(configDir);

        var sourceExe = Path.Combine(sourceDir, OperatingSystem.IsWindows() ? "TeachCraft.exe" : "TeachCraft");
        var sourceMcpDll = Path.Combine(sourceDir, "TeachCraft.Mcp.dll");
        File.WriteAllText(sourceExe, "exe-v1", Encoding.UTF8);
        File.WriteAllText(Path.Combine(sourceDir, "TeachCraft.dll"), "app-v1", Encoding.UTF8);
        File.WriteAllText(sourceMcpDll, "mcp-v1", Encoding.UTF8);

        var currentBaseRid = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        Directory.CreateDirectory(Path.Combine(sourceDir, "runtimes", currentBaseRid));
        File.WriteAllText(Path.Combine(sourceDir, "runtimes", currentBaseRid, "native.bin"), "ok", Encoding.UTF8);
        Directory.CreateDirectory(Path.Combine(sourceDir, "runtimes", "linux-riscv64"));
        File.WriteAllText(Path.Combine(sourceDir, "runtimes", "linux-riscv64", "skip.so"), "skip", Encoding.UTF8);

        // 先模拟旧配置直接指向 source\TeachCraft.exe（如 VS Debug bin 目录）
        File.WriteAllText(Path.Combine(configDir, "mcp.json"), $$"""
        {
          "mcpServers": {
            "teachcraft": {
              "command": "{{sourceExe.Replace("\\", "\\\\")}}",
              "args": ["--mcp"]
            }
          }
        }
        """, Encoding.UTF8);

        var integrator = new WorkBuddyIntegrator(
            configRootOverride: configDir,
            teachCraftCommandOverride: sourceExe,
            detectorOverride: () => new WorkBuddyInstallProbe(true, true, @"C:\Synthetic\WorkBuddy.exe"),
            launcher: new NoopWorkBuddyLauncher(),
            shadowHostRootOverride: shadowRoot,
            useShadowHostOverride: true);

        var before = integrator.InspectStatus();
        Assert.True(before.IsMcpConfigured);
        Assert.True(before.IsConfiguredCommandStale); // 直指编译输出目录时判定为待切换隔离副本
        Assert.StartsWith(Path.GetFullPath(shadowRoot), before.CurrentTeachCraftCommand, StringComparison.OrdinalIgnoreCase);

        var installed = integrator.Install();
        Assert.True(installed.Success, installed.Message);
        Assert.False(installed.Status.IsConfiguredCommandStale);
        Assert.True(installed.Status.IsFullyConfigured);
        var hostExe1 = installed.Status.ConfiguredCommand!;
        Assert.StartsWith(Path.GetFullPath(shadowRoot), hostExe1, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(hostExe1));
        var hostDir1 = Path.GetDirectoryName(hostExe1)!;
        Assert.True(File.Exists(Path.Combine(hostDir1, "TeachCraft.Mcp.dll")));
        Assert.True(File.Exists(Path.Combine(hostDir1, "runtimes", currentBaseRid, "native.bin")));
        Assert.False(Directory.Exists(Path.Combine(hostDir1, "runtimes", "linux-riscv64")));

        // 模拟 WorkBuddy 正锁定旧副本 hostExe1 运行，同时开发者在 VS 重新编译 sourceMcpDll
        using (var _ = File.Open(hostExe1, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            File.WriteAllText(sourceMcpDll, "mcp-v2-rebuilt-content", Encoding.UTF8);
            File.SetLastWriteTimeUtc(sourceMcpDll, DateTime.UtcNow.AddSeconds(5));

            var afterRebuild = integrator.InspectStatus();
            Assert.True(afterRebuild.IsConfiguredCommandStale);

            var upgraded = integrator.Install();
            Assert.True(upgraded.Success, upgraded.Message);
            var hostExe2 = upgraded.Status.ConfiguredCommand!;
            Assert.NotEqual(hostExe1, hostExe2);
            Assert.False(upgraded.Status.IsConfiguredCommandStale);
            Assert.Equal("mcp-v2-rebuilt-content",
                File.ReadAllText(Path.Combine(Path.GetDirectoryName(hostExe2)!, "TeachCraft.Mcp.dll"), Encoding.UTF8));
        }
    }
}
