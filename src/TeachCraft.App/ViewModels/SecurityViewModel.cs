using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.App.Security;
using TeachCraft.Core.Security;

namespace TeachCraft.App.ViewModels;

public sealed partial class SecurityTimeoutPreset : ObservableObject
{
    public SecurityTimeoutPreset(int minutes)
    {
        Minutes = minutes;
    }

    public int Minutes { get; }
    public string Label => $"{Minutes} 分钟";

    [ObservableProperty] private bool _isSelected;
}

/// <summary>
/// 安全设置侧栏抽屉状态机。默认关闭，开启自动锁定时必经 Windows 身份验证；
/// 走查或非 Windows 环境下保持禁用或明确提示，不修改本机配置也不主动弹窗。
/// </summary>
public sealed partial class SecurityViewModel : ObservableObject, IDisposable
{
    public const string NotConfiguredStatus = "安全设置 · 走查或受限模式下已禁用。";
    public const string DefaultOffStatus = "安全保护默认关闭 · 开启后无操作将切入只读保护";

    private readonly SecurityRuntime _runtime;
    private bool _applyingSnapshot;
    private bool _hasVerifiedThisSession;
    private bool _disposed;

    public SecurityViewModel(SecurityRuntime runtime)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        IsConfigured = runtime.IsConfigured && runtime.Service is not null;
        TimeoutPresets = SecuritySettings.PresetMinutes
            .Select(m => new SecurityTimeoutPreset(m))
            .ToArray();

        if (_runtime.Service is { } service)
        {
            service.StateChanged += OnServiceStateChanged;
            service.SettingsChanged += OnServiceSettingsChanged;
            ApplySnapshot(service.Settings);
            UpdateLockState(service.State);
        }
        else
        {
            ApplySnapshot(runtime.Snapshot);
            StatusLabel = NotConfiguredStatus;
            AvailabilityText = "当前为走查或受限模式";
        }
    }

    public SecurityRuntime Runtime => _runtime;
    public bool IsConfigured { get; }
    public IReadOnlyList<SecurityTimeoutPreset> TimeoutPresets { get; }

    [ObservableProperty] private bool _autoLockEnabled;
    [ObservableProperty] private int _idleTimeoutMinutes = SecuritySettings.DefaultIdleTimeoutMinutes;
    [ObservableProperty] private string _customMinutesText = SecuritySettings.DefaultIdleTimeoutMinutes.ToString();
    [ObservableProperty] private bool _obscureContentWhenLocked;
    [ObservableProperty] private SystemAuthAvailability _availability = SystemAuthAvailability.UnsupportedPlatform;
    [ObservableProperty] private string _availabilityText = "未检测（打开安全设置时检查本机能力）";
    [ObservableProperty] private string _statusLabel = DefaultOffStatus;
    [ObservableProperty] private string _feedbackMessage = string.Empty;
    [ObservableProperty] private string _settingsSaveWarning = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isLocked;

    public bool HasFeedbackMessage => !string.IsNullOrWhiteSpace(FeedbackMessage);
    public bool HasSettingsSaveWarning => !string.IsNullOrWhiteSpace(SettingsSaveWarning);

    private static bool IsUnavailable(SystemAuthAvailability availability) =>
        availability is SystemAuthAvailability.UnsupportedPlatform or SystemAuthAvailability.SystemPasscodeNotSet;

    public bool IsPlatformSupported =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || !IsUnavailable(Availability);

    public bool CanToggleAutoLock =>
        IsConfigured && !IsBusy && !IsLocked && !IsUnavailable(Availability);

    public bool CanEditSettings =>
        IsConfigured && !IsBusy && !IsLocked;

    public bool CanTestAuth =>
        IsConfigured && !IsBusy && !IsUnavailable(Availability);

    public bool CanLockNow =>
        IsConfigured && !IsBusy && !IsLocked && !IsUnavailable(Availability);

    public string AutoLockToggleHint => SecurityPlatformText.AutoLockToggleHint();
    public string AuthSectionTitle => SecurityPlatformText.AuthSectionTitle();
    public string TestAuthButtonText => SecurityPlatformText.TestAuthButtonText();
    public string PrivacyBoundaryNote => SecurityPlatformText.PrivacyBoundaryNote();

    public bool HasSidebarBadge => IsConfigured && AutoLockEnabled;
    public string SidebarBadgeText => $"{IdleTimeoutMinutes}m";

    partial void OnFeedbackMessageChanged(string value) => OnPropertyChanged(nameof(HasFeedbackMessage));
    partial void OnSettingsSaveWarningChanged(string value) => OnPropertyChanged(nameof(HasSettingsSaveWarning));

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggleAutoLock));
        OnPropertyChanged(nameof(CanEditSettings));
        OnPropertyChanged(nameof(CanTestAuth));
        OnPropertyChanged(nameof(CanLockNow));
    }

    partial void OnIsLockedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggleAutoLock));
        OnPropertyChanged(nameof(CanEditSettings));
        OnPropertyChanged(nameof(CanLockNow));
    }

    partial void OnAvailabilityChanged(SystemAuthAvailability value)
    {
        OnPropertyChanged(nameof(IsPlatformSupported));
        OnPropertyChanged(nameof(CanToggleAutoLock));
        OnPropertyChanged(nameof(CanTestAuth));
        OnPropertyChanged(nameof(CanLockNow));
    }

    partial void OnAutoLockEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(HasSidebarBadge));
        RefreshStatusLabel();
    }

    partial void OnIdleTimeoutMinutesChanged(int value)
    {
        OnPropertyChanged(nameof(SidebarBadgeText));
        foreach (var preset in TimeoutPresets)
            preset.IsSelected = preset.Minutes == value;
        RefreshStatusLabel();
    }

    partial void OnObscureContentWhenLockedChanged(bool value)
    {
        if (_applyingSnapshot || !IsConfigured || _runtime.Service is null) return;
        var result = _runtime.Service.UpdateObscureContentWhenLocked(value);
        ApplyChangeResult(result);
    }

    public void Refresh()
    {
        if (!IsConfigured || _runtime.Service is null)
        {
            StatusLabel = NotConfiguredStatus;
            AvailabilityText = "走查模式下安全设置已禁用";
            return;
        }

        ApplySnapshot(_runtime.Service.Settings);
        UpdateLockState(_runtime.Service.State);
        if (!string.IsNullOrEmpty(_runtime.Settings.LastError))
            SettingsSaveWarning = _runtime.Settings.LastError!;
        else
            SettingsSaveWarning = string.Empty;
    }

    public async Task RefreshAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || _runtime.Service is null) return;

        var detected = await _runtime.Service.CheckAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        DispatchUi(() =>
        {
            if (_disposed) return;
            Availability = detected;
            AvailabilityText = FormatAvailability(detected);
        });
    }

    public async Task<bool> SetAutoLockEnabledAsync(
        bool enabled,
        nint ownerWindowHandle,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || _runtime.Service is null || IsBusy)
            return false;

        IsBusy = true;
        FeedbackMessage = string.Empty;
        try
        {
            var result = await _runtime.Service
                .SetAutoLockEnabledAsync(enabled, ownerWindowHandle, cancellationToken)
                .ConfigureAwait(false);

            if (enabled && result.Succeeded)
                _hasVerifiedThisSession = true;

            DispatchUi(() => ApplyChangeResult(result));
            return result.Succeeded;
        }
        finally
        {
            DispatchUi(() => IsBusy = false);
        }
    }

    public void SelectPresetMinutes(int minutes)
    {
        if (!IsConfigured || _runtime.Service is null || IsBusy) return;
        var result = _runtime.Service.UpdateIdleTimeoutMinutes(minutes);
        ApplyChangeResult(result);
    }

    public void ApplyCustomMinutes()
    {
        if (!IsConfigured || _runtime.Service is null || IsBusy) return;

        if (!int.TryParse((CustomMinutesText ?? string.Empty).Trim(), out var parsed))
        {
            FeedbackMessage = $"请输入 {SecuritySettings.MinIdleTimeoutMinutes} 到 {SecuritySettings.MaxIdleTimeoutMinutes} 之间的整数分钟。";
            return;
        }

        if (parsed < SecuritySettings.MinIdleTimeoutMinutes || parsed > SecuritySettings.MaxIdleTimeoutMinutes)
        {
            FeedbackMessage = $"超时时间需在 {SecuritySettings.MinIdleTimeoutMinutes}–{SecuritySettings.MaxIdleTimeoutMinutes} 分钟之间，已自动按边界调整。";
            var clamped = _runtime.Service.UpdateIdleTimeoutMinutes(parsed);
            ApplySnapshot(clamped.Settings);
            if (!clamped.Succeeded)
                SettingsSaveWarning = clamped.Message;
            return;
        }

        var result = _runtime.Service.UpdateIdleTimeoutMinutes(parsed);
        ApplyChangeResult(result);
    }

    public async Task<SystemAuthResult> TestAuthenticationAsync(
        nint ownerWindowHandle,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || _runtime.Service is null)
            return SystemAuthResult.Unavailable(UnavailableSystemUserAuthenticator.UnsupportedMessage);
        if (IsBusy)
            return SystemAuthResult.Cancelled(SecurityPlatformText.AuthenticatingButtonLabel());

        IsBusy = true;
        FeedbackMessage = string.Empty;
        try
        {
            var result = await _runtime.Service
                .TestAuthenticationAsync(ownerWindowHandle, cancellationToken)
                .ConfigureAwait(false);

            if (result.IsVerified)
                _hasVerifiedThisSession = true;

            DispatchUi(() =>
            {
                FeedbackMessage = result.MethodLabel is { Length: > 0 } && result.IsVerified
                    ? $"{result.Message}（方式：{result.MethodLabel}）"
                    : result.Message;
            });
            return result;
        }
        finally
        {
            DispatchUi(() => IsBusy = false);
        }
    }

    public bool LockNow()
    {
        if (!IsConfigured || _runtime.Service is null || IsBusy)
            return false;

        if (Availability == SystemAuthAvailability.UnsupportedPlatform)
        {
            FeedbackMessage = UnavailableSystemUserAuthenticator.UnsupportedMessage;
            return false;
        }

        if (Availability == SystemAuthAvailability.SystemPasscodeNotSet)
        {
            FeedbackMessage = FormatAvailability(SystemAuthAvailability.SystemPasscodeNotSet);
            return false;
        }

        var isBiometryOrPinReady = Availability is
            SystemAuthAvailability.WindowsHelloReady or
            SystemAuthAvailability.MacBiometryReady;

        if (!isBiometryOrPinReady
            && !AutoLockEnabled
            && !_hasVerifiedThisSession)
        {
            FeedbackMessage = Availability == SystemAuthAvailability.MacPasswordFallbackOnly
                ? "当前未检测到触控 ID，请先点击「测试 macOS 验证」确认登录密码可正常解锁，再执行立即锁定。"
                : "当前未检测到 Windows Hello / PIN，请先点击「测试 Windows 验证」确认账户密码可正常解锁，再执行立即锁定。";
            return false;
        }

        var locked = _runtime.Service.LockNow($"已手动切入只读保护模式，验证 {SecurityPlatformText.IdentityLabel()}后恢复编辑");
        if (locked)
            FeedbackMessage = "所有知微窗口已进入只读保护。";
        return locked;
    }

    /// <summary>走查用：在内存里把面板切到指定演示状态，不碰真实配置文件与系统 API。</summary>
    internal void ApplyCaptureState(
        bool autoLockEnabled,
        int minutes,
        bool obscureContent,
        SystemAuthAvailability availability,
        string? feedback = null)
    {
        _applyingSnapshot = true;
        try
        {
            AutoLockEnabled = autoLockEnabled;
            IdleTimeoutMinutes = SecuritySettings.ClampTimeoutMinutes(minutes);
            CustomMinutesText = IdleTimeoutMinutes.ToString();
            ObscureContentWhenLocked = obscureContent;
            Availability = availability;
            AvailabilityText = FormatAvailability(availability);
            FeedbackMessage = feedback ?? string.Empty;
            SettingsSaveWarning = string.Empty;
            RefreshStatusLabel();
        }
        finally
        {
            _applyingSnapshot = false;
        }
    }

    private void ApplyChangeResult(SecuritySettingChangeResult result)
    {
        ApplySnapshot(result.Settings);
        FeedbackMessage = result.Message;
        SettingsSaveWarning = _runtime.Settings.LastError ?? string.Empty;
    }

    private void ApplySnapshot(SecuritySettings settings)
    {
        _applyingSnapshot = true;
        try
        {
            AutoLockEnabled = settings.AutoLockEnabled;
            IdleTimeoutMinutes = settings.IdleTimeoutMinutes;
            CustomMinutesText = settings.IdleTimeoutMinutes.ToString();
            ObscureContentWhenLocked = settings.ObscureContentWhenLocked;
            foreach (var preset in TimeoutPresets)
                preset.IsSelected = preset.Minutes == settings.IdleTimeoutMinutes;
            RefreshStatusLabel();
        }
        finally
        {
            _applyingSnapshot = false;
        }
    }

    private void UpdateLockState(WorkspaceLockState state)
    {
        IsLocked = state != WorkspaceLockState.Unlocked;
        RefreshStatusLabel();
    }

    private void RefreshStatusLabel()
    {
        if (!IsConfigured)
        {
            StatusLabel = NotConfiguredStatus;
            return;
        }

        if (IsLocked)
        {
            StatusLabel = "已锁定 · 当前所有窗口处于只读保护模式";
            return;
        }

        if (Availability == SystemAuthAvailability.UnsupportedPlatform)
        {
            StatusLabel = "当前平台暂不支持原生系统登录验证锁定（目前支持 Windows 与 macOS）";
            return;
        }

        if (Availability == SystemAuthAvailability.SystemPasscodeNotSet)
        {
            StatusLabel = "当前系统账户未设置登录密码 · 请先在系统设置中设置密码后再开启";
            return;
        }

        StatusLabel = AutoLockEnabled
            ? $"已启用 · 应用内 {IdleTimeoutMinutes} 分钟无操作后进入只读保护"
            : DefaultOffStatus;
    }

    private static string FormatAvailability(SystemAuthAvailability availability) => availability switch
    {
        SystemAuthAvailability.WindowsHelloReady => "Windows Hello / PIN 已就绪（支持人脸、指纹、PIN 与账户密码）",
        SystemAuthAvailability.WindowsCredentialFallbackOnly => "当前未启用 Windows Hello，验证时将自动呼出 Windows 账户密码框",
        SystemAuthAvailability.DisabledByPolicy => "策略限制部分生物识别，将回退至 Windows 账户密码验证",
        SystemAuthAvailability.MacBiometryReady => "触控 ID / 生物识别已就绪（支持触控 ID、Apple Watch 与 macOS 登录密码）",
        SystemAuthAvailability.MacPasswordFallbackOnly => "当前 Mac 未启用触控 ID，验证时将自动呼出 macOS 账户登录密码框",
        SystemAuthAvailability.SystemPasscodeNotSet => "当前系统账户未设置登录密码，请先在系统设置中设置密码后再开启自动锁定",
        _ => UnavailableSystemUserAuthenticator.UnsupportedMessage,
    };

    private void OnServiceStateChanged(object? sender, WorkspaceLockChangedEventArgs e)
    {
        DispatchUi(() =>
        {
            if (_disposed) return;
            UpdateLockState(e.State);
            if (!string.IsNullOrWhiteSpace(e.FeedbackMessage))
                FeedbackMessage = e.FeedbackMessage;
        });
    }

    private void OnServiceSettingsChanged(object? sender, SecuritySettings settings)
    {
        DispatchUi(() =>
        {
            if (!_disposed) ApplySnapshot(settings);
        });
    }

    private void DispatchUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess() || Avalonia.Application.Current is null)
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_runtime.Service is { } service)
        {
            service.StateChanged -= OnServiceStateChanged;
            service.SettingsChanged -= OnServiceSettingsChanged;
        }
    }
}
