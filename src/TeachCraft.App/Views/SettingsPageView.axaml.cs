using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TeachCraft.App.GlobalSummon;
using TeachCraft.App.ViewModels;
using TeachCraft.Shared;

namespace TeachCraft.App.Views;

/// <summary>
/// 设置中心页面：左侧分类、右侧内容。它**不做业务**——
/// 账号 / 集控 / WorkBuddy / 安全 / 更新各自的视图与状态机原样嵌进来，
/// 动作一律抛给主窗口（它持有 ViewModel 与进程控制权）。
/// </summary>
public partial class SettingsPageView : UserControl
{
    /// <summary>内容区宽度低于这个值时，分类导航改为顶部横向一排。</summary>
    private const double CompactThreshold = 900;

    private SettingsViewModel? _hookedSettings;
    private SettingsSection _lastSection = SettingsSection.General;

    public SettingsPageView()
    {
        InitializeComponent();

        // 嵌入设置中心：收起各面板的抽屉外壳（关闭钮 + 大标题），页面自己给普通标题。
        AccountPanel.IsEmbeddedInSettings = true;
        ControlPanel.IsEmbeddedInSettings = true;
        WorkBuddyPanel.IsEmbeddedInSettings = true;
        SecurityPanel.IsEmbeddedInSettings = true;
        UpdatePanel.IsEmbeddedInSettings = true;

        SizeChanged += OnSelfSizeChanged;
        DataContextChanged += (_, _) => HookSettings();
        DetachedFromVisualTree += (_, _) => UnhookSettings();
        ApplyCompactLayout(Bounds.Width);
    }

    /// <summary>账号页（宿主仍由主窗口接线：登录 / 退出 / 刷新名单都在主窗口那一侧）。</summary>
    public AccountPanelView AccountPanel => AccountPanelHost;

    public ControlPanelView ControlPanel => ControlPanelHost;

    public ClassroomLinkPanelView ClassroomLinkPanel => ClassroomLinkPanelHost;

    public WorkBuddyPanelView WorkBuddyPanel => WorkBuddyPanelHost;

    public SecurityPanelView SecurityPanel => SecurityPanelHost;

    public UpdatePanelView UpdatePanel => UpdatePanelHost;

    public GlobalSummonSettingsView SummonSettingsView => SummonView;

    /// <summary>返回工作台。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>重新观看首次引导。</summary>
    public event EventHandler? OpenOobeRequested;

    /// <summary>打开「本机优先 · 五处可选联网」浮层。</summary>
    public event EventHandler? ShowPrivacyRequested;

    /// <summary>打开本机班级名单库窗口。</summary>
    public event EventHandler? ManageRostersRequested;

    /// <summary>查看更新记录。</summary>
    public event EventHandler? ShowChangelogRequested;

    /// <summary>恢复被跳过的版本提示。</summary>
    public event EventHandler? RestoreSkippedUpdatesRequested;

    /// <summary>当前分类内容是否处于窄宽度布局（顶部横向分类）。走查与测试读它取证。</summary>
    public bool IsCompactLayout => TopNav.IsVisible;

    /// <summary>内容区滚动位置。切换分类时由主窗口滚回顶部；重复点同一分类不滚。</summary>
    public Vector ContentOffset
    {
        get => ContentScroll.Offset;
        set => ContentScroll.Offset = value;
    }

    /// <summary>
    /// 接上全局唤起设置（App 层注入控制器之后调用）。没接上时如实显示「当前不可用」，
    /// 绝不摆一个点了没反应的开关。
    /// </summary>
    public void AttachGlobalSummon(GlobalSummonSettingsViewModel? viewModel)
    {
        SummonView.DataContext = viewModel;
        SummonHost.IsVisible = viewModel is not null;
        SummonUnavailable.IsVisible = viewModel is null;
    }

    private void OnSelfSizeChanged(object? sender, SizeChangedEventArgs e) => ApplyCompactLayout(e.NewSize.Width);

    private void ApplyCompactLayout(double width)
    {
        // 宽度还没量出来（刚上树）时按常规布局走，等第一帧 SizeChanged 再定。
        var compact = width > 0 && width < CompactThreshold;
        TopNav.IsVisible = compact;
        SideNav.IsVisible = !compact;
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void HookSettings()
    {
        UnhookSettings();
        _hookedSettings = ViewModel?.Settings;
        if (_hookedSettings is not null)
        {
            _hookedSettings.PropertyChanged += OnSettingsPropertyChanged;
            _lastSection = _hookedSettings.CurrentSection;
        }
    }

    private void UnhookSettings()
    {
        if (_hookedSettings is not null)
        {
            _hookedSettings.PropertyChanged -= OnSettingsPropertyChanged;
            _hookedSettings = null;
        }
    }

    /// <summary>设置页打开时执行左侧分类栏与当前内容区的交错级联滑入（1:1 对齐 Luminalium）。</summary>
    internal void PlayOpenCascade()
    {
        if (!IsLoaded) return;
        if (SideNav.IsVisible)
            PaperEntrance.RunStaggeredCascade(SideNavItems, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);

        if (SectionPanelFor(_hookedSettings?.CurrentSection ?? _lastSection) is { } panel)
            PaperEntrance.RunStaggeredCascade(panel, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsViewModel.CurrentSection) || _hookedSettings is null)
            return;

        var next = _hookedSettings.CurrentSection;
        var prev = _lastSection;
        _lastSection = next;

        if (!IsLoaded || !_hookedSettings.IsOpen)
            return;

        PaperEntrance.CancelCascade(SectionPanelFor(prev));
        if (SectionPanelFor(next) is { } panel)
        {
            PaperEntrance.RunStaggeredCascade(
                panel,
                fromX: -20,
                fromY: 0,
                staggerMs: 40,
                durationMs: 500,
                maxStaggerItems: 15);
        }
    }

    private StackPanel? SectionPanelFor(SettingsSection section) => section switch
    {
        SettingsSection.General => GeneralSectionPanel,
        SettingsSection.LocalData => LocalDataSectionPanel,
        SettingsSection.AccountSync => AccountSectionPanel,
        SettingsSection.ControlDevice => ControlSectionPanel,
        SettingsSection.Collaboration => CollaborationSectionPanel,
        SettingsSection.SecurityPrivacy => SecuritySectionPanel,
        SettingsSection.UpdateAbout => UpdateSectionPanel,
        _ => null,
    };

    private void OnSectionClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not SettingsSection section) return;
        var changed = ViewModel?.Settings.Select(section) ?? false;
        if (changed) ContentScroll.Offset = new Vector(0, 0);
        e.Handled = true;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnOpenOobeClick(object? sender, RoutedEventArgs e) => OpenOobeRequested?.Invoke(this, EventArgs.Empty);

    private void OnShowPrivacyClick(object? sender, RoutedEventArgs e) => ShowPrivacyRequested?.Invoke(this, EventArgs.Empty);

    private void OnManageRostersClick(object? sender, RoutedEventArgs e) => ManageRostersRequested?.Invoke(this, EventArgs.Empty);

    private void OnShowChangelogClick(object? sender, RoutedEventArgs e) => ShowChangelogRequested?.Invoke(this, EventArgs.Empty);

    private void OnRestoreSkippedClick(object? sender, RoutedEventArgs e) => RestoreSkippedUpdatesRequested?.Invoke(this, EventArgs.Empty);
}
