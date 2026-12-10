using System.Collections.Concurrent;
using TeachCraft.App.Security;
using TeachCraft.App.ViewModels;
using TeachCraft.Core.Security;

namespace TeachCraft.Tests;

public sealed class SecurityLockTests : IDisposable
{
    private readonly string _dir;

    public SecurityLockTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "teachcraft-security-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class FakeSystemUserAuthenticator : ISystemUserAuthenticator
    {
        public SystemAuthAvailability Availability { get; set; } = SystemAuthAvailability.WindowsHelloReady;
        public int VerifyCalls { get; private set; }
        public nint LastWindowHandle { get; private set; }
        public Func<nint, string, CancellationToken, Task<SystemAuthResult>>? OnVerifyAsync { get; set; }

        public Task<SystemAuthAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Availability);

        public async Task<SystemAuthResult> VerifyCurrentUserAsync(
            nint ownerWindowHandle,
            string promptMessage,
            CancellationToken cancellationToken = default)
        {
            VerifyCalls++;
            LastWindowHandle = ownerWindowHandle;
            if (OnVerifyAsync is not null)
                return await OnVerifyAsync(ownerWindowHandle, promptMessage, cancellationToken);
            return SystemAuthResult.Verified("Windows Hello 验证已通过。", "Windows Hello");
        }
    }

    private sealed class MemorySecuritySettingsStore : ISecuritySettingsStore
    {
        public SecuritySettings Current { get; private set; } = SecuritySettings.Default;
        public int SaveCount { get; private set; }
        public string Path => string.Empty;
        public string? LastError => null;

        public SecuritySettings Load() => Current;

        public void Save(SecuritySettings settings)
        {
            Current = settings.Normalize();
            SaveCount++;
        }

        public bool TrySave(SecuritySettings settings)
        {
            Save(settings);
            return true;
        }
    }

    [Fact]
    public void Settings_DefaultsOff_ClampsTimeout_AndRecoversFromCorruption()
    {
        var defaults = SecuritySettings.Default;
        Assert.False(defaults.AutoLockEnabled);
        Assert.Equal(10, defaults.IdleTimeoutMinutes);
        Assert.False(defaults.ObscureContentWhenLocked);

        Assert.Equal(1, SecuritySettings.ClampTimeoutMinutes(-5));
        Assert.Equal(1, SecuritySettings.ClampTimeoutMinutes(0));
        Assert.Equal(120, SecuritySettings.ClampTimeoutMinutes(999));

        var store = new FileSecuritySettingsStore(_dir);
        Assert.Equal(SecuritySettings.Default, store.Load());
        Assert.Null(store.LastError);

        Assert.True(store.TrySave(new SecuritySettings(AutoLockEnabled: true, IdleTimeoutMinutes: 300, ObscureContentWhenLocked: true)));
        var reloaded = store.Load();
        Assert.True(reloaded.AutoLockEnabled);
        Assert.Equal(120, reloaded.IdleTimeoutMinutes);
        Assert.True(reloaded.ObscureContentWhenLocked);

        File.WriteAllText(store.Path, "{broken-json");
        var recovered = store.Load();
        Assert.False(recovered.AutoLockEnabled);
        Assert.Equal(10, recovered.IdleTimeoutMinutes);
        Assert.NotNull(store.LastError);
    }

    [Fact]
    public async Task EnableAutoLock_RequiresSystemVerification_AndStaysOffIfCancelledOrFailed()
    {
        var store = new MemorySecuritySettingsStore();
        var auth = new FakeSystemUserAuthenticator
        {
            OnVerifyAsync = (_, _, _) => Task.FromResult(SystemAuthResult.Cancelled("已取消 Windows Hello 验证。")),
        };
        var service = new WorkspaceLockService(store, auth);

        var cancelled = await service.SetAutoLockEnabledAsync(true, 0x1234);
        Assert.False(cancelled.Succeeded);
        Assert.False(service.Settings.AutoLockEnabled);
        Assert.Equal(0, store.SaveCount);
        Assert.Equal(1, auth.VerifyCalls);
        Assert.Equal((nint)0x1234, auth.LastWindowHandle);

        auth.OnVerifyAsync = (_, _, _) => Task.FromResult(SystemAuthResult.Verified("验证成功", "Windows Hello"));
        var enabled = await service.SetAutoLockEnabledAsync(true, 0x5678);
        Assert.True(enabled.Succeeded);
        Assert.True(service.Settings.AutoLockEnabled);
        Assert.Equal(1, store.SaveCount);

        var disabled = await service.SetAutoLockEnabledAsync(false, 0x5678);
        Assert.True(disabled.Succeeded);
        Assert.False(service.Settings.AutoLockEnabled);
        Assert.Equal(2, store.SaveCount);
        // 关闭自动锁定不再弹出验证框。
        Assert.Equal(2, auth.VerifyCalls);
    }

    [Fact]
    public async Task IdleTimeout_RespectsActivityReset_AndLockedIgnoresActivity()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero));
        var store = new MemorySecuritySettingsStore();
        store.Save(new SecuritySettings(AutoLockEnabled: true, IdleTimeoutMinutes: 10, ObscureContentWhenLocked: false));
        var auth = new FakeSystemUserAuthenticator();
        var service = new WorkspaceLockService(store, auth, clock);

        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.False(service.EvaluateIdleTimeout());
        Assert.False(service.IsLocked);

        // 9 分钟时有操作，计时清零。
        service.RecordActivity();
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.False(service.EvaluateIdleTimeout());
        Assert.False(service.IsLocked);

        // 再过 1 分钟凑满 10 分钟无操作，进入只读锁定。
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(service.EvaluateIdleTimeout());
        Assert.True(service.IsLocked);
        Assert.Equal(WorkspaceLockState.Locked, service.State);
        var lockedAt = service.LockedAtUtc;
        Assert.NotNull(lockedAt);

        // 锁定时尝试活动与改设置，全部拒绝。
        clock.Advance(TimeSpan.FromMinutes(5));
        service.RecordActivity();
        Assert.True(service.IsLocked);
        Assert.Equal(lockedAt, service.LockedAtUtc);
        Assert.False(service.UpdateIdleTimeoutMinutes(5).Succeeded);
        Assert.False(service.UpdateObscureContentWhenLocked(true).Succeeded);
        var toggleWhileLocked = await service.SetAutoLockEnabledAsync(false, 0);
        Assert.False(toggleWhileLocked.Succeeded);
    }

    [Fact]
    public async Task TryUnlock_FailClosedOnFailureOrException_AndBlocksConcurrentPrompts()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero));
        var store = new MemorySecuritySettingsStore();
        var tcs = new TaskCompletionSource<SystemAuthResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new FakeSystemUserAuthenticator
        {
            OnVerifyAsync = (_, _, _) => tcs.Task,
        };
        var service = new WorkspaceLockService(store, auth, clock);

        Assert.True(service.LockNow("手动锁定"));
        Assert.True(service.IsLocked);

        // 并发发起两次解锁，只应拉起一次系统验证。
        var first = service.TryUnlockAsync(0x111);
        var second = await service.TryUnlockAsync(0x222);
        Assert.False(second.IsVerified);
        Assert.Equal(1, auth.VerifyCalls);
        Assert.Equal(WorkspaceLockState.Authenticating, service.State);

        // 首次失败 -> 保持锁定（fail-closed）。
        tcs.SetResult(SystemAuthResult.Failed("密码不正确"));
        var firstResult = await first;
        Assert.False(firstResult.IsVerified);
        Assert.True(service.IsLocked);
        Assert.Equal(WorkspaceLockState.Locked, service.State);
        Assert.Equal("密码不正确", service.LastUnlockFeedback);

        // 验证器抛出原始英文异常 -> fail-closed 且不泄露英文异常原文。
        auth.OnVerifyAsync = (_, _, _) => throw new InvalidOperationException("raw native COM secret failure");
        var exResult = await service.TryUnlockAsync(0x111);
        Assert.False(exResult.IsVerified);
        Assert.True(service.IsLocked);
        Assert.DoesNotContain("raw native COM secret failure", exResult.Message, StringComparison.Ordinal);

        // 成功验证 -> 解锁并刷新活跃时间。
        clock.Advance(TimeSpan.FromMinutes(3));
        auth.OnVerifyAsync = (_, _, _) => Task.FromResult(SystemAuthResult.Verified("已解锁", "Windows Hello"));
        var okResult = await service.TryUnlockAsync(0x111);
        Assert.True(okResult.IsVerified);
        Assert.False(service.IsLocked);
        Assert.Equal(WorkspaceLockState.Unlocked, service.State);
        Assert.Equal(clock.GetUtcNow(), service.LastActivityUtc);
    }

    [Fact]
    public void WalkthroughWiring_ReturnsDisabled_EvenWhenSettingsEnabled()
    {
        new FileSecuritySettingsStore(_dir).Save(
            new SecuritySettings(AutoLockEnabled: true, IdleTimeoutMinutes: 5, ObscureContentWhenLocked: true));
        var auth = new FakeSystemUserAuthenticator();

        var runtime = SecurityWiring.Create(isWalkthrough: true, appDataRoot: _dir, authenticator: auth);

        Assert.False(runtime.IsConfigured);
        Assert.Null(runtime.Service);
        Assert.False(runtime.Snapshot.AutoLockEnabled);
        Assert.Equal(0, auth.VerifyCalls);
    }

    [Fact]
    public void OpenSecurityPanel_IsMutuallyExclusiveWithOtherPanels()
    {
        var vm = new MainViewModel();

        vm.OpenControlPanel();
        Assert.True(vm.IsControlPanelOpen);

        vm.OpenSecurityPanel();
        Assert.True(vm.IsSecurityPanelOpen);
        Assert.False(vm.IsControlPanelOpen);
        Assert.False(vm.IsAccountPanelOpen);
        Assert.False(vm.IsUpdatePanelOpen);
        Assert.False(vm.IsProjectPanelOpen);
        Assert.False(vm.IsWorkBuddyPanelOpen);
        Assert.False(vm.IsToolPanelOpen);
        Assert.True(vm.IsPanelOpen);

        vm.OpenWorkBuddyPanel();
        Assert.False(vm.IsSecurityPanelOpen);
        Assert.True(vm.IsWorkBuddyPanelOpen);

        vm.OpenSecurityPanel();
        vm.ClosePanels();
        Assert.False(vm.IsSecurityPanelOpen);
        Assert.False(vm.IsPanelOpen);
    }

    [Fact]
    public async Task SecurityViewModel_HandlesPresetsCustomInputPrivacyAndUnsupportedPlatform()
    {
        var store = new MemorySecuritySettingsStore();
        var auth = new FakeSystemUserAuthenticator();
        var runtime = SecurityWiring.Create(isWalkthrough: false, appDataRoot: _dir, authenticator: auth);
        var vm = new SecurityViewModel(runtime);

        await vm.RefreshAvailabilityAsync();
        Assert.True(vm.CanToggleAutoLock);

        vm.SelectPresetMinutes(15);
        Assert.Equal(15, vm.IdleTimeoutMinutes);
        Assert.Contains(vm.TimeoutPresets, p => p.Minutes == 15 && p.IsSelected);
        Assert.Equal("15m", vm.SidebarBadgeText);

        vm.CustomMinutesText = "abc";
        vm.ApplyCustomMinutes();
        Assert.Equal(15, vm.IdleTimeoutMinutes);
        Assert.Contains("整数", vm.FeedbackMessage, StringComparison.Ordinal);

        vm.CustomMinutesText = "25";
        vm.ApplyCustomMinutes();
        Assert.Equal(25, vm.IdleTimeoutMinutes);

        vm.ObscureContentWhenLocked = true;
        Assert.True(runtime.Service!.Settings.ObscureContentWhenLocked);

        var enabled = await vm.SetAutoLockEnabledAsync(true, 0);
        Assert.True(enabled);
        Assert.True(vm.AutoLockEnabled);
        Assert.True(vm.HasSidebarBadge);

        // 非 Windows 平台：不可启用、不可锁定。
        var unsupportedAuth = new UnavailableSystemUserAuthenticator();
        var unsupportedRuntime = new SecurityRuntime(
            true,
            new WorkspaceLockService(store, unsupportedAuth),
            store,
            unsupportedAuth,
            SecuritySettings.Default);
        var unsupportedVm = new SecurityViewModel(unsupportedRuntime);
        await unsupportedVm.RefreshAvailabilityAsync();
        Assert.Equal(SystemAuthAvailability.UnsupportedPlatform, unsupportedVm.Availability);
        Assert.False(unsupportedVm.CanToggleAutoLock);
        Assert.False(unsupportedVm.CanLockNow);
        Assert.False(unsupportedVm.LockNow());

        // 仅支持密码回退且未启用自动锁时：未经过会话验证不得立即锁定，避免无密码环境锁死；
        // 测试验证通过后允许立即锁定。
        var fallbackStore = new MemorySecuritySettingsStore();
        var fallbackAuth = new FakeSystemUserAuthenticator
        {
            Availability = SystemAuthAvailability.WindowsCredentialFallbackOnly,
        };
        var fallbackRuntime = new SecurityRuntime(
            true,
            new WorkspaceLockService(fallbackStore, fallbackAuth),
            fallbackStore,
            fallbackAuth,
            SecuritySettings.Default);
        var fallbackVm = new SecurityViewModel(fallbackRuntime);
        await fallbackVm.RefreshAvailabilityAsync();
        Assert.False(fallbackVm.LockNow());
        Assert.Contains("测试 Windows 验证", fallbackVm.FeedbackMessage, StringComparison.Ordinal);

        var testOutcome = await fallbackVm.TestAuthenticationAsync(0);
        Assert.True(testOutcome.IsVerified);
        Assert.True(fallbackVm.LockNow());
        Assert.True(fallbackRuntime.Service!.IsLocked);
    }

    [Fact]
    public void SecurityFeature_IntroducesNoNetworkOrCredentialLogging()
    {
        var files = RepoRoot.ReadAll(Path.Combine("src", "TeachCraft.Core", "Security"), ".cs")
            .Concat(RepoRoot.ReadAll(Path.Combine("src", "TeachCraft.App", "Security"), ".cs"))
            .Append(("src/TeachCraft.App/ViewModels/SecurityViewModel.cs",
                RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "ViewModels", "SecurityViewModel.cs"))))
            .Append(("src/TeachCraft.App/Views/SecurityPanelView.axaml.cs",
                RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "SecurityPanelView.axaml.cs"))))
            .Append(("src/TeachCraft.App/Controls/WindowLockOverlay.axaml.cs",
                RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Controls", "WindowLockOverlay.axaml.cs"))))
            .ToList();

        string[] forbiddenNet = ["http://", "https://", "HttpClient", "WebRequest", "ClientWebSocket", "Socket"];
        string[] forbiddenLog = ["Console.", "Debug.", "Trace.", "ILogger"];
        var offenders = new ConcurrentBag<string>();

        foreach (var (path, text) in files)
        {
            foreach (var token in forbiddenNet.Concat(forbiddenLog))
            {
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{path} 含禁止标记「{token}」");
            }
        }

        Assert.True(offenders.IsEmpty, "安全设置模块不得引入联网或凭据日志：" + string.Join("；", offenders));
    }

    [Fact]
    public async Task WindowsAuthenticator_ProbesLocalAvailabilityWithoutThrowing()
    {
        var auth = new WindowsSystemUserAuthenticator();
        var availability = await auth.CheckAvailabilityAsync();

        if (OperatingSystem.IsWindows())
            Assert.NotEqual(SystemAuthAvailability.UnsupportedPlatform, availability);
        else
            Assert.Equal(SystemAuthAvailability.UnsupportedPlatform, availability);
    }
}
