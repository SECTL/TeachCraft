using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Homework.App.Cloud;
using Homework.Core.Persistence;
using TeachCraft.App.Cloud;
using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Commands;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.Controls;
using TeachCraft.App.GlobalSummon;
using TeachCraft.Core.Control;
using TeachCraft.Core.Updating;
using SeatGrid.App;
using SeatGrid.App.Cloud;
using ClassBlock.App;
using TeachCraft.App.ViewModels;
using TeachCraft.Core.Tools;
using TeachCraft.Shared;

namespace TeachCraft.App.Views;

public partial class MainWindow : Window
{
    /// <summary>没有打开工具抽屉时拖入文件的提示，避免静默拒绝。</summary>
    private const string NoPanelDragHint = "请先打开对应工具面板，再拖入文件";

    private SeatGridWindow? _seatGridWindow;
    private ClassBlockWindow? _classBlockWindow;
    private GradeWeave.App.GradeWeaveWindow? _gradeWeaveWindow;
    private MeetRoster.App.MeetRosterWindow? _meetRosterWindow;
    private Homework.App.HomeworkWindow? _homeworkWindow;
    private PaperCraft.App.PaperCraftWindow? _paperCraftWindow;
    private FormLedger.App.FormLedgerWindow? _formLedgerWindow;
    private RetryBook.App.RetryBookWindow? _retryBookWindow;
    private SubmitBoard.App.SubmitBoardWindow? _submitBoardWindow;
    private GradeStrip.App.Views.MainWindow? _gradeStripWindow;
    private TeachCraft.App.Agent.AgentWindow? _agentWindow;
    private TeachCraft.Roster.App.RosterLibraryWindow? _rosterLibraryWindow;
    private ClassroomLinkWindow? _classroomLinkWindow;
    private bool _runDialogOpen;   // 输出对话框 / 任务运行期间的重入守卫
    private OobeViewModel? _oobeHooked; // 引导关闭焦点归还的订阅目标（随 DataContext 换绑）
    private ControlCenterService? _controlServiceHooked;
    private CommandPaletteViewModel? _commandPalette;      // 全局命令面板（DataContext 就绪后按需装配）
    private MainWindowCommandPaletteHost? _commandPaletteHost;
    private ICommandPaletteUsageStore? _commandPaletteUsageStore;
    private IAppWindowCoordinator? _commandPaletteCoordinator; // 应用级窗口协调器（App 层注入，两层入口共用）
    private GlobalSummonController? _globalSummonController;    // 全局唤起控制器（App 层注入）
    private GlobalSummonSettingsViewModel? _globalSummonSettings; // 设置中心「常规与唤起」的内容
    private MainViewModel? _motionHookedVm;
    private Vector _workbenchOffset;                            // 进设置页前工作台的滚动位置
    public MainWindow()
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        SearchBox.KeyDown += OnSearchKeyDown;
        CertificatePanel.TemplatePickRequested += (_, _) => _ = PickCertificateRoleAsync(template: true);
        CertificatePanel.RosterPickRequested += (_, _) => _ = PickCertificateRoleAsync(template: false);
        CertificatePanel.RunRequested += OnRunTool;
        CertificatePanel.CancelRequested += OnCancelTool;
        CertificatePanel.CloseRequested += OnClosePanel;
        CertificatePanel.OpenOutputRequested += OnOpenCertificateOutput;

        // 设置中心：五个面板原样嵌在设置页里，动作仍由主窗口接线——不复制任何业务逻辑。
        var accountPanel = SettingsPage.AccountPanel;
        accountPanel.SignInRequested += (_, _) => _ = ViewModel.Account.BeginSignInAsync(this);
        accountPanel.SignOutRequested += (_, _) => _ = ViewModel.Account.SignOutAsync();
        accountPanel.RefreshRostersRequested += (_, _) => _ = ViewModel.Account.RefreshRostersAsync();
        accountPanel.DeleteRosterRequested += (_, id) => _ = ViewModel.Account.DeleteRosterAsync(id);
        accountPanel.ConsentAcceptedRequested += (_, _) => ViewModel.Account.AcceptConsent();
        accountPanel.JumpToConsentRequested += (_, _) => accountPanel.RevealConsent();

        var controlPanel = SettingsPage.ControlPanel;
        controlPanel.SaveConfigRequested += (_, _) => ViewModel.ControlCenter.SaveHostAndDeviceName();
        controlPanel.EnrollPairCodeRequested += (_, _) => _ = ViewModel.ControlCenter.EnrollWithPairCodeAsync();
        controlPanel.UnenrollRequested += (_, _) => _ = ViewModel.ControlCenter.UnenrollAsync();
        controlPanel.LoadAccountSitesRequested += (_, _) => _ = ViewModel.ControlCenter.LoadAccountSitesAsync();
        controlPanel.EnrollWithAccountRequested += (_, _) => _ = ViewModel.ControlCenter.EnrollWithAccountAsync();
        controlPanel.RefreshTreeRequested += (_, _) => _ = ViewModel.ControlCenter.RefreshDeviceTreeAsync();
        controlPanel.AssignClassRequested += (_, _) => _ = ViewModel.ControlCenter.AssignSelectedClassAsync();
        controlPanel.OccupyClassRequested += (_, _) => _ = ViewModel.ControlCenter.OccupySelectedClassAsync();
        controlPanel.ReleaseClassRequested += (_, _) => _ = ViewModel.ControlCenter.ReleaseClassAsync();
        controlPanel.PreviewSeatsRequested += (_, _) => _ = ViewModel.ControlCenter.PreviewDeviceSeatsSummaryAsync();

        var workBuddyPanel = SettingsPage.WorkBuddyPanel;
        workBuddyPanel.InstallAndLaunchRequested += OnWorkBuddyInstallAndLaunch;
        workBuddyPanel.InstallOnlyRequested += OnWorkBuddyInstallOnly;
        workBuddyPanel.LaunchOnlyRequested += OnWorkBuddyLaunchOnly;
        workBuddyPanel.OpenConfigFolderRequested += OnWorkBuddyOpenConfigFolder;
        workBuddyPanel.RemoveRequested += OnWorkBuddyRemove;
        workBuddyPanel.CopySnippetRequested += OnWorkBuddyCopySnippet;
        workBuddyPanel.OpenHomeworkRequested += (_, _) => OnLaunchHomework(this, new RoutedEventArgs());
        workBuddyPanel.DismissLiveActivityRequested += (_, _) => ViewModel.WorkBuddy.DismissLiveActivity();

        var securityPanel = SettingsPage.SecurityPanel;
        securityPanel.ToggleAutoLockRequested += async (_, desired) =>
        {
            var hwnd = TryGetPlatformHandle()?.Handle ?? 0;
            await ViewModel.SecurityPanel.SetAutoLockEnabledAsync(desired, hwnd);
        };
        securityPanel.TestAuthRequested += async (_, _) =>
        {
            var hwnd = TryGetPlatformHandle()?.Handle ?? 0;
            await ViewModel.SecurityPanel.TestAuthenticationAsync(hwnd);
        };
        securityPanel.LockNowRequested += (_, _) =>
        {
            // 锁定成功后抽屉必须让位；设置页留着无妨——只读覆层会盖住全部输入。
            if (!ViewModel.SecurityPanel.LockNow() || !ViewModel.IsPanelOpen) return;
            StopPanelAnimation();
            ViewModel.ClosePanels();
            PanelHost.IsVisible = false;
            Backdrop.IsVisible = false;
        };

        var updatePanel = SettingsPage.UpdatePanel;
        updatePanel.CheckRequested += OnPanelCheckUpdate;
        updatePanel.InstallRequested += OnPanelInstallUpdate;
        updatePanel.DismissRequested += OnPanelDismissUpdate;

        SettingsPage.CloseRequested += (_, _) => CloseSettings();
        SettingsPage.OpenOobeRequested += (_, _) => OnOpenOobeClick(this, new RoutedEventArgs());
        SettingsPage.ShowPrivacyRequested += (_, _) => ShowPrivacyPopover();
        SettingsPage.ManageRostersRequested += (_, _) => OpenRosterLibrary();
        SettingsPage.ShowChangelogRequested += (_, _) => ShowChangelog();
        SettingsPage.RestoreSkippedUpdatesRequested += (_, _) => ViewModel.RestoreSkippedUpdates();

        // App 层还没注入全局唤起控制器：如实显示「当前不可用」，不摆一个点了没反应的开关。
        SettingsPage.AttachGlobalSummon(null);

        // 仓库里其余 16 个窗口都在 Opened 时把自己钳进工作区，唯独主窗口一直没做：
        // 1366×768 @125% 下工作区只有约 590 DIP 高，而窗口固定 840，底栏会落在屏幕外。
        Opened += (_, _) =>
        {
            WindowFit.Clamp(this);
            ViewModel.UpdatePanelWidth(Bounds.Width);
            _panelWidth = ViewModel.PanelWidth;
            PanelHost.Width = _panelWidth;
            if (PanelHost.RenderTransform is TranslateTransform transform) transform.X = _panelWidth;
        };

        // 引导遮罩关闭后把焦点还给搜索框（审计 P3-38）：遮罩期间 AppContent 被禁用，
        // 焦点随 IsVisible=false 丢回窗口级；不还回去的话，老师关闭引导后直接敲键盘没反应，
        // 要先拿鼠标点一下界面。DataContext 由 App 层在构造之后赋值，只能在这里挂钩。
        // DataContext 可能更换（走查/测试重复赋值），旧的订阅跟着 OobeViewModel 一起解绑。
        // 走查通道不受影响：焦点归还只是把键盘焦点挪回搜索框，无副作用。
        DataContextChanged += (_, _) =>
        {
            if (_motionHookedVm is not null) _motionHookedVm.PropertyChanged -= OnMotionVmPropertyChanged;
            _motionHookedVm = DataContextAsMainViewModel;
            if (_motionHookedVm is not null) _motionHookedVm.PropertyChanged += OnMotionVmPropertyChanged;

            if (_oobeHooked is not null) _oobeHooked.Closed -= OnOobeClosed;
            _oobeHooked = DataContextAsMainViewModel?.Oobe;
            _oobeHooked?.Closed += OnOobeClosed;

            var controlService = DataContextAsMainViewModel?.Control.Service;
            if (controlService is not null && !ReferenceEquals(_controlServiceHooked, controlService))
            {
                _controlServiceHooked = controlService;
                new TeachCraftControlDispatcher(controlService, new TeachCraft.App.ControlCenter.TeachCraftAppControlHost(this)).RegisterAll();
            }

            ResetCommandPalette();
        };

        Closed += (_, _) =>
        {
            if (_motionHookedVm is not null) _motionHookedVm.PropertyChanged -= OnMotionVmPropertyChanged;
            _motionHookedVm = null;
            StopPanelAnimation();
            _revealScrollTimer?.Stop();
        };
    }

    private void OnMotionVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsUpdateAvailable)
            && _motionHookedVm is { IsUpdateAvailable: true }
            && IsLoaded)
        {
            PaperEntrance.RunPopIn(UpdateBadgeBar, fromScale: 0.97, fromX: 8, fromY: 0, responseSeconds: 0.15);
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ViewModel.UpdatePanelWidth(e.NewSize.Width);
        _panelWidth = ViewModel.PanelWidth;
        if (PanelHost is null) return;
        PanelHost.Width = _panelWidth;
        if (PanelHost.RenderTransform is not TranslateTransform transform) return;
        if (!ViewModel.IsPanelOpen)
        {
            transform.X = _panelWidth;
            _panelSpring.Snap(_panelWidth);
        }
        else if (_panelTargetX > 0.5)
        {
            _panelTargetX = _panelWidth;
            transform.X = _panelWidth;
            _panelSpring.Snap(_panelWidth);
        }
    }

    /// <summary>引导遮罩关闭（看完 / 跳过）后，焦点回到搜索框，键盘立即可用。</summary>
    private void OnOobeClosed()
    {
        // 关闭引导的入口（Esc / 跳过 / 开始使用 / 第 4 页入口按钮）之后内容区重新启用，
        // 此时焦点归还搜索框与 Ctrl+K 的行为一致。
        Dispatcher.UIThread.Post(() =>
        {
            if (IsEffectivelyEnabled && SearchBox.IsEffectivelyEnabled) SearchBox.Focus();
        }, DispatcherPriority.Input);
    }

    private MainViewModel ViewModel => (MainViewModel)DataContext!;

    /// <summary>走查用：把当前 DataContext 暴露成 ViewModel，供 --preview-update-badge 使用。</summary>
    internal MainViewModel? DataContextAsMainViewModel => DataContext as MainViewModel;

    /// <summary>走查与测试用：设置中心页面本体（读布局状态、给安全面板塞演示状态）。</summary>
    internal SettingsPageView SettingsView => SettingsPage;

    /// <summary>
    /// 用户点「跳过这版」：收起提示条、把该版本记进跳过列表，并在状态栏说清后果
    /// （审计 P3-35：只恢复默认文案会让点击看起来毫无反应）。
    /// </summary>
    private void OnDismissUpdateClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.DismissUpdate();
        ViewModel.SetStatus(
            $"已跳过 v{ViewModel.LastSkippedVersion ?? "此版本"}，可随时在「检查更新」页恢复提示。");
    }

    /// <summary>
    /// 用户点「更新」：下载 → 校验 → 按安装形态执行。
    /// 进度与结果都落在状态栏，不弹模态框。
    /// </summary>
    private async void OnInstallUpdateClick(object? sender, RoutedEventArgs e)
    {
        // 状态栏这颗 mini 按钮也要守卫：自包含包上百 MB、下载几分钟，
        // 老师以为没点中再点一次，两个下载会写同一个 .part 并互相删掉（审计 P1-5）。
        // 面板版 OnPanelInstallUpdate 早就有这道守卫，这里漏了。
        if (ViewModel.IsUpdateBusy) return;

        try
        {
            ViewModel.IsUpdateBusy = true;
            // 状态栏也带速度：老师在这儿等的时候，最想知道的是「还要多久」。
            var progress = new Progress<DownloadProgress>(p =>
            {
                var detail = DownloadText.ProgressLine(p);
                ViewModel.SetStatus(detail.Length > 0
                    ? $"正在下载更新… {detail}"
                    : "正在下载更新…");
            });

            var message = await ViewModel.DownloadAndInstallAsync(progress);
            // 失败（含「已取消安装」）在 ViewModel 里已按 error:true 报过一次；
            // 这里若无条件重报，红点会被这句默认绿色冲掉——失败的话术必须沿用失败配色（审计 P2-28）。
            // 与面板版 OnPanelInstallUpdate（只写 UpdateStateText，不碰状态栏）保持各自的分工不变。
            ViewModel.SetStatus(message, error: ViewModel.IsLastInstallFailure);
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "更新"), error: true);
        }
        finally
        {
            ViewModel.IsUpdateBusy = false;
        }
    }

    /// <summary>侧栏底部「设置」：在主内容区打开设置中心（不开抽屉、不开第二个窗口）。</summary>
    private void OnSettingsClick(object? sender, RoutedEventArgs e) =>
        _ = OpenSettingsAsync(ViewModel.Settings.CurrentSection);

    /// <summary>
    /// 打开设置中心的某一栏。子窗口深链（「去账号设置」等）与命令面板都走这一条。
    /// 只摆出本机已知状态：不联网、不登录、不连接。
    /// </summary>
    internal async Task OpenSettingsAsync(SettingsSection section)
    {
        // 只读锁定期间不响应：设置页不能成为绕过锁定的入口。
        if (ViewModel.SecurityPanel.IsLocked) return;

        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        // 抽屉盖在主内容区上：进设置页之前先收起来。
        if (ViewModel.IsPanelOpen)
        {
            StopPanelAnimation();
            ViewModel.ClosePanels();
            PanelHost.IsVisible = false;
            Backdrop.IsVisible = false;
        }

        ViewModel.IsPrivacyPopoverOpen = false;

        // 第一次进设置页时记住工作台位置，离开时原样还原。
        var wasSettingsOpen = ViewModel.Settings.IsOpen;
        if (!wasSettingsOpen) _workbenchOffset = MainScroll.Offset;

        var changed = ViewModel.OpenSettings(section);
        if (changed) SettingsPage.ContentOffset = new Vector(0, 0);
        if (!wasSettingsOpen)
            SettingsPage.PlayOpenCascade();

        // 安全页补一次可用性探测：只读本机能力，不弹系统验证框。
        if (section == SettingsSection.SecurityPrivacy)
            _ = ViewModel.SecurityPanel.RefreshAvailabilityAsync();

        // 常规页把控制器的真实状态同步过来（注册成功与否、是否被占用、平台支不支持）。
        if (section == SettingsSection.General)
            _globalSummonSettings?.Refresh();

        Activate();
        await Task.CompletedTask;
    }

    /// <summary>退出设置页，回到进入前的工作台位置。</summary>
    internal void CloseSettings()
    {
        if (!ViewModel.Settings.IsOpen) return;
        ViewModel.CloseSettings();
        PaperEntrance.RunStaggeredCascade(MainSidebarStack, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
        PaperEntrance.RunStaggeredCascade(WorkbenchContentStack, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 12);

        var offset = _workbenchOffset;
        Dispatcher.UIThread.Post(() => MainScroll.Offset = offset, DispatcherPriority.Loaded);
    }

    /// <summary>更新页里的「检查更新」：真正联网的那一下。</summary>
    private async void OnPanelCheckUpdate(object? sender, EventArgs e)
    {
        if (ViewModel.IsUpdateBusy) return;

        try
        {
            ViewModel.IsUpdateBusy = true;
            ViewModel.UpdateStateText = "正在联网读取版本号…";
            await ViewModel.CheckUpdateAsync(fromUserGesture: true);
        }
        catch (Exception ex)
        {
            ViewModel.UpdateStateText = ErrorText.Describe(ex, "检查更新");
            ViewModel.SetStatus(ErrorText.Describe(ex, "检查更新"), error: true);
        }
        finally
        {
            ViewModel.IsUpdateBusy = false;
        }
    }

    /// <summary>更新页里的「下载并安装」。</summary>
    private async void OnPanelInstallUpdate(object? sender, EventArgs e)
    {
        if (ViewModel.IsUpdateBusy) return;

        try
        {
            ViewModel.IsUpdateBusy = true;
            ViewModel.UpdateProgress = 0;
            ViewModel.UpdateProgressDetail = string.Empty;

            var progress = new Progress<DownloadProgress>(p =>
            {
                ViewModel.UpdateProgress = p.IsSizeKnown ? p.Percent : 0;
                // 百分比已经写在上面那行状态里，速度行不再重复，只报量 / 速度 / 剩余。
                ViewModel.UpdateProgressDetail = DownloadText.AmountLine(p);
                ViewModel.UpdateStateText = p.IsSizeKnown
                    ? $"正在下载… {p.Percent}%"
                    : "正在下载…";
            });

            var message = await ViewModel.DownloadAndInstallAsync(progress);
            ViewModel.UpdateStateText = message;
            ViewModel.UpdateProgressDetail = string.Empty;
        }
        catch (Exception ex)
        {
            ViewModel.UpdateStateText = ErrorText.Describe(ex, "更新");
        }
        finally
        {
            ViewModel.IsUpdateBusy = false;
            // 速度行只在下载时有意义；收尾必须清掉，否则会停在最后一个读数上冒充「还在下」。
            ViewModel.UpdateProgressDetail = string.Empty;
        }
    }

    /// <summary>
    /// 引导第 4 页的三个入口。刻意复用侧栏与常备卡的同一批处理器，
    /// 不另写一套「打开应用」逻辑——否则引导与主界面迟早分叉。
    /// </summary>
    private void OnOobeActionRequested(TeachCraft.App.ViewModels.OobeActionKind kind)
    {
        switch (kind)
        {
            case TeachCraft.App.ViewModels.OobeActionKind.OpenGradeStrip:
                OnLaunchGradeStrip(this, new RoutedEventArgs());
                break;
            case TeachCraft.App.ViewModels.OobeActionKind.OpenSeatGrid:
                OnLaunchSeatGrid(this, new RoutedEventArgs());
                break;
            case TeachCraft.App.ViewModels.OobeActionKind.OpenUpdatePanel:
                // 只打开设置页的更新栏，不触发联网检查（AGENTS.md 八.3 与 UpdateWiringTests 都守着这条）。
                _ = OpenSettingsAsync(SettingsSection.UpdateAbout);
                break;
            case TeachCraft.App.ViewModels.OobeActionKind.OpenAccountPanel:
                // 同样只打开设置页的账号栏：不弹浏览器、不登录、不列共享名单。
                _ = OpenSettingsAsync(SettingsSection.AccountSync);
                break;
        }
    }

    private void OnWorkBuddyInstallAndLaunch(object? sender, EventArgs e)
    {
        var outcome = ViewModel.WorkBuddy.InstallAndLaunch();
        ViewModel.SetStatus(outcome.Message, !outcome.Success);
    }

    private void OnWorkBuddyInstallOnly(object? sender, EventArgs e)
    {
        var outcome = ViewModel.WorkBuddy.InstallOnly();
        ViewModel.SetStatus(outcome.Message, !outcome.Success);
    }

    private void OnWorkBuddyLaunchOnly(object? sender, EventArgs e)
    {
        var outcome = ViewModel.WorkBuddy.LaunchOnly();
        ViewModel.SetStatus(outcome.Message, !outcome.Success);
    }

    private void OnWorkBuddyRemove(object? sender, EventArgs e)
    {
        var outcome = ViewModel.WorkBuddy.RemoveIntegration();
        ViewModel.SetStatus(outcome.Message, !outcome.Success);
    }

    private void OnWorkBuddyOpenConfigFolder(object? sender, EventArgs e)
    {
        try
        {
            var folder = ViewModel.WorkBuddy.Status?.ConfigRoot
                ?? TeachCraft.Core.Integrations.WorkBuddyIntegrator.ResolveDefaultConfigRoot();
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
            ViewModel.SetStatus("已打开 WorkBuddy 配置目录：" + folder);
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开 WorkBuddy 配置目录"), true);
        }
    }

    private async void OnWorkBuddyCopySnippet(object? sender, EventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                ViewModel.SetStatus("当前环境无法访问剪贴板。", true);
                return;
            }

            await clipboard.SetValueAsync(DataFormat.Text, ViewModel.WorkBuddy.McpSnippet);
            ViewModel.SetStatus("已复制 WorkBuddy MCP 配置片段，可直接粘贴进 mcp.json。");
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "复制 MCP 配置片段"), true);
        }
    }

    private void OnDismissWorkBuddyActivity(object? sender, RoutedEventArgs e) =>
        ViewModel.WorkBuddy.DismissLiveActivity();

    /// <summary>
    /// 工作台活动条上的「活动详情」：实时活动条留在工作台，详情去设置中心的「协同与扩展」。
    /// 只打开设置页，不写磁盘、不唤起外部程序、不联网。
    /// </summary>
    private void OnWorkBuddyActivityDetailClick(object? sender, RoutedEventArgs e) =>
        _ = OpenSettingsAsync(SettingsSection.Collaboration);

    /// <summary>设置中心「常规与唤起」里的「重新观看首次引导」：从第一页重新看一遍。</summary>
    private void OnOpenOobeClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.Oobe.OpenAt(1);
        ViewModel.SetStatus("正在查看 首次引导");
    }

    /// <summary>更新页里的「跳过这版」。</summary>
    private void OnPanelDismissUpdate(object? sender, EventArgs e)
    {
        ViewModel.DismissUpdate();
        ViewModel.UpdateStateText =
            "已跳过这个版本，之后不再提示；可在「设置 · 更新与关于」里点「恢复已跳过的版本提示」。";
    }

    /// <summary>
    /// 设置中心「更新与关于」里的「查看更新记录」：读随程序走的内置 CHANGELOG，
    /// 纯本机资源，不发任何请求。
    /// </summary>
    private void ShowChangelog()
    {
        try
        {
            var releases = ChangelogParser.ParseDocument(EmbeddedChangelogProvider.ReadOrNull());
            var shown = releases.Take(5).ToArray();
            var latest = shown.FirstOrDefault();
            var current = BuildIdentity.Current(typeof(MainViewModel)).Version;

            var document = new UpdateChangelogDocument(
                current,
                latest?.Version ?? current,
                "更新记录",
                shown.Length == 0
                    ? "当前版本没有附带更新说明。"
                    : $"最近 {shown.Length} 个版本的更新说明",
                shown,
                IsFallbackSummary: shown.Length == 0);

            new UpdateChangelogWindow(document).Show(this);
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "查看更新记录"), true);
        }
    }

    /// <summary>把窗口渲染成 PNG，供设计走查使用（--shot 参数触发）。</summary>
    public void CaptureTo(string path)
    {
        var pixelSize = new PixelSize((int)Bounds.Width, (int)Bounds.Height);
        using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
        bitmap.Render(this);

        using var stream = File.Create(path);
        bitmap.Save(stream, new PngBitmapEncoderOptions());
    }

    /// <summary>设计走查：打开某个设置分类或抽屉后截图。</summary>
    public async Task ShowForShotAsync(string target)
    {
        // 设置分类走设置中心（主内容区），不再开右侧抽屉。
        if (SettingsSectionCatalog.TryFromKey(target, out var section))
        {
            await OpenSettingsAsync(section);
            return;
        }

        var wasOpen = ViewModel.IsPanelOpen;
        if (target == "project")
        {
            ViewModel.OpenProject();
        }
        else
        {
            var tool = ViewModel.FindTool(target);
            if (tool is null) return;
            ViewModel.OpenTool(tool);
        }

        await ShowPanelAsync(wasOpen);
    }


    // ----------------------------- 抽屉动效 -----------------------------

    private Task ShowPanelAsync(bool wasOpen)
    {
        ViewModel.IsPrivacyPopoverOpen = false;
        ViewModel.UpdatePanelWidth(Bounds.Width);
        _panelWidth = ViewModel.PanelWidth;
        PanelHost.Width = _panelWidth;
        PanelHost.IsVisible = true;
        Backdrop.IsVisible = true;

        if (PanelHost.RenderTransform is TranslateTransform transform)
        {
            if (!wasOpen)
            {
                transform.X = PanelWidth;
                _panelSpring.Snap(PanelWidth);
                PanelHost.Opacity = 0;
                Backdrop.Opacity = 0;
            }
        }

        // 上一次关闭还在跑：先放行它的等待方，再把目标改回 0。
        // 面板会从当前位置直接反向，不回跳到全开位。
        var pending = _panelTcs;
        _panelTcs = null;
        pending?.TrySetResult();

        StartPanelAnimation(0);
        return Task.CompletedTask;
    }

    private Task HidePanelAsync()
    {
        if (!ViewModel.IsPanelOpen) return Task.CompletedTask;
        if (!ViewModel.CanDismissPanel()) return Task.CompletedTask;

        if (_panelTcs is null || _panelTcs.Task.IsCompleted)
            _panelTcs = new TaskCompletionSource();

        StartPanelAnimation(PanelWidth);
        return _panelTcs.Task;
    }

    // 临界阻尼弹簧模型：只改 TranslateTransform.X 与 Opacity，中途折返保留实时速度。
    private const double StandardPanelWidth = 452;
    private double _panelWidth = StandardPanelWidth;
    private double PanelWidth => _panelWidth;
    private double _panelTargetX = StandardPanelWidth;
    private PaperSpring1D _panelSpring = new(StandardPanelWidth);
    private double _panelLastTime;
    private DispatcherTimer? _panelTimer;
    private Stopwatch? _panelClock;
    private TaskCompletionSource? _panelTcs;

    private void StartPanelAnimation(double targetX)
    {
        _panelTargetX = targetX;

        if (MotionPreference.ReduceMotion)
        {
            SnapPanelToTarget(targetX);
            return;
        }

        if (PanelHost.RenderTransform is TranslateTransform currentTransform)
            _panelSpring.Value = currentTransform.X;
        _panelSpring.Target = targetX;

        if (_panelTimer is null)
        {
            _panelTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _panelTimer.Tick += OnPanelTick;
            _panelClock = Stopwatch.StartNew();
        }

        if (!_panelTimer.IsEnabled)
        {
            _panelLastTime = _panelClock!.Elapsed.TotalSeconds;
            _panelTimer.Start();
        }
    }

    private void StopPanelAnimation() => _panelTimer?.Stop();

    private void SnapPanelToTarget(double targetX)
    {
        StopPanelAnimation();
        _panelSpring.Snap(targetX);
        var opening = targetX < PanelWidth - 0.5;
        if (PanelHost.RenderTransform is TranslateTransform transform)
            transform.X = targetX;
        var opacity = opening ? 1d : 0d;
        PanelHost.Opacity = opacity;
        Backdrop.Opacity = opacity;

        if (opening) return;

        ViewModel.ClosePanels();
        PanelHost.IsVisible = false;
        Backdrop.IsVisible = false;
        var tcs = _panelTcs;
        _panelTcs = null;
        tcs?.TrySetResult();
    }

    private void OnPanelTick(object? sender, EventArgs e)
    {
        if (MotionPreference.ReduceMotion)
        {
            SnapPanelToTarget(_panelTargetX);
            return;
        }

        if (PanelHost.RenderTransform is not TranslateTransform transform)
        {
            StopPanelAnimation();
            return;
        }

        var now = _panelClock!.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - _panelLastTime, 1.0 / 120.0, 1.0 / 24.0);
        _panelLastTime = now;

        var response = _panelTargetX < 0.5 ? 0.19 : 0.16;
        var settled = _panelSpring.Step(dt, response, 0.5, 4.0);
        transform.X = _panelSpring.Value;

        var progress = PanelWidth > 1 ? Math.Clamp(1 - transform.X / PanelWidth, 0, 1) : 1;
        PanelHost.Opacity = progress;
        Backdrop.Opacity = progress;

        if (!settled) return;

        transform.X = _panelTargetX;
        var finalOpacity = _panelTargetX <= 0.5 ? 1d : 0d;
        PanelHost.Opacity = finalOpacity;
        Backdrop.Opacity = finalOpacity;
        StopPanelAnimation();

        if (_panelTargetX < PanelWidth) return; // 停在打开态，无需收尾

        ViewModel.ClosePanels();
        PanelHost.IsVisible = false;
        Backdrop.IsVisible = false;
        var tcs = _panelTcs;
        _panelTcs = null;
        tcs?.TrySetResult();
    }

    // ----------------------------- 导航 -----------------------------

    private string _lastNavSection = "all";
    private string _lastToolCategory = "all";

    /// <summary>点主侧栏的工作台入口：先退出设置页，再回到对应工作台页面。</summary>
    private void LeaveSettings()
    {
        if (!ViewModel.Settings.IsOpen) return;
        ViewModel.CloseSettings();
        PaperEntrance.RunStaggeredCascade(MainSidebarStack, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
        PaperEntrance.RunStaggeredCascade(WorkbenchContentStack, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 12);
    }

    private void SwitchWorkbenchSection(string section)
    {
        var leftSettings = ViewModel.Settings.IsOpen;
        LeaveSettings();
        ViewModel.IsPrivacyPopoverOpen = false;
        var changed = !string.Equals(_lastNavSection, section, StringComparison.Ordinal);
        _lastNavSection = section;
        ViewModel.SetSection(section);
        MainScroll.Offset = new Vector(0, 0);
        if (!leftSettings && changed && IsLoaded)
            PaperEntrance.RunStaggeredCascade(WorkbenchContentStack, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 12);
    }

    private void SwitchToolCategory(string category)
    {
        var changed = !string.Equals(_lastToolCategory, category, StringComparison.Ordinal);
        _lastToolCategory = category;
        ViewModel.SetToolCategory(category);
        if (changed && IsLoaded)
            PaperEntrance.RunStaggeredCascade(ToolGroupsHost, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 12);
    }

    private void OnNavAll(object? sender, RoutedEventArgs e) => SwitchWorkbenchSection("all");

    private void OnNavApps(object? sender, RoutedEventArgs e) => SwitchWorkbenchSection("apps");

    private void OnNavImage(object? sender, RoutedEventArgs e) => SwitchWorkbenchSection("image");

    private void OnNavFile(object? sender, RoutedEventArgs e) => SwitchWorkbenchSection("file");

    private void OnNavTeach(object? sender, RoutedEventArgs e) => SwitchWorkbenchSection("teach");

    private void OnToolTabAll(object? sender, RoutedEventArgs e) => SwitchToolCategory("all");
    private void OnToolTabImage(object? sender, RoutedEventArgs e) => SwitchToolCategory("image");
    private void OnToolTabFile(object? sender, RoutedEventArgs e) => SwitchToolCategory("file");
    private void OnToolTabTeach(object? sender, RoutedEventArgs e) => SwitchToolCategory("teach");

    private void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.SearchText = string.Empty;
        SearchBox.Focus();
    }

    /// <summary>打开「本机优先 · 五处可选联网」浮层。入口在设置中心与命令面板里。</summary>
    private void ShowPrivacyPopover()
    {
        // 两个浮层互斥：点开隐私说明时把命令面板收起来。
        if (_commandPalette is { IsOpen: true } palette) palette.Close();
        ViewModel.IsPrivacyPopoverOpen = true;
        PaperEntrance.RunPopIn(PrivacyPopoverCard, fromScale: 0.96, fromX: 0, fromY: 6, responseSeconds: 0.14);
        ViewModel.SetStatus("正在查看 本机优先与联网说明");
    }

    private void OnClosePrivacyPopover(object? sender, RoutedEventArgs e) =>
        ViewModel.IsPrivacyPopoverOpen = false;

    private void OnPrivacyBackdropPressed(object? sender, PointerPressedEventArgs e) =>
        ViewModel.IsPrivacyPopoverOpen = false;

    private async void OnQuickLockClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.IsPrivacyPopoverOpen = false;
        await ViewModel.SecurityPanel.RefreshAvailabilityAsync();
        if (ViewModel.SecurityPanel.LockNow())
        {
            if (ViewModel.IsPanelOpen)
            {
                StopPanelAnimation();
                ViewModel.ClosePanels();
                PanelHost.IsVisible = false;
                Backdrop.IsVisible = false;
            }
            ViewModel.SetStatus("已进入多窗口只读锁定");
            return;
        }

        // 未满足直接锁定条件时（例如需先测试系统验证或受限模式），打开设置中心的安全栏给出明确指引。
        await OpenSettingsAsync(SettingsSection.SecurityPrivacy);
    }

    private async void OnNavProject(object? sender, RoutedEventArgs e)
    {
        LeaveSettings();
        MainScroll.Offset = new Vector(0, 0);
        var wasOpen = ViewModel.IsPanelOpen;
        ViewModel.OpenProject();
        await ShowPanelAsync(wasOpen);
    }

    private async void OnOpenProject(object? sender, RoutedEventArgs e)
    {
        LeaveSettings();
        var wasOpen = ViewModel.IsPanelOpen;
        ViewModel.OpenProject();
        await ShowPanelAsync(wasOpen);
    }

    private async void OnOpenTool(object? sender, RoutedEventArgs e)
    {
        // 工具卡的「打开」以事件冒上来，DataContext 就是该工具；
        // 旧版按钮走 Tag，两种来源都认，避免漏掉将来的入口。
        var tool = (sender as Control)?.DataContext as ToolItemViewModel
                   ?? (sender as Control)?.Tag as ToolItemViewModel;
        if (tool is null) return;

        await OpenToolAsync(tool);
    }

    /// <summary>打开某件工具的抽屉（工具卡的「打开」与「打开工具面板」共用）。</summary>
    private async Task OpenToolAsync(ToolItemViewModel tool)
    {
        LeaveSettings();
        var wasOpen = ViewModel.IsPanelOpen;
        ViewModel.OpenTool(tool);
        await ShowPanelAsync(wasOpen);
    }

    // ----------------------------- 卡片说明展开 -----------------------------

    /// <summary>常备卡：点卡片或标题展开说明；点卡内按钮（打开应用 / 项目详情）时不抢点击。</summary>
    private void OnAppCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null) return;

        if ((sender as Control)?.Tag is AppCardViewModel card)
        {
            ViewModel.ToggleAppCardInRow(card);
            ViewModel.SetStatus(card.IsDescriptionExpanded
                ? "已展开 " + card.Name + " 的说明"
                : "已收起 " + card.Name + " 的说明");
            if (card.IsDescriptionExpanded) BringAppCardIntoView(card);
        }

        e.Handled = true;
    }

    private void OnToggleAppDescriptionClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Control)?.Tag is not AppCardViewModel card) return;

        ViewModel.ToggleAppCardInRow(card);
        ViewModel.SetStatus(card.IsDescriptionExpanded
            ? "已展开 " + card.Name + " 的说明"
            : "已收起 " + card.Name + " 的说明");
        if (card.IsDescriptionExpanded) BringAppCardIntoView(card);
    }

    private void OnAppCardKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel.Oobe.IsOpen) return;
        if (e.Key is not (Key.Enter or Key.Space)) return;
        if ((sender as Control)?.Tag is not AppCardViewModel card) return;

        ViewModel.ToggleAppCardInRow(card);
        if (card.IsDescriptionExpanded) BringAppCardIntoView(card);
        e.Handled = true;
    }

    private void OnCollapseAppDescription(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Control)?.Tag is AppCardViewModel { IsDescriptionExpanded: true } card)
            card.ToggleDescription();
    }

    /// <summary>工具卡展开后把卡片本身滚进可见区（收起时不滚，避免页面无故跳动）。</summary>
    private void OnToolCardExpanded(object? sender, EventArgs e)
    {
        if ((sender as ToolCardView)?.DataContext is not ToolItemViewModel tool) return;
        BringCardIntoView(tool);
    }

    private async void OnClosePanel(object? sender, EventArgs e) => await HidePanelAsync();

    private void OnOpenCertificateOutput(object? sender, EventArgs e)
    {
        if (ViewModel.SelectedTool is not { IsCertificateBatch: true } tool) return;

        try
        {
            if (string.IsNullOrEmpty(tool.LastOutputPath))
            {
                ViewModel.SetStatus("还没有生成奖状 PDF，请先完成设置并点击「生成 PDF」。", true);
                return;
            }

            var directory = Directory.Exists(tool.LastOutputPath)
                ? tool.LastOutputPath : Path.GetDirectoryName(tool.LastOutputPath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                ViewModel.SetStatus("找不到奖状所在文件夹，它可能已被移动或删除。请重新生成并选择保存位置。", true);
                return;
            }

            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
            ViewModel.SetStatus("已打开文件夹：" + directory);
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开奖状所在文件夹")
                + " 可按面板中的输出路径手动打开文件夹。", true);
        }
    }

    private async void OnBackdropPressed(object? sender, PointerPressedEventArgs e) => await HidePanelAsync();


    /// <summary>
    /// 展开后把卡片滚进可见区。必须等高度长开再算：揭示动画期间卡片高度还在变，
    /// 这一刻算出来的底部位置偏小，滚完内容仍然有一截落在视口外。
    /// 与揭示动画同长（0.26s）之后再量一次最终 Bounds，然后做「最少必要」的滚动。
    /// </summary>
    private void RevealScrollTo(Control? card)
    {
        if (card is null) return;
        if (MotionPreference.ReduceMotion)
        {
            _revealScrollTimer?.Stop();
            _pendingScrollCard = null;
            ScrollIntoView(card);
            return;
        }

        // 复用同一个定时器：每次展开都 new 一个会让 Tick 委托与卡片一起挂在窗口上，
        // 反复展开几十次就积压几十个计时器，而且旧的那些还会按过期卡片乱滚。
        _pendingScrollCard = card;
        if (_revealScrollTimer is null)
        {
            _revealScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _revealScrollTimer.Tick += OnRevealScrollTick;
            _revealScrollTimerCount++;
        }

        _revealScrollTimer.Stop();
        _revealScrollTimer.Start();
    }

    private DispatcherTimer? _revealScrollTimer;
    private Control? _pendingScrollCard;
    private int _revealScrollTimerCount;

    /// <summary>走查用：确认滚动定时器被复用而不是每次都新建（防止泄漏回归）。</summary>
    public int RevealScrollTimerCount => _revealScrollTimerCount;

    private void OnRevealScrollTick(object? sender, EventArgs e)
    {
        _revealScrollTimer?.Stop();
        var card = _pendingScrollCard;
        _pendingScrollCard = null;
        if (card is not null) ScrollIntoView(card);
    }

    /// <summary>
    /// 展开后把卡片滚到可见区：说明区有 300–400px 高，靠窗口底部的卡展开时
    /// 内容会直接落到视口外面，看起来就像「点了没反应」。
    /// 先等一帧让揭示动画起头把高度撑开，再按展开后的目标位置滚。
    /// </summary>
    private void BringCardIntoView(ToolItemViewModel tool)
    {
        var card = this.GetVisualDescendants().OfType<ToolCardView>()
            .FirstOrDefault(view => ReferenceEquals(view.DataContext, tool));
        RevealScrollTo(card);
    }

    private void BringAppCardIntoView(AppCardViewModel card)
    {
        Control? target = card.IsDescriptionExpanded
            ? this.GetVisualDescendants().OfType<ExpandReveal>()
                .FirstOrDefault(reveal => ReferenceEquals(reveal.Tag, card))
            : null;
        target ??= this.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(view => ReferenceEquals(view.Tag, card) && view.Classes.Contains("app-card"));
        RevealScrollTo(target);
    }


    /// <summary>只做「最少必要的滚动」：卡片整张可见时不动，避免每次展开都把页面跳走。</summary>
    private void ScrollIntoView(Control card)
    {
        UpdateLayout();

        var top = card.TranslatePoint(new Point(0, 0), MainScroll)?.Y;
        if (top is null) return;

        var viewport = MainScroll.Viewport.Height;
        if (viewport <= 0) return;

        var offset = MainScroll.Offset.Y;
        var contentTop = offset + top.Value;
        var contentBottom = contentTop + card.Bounds.Height;
        var maxOffset = Math.Max(0, MainScroll.Extent.Height - viewport);

        double target;
        if (card.Bounds.Height <= viewport - 32)
        {
            // 整张卡放得下：上边露出一截就往上顶，下边被切就往下送，尽量不动。
            if (contentTop < offset + 8)
                target = contentTop - 16;
            else if (contentBottom > offset + viewport - 8)
                target = contentBottom - viewport + 16;
            else
                return;
        }
        else
        {
            // 比视口还高：只保证从卡片顶部开始看，剩下的交给用户自己滚。
            target = contentTop - 16;
        }

        target = Math.Clamp(target, 0, maxOffset);
        if (Math.Abs(target - offset) < 1) return;

        PaperEntrance.SmoothScrollTo(MainScroll, new Vector(MainScroll.Offset.X, target), responseSeconds: 0.16);
    }

    // ----------------------------- 文件选择 -----------------------------

    private async void OnPickFiles(object? sender, EventArgs e)
    {
        var tool = ViewModel.SelectedTool;
        if (tool is null) return;
        if (tool.IsCertificateBatch)
        {
            ViewModel.SetStatus("请使用奖状面板中的底图和名单选择按钮。", true);
            return;
        }

        var (label, patterns) = InputFilter(tool);
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = tool.IsMultiFile ? "选择文件（可多选）" : "选择文件",
            AllowMultiple = tool.IsMultiFile,
            FileTypeFilter = new[] { new FilePickerFileType(label) { Patterns = patterns } },
        });

        if (files.Count == 0) return;

        var paths = files.Select(GetLocalPath).Where(path => !string.IsNullOrEmpty(path)).Cast<string>().ToList();
        if (paths.Count == 0) return;

        if (tool.IsExcelClassSplit)
        {
            SelectExcelClassSplitInput(tool, paths);
            return;
        }

        if (tool.IsMultiFile) tool.AddFiles(paths);
        else tool.ReplaceFiles(paths.Take(1));

        ViewModel.SetStatus($"{tool.Name} · 已选择 {tool.Files.Count} 个文件");
    }

    private async Task PickCertificateRoleAsync(bool template)
    {
        if (ViewModel.SelectedTool is not { IsCertificateBatch: true, IsBusy: false } tool) return;
        var filter = template
            ? new FilePickerFileType("奖状底图") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" } }
            : new FilePickerFileType("Excel 名单") { Patterns = new[] { "*.xlsx", "*.xls" } };
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = template ? "选择奖状底图" : "选择获奖名单",
            AllowMultiple = false,
            FileTypeFilter = new[] { filter },
        });
        if (files.Count == 0) return;
        var path = GetLocalPath(files[0]);
        if (path is null || ViewModel.SelectedTool != tool || tool.IsBusy) return;

        var draft = tool.Certificate!;
        if (template)
        {
            var assigned = draft.AssignTemplate(path);
            ViewModel.SetStatus(draft.StatusText, !assigned);
            return;
        }

        var (applied, error) = await draft.AssignRosterAsync(path);
        if (ViewModel.SelectedTool == tool && ViewModel.IsToolPanelOpen && (applied || error is not null))
            ViewModel.SetStatus(error ?? draft.StatusText, !applied);
    }

    private async void OnRunTool(object? sender, EventArgs e)
    {
        var tool = ViewModel.SelectedTool;
        if (tool is null || tool.IsBusy || _runDialogOpen) return;

        if (!tool.HasFiles)
        {
            ViewModel.SetStatus("请先选择要处理的文件。", true);
            return;
        }

        if (tool.IsCertificateBatch && !tool.CanRun)
        {
            ViewModel.SetStatus(tool.Certificate?.StatusText ?? "请完成奖状生成设置。", true);
            return;
        }

        if (tool.IsExcelClassSplit && !tool.CanRun)
        {
            ViewModel.SetStatus(tool.ExcelClassSplitStatus, true);
            return;
        }

        // 参数错误先于保存框报出：合并只选了一份、页码写错，不该让老师先挑完
        // 输出位置再被打回来（调研 P2-24 / 上轮 P3-18）。
        if (!tool.IsCertificateBatch && ToolParameterCheck.Validate(tool.Kind, tool.Files, tool.PageRange) is { } invalid)
        {
            tool.ResultText = invalid;
            tool.HasResult = true;
            tool.ResultIsError = true;
            ViewModel.SetStatus(invalid, true);
            return;
        }

        // 输出对话框弹出期间按钮仍是启用态，快速双击会叠出两个保存框、同任务跑两遍。
        // 用一个独立的对话标志兜住入口，而不是等到 RunToolAsync 才置 IsBusy。
        _runDialogOpen = true;
        try
        {
            var output = await PickOutputAsync(tool);
            if (string.IsNullOrEmpty(output)) return;

            await RunToolAsync(tool, output);
        }
        finally
        {
            _runDialogOpen = false;
        }
    }

    /// <summary>设计走查 / 自测：跳过系统文件对话框，直接跑一遍完整 UI 流程。</summary>
    public async Task RunForShotAsync(string toolId, string input, string output)
    {
        var tool = ViewModel.FindTool(toolId);
        if (tool is null) return;

        tool.ReplaceFiles(input.Split(';', StringSplitOptions.RemoveEmptyEntries));
        var wasOpen = ViewModel.IsPanelOpen;
        ViewModel.OpenTool(tool);
        await ShowPanelAsync(wasOpen);
        await RunToolAsync(tool, output);
    }

    internal object CaptureCertificateLayoutMetrics() => CertificatePanel.CaptureLayoutMetrics();

    internal void ScrollCertificateSettingsToEnd() => CertificatePanel.ScrollSettingsToEnd();

    internal async Task<string> ProbeCertificateAsync(string alternateTemplate, string? exportPath, bool interact)
    {
        var tool = ViewModel.SelectedTool ?? throw new InvalidOperationException("未打开奖状工具。");
        var draft = tool.Certificate ?? throw new InvalidOperationException("当前不是奖状工具。");
        var evidence = new List<string>();
        await CertificatePanel.WaitForPreviewAsync();
        if (interact)
        {
            tool.IsBusy = true;
            try
            {
                await HidePanelAsync();
                if (!ViewModel.IsCertificateBatchPanelOpen || !PanelHost.IsVisible)
                    throw new InvalidOperationException("生成期间奖状面板被关闭。");
            }
            finally { tool.IsBusy = false; }
            evidence.Add("busy-panel-dismissal-blocked=pass");
            var empty = new CertificateBatchDraft();
            if (empty.AssignPaths(new[] { draft.TemplatePath!, "invalid.txt" }, out _)
                || empty.HasTemplate || empty.HasRoster)
                throw new InvalidOperationException("无效的第二个文件造成部分赋值。");
            if (empty.AssignPaths(new[] { draft.TemplatePath!, Path.Combine(Path.GetDirectoryName(alternateTemplate)!, "missing.xlsx") }, out _)
                || empty.HasTemplate || empty.HasRoster)
                throw new InvalidOperationException("损坏名单造成部分赋值。");
            evidence.Add("atomic-invalid-second-and-unreadable-roster=pass");
            evidence.Add(await CertificatePanel.ProbeInteractionAsync());
            var originalTemplate = draft.TemplatePath!;
            await CertificatePanel.ProbeFailureRetryAsync(originalTemplate);
            evidence.Add("failure-no-loop-explicit-same-path-retry=pass");
            var originalImage = tool.CertificatePreviewImage;
            draft.AssignTemplate(alternateTemplate);
            if (tool.HasCertificatePreview) throw new InvalidOperationException("更换底图后仍显示旧预览。");
            await CertificatePanel.WaitForPreviewAsync();
            if (ReferenceEquals(originalImage, tool.CertificatePreviewImage)) throw new InvalidOperationException("底图未重绘。");
            draft.ClearTemplate();
            if (tool.HasCertificatePreview) throw new InvalidOperationException("清除底图后仍有预览。");
            await Task.Delay(300);
            if (tool.HasCertificatePreview) throw new InvalidOperationException("清除后的旧任务回写了预览。");
            draft.AssignTemplate(originalTemplate);
            await CertificatePanel.WaitForPreviewAsync();
            ViewModel.OpenTool(ViewModel.FindTool("image-convert")!);
            await Task.Delay(300);
            if (tool.HasCertificatePreview) throw new InvalidOperationException("切换工具未释放奖状预览。");
            ViewModel.OpenTool(tool);
            await CertificatePanel.WaitForPreviewAsync();
            ViewModel.ClosePanels();
            await Task.Delay(300);
            if (tool.HasCertificatePreview) throw new InvalidOperationException("隐藏面板未释放奖状预览。");
            await ShowForShotAsync("certificate-batch");
            await CertificatePanel.WaitForPreviewAsync();
            var nameColumn = draft.SelectedNameColumn;
            var awardColumn = draft.SelectedAwardColumn;
            draft.SelectedAwardColumn = CertificateColumnOption.NoAward;
            draft.SelectedNameColumn = null;
            if (draft.PreviewRecord?.Award != "") throw new InvalidOperationException("不印奖项时回退示例仍含奖项。");
            draft.SelectedNameColumn = nameColumn;
            draft.SelectedAwardColumn = awardColumn;
            await CertificatePanel.WaitForPreviewAsync();
            evidence.Add("template-swap-clear-switch-hide-reopen=pass; no-award-fallback=pass");
        }
        if (exportPath is not null)
        {
            await RunToolAsync(tool, exportPath);
            if (!tool.HasResult || tool.ResultIsError || tool.LastOutputPath != exportPath
                || !File.Exists(exportPath) || new FileInfo(exportPath).Length == 0)
                throw new InvalidOperationException("奖状 UI 导出失败：" + tool.ResultText);
            evidence.Add($"RunToolAsync-export=pass; bytes={new FileInfo(exportPath).Length}; result={tool.ResultText}");
            var resultText = tool.ResultText;
            await HidePanelAsync();
            await ShowForShotAsync("certificate-batch");
            await CertificatePanel.WaitForPreviewAsync();
            if (!tool.HasResult || tool.ResultIsError || tool.ResultText != resultText
                || tool.LastOutputPath != exportPath)
                throw new InvalidOperationException("重新打开奖状面板后导出结果丢失。");
            evidence.Add("export-result-close-reopen=pass");
        }
        return string.Join(Environment.NewLine, evidence);
    }

    private async Task RunToolAsync(ToolItemViewModel tool, string output)
    {
        if ((tool.IsExcelClassSplit || tool.IsCertificateBatch) && !tool.CanRun) return;

        // 取消后是否清掉输出，要看盘上的文件是不是**本轮**写的：同路径重跑时，
        // 上一场留下的完好成品与本轮的半成品都「存在」，只看 File.Exists 分不出来（调研 P2-22）。
        // 所以在本轮开始前拍一份起点快照，连同开始时刻一起交给取消路径。
        var outputBefore = tool.IsCertificateBatch ? default : CaptureOutputSnapshot(tool.Kind, output);
        var runStartedUtc = DateTime.UtcNow;

        tool.IsBusy = true;
        tool.Progress = 0;
        tool.HasProgress = false;
        tool.ResultText = string.Empty;
        tool.HasResult = false;
        tool.CancelRequested = false;
        ViewModel.SetStatus($"正在处理 {tool.Name}…");

        var cancellation = new CancellationTokenSource();
        _toolCancellation = cancellation;

        try
        {
            var progress = new Progress<int>(value =>
            {
                tool.Progress = value;
                // 0% 不动看起来像死机；只有在真的开始推进时才显示进度条（审计 P2-30）。
                if (value > 0) tool.HasProgress = true;
            });
            var request = tool.ToRequest(output);
            var token = cancellation.Token;

            var summary = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var result = ToolDispatcher.Run(request, progress, token);
                // 长任务在逐页/逐张循环里无法中途抛出（QuestPDF / OpenXml 的写盘不可中断），
                // 所以在完成点检查一次：取消过的任务不把输出当成成功。
                if (request.Kind != ToolKind.CertificateBatch)
                    token.ThrowIfCancellationRequested();
                return result;
            }, token);

            tool.Progress = 100;
            tool.HasProgress = true;
            tool.ResultText = summary;
            tool.HasResult = true;
            tool.ResultIsError = false;
            tool.LastOutputPath = output;
            ViewModel.SetStatus("处理完成 · " + summary);
        }
        catch (OperationCanceledException)
        {
            // 取消后清理半成品：留下一个用户没要的残缺文件比什么都不留更糟。
            if (!tool.IsCertificateBatch)
                TryDeletePartialOutput(tool, output, outputBefore, runStartedUtc);
            tool.ResultText = "已取消。";
            tool.HasResult = true;
            tool.ResultIsError = true;
            ViewModel.SetStatus("已取消处理。");
        }
        catch (ToolboxException ex)
        {
            var message = ErrorText.Describe(ex, "处理");
            tool.ResultText = message;
            tool.HasResult = true;
            tool.ResultIsError = true;
            ViewModel.SetStatus(message, true);
        }
        catch (Exception ex)
        {
            var message = ErrorText.Describe(ex, "处理");
            tool.ResultText = message;
            tool.HasResult = true;
            tool.ResultIsError = true;
            ViewModel.SetStatus(message, true);
        }
        finally
        {
            _toolCancellation = null;
            cancellation.Dispose();
            tool.IsBusy = false;
            tool.CancelRequested = false;
        }
    }

    private static void TryDeletePartialOutput(
        ToolItemViewModel tool, string output, OutputSnapshot before, DateTime runStartedUtc)
    {
        try
        {
            DeleteCancelledOutput(tool.Kind, output, before, runStartedUtc);
        }
        catch
        {
            // 删不掉不影响「已取消」这个结论。
        }
    }

    /// <summary>本轮开始前对输出路径拍的快照：是否存在、当时的最后写入时间（UTC），以及文件夹型输出的已有文件。</summary>
    public readonly record struct OutputSnapshot(
        bool Existed,
        DateTime? LastWriteTimeUtc,
        IReadOnlyDictionary<string, DateTime>? DirectoryFiles = null);

    /// <summary>
    /// 本轮开始前拍快照。拍不到（路径非法等）就按「不存在」处理——
    /// 那种情况下取消多删一个本轮的残件，也比留下半成品好。
    /// </summary>
    public static OutputSnapshot CaptureOutputSnapshot(string output)
    {
        try
        {
            var info = new FileInfo(output);
            return info.Exists
                ? new OutputSnapshot(true, info.LastWriteTimeUtc)
                : new OutputSnapshot(false, null);
        }
        catch
        {
            return new OutputSnapshot(false, null);
        }
    }

    public static OutputSnapshot CaptureOutputSnapshot(ToolKind kind, string output)
    {
        if (!ToolItemViewModel.IsFolderOutput(kind))
            return CaptureOutputSnapshot(output);

        try
        {
            if (!Directory.Exists(output))
                return new OutputSnapshot(false, null, new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase));

            var files = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(output))
                files[Path.GetFullPath(file)] = File.GetLastWriteTimeUtc(file);
            return new OutputSnapshot(true, Directory.GetLastWriteTimeUtc(output), files);
        }
        catch
        {
            return new OutputSnapshot(false, null, new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// 取消路径的清理判定（判定 + 一次删除，纯文件操作，便于回归）。
    ///
    /// 只删**本轮产出**的文件：本轮之前不存在，或本轮重写过（写入时间晚于开始时刻）。
    /// 对文件夹型输出，仅清理本轮新增且符合该工具命名规则的文件，运行前已有文件一律不动。
    /// </summary>
    /// <returns>真的删了文件时为 true。</returns>
    public static bool DeleteCancelledOutput(
        ToolKind kind, string output, OutputSnapshot before, DateTime runStartedUtc)
    {
        if (kind == ToolKind.CertificateBatch) return false;
        if (ToolItemViewModel.IsFolderOutput(kind))
            return DeleteCancelledFolderOutput(kind, output, before, runStartedUtc);
        if (!File.Exists(output)) return false;

        var writeTime = File.GetLastWriteTimeUtc(output);
        // 时间戳与起点快照完全一致：本轮根本没动过这个文件。
        if (before.Existed && before.LastWriteTimeUtc == writeTime) return false;

        var writtenThisRun = !before.Existed || writeTime > runStartedUtc;
        if (!writtenThisRun) return false;

        File.Delete(output);
        return true;
    }

    private static bool DeleteCancelledFolderOutput(
        ToolKind kind, string outputDirectory, OutputSnapshot before, DateTime runStartedUtc)
    {
        if (!Directory.Exists(outputDirectory)) return false;

        var deletedAny = false;
        foreach (var file in Directory.EnumerateFiles(outputDirectory))
        {
            var full = Path.GetFullPath(file);
            if (!MatchesFolderOutputRule(kind, Path.GetFileName(full))) continue;

            if (before.DirectoryFiles is { } preexisting)
            {
                if (preexisting.ContainsKey(full)) continue;
            }
            else if (before.Existed || File.GetLastWriteTimeUtc(full) <= runStartedUtc)
            {
                continue;
            }

            File.Delete(full);
            deletedAny = true;
        }

        return deletedAny;
    }

    private static bool MatchesFolderOutputRule(ToolKind kind, string fileName) => kind switch
    {
        ToolKind.PdfToImages => System.Text.RegularExpressions.Regex.IsMatch(
            fileName, @"-第\d+页\.png$", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
        ToolKind.ExcelClassSplit => fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>当前在跑的工具任务；面板上的「取消」按钮用它。</summary>
    private CancellationTokenSource? _toolCancellation;

    private void OnCancelTool(object? sender, EventArgs e)
    {
        var cancellation = _toolCancellation;
        if (cancellation is null) return;
        if (ViewModel.SelectedTool is { } tool) tool.CancelRequested = true;
        cancellation.Cancel();
    }

    private async Task<string?> PickOutputAsync(ToolItemViewModel tool)
    {
        if (tool.UsesOutputFolder)
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = tool.IsExcelClassSplit ? "选择 Excel 输出文件夹" : "选择 PNG 输出文件夹",
                AllowMultiple = false,
            });
            return folders.Count > 0 ? GetLocalPath(folders[0]) : null;
        }

        var suggested = tool.SuggestedFileName();
        var extension = Path.GetExtension(suggested).TrimStart('.');
        var (label, patterns) = SaveFilter(tool, extension);

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存处理结果",
            SuggestedFileName = suggested,
            DefaultExtension = extension,
            FileTypeChoices = new[] { new FilePickerFileType(label) { Patterns = patterns } },
            ShowOverwritePrompt = true,
        });

        return file is null ? null : GetLocalPath(file);
    }

    private static (string Label, string[] Patterns) InputFilter(ToolItemViewModel tool) => tool.Kind switch
    {
        ToolKind.PdfToWord or ToolKind.PdfToImages or ToolKind.PdfMerge or ToolKind.PdfSplit =>
            ("PDF 文档", new[] { "*.pdf" }),
        ToolKind.WordToPdf =>
            // .doc 也放进来：Core 会给出「请先另存为 .docx」的明确指引。
            // 挡在过滤器外面，老师的文件在选择器里直接「隐身」（审计 P2-26）。
            ("Word 文档", new[] { "*.docx", "*.doc" }),
            ToolKind.RosterCompare => ("名单文件", new[] { "*.txt", "*.xlsx", "*.xls" }),
        ToolKind.CertificateBatch => ("图片或 Excel 名单", new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.xlsx", "*.xls" }),
        ToolKind.ExcelClassSplit => ("Excel 工作簿", new[] { "*.xlsx", "*.xls" }),
        ToolKind.ExamPaperLayout => ("PDF 文档", new[] { "*.pdf" }),
        _ =>
            ("图片", new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.gif" }),
    };

    private static (string Label, string[] Patterns) SaveFilter(ToolItemViewModel tool, string extension) =>
        tool.Kind switch
        {
            ToolKind.PdfToWord => ("Word 文档", new[] { "*.docx" }),
            ToolKind.ExamPaperLayout => ("PDF 文档", new[] { "*.pdf" }),
            ToolKind.CertificateBatch => ("PDF 文档", new[] { "*.pdf" }),
            ToolKind.RosterCompare => ("文本报告", new[] { "*.txt" }),
            ToolKind.WordToPdf or ToolKind.PdfMerge or ToolKind.PdfSplit or ToolKind.ImagesToPdf =>
                ("PDF 文档", new[] { "*.pdf" }),
            ToolKind.ImageConvert => (tool.SelectedFormat + " 图片", new[] { "*." + extension }),
            _ => ("图片", new[] { "*." + extension }),
        };

    private void OnProjectLaunch(object? sender, EventArgs e) => OnLaunchGradeStrip(sender, new RoutedEventArgs());

    internal SeatGridWindow? ActiveSeatGridWindow => _seatGridWindow is { IsVisible: true } ? _seatGridWindow : null;
    internal ClassBlockWindow? ActiveClassBlockWindow => _classBlockWindow is { IsVisible: true } ? _classBlockWindow : null;
    internal GradeWeave.App.GradeWeaveWindow? ActiveGradeWeaveWindow => _gradeWeaveWindow is { IsVisible: true } ? _gradeWeaveWindow : null;
    internal MeetRoster.App.MeetRosterWindow? ActiveMeetRosterWindow => _meetRosterWindow is { IsVisible: true } ? _meetRosterWindow : null;
    internal Homework.App.HomeworkWindow? ActiveHomeworkWindow => _homeworkWindow is { IsVisible: true } ? _homeworkWindow : null;
    internal PaperCraft.App.PaperCraftWindow? ActivePaperCraftWindow => _paperCraftWindow is { IsVisible: true } ? _paperCraftWindow : null;
    internal FormLedger.App.FormLedgerWindow? ActiveFormLedgerWindow => _formLedgerWindow is { IsVisible: true } ? _formLedgerWindow : null;
    internal RetryBook.App.RetryBookWindow? ActiveRetryBookWindow => _retryBookWindow is { IsVisible: true } ? _retryBookWindow : null;
    internal GradeStrip.App.Views.MainWindow? ActiveGradeStripWindow => _gradeStripWindow is { IsVisible: true } ? _gradeStripWindow : null;
    internal TeachCraft.Roster.App.RosterLibraryWindow? ActiveRosterLibraryWindow => _rosterLibraryWindow is { IsVisible: true } ? _rosterLibraryWindow : null;

    internal SeatGridWindow EnsureSeatGridWindowOpen()
    {
        if (_seatGridWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return existing;
        }

        var runtime = ViewModel.Account.Runtime;
        ISeatGridCloudBridge bridge = runtime.IsConfigured
                                      && runtime.Account is not null
                                      && runtime.SeatDocuments is not null
                                      && runtime.Rosters is not null
            ? new SeatGridCloudBridge(runtime.Account, runtime.Rosters, runtime.SeatDocuments, runtime.Settings)
            : new NullSeatGridCloudBridge();

        var seatGridVm = new SeatGridViewModel();
        seatGridVm.AttachConstraintsMemory(SeatGrid.Core.Seating.FileSeatConstraintsMemoryStore.Default);
        var created = new SeatGridWindow(seatGridVm, bridge);
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_seatGridWindow, created)) _seatGridWindow = null;
            (bridge as IDisposable)?.Dispose();
        };
        _seatGridWindow = created;
        created.Show();
        ViewModel.SetStatus("已打开 归位 · SeatGrid");
        return created;
    }

    internal ClassBlockWindow EnsureClassBlockWindowOpen()
    {
        if (_classBlockWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return existing;
        }

        var created = new ClassBlockWindow();
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_classBlockWindow, created)) _classBlockWindow = null;
        };
        _classBlockWindow = created;
        created.Show();
        ViewModel.SetStatus("已打开 时序 · ClassBlock");
        return created;
    }

    // ----------------------------- 归位 · SeatGrid -----------------------------

    private void OnLaunchSeatGrid(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsureSeatGridWindowOpen();
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开归位"), true);
        }
    }

    // ----------------------------- 时序 · ClassBlock -----------------------------

    private void OnLaunchClassBlock(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsureClassBlockWindowOpen();
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开时序"), true);
        }
    }

    // ----------------------------- 织序 · GradeWeave -----------------------------

    internal GradeWeave.App.GradeWeaveWindow EnsureGradeWeaveWindowOpen()
    {
        if (_gradeWeaveWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var created = new GradeWeave.App.GradeWeaveWindow();
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_gradeWeaveWindow, created)) _gradeWeaveWindow = null;
        };
        _gradeWeaveWindow = created;
        created.Show();
        ViewModel.SetStatus("已打开 织序 · GradeWeave");
        return created;
    }

    private void OnLaunchGradeWeave(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsureGradeWeaveWindowOpen();
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开织序"), true);
        }
    }

    // ----------------------------- 竞名 · MeetRoster -----------------------------

    internal MeetRoster.App.MeetRosterWindow EnsureMeetRosterWindowOpen()
    {
        if (_meetRosterWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var created = new MeetRoster.App.MeetRosterWindow();
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_meetRosterWindow, created)) _meetRosterWindow = null;
        };
        _meetRosterWindow = created;
        created.Show();
        ViewModel.SetStatus("已打开 竞名 · MeetRoster");
        return created;
    }

    private void OnLaunchMeetRoster(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsureMeetRosterWindowOpen();
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开竞名"), true);
        }
    }

    // ----------------------------- 辑册 · WorkFolio -----------------------------

    internal Homework.App.HomeworkWindow EnsureHomeworkWindowOpen(bool bringToFront = true)
    {
        if (_homeworkWindow is { IsVisible: true } existing)
        {
            if (bringToFront)
            {
                if (existing.WindowState == WindowState.Minimized)
                    existing.WindowState = WindowState.Normal;
                existing.Activate();
            }
            return existing;
        }

        // 未配置 / 走查时注入空桥：辑册照常打开，共享名单按钮只给出不可用提示。
        var runtime = ViewModel.Cloud;
        IHomeworkRosterBridge bridge = runtime.IsConfigured
                                       && runtime.Account is not null
                                       && runtime.Rosters is not null
            ? new HomeworkRosterBridge(runtime.Account, runtime.Rosters, runtime.Settings)
            : NullHomeworkRosterBridge.Instance;

        _homeworkWindow = new Homework.App.HomeworkWindow(new Homework.App.HomeworkViewModel(), bridge);
        _homeworkWindow.Closed += (_, _) =>
        {
            _homeworkWindow = null;
            (bridge as IDisposable)?.Dispose();
        };
        _homeworkWindow.Show();
        if (bringToFront)
            _homeworkWindow.Activate();
        ViewModel.SetStatus("已打开 辑册 · WorkFolio");
        return _homeworkWindow;
    }

    internal async Task<HomeworkLiveResponse> HandleHomeworkLiveRequestAsync(
        HomeworkLiveRequest request, CancellationToken token)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                if (string.Equals(request.Action, HomeworkLiveActions.Ping, StringComparison.Ordinal))
                {
                    if (_homeworkWindow is { IsVisible: true } hw)
                    {
                        var st = hw.DescribeLiveState();
                        st.Data?["isPaperCraftOpen"] = _paperCraftWindow is { IsVisible: true };
                        return st;
                    }

                    return new HomeworkLiveResponse(
                        true,
                        "ok",
                        "知微主窗口已就绪（辑册待打开）。",
                        new System.Text.Json.Nodes.JsonObject
                        {
                            ["isHomeworkOpen"] = false,
                            ["isWorkspaceOpen"] = false,
                            ["isPaperCraftOpen"] = _paperCraftWindow is { IsVisible: true },
                        });
                }

                if (request.Action.StartsWith("papercraft_", StringComparison.Ordinal))
                {
                    var paperCraft = EnsurePaperCraftWindowOpen(request.BringToFront);
                    var pcResponse = await paperCraft.HandleLiveCommandAsync(request).ConfigureAwait(true);
                    ViewModel.WorkBuddy.TryRefreshLiveActivity();
                    return pcResponse;
                }

                var homework = EnsureHomeworkWindowOpen(request.BringToFront);
                var response = await homework.HandleLiveCommandAsync(request).ConfigureAwait(true);
                ViewModel.WorkBuddy.TryRefreshLiveActivity();
                return response;
            }
            catch (Exception ex)
            {
                return new HomeworkLiveResponse(false, "ui_error", ErrorText.Describe(ex, "Live 控制"));
            }
        }).ConfigureAwait(false);
    }

    private void OnLaunchHomework(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsureHomeworkWindowOpen(bringToFront: true);
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开辑册"), true);
        }
    }

    internal PaperCraft.App.PaperCraftWindow EnsurePaperCraftWindowOpen(bool bringToFront)
    {
        if (_paperCraftWindow is { IsVisible: true })
        {
            if (bringToFront)
                _paperCraftWindow.Activate();
            return _paperCraftWindow;
        }

        var vm = new PaperCraft.App.PaperCraftViewModel();
        _paperCraftWindow = new PaperCraft.App.PaperCraftWindow(
            vm,
            openHomeworkRequested: _ => EnsureHomeworkWindowOpen(bringToFront: true),
            openWorkBuddyRequested: () =>
            {
                // 成卷里的深链：唤回主窗口并打开设置中心的「协同与扩展」分类。
                _ = OpenSettingsAsync(SettingsSection.Collaboration);
            });
        _paperCraftWindow.Closed += (_, _) => _paperCraftWindow = null;
        _paperCraftWindow.Show();
        if (bringToFront)
            _paperCraftWindow.Activate();
        ViewModel.SetStatus("已打开 成卷 · PaperCraft");
        return _paperCraftWindow;
    }

    private void OnLaunchPaperCraft(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsurePaperCraftWindowOpen(bringToFront: true);
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开成卷"), true);
        }
    }

    // ----------------------------- 制式 · FormLedger -----------------------------

    internal FormLedger.App.FormLedgerWindow EnsureFormLedgerWindowOpen()
    {
        if (_formLedgerWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return existing;
        }

        var created = new FormLedger.App.FormLedgerWindow(new FormLedger.App.FormLedgerViewModel());
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_formLedgerWindow, created)) _formLedgerWindow = null;
        };
        _formLedgerWindow = created;
        created.Show();
        created.Activate();
        ViewModel.SetStatus("已打开 制式 · FormLedger");
        return created;
    }

    private void OnLaunchFormLedger(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsureFormLedgerWindowOpen();
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开制式"), true);
        }
    }

    // ----------------------------- 温题 · RetryBook -----------------------------

    internal RetryBook.App.RetryBookWindow EnsureRetryBookWindowOpen()
    {
        if (_retryBookWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var created = new RetryBook.App.RetryBookWindow(new RetryBook.App.RetryBookViewModel());
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_retryBookWindow, created)) _retryBookWindow = null;
        };
        _retryBookWindow = created;
        created.Show();
        created.Activate();
        ViewModel.SetStatus("已打开 温题 · RetryBook");
        return created;
    }

    private void OnLaunchRetryBook(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsureRetryBookWindowOpen();
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开温题"), true);
        }
    }

    // ----------------------------- 交册 · SubmitBoard -----------------------------

    internal SubmitBoard.App.SubmitBoardWindow EnsureSubmitBoardWindowOpen()
    {
        if (_submitBoardWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var link = ViewModel.ClassroomLink;
        var vm = new SubmitBoard.App.SubmitBoardViewModel(
            canUseCloud: () => link.CanUseCloud,
            pullFromCloud: async () => ViewModel.Cloud.ClassroomSync is { } sync
                ? await sync.PullLatestHomeworkBoardAsync()
                : null,
            publishToCloud: async snapshot =>
            {
                if (ViewModel.Cloud.ClassroomSync is not { } sync)
                    throw new InvalidOperationException("未登录官方 SECTL 云账号。");
                var info = await sync.PublishHomeworkBoardAsync(snapshot);
                return $"已回传作业板：{info.Name}（第 {info.Revision} 版）";
            },
            isLanEnabled: () => link.LanEnabled,
            setLanEnabled: on => link.LanEnabled = on,
            openLinkSettings: () => _ = OpenSettingsAsync(SettingsSection.ControlDevice));

        if (link.CurrentBoard is { Entries.Count: > 0 } current)
            vm.ApplyBoardResult(current);

        var created = new SubmitBoard.App.SubmitBoardWindow(vm);
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_submitBoardWindow, created)) _submitBoardWindow = null;
        };
        _submitBoardWindow = created;
        created.Show();
        created.Activate();
        ViewModel.SetStatus("已打开 交册 · SubmitBoard");
        return created;
    }

    private void OnLaunchSubmitBoard(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsureSubmitBoardWindowOpen();
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开交册"), true);
        }
    }

    // ----------------------------- 知微 Agent（主界面本机工作台） -----------------------------

    internal TeachCraft.App.Agent.AgentWindow EnsureAgentWindowOpen(TeachCraft.App.Agent.AgentViewModel? viewModel = null)
    {
        if (_agentWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var created = new TeachCraft.App.Agent.AgentWindow(
            viewModel ?? new TeachCraft.App.Agent.AgentViewModel(
                openApp: OpenAppByKey,
                readAppSummary: ReadAppSummaryForAgent));
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_agentWindow, created)) _agentWindow = null;
        };
        _agentWindow = created;
        created.Show();
        created.Activate();
        ViewModel.SetStatus("已打开 知微 Agent · 本机工作台");
        return created;
    }

    /// <summary>
    /// Agent 的「打开应用」出口。返回 null 表示成功，否则返回一句可读中文。
    /// 全部经既有单实例窗口入口，不启动外部 exe。
    /// </summary>
    private string? OpenAppByKey(string key)
    {
        try
        {
            switch (key)
            {
                case "gradestrip":
                    EnsureGradeStripWindowOpen();
                    return null;
                case "seatgrid":
                    EnsureSeatGridWindowOpen();
                    return null;
                case "classblock":
                    EnsureClassBlockWindowOpen();
                    return null;
                case "gradeweave":
                    EnsureGradeWeaveWindowOpen();
                    return null;
                case "meetroster":
                    EnsureMeetRosterWindowOpen();
                    return null;
                case "homework":
                    EnsureHomeworkWindowOpen();
                    return null;
                case "papercraft":
                    EnsurePaperCraftWindowOpen(bringToFront: true);
                    return null;
                case "formledger":
                    EnsureFormLedgerWindowOpen();
                    return null;
                case "retrybook":
                    EnsureRetryBookWindowOpen();
                    return null;
                case "rosters":
                    // Agent 只负责打开名单库窗口：名单内容不读进会话、不发给模型。
                    EnsureRosterLibraryWindowOpen();
                    return null;
                default:
                    return "这个应用不在本机目录里。";
            }
        }
        catch (Exception ex)
        {
            return ErrorText.Describe(ex, "打开应用");
        }
    }

    /// <summary>
    /// Agent 的「只读摘要」出口：只读已打开窗口的计数与布尔状态，**不**调用任何 Ensure*WindowOpen、
    /// 不读归档 / 快照文件；未打开的应用返回 IsOpen=false。异常只回落成未打开，绝不把异常文本塞进摘要。
    /// 必须在 UI 线程调用（工具执行器与本地命令都已包在 UI 线程上）。
    /// </summary>
    private TeachCraft.Core.Agent.AgentAppSummary? ReadAppSummaryForAgent(string key)
    {
        try
        {
            switch (key)
            {
                case "seatgrid":
                    if (ActiveSeatGridWindow is not { } seatGrid)
                        return TeachCraft.App.Agent.AgentAppSummaryReader.NotOpen(key);
                    var s = seatGrid.ReadRemoteSummary();
                    return new TeachCraft.Core.Agent.AgentAppSummary(
                        key,
                        TeachCraft.Core.Agent.AgentAppSummaryCatalog.AppNameOf(key),
                        true,
                        new Dictionary<string, object?>
                        {
                            ["studentCount"] = s.StudentCount,
                            ["assignedCount"] = s.AssignedCount,
                            ["seatCount"] = s.SeatCount,
                            ["groups"] = s.Groups,
                            ["rows"] = s.Rows,
                            ["columns"] = s.Columns,
                            ["isExam"] = s.IsExam,
                            ["view"] = s.View,
                            ["projecting"] = s.Projecting,
                        });
                case "classblock":
                    if (ActiveClassBlockWindow is not { } classBlock)
                        return TeachCraft.App.Agent.AgentAppSummaryReader.NotOpen(key);
                    var cb = classBlock.ReadRemoteSummary();
                    return new TeachCraft.Core.Agent.AgentAppSummary(
                        key,
                        TeachCraft.Core.Agent.AgentAppSummaryCatalog.AppNameOf(key),
                        true,
                        new Dictionary<string, object?>
                        {
                            ["hasMaster"] = cb.HasMaster,
                            ["classCount"] = cb.Classes.Count,
                            ["selectedClass"] = cb.SelectedClass,
                        });
                case "gradeweave":
                    if (ActiveGradeWeaveWindow is not { } weave)
                        return TeachCraft.App.Agent.AgentAppSummaryReader.NotOpen(key);
                    var gw = weave.ReadRemoteSummary();
                    return new TeachCraft.Core.Agent.AgentAppSummary(
                        key,
                        TeachCraft.Core.Agent.AgentAppSummaryCatalog.AppNameOf(key),
                        true,
                        new Dictionary<string, object?>
                        {
                            ["hasProject"] = gw.HasProject,
                            ["classCount"] = gw.Classes.Count,
                            ["conflictTotal"] = gw.ConflictTotal,
                            ["teacherClash"] = gw.TeacherClash,
                            ["classClash"] = gw.ClassClash,
                            ["teacherUnavailable"] = gw.TeacherUnavailable,
                            ["layeredClash"] = gw.LayeredClash,
                            ["missingTeacher"] = gw.MissingTeacher,
                            ["periodMismatch"] = gw.PeriodMismatch,
                            ["unplaced"] = gw.Unplaced,
                        });
                case "meetroster":
                    return FromWindow(key, ActiveMeetRosterWindow?.ReadAgentCounts());
                case "homework":
                    return FromWindow(key, ActiveHomeworkWindow?.ReadAgentCounts());
                case "papercraft":
                    return FromWindow(key, ActivePaperCraftWindow?.ReadAgentCounts());
                case "formledger":
                    return FromWindow(key, ActiveFormLedgerWindow?.ReadAgentCounts());
                case "retrybook":
                    return FromWindow(key, ActiveRetryBookWindow?.ReadAgentCounts());
                case "gradestrip":
                    return FromWindow(key, ActiveGradeStripWindow?.ReadAgentCounts());
                case "rosters":
                    return FromWindow(key, ActiveRosterLibraryWindow?.ReadAgentCounts());
                default:
                    return TeachCraft.App.Agent.AgentAppSummaryReader.NotOpen(key);
            }
        }
        catch (Exception)
        {
            return TeachCraft.App.Agent.AgentAppSummaryReader.NotOpen(key);
        }

        static TeachCraft.Core.Agent.AgentAppSummary FromWindow(
            string appKey,
            IReadOnlyDictionary<string, object?>? counts) =>
            counts is null
                ? TeachCraft.App.Agent.AgentAppSummaryReader.NotOpen(appKey)
                : new TeachCraft.Core.Agent.AgentAppSummary(
                    appKey,
                    TeachCraft.Core.Agent.AgentAppSummaryCatalog.AppNameOf(appKey),
                    true,
                    counts);
    }

    private void OnAgentClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsureAgentWindowOpen();
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开 Agent"), true);
        }
    }

    // ----------------------------- 本机班级名单库 -----------------------------

    /// <summary>
    /// 名单库窗口的单实例入口。名单库只读写自己的文件夹（<c>%LOCALAPPDATA%\TeachCraft\Rosters</c>），
    /// 不扫描任何应用的数据，也不联网；这里只负责开窗与复用。
    /// </summary>
    internal TeachCraft.Roster.App.RosterLibraryWindow EnsureRosterLibraryWindowOpen()
    {
        if (_rosterLibraryWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var created = TeachCraft.Roster.App.RosterWindows.CreateLibraryWindow();
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_rosterLibraryWindow, created)) _rosterLibraryWindow = null;
        };
        _rosterLibraryWindow = created;
        created.Show();
        created.Activate();
        ViewModel.SetStatus("已打开 本机班级名单库");
        return created;
    }

    /// <summary>教室端联动窗口单实例入口（官方 SECTL 云传输 + 局域网直连兜底）。</summary>
    internal ClassroomLinkWindow EnsureClassroomLinkWindowOpen()
    {
        if (_classroomLinkWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var vm = ViewModel.ClassroomLink;
        var created = new ClassroomLinkWindow { DataContext = vm };
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_classroomLinkWindow, created)) _classroomLinkWindow = null;
        };
        _classroomLinkWindow = created;
        created.Show();
        created.Activate();
        ViewModel.SetStatus("已打开 教室端联动");
        return created;
    }

    /// <summary>设置中心「本机数据」里的「管理名单」：打开现有名单库窗口，不重写名单管理功能。</summary>
    private void OpenRosterLibrary()
    {
        try
        {
            EnsureRosterLibraryWindowOpen();
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开名单库"), true);
        }
    }

    // ----------------------------- 分晓 -----------------------------

    internal GradeStrip.App.Views.MainWindow EnsureGradeStripWindowOpen()
    {
        // 单实例复用：分晓一次导入可能持有数千名学生的数据与报表视图模型，
        // 重复打开窗口等于把这份内存翻倍。
        if (_gradeStripWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var created = new GradeStrip.App.Views.MainWindow
        {
            DataContext = new GradeStrip.App.ViewModels.MainViewModel(),
        };
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_gradeStripWindow, created)) _gradeStripWindow = null;
        };
        _gradeStripWindow = created;
        created.Show();
        ViewModel.SetStatus("已打开 分晓 · GradeStrip");
        return created;
    }

    private void OnLaunchGradeStrip(object? sender, RoutedEventArgs e)
    {
        try
        {
            EnsureGradeStripWindowOpen();
        }
        catch (Exception ex)
        {
            ViewModel.SetStatus(ErrorText.Describe(ex, "打开分晓"), true);
        }
    }

    // ----------------------------- 全局命令面板 -----------------------------

    /// <summary>走查通道（命令行带 <c>--</c> 参数）：最近使用记录一律进内存，不写本机目录。</summary>
    internal static bool IsWalkthroughLaunch =>
        Environment.GetCommandLineArgs().Any(a => a.StartsWith("--", StringComparison.Ordinal));

    /// <summary>当前面板（未装配时为 null）。</summary>
    internal CommandPaletteViewModel? CommandPalette => _commandPalette;

    /// <summary>
    /// App 层在创建主窗口之后注入应用级窗口协调器。
    /// 没注入时（单窗口走查等）由主窗口自己建一个，行为不变。
    /// </summary>
    internal void AttachCommandPaletteCoordinator(IAppWindowCoordinator coordinator)
    {
        _commandPaletteCoordinator = coordinator;
        // 已经装配过的面板要跟着换宿主：否则它会继续用旧协调器里的使用记录。
        ResetCommandPalette();
    }

    /// <summary>输出对话框 / 任务运行期间的重入守卫（全局唤起框也认这一条）。</summary>
    internal bool IsRunDialogOpen => _runDialogOpen;

    /// <summary>
    /// App 层注入全局唤起控制器。设置中心「常规与唤起」里的开关与组合键靠它接线；
    /// 注入之前设置页如实显示「当前不可用」，不摆一个点了没反应的开关。
    /// </summary>
    internal void AttachGlobalSummon(GlobalSummonController controller)
    {
        _globalSummonController = controller;
        _globalSummonSettings = new GlobalSummonSettingsViewModel(controller);
        SettingsPage.AttachGlobalSummon(_globalSummonSettings);
    }

    /// <summary>
    /// 按需装配命令面板。索引与使用记录都只落在本机：
    /// 走查通道注入内存记录，避免一次截图写进开发者的 %LOCALAPPDATA%。
    /// </summary>
    private CommandPaletteViewModel? EnsureCommandPalette()
    {
        if (_commandPalette is not null) return _commandPalette;
        if (DataContextAsMainViewModel is not { } vm) return null;

        // 两层入口共用同一份最近使用记录：内嵌面板与全局唤起框各读各的会互相覆盖。
        _commandPaletteUsageStore = _commandPaletteCoordinator?.UsageStore
            ?? (IsWalkthroughLaunch
                ? new InMemoryCommandPaletteUsageStore()
                : new CommandPaletteUsageFileStore());

        var coordinator = _commandPaletteCoordinator
                          ?? new AppWindowCoordinator(this, vm, _commandPaletteUsageStore);
        _commandPaletteHost = new MainWindowCommandPaletteHost(coordinator);

        var palette = new CommandPaletteViewModel(
            new CommandPaletteIndex(CommandPaletteProviders.CreateDefault(), _commandPaletteHost),
            _commandPaletteHost,
            _commandPaletteUsageStore);

        // 引导遮罩、只读锁定与输出对话框期间都不开面板：它们各自已经接管了键盘与焦点。
        palette.CanOpen = () => !vm.Oobe.IsOpen && !vm.SecurityPanel.IsLocked && !_runDialogOpen;
        palette.Closed += OnCommandPaletteClosed;

        _commandPalette = palette;
        CommandPaletteOverlay.DataContext = palette;

        vm.Oobe.PropertyChanged += OnCommandPaletteGuardChanged;
        vm.SecurityPanel.PropertyChanged += OnCommandPaletteGuardChanged;

        return palette;
    }

    /// <summary>DataContext 换了就把面板连同订阅一起拆掉，下一次按键重新装配。</summary>
    private void ResetCommandPalette()
    {
        if (_commandPalette is not null)
        {
            _commandPalette.Closed -= OnCommandPaletteClosed;
            if (DataContextAsMainViewModel is { } previous)
            {
                previous.Oobe.PropertyChanged -= OnCommandPaletteGuardChanged;
                previous.SecurityPanel.PropertyChanged -= OnCommandPaletteGuardChanged;
            }
        }

        _commandPalette = null;
        _commandPaletteHost = null;
        _commandPaletteUsageStore = null;
        CommandPaletteOverlay.DataContext = null;
    }

    /// <summary>引导遮罩打开或进入只读锁定：面板必须立刻让位，且不把焦点抢回来。</summary>
    private void OnCommandPaletteGuardChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(OobeViewModel.IsOpen) or nameof(SecurityViewModel.IsLocked))) return;
        if (_commandPalette is not { IsOpen: true } palette) return;
        if (palette.CanOpen is { } guard && !guard()) palette.Close(returnFocus: false);
    }

    /// <summary>面板关闭后把焦点还给打开它的控件；原控件不在了就退到搜索框。</summary>
    private void OnCommandPaletteClosed(object? sender, CommandPaletteClosedEventArgs e)
    {
        var origin = e.FocusOrigin as Control;
        var fallback = SearchBox;

        var decision = CommandPaletteFocusPolicy.Decide(
            e.ReturnFocus,
            origin is not null,
            origin is not null && origin.IsVisible && origin.IsEffectivelyEnabled && origin.IsAttachedToVisualTree(),
            fallback.IsVisible && fallback.IsEffectivelyEnabled && fallback.IsAttachedToVisualTree());

        if (decision == CommandPaletteFocusReturn.None) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (decision == CommandPaletteFocusReturn.Origin) origin!.Focus();
            else fallback.Focus();
        }, DispatcherPriority.Input);
    }

    /// <summary>Ctrl+K：打开居中命令面板（已打开则关闭）。</summary>
    private bool ToggleCommandPalette()
    {
        var palette = EnsureCommandPalette();
        if (palette is null) return false;

        if (palette.IsOpen)
        {
            palette.Close();
            return true;
        }

        // 隐私浮层与面板互斥：两个浮层叠在一起，老师分不清自己点的是哪一个。
        ViewModel.IsPrivacyPopoverOpen = false;
        return palette.Open(FocusManager?.GetFocusedElement());
    }

    /// <summary>命令面板宿主用：按工具 ID 打开工具抽屉。</summary>
    internal Task OpenToolByIdAsync(string toolId)
    {
        var tool = ViewModel.FindTool(toolId);
        return tool is null ? Task.CompletedTask : OpenToolAsync(tool);
    }

    /// <summary>
    /// 命令面板宿主用：直达设置中心的某一栏（与点击入口走同一批方法，不另写一套）。
    /// 只摆出本机已知状态——打开账号 / 集控 / 更新 / WorkBuddy 都不联网。
    /// </summary>
    internal Task OpenSidebarPanelAsync(string panelKey)
    {
        if (SettingsSectionCatalog.TryFromKey(panelKey, out var section))
            return OpenSettingsAsync(section);

        // 抽屉现在只剩项目详情这一种。
        if (panelKey != "project") return Task.CompletedTask;

        LeaveSettings();
        var wasOpen = ViewModel.IsPanelOpen;
        ViewModel.OpenProject();
        return ShowPanelAsync(wasOpen);
    }

    internal void ShowPrivacyPopoverFromPalette()
    {
        ShowPrivacyPopover();
    }

    internal void OpenOobeFromPalette()
    {
        ViewModel.Oobe.OpenAt(1);
        ViewModel.SetStatus("正在查看 首次引导");
    }

    internal void ShowAllAppsFromPalette()
    {
        LeaveSettings();
        ViewModel.IsPrivacyPopoverOpen = false;
        ViewModel.SetSection("apps");
        MainScroll.Offset = new Vector(0, 0);
        ViewModel.SetStatus("正在查看 案头常备");
    }

    /// <summary>命令面板宿主用：与顶栏「锁定」按钮同一条路径。</summary>
    internal async Task LockAllWindowsAsync()
    {
        await ViewModel.SecurityPanel.RefreshAvailabilityAsync();
        if (ViewModel.SecurityPanel.LockNow())
        {
            if (ViewModel.IsPanelOpen)
            {
                StopPanelAnimation();
                ViewModel.ClosePanels();
                PanelHost.IsVisible = false;
                Backdrop.IsVisible = false;
            }
            ViewModel.SetStatus("已进入多窗口只读锁定");
            return;
        }

        // 未满足直接锁定条件时，打开设置中心的安全栏给出明确指引。
        await OpenSettingsAsync(SettingsSection.SecurityPrivacy);
    }

    /// <summary>命令面板宿主用：已打开的应用窗口（没有则 null）。</summary>
    internal object? GetOpenAppWindow(string appKey) => appKey switch
    {
        ToolDescriptionCatalog.GradeStripKey => _gradeStripWindow is { IsVisible: true } ? _gradeStripWindow : null,
        ToolDescriptionCatalog.SeatGridKey => ActiveSeatGridWindow,
        ToolDescriptionCatalog.ClassBlockKey => ActiveClassBlockWindow,
        ToolDescriptionCatalog.GradeWeaveKey => ActiveGradeWeaveWindow,
        ToolDescriptionCatalog.MeetRosterKey => _meetRosterWindow is { IsVisible: true } ? _meetRosterWindow : null,
        ToolDescriptionCatalog.HomeworkKey => _homeworkWindow is { IsVisible: true } ? _homeworkWindow : null,
        ToolDescriptionCatalog.PaperCraftKey => _paperCraftWindow is { IsVisible: true } ? _paperCraftWindow : null,
        ToolDescriptionCatalog.FormLedgerKey => _formLedgerWindow is { IsVisible: true } ? _formLedgerWindow : null,
        ToolDescriptionCatalog.RetryBookKey => _retryBookWindow is { IsVisible: true } ? _retryBookWindow : null,
        ToolDescriptionCatalog.SubmitBoardKey => _submitBoardWindow is { IsVisible: true } ? _submitBoardWindow : null,
        CommandPaletteKeys.AgentApp => _agentWindow is { IsVisible: true } ? _agentWindow : null,
        CommandPaletteKeys.RosterLibraryApp =>
            _rosterLibraryWindow is { IsVisible: true } ? _rosterLibraryWindow : null,
        CommandPaletteKeys.ClassroomLinkApp =>
            _classroomLinkWindow is { IsVisible: true } ? _classroomLinkWindow : null,
        _ => null,
    };

    // ----------------------------- 键盘 / 拖放 -----------------------------

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        // 从侧栏重开引导时搜索框可能仍持有焦点；不拦住的话 Enter 会在遮罩背后打开抽屉。
        if (ViewModel.Oobe.IsOpen) return;

        if (e.Key != Key.Enter) return;

        // 搜索框回车 = 打开第一个命中工具，而不是把按键吞掉什么也不做。
        var first = ViewModel.VisibleImageTools.FirstOrDefault()
                    ?? ViewModel.VisibleFileTools.FirstOrDefault()
                    ?? ViewModel.VisibleTeachTools.FirstOrDefault();
        if (first is not null)
        {
            var wasOpen = ViewModel.IsPanelOpen;
            ViewModel.OpenTool(first);
            _ = ShowPanelAsync(wasOpen);
        }

        e.Handled = true;
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        // 引导打开时键盘全部交给遮罩：OnKeyDown 末尾会无条件消费 Escape，
        // 不早退的话遮罩自己的 Esc 处理永远轮不到（这是仓库里既有的行为，不是猜测）。
        if (ViewModel.Oobe.IsOpen) return;

        var control = (e.KeyModifiers & KeyModifiers.Control) != 0 || (e.KeyModifiers & KeyModifiers.Meta) != 0;
        if (control && e.Key == Key.K)
        {
            // Ctrl+K 打开的是居中命令面板（搜索框仍在原处照常过滤工具卡片）。
            ToggleCommandPalette();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            // 面板开着时 Esc 先关面板：它是最上层的浮层，不能让 Esc 顺带把底下的抽屉也关了。
            if (_commandPalette is { IsOpen: true } palette)
            {
                palette.Close();
                e.Handled = true;
                return;
            }

            if (ViewModel.IsPrivacyPopoverOpen) ViewModel.IsPrivacyPopoverOpen = false;
            else if (ViewModel.IsPanelOpen) await HidePanelAsync();
            else if (SearchBox.IsFocused || !string.IsNullOrEmpty(ViewModel.SearchText)) SearchBox.Text = string.Empty;
            e.Handled = true;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (ViewModel.Oobe.IsOpen)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var hasFiles = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = hasFiles && ViewModel.IsToolPanelOpen
            ? DragDropEffects.Copy
            : DragDropEffects.None;

        if (hasFiles && !ViewModel.IsToolPanelOpen && ViewModel.StatusText != NoPanelDragHint)
            ViewModel.SetStatus(NoPanelDragHint);
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        // 引导期间拖进来的文件既不能挂到工具上，也不该在状态栏留提示。
        if (ViewModel.Oobe.IsOpen) return;

        if (!ViewModel.IsToolPanelOpen || ViewModel.SelectedTool is null)
        {
            if (e.DataTransfer.Contains(DataFormat.File)) ViewModel.SetStatus(NoPanelDragHint);
            return;
        }

        var files = e.DataTransfer.TryGetFiles();
        if (files is null) return;

        var paths = files.Select(GetLocalPath).Where(path => !string.IsNullOrEmpty(path)).Cast<string>().ToList();
        if (paths.Count == 0) return;

        var tool = ViewModel.SelectedTool;
        if (tool.IsCertificateBatch)
        {
            if (tool.IsBusy) return;
            var draft = tool.Certificate!;
            var (applied, error) = await draft.AssignPathsAsync(paths);
            if (ViewModel.SelectedTool == tool && ViewModel.IsToolPanelOpen && (applied || error is not null))
                ViewModel.SetStatus(error ?? draft.StatusText, !applied);
            return;
        }
        if (tool.IsExcelClassSplit)
        {
            SelectExcelClassSplitInput(tool, paths);
            return;
        }

        if (tool.IsMultiFile) tool.AddFiles(paths);
        else
        {
            tool.ReplaceFiles(paths.Take(1));
            // 多文件拖到单文件工具上时不能静默丢掉其余的：
            // 老师以为 30 张都转好了，其实只处理了第一张（审计 P2-25）。
            if (paths.Count > 1)
                ViewModel.SetStatus($"{tool.Name} · 一次只能处理一个文件，已取第一个：{Path.GetFileName(paths[0])}", true);
            else
                ViewModel.SetStatus($"{tool.Name} · 已选择 {tool.Files.Count} 个文件");
            return;
        }

        ViewModel.SetStatus($"{tool.Name} · 已选择 {tool.Files.Count} 个文件");
    }

    private void SelectExcelClassSplitInput(ToolItemViewModel tool, IReadOnlyList<string> paths)
    {
        if (tool.TrySelectExcelClassSplitInput(paths))
            ViewModel.SetStatus($"{tool.Name} · 已选择 {tool.FileSummary}");
        else
            ViewModel.SetStatus("请选择一份 .xlsx 或 .xls 工作簿。", true);
    }

    private static string? GetLocalPath(IStorageItem? item)
    {
        if (item is null) return null;

        var path = item.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            if (item.Path.IsAbsoluteUri && item.Path.IsFile)
                path = item.Path.LocalPath;
            else if (item.Path.IsAbsoluteUri)
                path = Uri.UnescapeDataString(item.Path.AbsolutePath);
            else
                path = item.Path.ToString();
        }

        return path?.Normalize(System.Text.NormalizationForm.FormC);
    }
}
