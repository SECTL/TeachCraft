using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 「启用全局唤起」设置页的状态。默认关闭；首次启用时给出建议组合键并允许老师改。
/// 注册失败、被占用或平台不支持时如实显示原因，不把开关停在「已启用」。
/// </summary>
public sealed partial class GlobalSummonSettingsViewModel : ObservableObject
{
    private readonly GlobalSummonController _controller;

    public GlobalSummonSettingsViewModel(GlobalSummonController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _controller.StateChanged += OnControllerStateChanged;

        _gestureText = string.IsNullOrWhiteSpace(_controller.Settings.Gesture)
            ? _controller.SuggestedGestureText
            : _controller.Settings.Gesture;

        Refresh();
    }

    [ObservableProperty] private bool _isEnabled;

    /// <summary>组合键文本。老师可以随便改；写错了会在状态里说明。</summary>
    [ObservableProperty] private string _gestureText = string.Empty;

    [ObservableProperty] private string _statusText = string.Empty;

    [ObservableProperty] private bool _statusIsError;

    public bool IsPlatformSupported => _controller.IsPlatformSupported;

    public string PlatformNote => _controller.IsPlatformSupported
        ? "知微运行时按下组合键即可唤起悬浮框；关闭知微后不保留任何后台进程。"
        : _controller.PlatformUnsupportedReason ?? "当前系统没有可用的全局热键接口，应用内 Ctrl+K 仍然可用。";

    public string SuggestedGestureText => _controller.SuggestedGestureText;

    public bool CanEdit => _controller.IsPlatformSupported;

    /// <summary>状态文案与平台说明完全相同时不重复摆第二遍。</summary>
    public bool ShowSeparateStatusText =>
        !string.IsNullOrWhiteSpace(StatusText)
        && !string.Equals(StatusText, PlatformNote, StringComparison.Ordinal);

    partial void OnStatusTextChanged(string value) =>
        OnPropertyChanged(nameof(ShowSeparateStatusText));

    /// <summary>打开设置页时把控制器的真实状态同步过来。</summary>
    public void Refresh()
    {
        IsEnabled = _controller.IsEnabled;
        StatusText = _controller.StatusText;
        StatusIsError = !_controller.IsEnabled
                        && !string.IsNullOrWhiteSpace(_controller.StatusText)
                        && _controller.Settings.Enabled;
        OnPropertyChanged(nameof(IsPlatformSupported));
        OnPropertyChanged(nameof(PlatformNote));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(ShowSeparateStatusText));
    }

    /// <summary>开关：打开时按当前组合键注册，失败就留在关闭并把原因摆出来。</summary>
    public void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            var result = _controller.TryEnable(GestureText);
            StatusText = result.Message;
            StatusIsError = !result.Succeeded;
        }
        else
        {
            _controller.Disable();
            StatusText = _controller.StatusText;
            StatusIsError = false;
        }

        // 开关永远跟着「真的注册上了没有」，而不是跟着老师刚才点的那一下。
        IsEnabled = _controller.IsEnabled;
    }

    /// <summary>把组合键填成建议值（不注册）。</summary>
    public void UseSuggestedGesture() => GestureText = SuggestedGestureText;

    private void OnControllerStateChanged(object? sender, EventArgs e) => Refresh();
}
