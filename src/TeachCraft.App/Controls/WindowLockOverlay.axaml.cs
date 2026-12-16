using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using TeachCraft.Core.Security;
using TeachCraft.Shared;

namespace TeachCraft.App.Controls;

/// <summary>
/// 挂在各窗口 OverlayLayer 上的只读保护覆层：
/// - 支持「全窗纸墨扫幕过渡动画」（280ms 扫入 + 650ms 停驻 + 370ms 落位），严格尊重减弱动效；
/// - 支持「清晰只读」与「隐私遮蔽」两种稳态；
/// - 尝试编辑误触时不自动弹系统弹窗，只做克制微晃与中文提示，由「验证解锁」按钮或 Enter/Space 触发 Windows 登录校验。
/// </summary>
public partial class WindowLockOverlay : UserControl
{
    private static readonly IBrush ClearBackdropBrush = new ImmutableSolidColorBrush(Color.Parse("#01000000"));
    private static readonly IBrush PaperBackdropBrush = new ImmutableSolidColorBrush(Color.Parse("#FAF9F5"));
    private static readonly IBrush PillDefaultBorder = new ImmutableSolidColorBrush(Color.Parse("#D9A58E"));
    private static readonly IBrush CardDefaultBorder = new ImmutableSolidColorBrush(Color.Parse("#E7E3D8"));
    private static readonly IBrush HighlightBorder = new ImmutableSolidColorBrush(Color.Parse("#D97757"));

    private const double SweepMs = 280;
    private const double HoldMs = 650;
    private const double SettleMs = 370;
    private const double UnlockFadeMs = 180;
    private const double ShakeMs = 240;

    private readonly TranslateTransform _pillTransform = new();
    private readonly TranslateTransform _privacyCardTransform = new();
    private readonly ScaleTransform _curtainScale = new(1, 0);
    private readonly TranslateTransform _scanLineTransform = new();
    private readonly ScaleTransform _sealScale = new(1, 1);
    private readonly TranslateTransform _sealTranslate = new();

    private DispatcherTimer? _animTimer;
    private DispatcherTimer? _feedbackTimer;
    private Stopwatch? _animClock;
    private Stopwatch? _feedbackClock;
    private bool _obscureContent;
    private string _baseSubtitle = "已锁定编辑 · 点击右侧验证解锁";
    private bool _isAuthenticating;

    public event EventHandler? UnlockRequested;

    public WindowLockOverlay()
    {
        InitializeComponent();

        ReadOnlyPill.RenderTransform = _pillTransform;
        PrivacyCard.RenderTransform = _privacyCardTransform;
        CurtainFill.RenderTransform = _curtainScale;
        CurtainScanLine.RenderTransform = _scanLineTransform;
        var sealGroup = new TransformGroup();
        sealGroup.Children.Add(_sealScale);
        sealGroup.Children.Add(_sealTranslate);
        SealBadge.RenderTransform = sealGroup;

        PrivacyDescriptionText.Text = SecurityPlatformText.PrivacyCardDescription();
        PrivacyUnlockButton.Content = SecurityPlatformText.UnlockButtonLabel();
        PrivacyEnterHintText.Text = SecurityPlatformText.EnterHintText();

        DetachedFromVisualTree += (_, _) => StopAllTimers();
    }

    public void PlayLockTransition(
        bool obscureContent,
        DateTimeOffset lockedAtUtc,
        string windowTitle,
        string? lockReason = null)
    {
        _obscureContent = obscureContent;
        _isAuthenticating = false;
        UpdateMetaText(lockedAtUtc, windowTitle, lockReason);
        SetAuthenticating(false, null);

        IsVisible = true;
        Opacity = 1;

        if (MotionPreference.ReduceMotion)
        {
            ShowLockedImmediate(obscureContent, lockedAtUtc, windowTitle, lockReason);
            return;
        }

        StopAnimTimer();
        RootGrid.Opacity = 1;

        BackdropLayer.Background = ClearBackdropBrush;
        BackdropLayer.Opacity = 1;
        ReadOnlyFrame.IsVisible = false;
        ReadOnlyFrame.Opacity = 0;
        ReadOnlyPill.IsVisible = false;
        ReadOnlyPill.Opacity = 0;
        _pillTransform.Y = -8;
        PrivacyCardHost.IsVisible = false;
        PrivacyCardHost.Opacity = 0;

        TransitionCurtain.IsVisible = true;
        TransitionCurtain.Opacity = 1;
        _curtainScale.ScaleY = 0;
        _scanLineTransform.Y = 0;
        CurtainScanLine.Opacity = 1;
        SealBadge.Opacity = 0;
        _sealScale.ScaleX = _sealScale.ScaleY = 0.96;
        _sealTranslate.Y = 10;

        _animClock = Stopwatch.StartNew();
        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += (_, _) => TickLockTransition();
        _animTimer.Start();
    }

    public void ShowLockedImmediate(
        bool obscureContent,
        DateTimeOffset lockedAtUtc,
        string windowTitle,
        string? lockReason = null)
    {
        StopAnimTimer();
        _obscureContent = obscureContent;
        UpdateMetaText(lockedAtUtc, windowTitle, lockReason);
        SetAuthenticating(_isAuthenticating, null);

        IsVisible = true;
        Opacity = 1;
        RootGrid.Opacity = 1;
        TransitionCurtain.IsVisible = false;
        TransitionCurtain.Opacity = 0;

        if (obscureContent)
        {
            BackdropLayer.Background = PaperBackdropBrush;
            BackdropLayer.Opacity = 1;
            ReadOnlyFrame.IsVisible = false;
            ReadOnlyPill.IsVisible = false;
            PrivacyCardHost.IsVisible = true;
            PrivacyCardHost.Opacity = 1;
            _privacyCardTransform.X = 0;
            _privacyCardTransform.Y = 0;
        }
        else
        {
            BackdropLayer.Background = ClearBackdropBrush;
            BackdropLayer.Opacity = 1;
            PrivacyCardHost.IsVisible = false;
            ReadOnlyFrame.IsVisible = true;
            ReadOnlyFrame.Opacity = 1;
            ReadOnlyPill.IsVisible = true;
            ReadOnlyPill.Opacity = 1;
            _pillTransform.X = 0;
            _pillTransform.Y = 0;
        }
    }

    /// <summary>走查取证用：将覆层静态定格在过渡动画扫幕展开中段，用于截图核验过渡帧视觉。</summary>
    public void ShowTransitionMidFrameForDiagnostics(
        bool obscureContent,
        DateTimeOffset lockedAtUtc,
        string windowTitle,
        string? lockReason = null)
    {
        StopAnimTimer();
        _obscureContent = obscureContent;
        UpdateMetaText(lockedAtUtc, windowTitle, lockReason);

        IsVisible = true;
        Opacity = 1;
        RootGrid.Opacity = 1;

        BackdropLayer.Background = ClearBackdropBrush;
        BackdropLayer.Opacity = 1;
        PrivacyCardHost.IsVisible = false;
        ReadOnlyPill.IsVisible = false;
        ReadOnlyFrame.IsVisible = true;
        ReadOnlyFrame.Opacity = 0.55;

        TransitionCurtain.IsVisible = true;
        TransitionCurtain.Opacity = 1;
        _curtainScale.ScaleY = 1;
        var h = Bounds.Height > 10 ? Bounds.Height : 720;
        _scanLineTransform.Y = Math.Max(0, h * 0.72);
        CurtainScanLine.Opacity = 0.9;
        SealBadge.Opacity = 1;
        _sealScale.ScaleX = _sealScale.ScaleY = 1;
        _sealTranslate.Y = 0;
    }

    public void PlayUnlockTransition(Action onCompleted)
    {
        StopFeedbackTimer();
        StopAnimTimer();
        _isAuthenticating = false;

        if (MotionPreference.ReduceMotion || !IsVisible)
        {
            IsVisible = false;
            Opacity = 1;
            RootGrid.Opacity = 1;
            onCompleted();
            return;
        }

        var startOpacity = RootGrid.Opacity;
        _animClock = Stopwatch.StartNew();
        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += (_, _) =>
        {
            var progress = Math.Clamp(_animClock.Elapsed.TotalMilliseconds / UnlockFadeMs, 0, 1);
            var eased = EaseOutCubic(progress);
            RootGrid.Opacity = startOpacity * (1 - eased);
            if (progress < 1) return;

            StopAnimTimer();
            IsVisible = false;
            RootGrid.Opacity = 1;
            onCompleted();
        };
        _animTimer.Start();
    }

    public void SetAuthenticating(bool authenticating, string? feedback)
    {
        _isAuthenticating = authenticating;
        PillUnlockButton.IsEnabled = !authenticating;
        PillUnlockButton.Content = authenticating ? "验证中…" : "验证解锁";
        PrivacyUnlockButton.IsEnabled = !authenticating;
        PrivacyUnlockButton.Content = authenticating
            ? SecurityPlatformText.AuthenticatingButtonLabel()
            : SecurityPlatformText.UnlockButtonLabel();

        if (!string.IsNullOrWhiteSpace(feedback))
        {
            ApplyFeedbackText(feedback, isAlert: true);
        }
        else if (!authenticating)
        {
            PillSubtitleText.Text = _baseSubtitle;
            PillSubtitleText.Foreground = PillMutedBrush();
            PrivacyFeedbackBox.IsVisible = false;
            PrivacyFeedbackText.Text = string.Empty;
        }
    }

    public void PlayBlockedEditFeedback(string? hint = null)
    {
        var message = string.IsNullOrWhiteSpace(hint)
            ? $"当前为只读保护，请先验证 {SecurityPlatformText.IdentityLabel()}后编辑"
            : hint.Trim();

        ApplyFeedbackText(message, isAlert: true);
        ReadOnlyPill.BorderBrush = HighlightBorder;
        PrivacyCard.BorderBrush = HighlightBorder;

        StopFeedbackTimer();
        _pillTransform.X = 0;
        _privacyCardTransform.X = 0;

        if (MotionPreference.ReduceMotion)
        {
            ScheduleFeedbackReset(950);
            return;
        }

        _feedbackClock = Stopwatch.StartNew();
        _feedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _feedbackTimer.Tick += (_, _) =>
        {
            var elapsed = _feedbackClock.Elapsed.TotalMilliseconds;
            if (elapsed <= ShakeMs)
            {
                var p = elapsed / ShakeMs;
                var offset = Math.Sin(p * Math.PI * 4) * 4.5 * (1 - p);
                _pillTransform.X = offset;
                _privacyCardTransform.X = offset;
                return;
            }

            _pillTransform.X = 0;
            _privacyCardTransform.X = 0;
            ScheduleFeedbackReset(Math.Max(16, 950 - elapsed));
        };
        _feedbackTimer.Start();
    }

    private void ScheduleFeedbackReset(double delayMs)
    {
        StopFeedbackTimer();
        _feedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        _feedbackTimer.Tick += (_, _) =>
        {
            StopFeedbackTimer();
            _pillTransform.X = 0;
            _privacyCardTransform.X = 0;
            ReadOnlyPill.BorderBrush = PillDefaultBorder;
            PrivacyCard.BorderBrush = CardDefaultBorder;
        };
        _feedbackTimer.Start();
    }

    private void TickLockTransition()
    {
        var elapsed = _animClock!.Elapsed.TotalMilliseconds;
        var height = Bounds.Height > 1 ? Bounds.Height : 720;

        if (elapsed < SweepMs)
        {
            var p = EaseOutCubic(elapsed / SweepMs);
            _curtainScale.ScaleY = p;
            _scanLineTransform.Y = Math.Max(0, height - 2) * p;
            CurtainScanLine.Opacity = 1;
            SealBadge.Opacity = Math.Clamp(p * 1.15, 0, 1);
            _sealScale.ScaleX = _sealScale.ScaleY = 0.96 + 0.04 * p;
            _sealTranslate.Y = 10 * (1 - p);
            return;
        }

        if (elapsed < SweepMs + HoldMs)
        {
            var holdElapsed = elapsed - SweepMs;
            _curtainScale.ScaleY = 1;
            _scanLineTransform.Y = Math.Max(0, height - 2);
            CurtainScanLine.Opacity = 1 - Math.Clamp(holdElapsed / 180.0, 0, 1);
            SealBadge.Opacity = 1;
            _sealScale.ScaleX = _sealScale.ScaleY = 1;
            _sealTranslate.Y = 0;

            if (_obscureContent)
            {
                // 在纸墨扫幕完全遮住画面后再切为不透明纸墨底，避免瞬间闪烁。
                BackdropLayer.Background = PaperBackdropBrush;
                BackdropLayer.Opacity = 1;
            }
            return;
        }

        var settleElapsed = elapsed - (SweepMs + HoldMs);
        var settleProgress = Math.Clamp(settleElapsed / SettleMs, 0, 1);
        var eased = EaseOutCubic(settleProgress);

        TransitionCurtain.Opacity = 1 - eased;
        CurtainScanLine.Opacity = 0;

        if (_obscureContent)
        {
            BackdropLayer.Background = PaperBackdropBrush;
            BackdropLayer.Opacity = 1;
            PrivacyCardHost.IsVisible = true;
            PrivacyCardHost.Opacity = eased;
            _privacyCardTransform.Y = 8 * (1 - eased);
        }
        else
        {
            BackdropLayer.Background = ClearBackdropBrush;
            BackdropLayer.Opacity = 1;
            ReadOnlyFrame.IsVisible = true;
            ReadOnlyFrame.Opacity = eased;
            ReadOnlyPill.IsVisible = true;
            ReadOnlyPill.Opacity = eased;
            _pillTransform.Y = -8 * (1 - eased);
        }

        if (settleProgress < 1) return;

        StopAnimTimer();
        TransitionCurtain.IsVisible = false;
        TransitionCurtain.Opacity = 0;
        _privacyCardTransform.Y = 0;
        _pillTransform.Y = 0;
        ReadOnlyFrame.Opacity = 1;
        ReadOnlyPill.Opacity = 1;
        PrivacyCardHost.Opacity = 1;
    }

    private void UpdateMetaText(DateTimeOffset lockedAtUtc, string windowTitle, string? lockReason)
    {
        var localTime = lockedAtUtc.ToLocalTime().ToString("HH:mm");
        var cleanTitle = string.IsNullOrWhiteSpace(windowTitle) ? "知微窗口" : windowTitle.Trim();
        _baseSubtitle = $"{localTime} 起进入只读 · 验证 {SecurityPlatformText.IdentityLabel()}后恢复编辑";
        PillSubtitleText.Text = _baseSubtitle;
        PillSubtitleText.Foreground = PillMutedBrush();
        PrivacyWindowLabel.Text = $"{cleanTitle} · 锁定于 {localTime}";
        SealDetailText.Text = string.IsNullOrWhiteSpace(lockReason)
            ? $"窗口内编辑已暂停，验证 {SecurityPlatformText.IdentityLabel()}后恢复"
            : lockReason;
    }

    private void ApplyFeedbackText(string text, bool isAlert)
    {
        PillSubtitleText.Text = text;
        PillSubtitleText.Foreground = isAlert ? PillAlertBrush() : PillMutedBrush();
        PrivacyFeedbackText.Text = text;
        PrivacyFeedbackBox.IsVisible = true;
    }

    private IBrush PillMutedBrush() =>
        this.TryFindResource("MutedBrush", out var res) && res is IBrush brush
            ? brush
            : new ImmutableSolidColorBrush(Color.Parse("#6F6A5E"));

    private IBrush PillAlertBrush() =>
        this.TryFindResource("AccentDeepBrush", out var res) && res is IBrush brush
            ? brush
            : new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    private void OnUnlockClick(object? sender, RoutedEventArgs e)
    {
        if (_isAuthenticating) return;
        UnlockRequested?.Invoke(this, EventArgs.Empty);
    }

    private void StopAnimTimer()
    {
        _animTimer?.Stop();
        _animTimer = null;
    }

    private void StopFeedbackTimer()
    {
        _feedbackTimer?.Stop();
        _feedbackTimer = null;
    }

    private void StopAllTimers()
    {
        StopAnimTimer();
        StopFeedbackTimer();
    }

    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);
}
