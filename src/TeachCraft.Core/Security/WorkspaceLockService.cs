using TeachCraft.Shared;

namespace TeachCraft.Core.Security;

public enum WorkspaceLockState
{
    Unlocked,
    Locked,
    Authenticating,
}

public sealed class WorkspaceLockChangedEventArgs : EventArgs
{
    public WorkspaceLockChangedEventArgs(
        WorkspaceLockState state,
        SecuritySettings settings,
        string? reason = null,
        string? feedbackMessage = null,
        DateTimeOffset? lockedAtUtc = null)
    {
        State = state;
        Settings = settings;
        Reason = reason;
        FeedbackMessage = feedbackMessage;
        LockedAtUtc = lockedAtUtc;
    }

    public WorkspaceLockState State { get; }
    public SecuritySettings Settings { get; }
    public string? Reason { get; }
    public string? FeedbackMessage { get; }
    public DateTimeOffset? LockedAtUtc { get; }
}

public sealed record SecuritySettingChangeResult(
    bool Succeeded,
    SecuritySettings Settings,
    string Message);

/// <summary>
/// 全应用无操作只读锁定状态机：
/// 1. 维护安全偏好（开关、闲置分钟、隐私遮蔽）与最近活跃时间；
/// 2. 启用自动锁定前必须通过一次系统身份验证，防止在无凭据环境锁死；
/// 3. 解锁失败/取消/异常一律 fail-closed 保持锁定，且支持并发重入保护。
/// </summary>
public sealed class WorkspaceLockService
{
    private readonly ISecuritySettingsStore _store;
    private readonly ISystemUserAuthenticator _authenticator;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();

    private SecuritySettings _settings;
    private WorkspaceLockState _state = WorkspaceLockState.Unlocked;
    private DateTimeOffset _lastActivityUtc;
    private DateTimeOffset? _lockedAtUtc;
    private string? _lockReason;
    private string? _lastUnlockFeedback;

    public WorkspaceLockService(
        ISecuritySettingsStore store,
        ISystemUserAuthenticator authenticator,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _authenticator = authenticator ?? throw new ArgumentNullException(nameof(authenticator));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _settings = _store.Load().Normalize();
        _lastActivityUtc = _timeProvider.GetUtcNow();
    }

    public SecuritySettings Settings
    {
        get { lock (_gate) return _settings; }
    }

    public WorkspaceLockState State
    {
        get { lock (_gate) return _state; }
    }

    public bool IsLocked => State != WorkspaceLockState.Unlocked;
    public bool IsAuthenticating => State == WorkspaceLockState.Authenticating;

    public DateTimeOffset LastActivityUtc
    {
        get { lock (_gate) return _lastActivityUtc; }
    }

    public DateTimeOffset? LockedAtUtc
    {
        get { lock (_gate) return _lockedAtUtc; }
    }

    public string? LockReason
    {
        get { lock (_gate) return _lockReason; }
    }

    public string? LastUnlockFeedback
    {
        get { lock (_gate) return _lastUnlockFeedback; }
    }

    public event EventHandler<WorkspaceLockChangedEventArgs>? StateChanged;
    public event EventHandler<SecuritySettings>? SettingsChanged;

    public Task<SystemAuthAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
        _authenticator.CheckAvailabilityAsync(cancellationToken);

    public void RecordActivity()
    {
        lock (_gate)
        {
            if (_state != WorkspaceLockState.Unlocked)
                return;
            _lastActivityUtc = _timeProvider.GetUtcNow();
        }
    }

    public bool EvaluateIdleTimeout()
    {
        string reason;
        lock (_gate)
        {
            if (!_settings.AutoLockEnabled || _state != WorkspaceLockState.Unlocked)
                return false;

            var elapsed = _timeProvider.GetUtcNow() - _lastActivityUtc;
            if (elapsed < TimeSpan.FromMinutes(_settings.IdleTimeoutMinutes))
                return false;

            reason = $"已超过 {_settings.IdleTimeoutMinutes} 分钟无操作，已自动进入只读保护模式";
        }

        return LockNow(reason);
    }

    public bool LockNow(string? reason = null)
    {
        WorkspaceLockChangedEventArgs args;
        lock (_gate)
        {
            if (_state != WorkspaceLockState.Unlocked)
                return false;

            _state = WorkspaceLockState.Locked;
            _lockedAtUtc = _timeProvider.GetUtcNow();
            _lockReason = string.IsNullOrWhiteSpace(reason)
                ? $"已进入只读保护模式，验证 {SecurityPlatformText.IdentityLabel()}后即可恢复编辑"
                : reason.Trim();
            _lastUnlockFeedback = null;
            args = new WorkspaceLockChangedEventArgs(
                _state,
                _settings,
                _lockReason,
                _lastUnlockFeedback,
                _lockedAtUtc);
        }

        StateChanged?.Invoke(this, args);
        return true;
    }

    public async Task<SystemAuthResult> TryUnlockAsync(
        nint ownerWindowHandle,
        CancellationToken cancellationToken = default)
    {
        SecuritySettings snapshot;
        DateTimeOffset? lockedAt;
        string? reason;

        lock (_gate)
        {
            if (_state == WorkspaceLockState.Unlocked)
                return SystemAuthResult.Verified("当前未处于锁定状态。");

            if (_state == WorkspaceLockState.Authenticating)
                return SystemAuthResult.Cancelled(SecurityPlatformText.AuthenticatingButtonLabel());

            _state = WorkspaceLockState.Authenticating;
            _lastUnlockFeedback = null;
            snapshot = _settings;
            lockedAt = _lockedAtUtc;
            reason = _lockReason;
        }

        StateChanged?.Invoke(this, new WorkspaceLockChangedEventArgs(
            WorkspaceLockState.Authenticating,
            snapshot,
            reason,
            null,
            lockedAt));

        SystemAuthResult outcome;
        try
        {
            outcome = await _authenticator.VerifyCurrentUserAsync(
                ownerWindowHandle,
                $"知微当前处于只读保护模式，请验证 {SecurityPlatformText.IdentityLabel()}后恢复编辑。",
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            outcome = SystemAuthResult.Cancelled($"已取消 {SecurityPlatformText.IdentityLabel()}验证。");
        }
        catch (Exception ex)
        {
            outcome = SystemAuthResult.Failed(ErrorText.Describe(ex, "身份验证"));
        }

        WorkspaceLockChangedEventArgs finalArgs;
        lock (_gate)
        {
            if (outcome.IsVerified)
            {
                _state = WorkspaceLockState.Unlocked;
                _lastActivityUtc = _timeProvider.GetUtcNow();
                _lockedAtUtc = null;
                _lockReason = null;
                _lastUnlockFeedback = null;
            }
            else
            {
                _state = WorkspaceLockState.Locked;
                _lastUnlockFeedback = outcome.Message;
            }

            finalArgs = new WorkspaceLockChangedEventArgs(
                _state,
                _settings,
                _lockReason,
                _lastUnlockFeedback,
                _lockedAtUtc);
        }

        StateChanged?.Invoke(this, finalArgs);
        return outcome;
    }

    public async Task<SecuritySettingChangeResult> SetAutoLockEnabledAsync(
        bool enabled,
        nint ownerWindowHandle,
        CancellationToken cancellationToken = default)
    {
        SecuritySettings current;
        lock (_gate)
        {
            if (_state != WorkspaceLockState.Unlocked)
                return new SecuritySettingChangeResult(false, _settings, "当前处于只读锁定状态，请先解锁后再修改安全设置。");

            current = _settings;
            if (current.AutoLockEnabled == enabled)
            {
                return new SecuritySettingChangeResult(true, current,
                    enabled ? "无操作自动锁定已启用。" : "无操作自动锁定已关闭。");
            }
        }

        if (enabled)
        {
            SystemAuthResult auth;
            try
            {
                auth = await _authenticator.VerifyCurrentUserAsync(
                    ownerWindowHandle,
                    $"开启“无操作自动只读锁定”前，请先验证一次 {SecurityPlatformText.IdentityLabel()}以确保本机可正常解锁。",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                auth = SystemAuthResult.Cancelled($"已取消 {SecurityPlatformText.IdentityLabel()}验证。");
            }
            catch (Exception ex)
            {
                auth = SystemAuthResult.Failed(ErrorText.Describe(ex, "身份验证"));
            }

            if (!auth.IsVerified)
            {
                SecuritySettings latest;
                lock (_gate) latest = _settings;
                return new SecuritySettingChangeResult(false, latest, auth.Message);
            }
        }

        SecuritySettings updated;
        bool saved;
        lock (_gate)
        {
            if (_state != WorkspaceLockState.Unlocked)
                return new SecuritySettingChangeResult(false, _settings, "当前处于只读锁定状态，请先解锁后再修改安全设置。");

            updated = (_settings with { AutoLockEnabled = enabled }).Normalize();
            _settings = updated;
            _lastActivityUtc = _timeProvider.GetUtcNow();
            saved = _store.TrySave(updated);
        }

        SettingsChanged?.Invoke(this, updated);
        var message = saved
            ? (enabled
                ? $"已启用无操作自动锁定（{updated.IdleTimeoutMinutes} 分钟后进入只读保护）。"
                : "已关闭无操作自动锁定。")
            : (_store.LastError ?? "保存安全设置失败，请检查本机写入权限。");

        return new SecuritySettingChangeResult(saved, updated, message);
    }

    public SecuritySettingChangeResult UpdateIdleTimeoutMinutes(int minutes)
    {
        SecuritySettings updated;
        bool saved;
        lock (_gate)
        {
            if (_state != WorkspaceLockState.Unlocked)
                return new SecuritySettingChangeResult(false, _settings, "当前处于只读锁定状态，请先解锁后再修改超时时间。");

            var clamped = SecuritySettings.ClampTimeoutMinutes(minutes);
            updated = (_settings with { IdleTimeoutMinutes = clamped }).Normalize();
            _settings = updated;
            _lastActivityUtc = _timeProvider.GetUtcNow();
            saved = _store.TrySave(updated);
        }

        SettingsChanged?.Invoke(this, updated);
        return new SecuritySettingChangeResult(
            saved,
            updated,
            saved ? $"已将无操作锁定时间设为 {updated.IdleTimeoutMinutes} 分钟。" : (_store.LastError ?? "保存安全设置失败。"));
    }

    public SecuritySettingChangeResult UpdateObscureContentWhenLocked(bool obscure)
    {
        SecuritySettings updated;
        bool saved;
        lock (_gate)
        {
            if (_state != WorkspaceLockState.Unlocked)
                return new SecuritySettingChangeResult(false, _settings, "当前处于只读锁定状态，请先解锁后再修改隐私遮蔽设置。");

            updated = (_settings with { ObscureContentWhenLocked = obscure }).Normalize();
            _settings = updated;
            saved = _store.TrySave(updated);
        }

        SettingsChanged?.Invoke(this, updated);
        var desc = obscure
            ? "已开启「锁定后遮蔽窗口内容」，锁定后将覆盖不透明纸墨锁屏以保护成绩与名单隐私。"
            : "已设为「清晰只读模式」，锁定后保持课表与座位表可见，同时禁止编辑操作。";
        return new SecuritySettingChangeResult(
            saved,
            updated,
            saved ? desc : (_store.LastError ?? "保存安全设置失败。"));
    }

    public async Task<SystemAuthResult> TestAuthenticationAsync(
        nint ownerWindowHandle,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _authenticator.VerifyCurrentUserAsync(
                ownerWindowHandle,
                $"测试知微安全验证：请使用{SecurityPlatformText.AuthMethodsSummary()}确认身份。",
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return SystemAuthResult.Cancelled($"已取消 {SecurityPlatformText.IdentityLabel()}验证。");
        }
        catch (Exception ex)
        {
            return SystemAuthResult.Failed(ErrorText.Describe(ex, "身份验证"));
        }
    }
}
