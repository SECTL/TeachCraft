using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TeachCraft.App.Cloud;
using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ControlCenter;
using TeachCraft.App.Controls;
using TeachCraft.App.GlobalSummon;
using TeachCraft.App.Output;
using TeachCraft.App.Security;
using TeachCraft.App.ViewModels;
using TeachCraft.App.Views;
using TeachCraft.Core.Cloud;
using TeachCraft.Core.Control;
using TeachCraft.Core.Oobe;
using TeachCraft.Core.Security;
using TeachCraft.Core.Updating;
using Homework.App.Cloud;
using Homework.Core.Roster;
using SeatGrid.App.Cloud;
using SeatGrid.Core.Cloud;
using TeachCraft.Shared;

namespace TeachCraft.App;

public partial class App : Application
{
    private SingleInstanceGuard? _singleInstance;

    /// <summary>
    /// 释放单实例锁。更新安装前必须调用，否则重启的新进程会被自己的锁挡住。
    /// 等待线程一并停掉：本进程马上退出，不再需要唤回，也避免重启后的新进程
    /// 在这两三秒窗口里把信号发进一个正在关闭的实例。
    /// </summary>
    private void ReleaseSingleInstance()
    {
        try
        {
            SingleInstanceSignal.Reset();
        }
        catch (Exception)
        {
            // 停不下来也无所谓：后台线程随进程消亡，不影响安装。
        }
        try
        {
            _singleInstance?.Release();
            _singleInstance = null;
        }
        catch (Exception)
        {
            // 释放失败不该拦住退出。
        }
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // --check-update 必须早于窗口与 ViewModel 创建：
            // 一旦走正常启动路径，状态存储可能已经在构造期落盘，「无副作用」就无从保证。
            // 这条路径也不弹窗、不抢单实例锁，退出码是唯一契约。
            if (RunCheckUpdateIfRequested(desktop))
                return;

            // 单实例守卫：更新时「关闭 → 安装 → 重启」若与旧实例并存，
            // 两个进程会抢同一个二进制文件。走查参数不参与，否则会和自动化打架。
            // 第二实例退出前还会发唤醒信号（SingleInstanceSignal）：互斥锁只保证
            // 不弹第二个窗口，但老师点任务栏图标时窗口毫无反应、看起来像程序坏了——
            // 首实例收到信号后把主窗口激活置前（审计 P2-25）。
            var args = desktop.Args ?? Array.Empty<string>();
            var isWalkthrough = args.Any(a => a.StartsWith("--", StringComparison.Ordinal));

            // 走查专用：--motion-reduce 在进入任何窗口构造之前把 MotionPreference 钉成「减弱动效」，
            // 使 WindowMotion.Attach 与各助手在真实走查窗口里走 0ms 落位分支（截图 / 状态串取证）。
            // 必须在 MainWindow 创建之前生效；走查进程结束即恢复探测，不写任何状态文件。
            if (args.Contains("--motion-reduce"))
                ApplyReducedMotionForWalkthrough();

            if (!isWalkthrough)
            {
                _singleInstance = new SingleInstanceGuard(@"Local\TeachCraft.App");
                if (!_singleInstance.TryAcquire())
                {
                    // 已有实例在跑：发信号唤回它的主窗口，然后直接退出，不再开第二个窗口。
                    SingleInstanceSignal.SignalFirstInstance();
                    Environment.Exit(0);
                    return;
                }

                // 首实例注册等待线程。回调必须 Post 回 UI 线程——等待线程碰不了 Avalonia。
                // 信号在窗口尚未创建的极端时序下也不会丢：命名事件留在内核里，
                // Post 执行时 MainWindow 早已赋值。
                SingleInstanceSignal.StartListener(() =>
                    Dispatcher.UIThread.Post(() => desktop.MainWindow?.Activate()));
            }

            // 首次引导：走查参数默认抑制，但 --oobe 与 --oobe-* 自己例外
            // （只写精确匹配 --oobe 会让 --oobe-shot 截到一张没有遮罩的图）。
            // --oobe-reset 不算——它只删状态、不开窗口。
            // 「强制打开遮罩」只认 --oobe 与真正要取证的通道；
            // --oobe-metrics 与 --oobe-reset 不在其中——前者要如实反映「按状态该不该弹」，
            // 后者只删状态。否则前缀匹配会把它们也算成强制，判定就永远测不出来。
            var forceOobe = args.Contains("--oobe") ||
                args.Contains("--oobe-shot") ||
                args.Contains("--oobe-keys") ||
                args.Contains("--oobe-motion") ||
                args.Contains("--oobe-interact");
            var showOobe = forceOobe || !isWalkthrough;

            // 走查路径一律注入空存储：否则在 --oobe-shot 里按一次 Esc
            // 就会把 Skipped 写进开发者真实的 %LOCALAPPDATA%。
            // 走查一律注入空存储，**除了** --oobe-metrics：那条通道的用途正是验证「按真实状态该不该弹」，
            // 用空存储会让它永远读到「首次运行」。它只读不写，且 --oobe 仍会强制覆盖判定。
            // --oobe-metrics 尊重启动判定；--oobe-shot / --oobe-keys 等仍强制打开（它们要取证界面本身）。
        var readsRealState = args.Contains("--oobe-metrics") && !forceOobe && !args.Contains("--oobe-shot");
            var oobeStore = isWalkthrough && !readsRealState
                ? (IOobeStateStore)new NoopOobeStateStore()
                : new OobeStateStore();

            // oobeOverride 按四种组合取值（调研 P1-6：此前正常启动误传 showOobe=true，
            // 引导每次启动都强制弹出，OobeStateStore 记的「已结束」形同虚设）：
            //   --oobe-metrics → null：判定权交回 MainViewModel，按真实状态决定该不该弹；
            //   普通走查（--shot 家族等）→ showOobe（此处为 false）：截图不带遮罩；
            //   强制通道（--oobe / --oobe-shot 等）→ showOobe（此处为 true）：取证界面本身；
            //   正常启动 → null：由 OobeStateStore 的状态决定，只弹一次，结束过就不再打扰。
            var oobeOverride = readsRealState ? (bool?)null : (isWalkthrough ? showOobe : (bool?)null);
            var cloudRuntime = CloudWiring.Create(
                isWalkthrough, SectlPlatformDefaults.ClientId, SectlPlatformDefaults.RedirectUri, handler: null);
            var controlRuntime = ControlWiring.Create(
                isWalkthrough, BuildIdentity.Current(typeof(MainViewModel)).Describe());
            var securityRuntime = SecurityWiring.Create(isWalkthrough);
            IPendingChangelogStore pendingChangelogStore = isWalkthrough
                ? new NoopPendingChangelogStore()
                : new PendingChangelogStore();
            var viewModel = new MainViewModel(
                oobeStateStore: oobeStore, showOobe: oobeOverride, cloudRuntime: cloudRuntime,
                pendingChangelogStore: pendingChangelogStore, controlRuntime: controlRuntime,
                workBuddyIntegrator: isWalkthrough
                    ? new TeachCraft.Core.Integrations.WorkBuddyIntegrator(
                        launcher: new TeachCraft.Core.Integrations.NoopWorkBuddyLauncher())
                    : null,
                securityRuntime: securityRuntime);
            var window = new MainWindow { DataContext = viewModel };
            desktop.MainWindow = window;

            // 应用级窗口协调器：内嵌面板与全局唤起框共用同一批真实入口与同一份最近使用记录。
            ICommandPaletteUsageStore paletteUsageStore = isWalkthrough
                ? new InMemoryCommandPaletteUsageStore()
                : new CommandPaletteUsageFileStore();
            var coordinator = new AppWindowCoordinator(window, viewModel, paletteUsageStore);
            window.AttachCommandPaletteCoordinator(coordinator);

            // 全局唤起：默认关闭，热键只在知微进程还活着时存在；
            // 走查通道一律不注册系统热键、不写本机设置。
            IGlobalSummonSettingsStore summonSettingsStore = isWalkthrough
                ? new InMemoryGlobalSummonSettingsStore()
                : new FileGlobalSummonSettingsStore();
            var summonController = new GlobalSummonController(
                GlobalShortcutServiceFactory.Create(isWalkthrough),
                summonSettingsStore,
                new MainWindowGlobalSummonGuardSource(window, viewModel, securityRuntime.Service),
                GlobalSummonFocusTrackerFactory.Create());
            var summonViewModel = new GlobalSummonViewModel(
                new CommandPaletteIndex(CommandPaletteProviders.CreateDefault(), coordinator),
                coordinator,
                paletteUsageStore);
            var summonWindow = new GlobalSummonWindow(summonViewModel);

            summonViewModel.Closed += (_, e) => summonController.NotifyClosed(e.CommandTookFocus);
            summonController.ShortcutPressed += (_, _) =>
                Dispatcher.UIThread.Post(() => summonController.RequestSummon());
            summonController.SummonRequested += (_, request) =>
                Dispatcher.UIThread.Post(() => summonWindow.ShowForSummon(request));

            // 守卫变化（进入只读锁定 / 打开引导 / 弹出隐私浮层）时，已经开着的悬浮框必须立刻让位。
            void OnSummonGuardChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName is not (nameof(OobeViewModel.IsOpen)
                    or nameof(SecurityViewModel.IsLocked)
                    or nameof(MainViewModel.IsPrivacyPopoverOpen)))
                    return;
                if (!summonViewModel.IsOpen) return;
                Dispatcher.UIThread.Post(() => summonViewModel.Close(commandTookFocus: false));
            }

            viewModel.Oobe.PropertyChanged += OnSummonGuardChanged;
            viewModel.SecurityPanel.PropertyChanged += OnSummonGuardChanged;
            viewModel.PropertyChanged += OnSummonGuardChanged;
            if (securityRuntime.Service is { } summonLockService)
            {
                summonLockService.StateChanged += (_, _) => Dispatcher.UIThread.Post(() =>
                {
                    if (summonViewModel.IsOpen) summonViewModel.Close(commandTookFocus: false);
                });
            }

            window.AttachGlobalSummon(summonController);
            desktop.ShutdownRequested += (_, _) =>
            {
                summonController.Dispose();
                if (summonWindow.IsVisible) summonWindow.Hide();
            };

            // 按设置恢复。注册失败时把原因摆到状态栏：绝不静默降级成「已启用」。
            var summonRestored = summonController.RestoreFromSettings();
            if (summonController.Settings.Enabled && !summonRestored.Succeeded)
                viewModel.SetStatus(summonRestored.Message, true);

            if (!isWalkthrough && securityRuntime.Service is { } lockService)
            {
                var lockCoordinator = new WorkspaceLockCoordinator(desktop, lockService);
                desktop.ShutdownRequested += (_, _) => lockCoordinator.Dispose();
            }

            if (!isWalkthrough)
            {
                viewModel.WorkBuddy.StartActivityWatcher();
                desktop.ShutdownRequested += (_, _) => viewModel.WorkBuddy.StopActivityWatcher();

                var livePipeServer = new Homework.Core.Persistence.NamedPipeHomeworkLiveServer(
                    window.HandleHomeworkLiveRequestAsync);
                livePipeServer.Start();
                desktop.ShutdownRequested += (_, _) =>
                {
                    try { Task.Run(() => livePipeServer.DisposeAsync().AsTask()).Wait(800); }
                    catch (Exception) { }
                };
            }

            if (!isWalkthrough && controlRuntime.Service is { } controlService)
            {
                if (controlRuntime.Snapshot.Enabled)
                    _ = controlService.StartAsync();

                desktop.ShutdownRequested += (_, _) =>
                {
                    try { Task.Run(() => controlService.DisposeAsync().AsTask()).Wait(1500); }
                    catch (Exception) { }
                };
            }

            // 真正启动安装包 / 替换文件只能由 App 层做：它决定何时关窗、何时退出、何时重启。
            // 两条路径都先过同一道「未保存窗口」前置（ConfirmUnsavedBeforeInstall），
            // 确认不通过就不会有任何助手进程被启动（审计 P1-1）。
            viewModel.InstallerRequested += (path, plan) => plan.Action == InstallerAction.ReplacePortable
                ? this.RunPortableReplace(desktop, path, plan, viewModel, pendingChangelogStore)
                : this.RunInstallerAsync(desktop, path, plan, viewModel, pendingChangelogStore);

            // 启动时清掉上次被强杀留下的半截下载（进程被杀时 finally 不会执行）。
            // 这一步不联网、不碰状态文件，失败也不影响启动。
            if (!isWalkthrough)
            {
                try { new UpdateDownloader(SharedHandlers.Default).CleanupStaleParts(); }
                catch (Exception) { /* 清理失败不该拦住启动 */ }

                // 上次被强杀 / 断电留下的输出暂存区：能证明安全的自动清掉，判断不了的只报告。
                // 纯本机文件操作，不联网；走查通道不碰开发者真实的本机状态。
                StartupOutputRecovery.Run(viewModel);

                // 上一次绿色版自替换的结果。失败时用户刚经历「程序关了又开回来还是旧的」，
                // 不说清楚他会以为更新没生效，反复点。
                var portableOutcome = ReportLastPortableReplace(viewModel);

                // 安装包路径的自动重启失败痕迹以前只写不读：程序关了没再回来，
                // 老师不知道安装其实成功了（审计 P3-19）。
                ReportLastRestartFailure(viewModel);

                // 仅在通过应用内更新模块升级成功并进入目标版本后展示一次更新日志；
                // 安装失败、取消或外部手动覆盖均不触发，消费即清除标记。
                var currentVersion = BuildIdentity.Current(typeof(MainViewModel)).Version;
                var startupChangelog = UpdateChangelogPlanner.ResolveOnStartup(
                    pendingChangelogStore,
                    currentVersion,
                    portableReplaceFailed: portableOutcome == PortableReplaceOutcome.Failed,
                    EmbeddedChangelogProvider.ReadOrNull());
                if (startupChangelog is not null)
                {
                    viewModel.SetStartupChangelog(startupChangelog);
                    WireStartupChangelog(window, viewModel);
                }
            }

            if (!CaptureGlobalSummonIfRequested(desktop, summonWindow, summonViewModel, summonController) &&
                !CaptureGradeStripIfRequested(desktop) && !CaptureSeatGridIfRequested(desktop) &&
                !CaptureClassBlockIfRequested(desktop) && !CaptureGradeWeaveIfRequested(desktop) &&
                !CaptureGradeWeaveTimetableIfRequested(desktop) &&
                !CaptureGradeWeaveAssignmentIfRequested(desktop) &&
                !CaptureGradeWeaveNewProjectIfRequested(desktop) &&
                !CaptureGradeWeaveConflictIfRequested(desktop) &&
                !CaptureGradeWeaveExportIfRequested(desktop) &&
                !CaptureMeetRosterIfRequested(desktop) &&
                !CaptureSeatGridCloudIfRequested(desktop) &&
                !CaptureFormLedgerIfRequested(desktop) &&
                !CaptureRetryBookIfRequested(desktop) &&
                !CaptureSubmitBoardIfRequested(desktop) &&
                !CaptureRosterLibraryIfRequested(desktop) &&
                !CaptureAgentIfRequested(desktop) &&
                !CaptureAgentOpenIfRequested(desktop, window) &&
                !CaptureAgentSettingsIfRequested(desktop) &&
                !CaptureAgentModelPickerIfRequested(desktop) &&
                !CaptureHomeworkRosterIfRequested(desktop) &&
                !CaptureChangelogIfRequested(desktop) &&
                !RunSliderBenchIfRequested(desktop) &&
                !RunPerfBenchIfRequested(desktop) &&
                !ShowGradeWeaveDemoIfRequested(desktop) &&
                !ShowSeatGridDemoIfRequested(desktop) &&
                !CaptureSettingsIfRequested(desktop, window))
                CaptureIfRequested(desktop, window);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>设计走查：打开「时序」并导入指定总表后截图。</summary>
    private static bool CaptureClassBlockIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--classblock-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];
        var master = index + 2 < args.Length ? args[index + 2] : null;
        var className = index + 3 < args.Length ? args[index + 3] : null;

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(500);
                var window = new ClassBlock.App.ClassBlockWindow();
                window.Show();

                if (master is not null)
                {
                    await window.LoadMasterAsync(master);
                    if (className is not null) await window.SelectClassAsync(className);
                    await Task.Delay(400);
                }

                await Task.Delay(900);
                window.CaptureTo(target);
                window.Close();
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>
    /// 设计走查：打开「制式」并按可选的模板与合成名单渲染，输出截图与状态串。
    /// 走查一律注入内存工作区——一次截图也不能写进开发者本机的 %LOCALAPPDATA%。
    /// </summary>
    private static bool CaptureFormLedgerIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--formledger-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        var widthIndex = Array.IndexOf(args, "--width");
        var width = widthIndex >= 0 && widthIndex + 1 < args.Length
            && double.TryParse(args[widthIndex + 1], out var parsedWidth)
            ? parsedWidth : 1440;
        var heightIndex = Array.IndexOf(args, "--height");
        var height = heightIndex >= 0 && heightIndex + 1 < args.Length
            && double.TryParse(args[heightIndex + 1], out var parsedHeight)
            ? parsedHeight : 920;
        var templateIndex = Array.IndexOf(args, "--formledger-template");
        var templateId = templateIndex >= 0 && templateIndex + 1 < args.Length ? args[templateIndex + 1] : null;
        var withDemoRoster = args.Contains("--formledger-demo");

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                var viewModel = new FormLedger.App.FormLedgerViewModel(
                    new FormLedger.Core.Persistence.InMemoryFormWorkspaceStore());
                var window = new FormLedger.App.FormLedgerWindow(viewModel) { Width = width, Height = height };
                window.Show();
                await Task.Delay(300);

                if (withDemoRoster)
                {
                    // 合成班级与姓名（FormLedgerDemo），不含任何真实学生信息。
                    viewModel.ApplyRoster(new FormLedger.Core.Roster.FormRosterImportResult(
                        FormLedger.App.FormLedgerDemo.CreateRoster(), Array.Empty<string>()));
                }

                if (FormLedger.Core.Templates.FormTemplateCatalog.Find(templateId) is { } template)
                    viewModel.SelectedTemplate = template;

                // --formledger-span <n>：指定展开列数，用来给「宽表按列拆页」取证。
                var spanIndex = Array.IndexOf(args, "--formledger-span");
                if (spanIndex >= 0 && spanIndex + 1 < args.Length
                    && int.TryParse(args[spanIndex + 1], out var spanCount))
                    viewModel.SpanCount = spanCount;

                // 预览由窗口的防抖定时器出图：等它跑完再截，不自己抢着渲染。
                await Task.Delay(900);
                window.UpdateLayout();
                window.CaptureTo(target);
                File.WriteAllText(target + ".state.txt", window.DescribeState());
                window.Close();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });

        return true;
    }

    /// <summary>
    /// 设计走查：打开「温题」并按可选的视图渲染，输出截图与状态串。
    /// 走查一律注入内存错题本存储与合成错题——一次截图也不能写进开发者本机的 %LOCALAPPDATA%。
    /// </summary>
    /// <summary>设计走查：打开「交册 · SubmitBoard」并输出截图（--submitboard-demo 注入合成数据）。</summary>
    private static bool CaptureSubmitBoardIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--submitboard-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        var withDemo = args.Contains("--submitboard-demo");
        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var vm = new SubmitBoard.App.SubmitBoardViewModel();
                if (withDemo) vm.LoadDemoData();
                var window = new SubmitBoard.App.SubmitBoardWindow(vm) { Width = 1360, Height = 880 };
                window.Show();
                await Task.Delay(350);
                window.UpdateLayout();
                using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(
                    new Avalonia.PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height),
                    new Avalonia.Vector(96, 96));
                rtb.Render(window);
                rtb.Save(target);
                window.Close();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                exitCode = 1;
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });
        return true;
    }

    private static bool CaptureRetryBookIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--retrybook-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        var widthIndex = Array.IndexOf(args, "--width");
        var width = widthIndex >= 0 && widthIndex + 1 < args.Length
            && double.TryParse(args[widthIndex + 1], out var parsedWidth)
            ? parsedWidth : 1440;
        var heightIndex = Array.IndexOf(args, "--height");
        var height = heightIndex >= 0 && heightIndex + 1 < args.Length
            && double.TryParse(args[heightIndex + 1], out var parsedHeight)
            ? parsedHeight : 920;
        var viewIndex = Array.IndexOf(args, "--retrybook-view");
        var view = viewIndex >= 0 && viewIndex + 1 < args.Length ? args[viewIndex + 1] : "collect";
        var withDemo = args.Contains("--retrybook-demo");

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                var viewModel = withDemo
                    ? RetryBook.App.RetryBookViewModel.CreateDemo()
                    : new RetryBook.App.RetryBookViewModel(new RetryBook.Core.Persistence.InMemoryRetryBookStore(),
                        homeworkBatches: null, library: null,
                        cropRootDirectory: Path.Combine(Path.GetTempPath(), "TeachCraft", "RetryBook", "shot-" + Guid.NewGuid().ToString("N")));
                // 走查绝不装配联网客户端：注入 Noop 批改设置并置 isWalkthrough。
                var window = new RetryBook.App.RetryBookWindow(
                    viewModel,
                    new Homework.Core.Grading.NoopHomeworkGradingSettingsStore(),
                    isWalkthrough: true)
                { Width = width, Height = height };
                window.Show();
                await Task.Delay(300);

                var withAgent = args.Contains("--retrybook-agent");
                if (withAgent)
                {
                    var agentWindow = window.OpenAgentWindow();
                    await Task.Delay(700);
                    agentWindow.UpdateLayout();
                    agentWindow.CaptureTo(target);
                    File.WriteAllText(target + ".state.txt",
                        $"{agentWindow.DescribeState()}; {window.DescribeState()}");
                    agentWindow.Close();
                    window.Close();
                    return;
                }

                viewModel.SetView(view);
                if (view == "sheet" && viewModel.SheetSelectedCount > 0)
                {
                    await viewModel.RenderSheetPreviewAsync();
                }
                else if (view == "collect" && viewModel.SourceGroups.Count > 0)
                {
                    viewModel.SelectedSourceGroup = viewModel.SourceGroups[0];
                    await viewModel.LoadSelectedPagePreviewAsync();
                }
                else if (view == "book" && viewModel.VisibleItems.Count > 0)
                {
                    viewModel.SelectedItem = viewModel.VisibleItems[0];
                }

                await Task.Delay(700);
                window.UpdateLayout();
                window.CaptureTo(target);
                File.WriteAllText(target + ".state.txt", window.DescribeState());
                window.Close();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });

        return true;
    }

    /// <summary>
    /// 设计走查：打开本机班级名单库并截图。
    /// 一律注入内存名单库与合成名单，绝不读写开发者本机的 %LOCALAPPDATA%\TeachCraft\Rosters。
    /// </summary>
    private static bool CaptureRosterLibraryIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--roster-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        var widthIndex = Array.IndexOf(args, "--width");
        var width = widthIndex >= 0 && widthIndex + 1 < args.Length
            && double.TryParse(args[widthIndex + 1], out var parsedWidth)
            ? parsedWidth : 1180;
        var heightIndex = Array.IndexOf(args, "--height");
        var height = heightIndex >= 0 && heightIndex + 1 < args.Length
            && double.TryParse(args[heightIndex + 1], out var parsedHeight)
            ? parsedHeight : 760;
        var withDemo = args.Contains("--roster-demo");

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                var store = TeachCraft.Roster.RosterLibrary.UseInMemory();
                if (withDemo)
                {
                    // 合成班级与姓名（八年级1班 40 人），不含任何真实学生信息。
                    var entries = new List<TeachCraft.Roster.RosterEntry>();
                    for (var number = 1; number <= 40; number++)
                    {
                        entries.Add(new TeachCraft.Roster.RosterEntry(
                            $"示例学生{number:00}",
                            number.ToString("D4"),
                            number % 2 == 0 ? "女" : "男"));
                    }

                    var created = store.Create("八年级1班", "八年级1班", entries, "走查注入");
                    if (created.Ok && created.Snapshot is not null)
                    {
                        // 第二版只改一个名字：给版本历史与差异确认取证。
                        var renamed = entries.ToArray();
                        renamed[0] = renamed[0] with { Name = "苏晚晴" };
                        store.Update(created.Snapshot.RosterId, 1, "八年级1班", "八年级1班", renamed, "改了一个名字");
                    }
                }

                var window = new TeachCraft.Roster.App.RosterLibraryWindow(store) { Width = width, Height = height };
                window.Show();
                await Task.Delay(400);

                if (withDemo && window.DataContext is TeachCraft.Roster.App.RosterLibraryViewModel viewModel)
                {
                    viewModel.CompareSelectedWithPrevious();
                }

                window.UpdateLayout();
                window.CaptureTo(target);
                File.WriteAllText(target + ".state.txt", window.DescribeState());
                window.Close();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });

        return true;
    }

    /// <summary>
    /// 设计走查：打开主界面「知微 Agent」本机工作台并截图。
    /// 一律注入内存工作区与合成会话 / 记忆 / 任务，绝不写开发者本机的 %LOCALAPPDATA%。
    /// </summary>
    private static bool CaptureAgentIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--agent-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        var widthIndex = Array.IndexOf(args, "--width");
        var width = widthIndex >= 0 && widthIndex + 1 < args.Length
            && double.TryParse(args[widthIndex + 1], out var parsedWidth)
            ? parsedWidth : 1320;
        var heightIndex = Array.IndexOf(args, "--height");
        var height = heightIndex >= 0 && heightIndex + 1 < args.Length
            && double.TryParse(args[heightIndex + 1], out var parsedHeight)
            ? parsedHeight : 880;
        var withDemo = args.Contains("--agent-demo");
        var withWorkflow = args.Contains("--agent-workflow");
        var withInvalidWorkflow = args.Contains("--agent-workflow-invalid");
        var openedApps = new List<string>();

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                var store = new TeachCraft.Core.Agent.InMemoryAgentWorkspaceStore();
                TeachCraft.Core.Agent.InMemoryAgentModelSettingsStore? demoModelStore = null;
                TeachCraft.Core.Agent.InMemoryAgentSecretStore? demoSecretStore = null;
                TeachCraft.Core.Agent.InMemoryAgentModelHubStore? demoHubStore = null;
                TeachCraft.Core.Agent.InMemoryAgentProfileSecretStore? demoProfileSecrets = null;
                TeachCraft.Core.Agent.IAgentModelClient? demoClient = null;
                var withStreamDemo = args.Contains("--agent-stream-demo");
                var streamGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (args.Contains("--agent-hub-demo") || args.Contains("--agent-flyout") || withStreamDemo)
                {
                    (demoModelStore, demoSecretStore, demoHubStore, demoProfileSecrets) = BuildDemoModelHubStores();
                    demoClient = withStreamDemo
                        ? new DemoStreamingAgentClient(streamGate)
                        : new StubAgentModelClient();
                }

                var viewModel = new TeachCraft.App.Agent.AgentViewModel(
                    store,
                    openApp: key =>
                    {
                        openedApps.Add(key);
                        return null;
                    },
                    modelSettingsStore: demoModelStore,
                    secretStore: demoSecretStore,
                    modelClient: demoClient,
                    modelHubStore: demoHubStore,
                    profileSecretStore: demoProfileSecrets);
                var window = new TeachCraft.App.Agent.AgentWindow(viewModel) { Width = width, Height = height };
                window.Show();
                await Task.Delay(300);

                if (withDemo)
                {
                    // 合成内容：只用于走查与测试，不含任何真实师生信息。
                    viewModel.NewMemoryText = "周三下午不排公开课";
                    viewModel.NewMemoryTagsText = "安排, 课表";
                    viewModel.NewMemoryPinned = true;
                    viewModel.AddMemory();

                    viewModel.NewMemoryText = "成绩条导出前先核对考试名称";
                    viewModel.NewMemoryTagsText = "分晓";
                    viewModel.AddMemory();

                    viewModel.NewTaskText = "整理八年级月考成绩";
                    viewModel.AddTask();
                    viewModel.NewTaskText = "打印下周座位表";
                    viewModel.AddTask();

                    // 先铺好记忆与任务，再重开一轮会话，让问候语里的数字与画面一致。
                    viewModel.ClearActiveSession();

                    viewModel.Input = "/记住 期末前把作业归档按班级分开 #辑册";
                    viewModel.Send();
                    viewModel.Input = "/总结";
                    viewModel.Send();
                }

                // 流程走查：一条已运行（带运行状态与撤销入口），一条校验不过（预览如实标红、不会执行）。
                if (withWorkflow || withInvalidWorkflow)
                {
                    viewModel.Input = "/流程 新建 备课收尾：记住 期末归档要求 → 新建任务 打印座位表 → 打开 归位 → 完成 座位表";
                    viewModel.Send();
                    viewModel.Input = "/流程 新建 周一晨会：新建任务 打印本周课表 → 打开 时序";
                    viewModel.Send();

                    if (withWorkflow)
                    {
                        viewModel.Input = "/流程 运行 备课收尾";
                        viewModel.Send();
                    }
                    else
                    {
                        viewModel.Input = "/流程 新建 缺一步：记住 归档要求 → 打开 归位 → 完成 不存在的任务";
                        viewModel.Send();
                        viewModel.Input = "/流程 运行 缺一步";
                        viewModel.Send();
                    }

                    var rowToExpand = withInvalidWorkflow
                        ? viewModel.Workflows.FirstOrDefault(row => row.Name == "缺一步")
                        : viewModel.Workflows.FirstOrDefault();
                    if (rowToExpand is not null) viewModel.ToggleWorkflowPreview(rowToExpand);
                }

                if (args.Contains("--agent-composer"))
                    viewModel.ToggleMemoryComposer();
                if (args.Contains("--agent-rename"))
                    viewModel.BeginRenameSession();

                var memorySearchIndex = Array.IndexOf(args, "--agent-memory-search");
                if (memorySearchIndex >= 0 && memorySearchIndex + 1 < args.Length)
                    viewModel.MemorySearch = args[memorySearchIndex + 1];

                var tabIndex = Array.IndexOf(args, "--agent-tab");
                if (tabIndex >= 0 && tabIndex + 1 < args.Length)
                {
                    var tab = args[tabIndex + 1].ToLowerInvariant() switch
                    {
                        "tasks" => TeachCraft.App.Agent.AgentInspectorTab.Tasks,
                        "workflows" => TeachCraft.App.Agent.AgentInspectorTab.Workflows,
                        _ => TeachCraft.App.Agent.AgentInspectorTab.Memories,
                    };
                    viewModel.SelectInspectorTab(tab);
                }

                if (args.Contains("--agent-no-sidebar"))
                    viewModel.IsSidebarOpen = false;
                if (args.Contains("--agent-no-inspector"))
                    viewModel.IsInspectorOpen = false;

                if (args.Contains("--agent-flyout"))
                {
                    await Task.Delay(300);
                    var hoverFlyout = args.Contains("--agent-flyout-hover");
                    window.OpenModelSwitcherFlyoutForAudit(hoverFirstModel: hoverFlyout);
                    await Task.Delay(400);
                    window.CaptureFlyoutTo(target + ".flyout.png");
                }

                if (withStreamDemo)
                {
                    // 1) 建一个归档历史会话，演示左栏会话切换/归档/已归档恢复抽屉；
                    viewModel.Input = "/记住 上学期物理实验器材清点表";
                    viewModel.Send();
                    var archivedTarget = viewModel.Sessions[0];
                    viewModel.ArchiveSession(archivedTarget);

                    // 2) 第一条带多步工具调用的完成消息（展开一条工具入参/回执，展示工具详细显示）；
                    viewModel.Input = "帮我记住周三下午教研会，并建两项准备任务";
                    await viewModel.SendAsync();
                    if (viewModel.Turns.LastOrDefault() is { HasThinkingSteps: true } finishedTurn)
                    {
                        finishedTurn.IsThinkingExpanded = true;
                        var firstTool = finishedTurn.ThinkingSteps.FirstOrDefault(s => s.IsTool);
                        firstTool?.ToggleDetails();
                    }
                    await Task.Delay(350);

                    // 3) 发起第二条正在流式渐变输出的对话，截下流式正文渐现尾迹与呼吸状态点。
                    viewModel.Input = "再整理一下接下来的教务准备节奏";
                    var pending = viewModel.SendAsync();
                    await Task.Delay(550);
                    window.UpdateLayout();
                    window.ScrollConversationToEndForAudit();
                    await Task.Delay(150);
                    window.UpdateLayout();
                    window.CaptureTo(target);
                    File.WriteAllText(
                        target + ".state.txt",
                        $"{window.DescribeState()}; isBusy={viewModel.IsBusy}; archived={viewModel.ArchivedCount}; opened=[{string.Join(",", openedApps)}]");
                    streamGate.TrySetResult();
                    await pending;
                    window.Close();
                    return;
                }

                await Task.Delay(700);
                window.UpdateLayout();
                window.CaptureTo(target);
                File.WriteAllText(
                    target + ".state.txt",
                    $"{window.DescribeState()}; opened=[{string.Join(",", openedApps)}]");
                if (args.Contains("--agent-interact"))
                    File.WriteAllText(target + ".interact.txt", window.RunInteractionProbe());
                window.Close();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });

        return true;
    }

    private static (
        TeachCraft.Core.Agent.InMemoryAgentModelSettingsStore ModelSettings,
        TeachCraft.Core.Agent.InMemoryAgentSecretStore SecretStore,
        TeachCraft.Core.Agent.InMemoryAgentModelHubStore HubStore,
        TeachCraft.Core.Agent.InMemoryAgentProfileSecretStore ProfileSecrets)
        BuildDemoModelHubStores(bool shareAppSummaries = false)
    {
        var now = DateTimeOffset.UtcNow;
        var deepSeek = new TeachCraft.Core.Agent.AgentProviderProfile(
            Id: Guid.NewGuid(),
            Name: "DeepSeek",
            PresetKey: "deepseek",
            BaseUrl: "https://api.deepseek.invalid/v1",
            Models:
            [
                new TeachCraft.Core.Agent.AgentConfiguredModel("deepseek-chat", Note: "主力对话模型", ReasoningEffort: "medium", ContextLengthTokens: 256_000),
                new TeachCraft.Core.Agent.AgentConfiguredModel("deepseek-reasoner", Note: "复杂排课推理", ReasoningEffort: "high", ContextLengthTokens: 512_000),
                new TeachCraft.Core.Agent.AgentConfiguredModel("deepseek-coder", Note: "子代理轻量并行", ReasoningEffort: "low", ContextLengthTokens: 128_000),
            ],
            ActiveModel: "deepseek-chat",
            SubagentModel: "deepseek-coder",
            TimeoutSeconds: 60,
            UpdatedAt: now).Normalized();

        var openAi = new TeachCraft.Core.Agent.AgentProviderProfile(
            Id: Guid.NewGuid(),
            Name: "OpenAI 兼容网关",
            PresetKey: "openai",
            BaseUrl: "https://gateway.teachcraft.invalid/v1",
            Models:
            [
                new TeachCraft.Core.Agent.AgentConfiguredModel("gpt-4o", Note: "通用主力"),
                new TeachCraft.Core.Agent.AgentConfiguredModel("gpt-4o-mini", Note: "子代理低延迟"),
            ],
            ActiveModel: "gpt-4o",
            SubagentModel: "gpt-4o-mini",
            TimeoutSeconds: 60,
            UpdatedAt: now).Normalized();

        var ollama = new TeachCraft.Core.Agent.AgentProviderProfile(
            Id: Guid.NewGuid(),
            Name: "Ollama 本机模型",
            PresetKey: "ollama",
            BaseUrl: "http://127.0.0.1:11434/v1",
            Models:
            [
                new TeachCraft.Core.Agent.AgentConfiguredModel("qwen2.5:14b", Note: "本机主力"),
                new TeachCraft.Core.Agent.AgentConfiguredModel("qwen2.5:7b", Note: "本机子代理"),
            ],
            ActiveModel: "qwen2.5:14b",
            SubagentModel: string.Empty,
            TimeoutSeconds: 90,
            UpdatedAt: now).Normalized();

        var hub = new TeachCraft.Core.Agent.AgentModelHubConfig(
            TeachCraft.Core.Agent.AgentModelHubConfig.CurrentSchemaVersion,
            Enabled: true,
            SendContext: true,
            ActiveProfileId: deepSeek.Id,
            Profiles: [deepSeek, openAi, ollama],
            SubagentConcurrencyLimit: 4,
            ContextTurnLimit: 12,
            Temperature: 0.35,
            SystemPromptAppendix: "面向中国中小学教师日常教务场景，先给出步骤结论再说明依据。",
            ShareAppSummaries: shareAppSummaries);

        var secrets = new TeachCraft.Core.Agent.InMemoryAgentProfileSecretStore();
        secrets.Save(deepSeek.Id, "demo-ds-key-01");
        secrets.Save(openAi.Id, "demo-oa-key-02");

        return (
            new TeachCraft.Core.Agent.InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new TeachCraft.Core.Agent.InMemoryAgentSecretStore("demo-ds-key-01"),
            new TeachCraft.Core.Agent.InMemoryAgentModelHubStore(hub),
            secrets);
    }

    /// <summary>
    /// 设计走查：从主窗口走一次真实入口 `EnsureAgentWindowOpen`，证明磁贴接线可用。
    /// 注入内存工作区，不写开发者本机。
    /// </summary>
    private static bool CaptureAgentOpenIfRequested(
        IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--agent-open-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await Task.Delay(700);

                var viewModel = new TeachCraft.App.Agent.AgentViewModel(
                    new TeachCraft.Core.Agent.InMemoryAgentWorkspaceStore());
                var agentWindow = window.EnsureAgentWindowOpen(viewModel);
                agentWindow.Width = 1320;
                agentWindow.Height = 880;

                await Task.Delay(700);
                agentWindow.UpdateLayout();
                agentWindow.CaptureTo(target);
                File.WriteAllText(target + ".state.txt", agentWindow.DescribeState());
                agentWindow.Close();
                window.Close();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });

        return true;
    }

    /// <summary>
    /// 设计走查：打开「知微 Agent」设置对话框并截图。
    /// 一律注入内存工作区、内存模型设置、内存密钥与假模型客户端——不碰开发者本机的
    /// %LOCALAPPDATA%，也不发起任何网络请求。状态行只写布尔值与超时数字，绝不包含密钥本身。
    /// </summary>
    private static bool CaptureAgentSettingsIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--agent-settings-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        var workflowsPage = args.Contains("--agent-settings-workflows");

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await Task.Delay(400);

                // 合成配置与合成密钥：只用于走查与截图，不含任何真实密钥。
                TeachCraft.App.Agent.AgentViewModel viewModel;
                if (args.Contains("--agent-settings-demo"))
                {
                    var (modelStore, secretStore, hubStore, profileSecrets) =
                        BuildDemoModelHubStores(shareAppSummaries: args.Contains("--agent-settings-share-summaries"));
                    viewModel = new TeachCraft.App.Agent.AgentViewModel(
                        new TeachCraft.Core.Agent.InMemoryAgentWorkspaceStore(),
                        null,
                        null,
                        modelStore,
                        secretStore,
                        new StubAgentModelClient(),
                        hubStore,
                        profileSecrets);
                }
                else
                {
                    var modelSettings = new TeachCraft.Core.Agent.InMemoryAgentModelSettingsStore(
                        new TeachCraft.Core.Agent.AgentModelSettings(
                            Enabled: true,
                            BaseUrl: "https://demo.teachcraft.invalid/v1",
                            Model: "demo-model",
                            SendContext: true,
                            TimeoutSeconds: TeachCraft.Core.Agent.AgentModelSettings.DefaultTimeoutSeconds));
                    viewModel = new TeachCraft.App.Agent.AgentViewModel(
                        new TeachCraft.Core.Agent.InMemoryAgentWorkspaceStore(),
                        null,
                        null,
                        modelSettings,
                        new TeachCraft.Core.Agent.InMemoryAgentSecretStore("demo-key-ab12"),
                        new StubAgentModelClient());
                }

                var agentWindow = new TeachCraft.App.Agent.AgentWindow(viewModel) { Width = 1320, Height = 880 };
                agentWindow.Show();
                await Task.Delay(500);

                if (workflowsPage)
                {
                    viewModel.Input = "/流程 新建 备课收尾：记住 期末归档要求 → 新建任务 打印座位表 → 打开 归位 → 完成 座位表";
                    viewModel.Send();
                    viewModel.EditWorkflow(viewModel.Workflows[0]);
                }

                var dialog = new TeachCraft.App.Agent.AgentSettingsWindow(
                    viewModel,
                    workflowsPage
                        ? TeachCraft.App.Agent.AgentSettingsPage.Workflows
                        : TeachCraft.App.Agent.AgentSettingsPage.Model);
                _ = dialog.ShowDialog(agentWindow);
                await Task.Delay(700);

                // 走查流程页的空态：先开编辑器再「取消编辑」，验证编辑器与空态互斥、不重叠。
                if (workflowsPage && args.Contains("--agent-settings-workflows-empty"))
                {
                    viewModel.CancelWorkflowEdit();
                    await Task.Delay(700);
                }

                if (args.Contains("--agent-settings-scroll"))
                {
                    dialog.ScrollModelDetailToEndForAudit();
                    await Task.Delay(250);
                }
                dialog.UpdateLayout();
                dialog.CaptureTo(target);
                File.WriteAllText(
                    target + ".state.txt",
                    $"{agentWindow.DescribeState()} | {dialog.DescribeState()}");
                dialog.Close();
                agentWindow.Close();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });

        return true;
    }

    /// <summary>走查用假模型客户端：不构造任何请求、不联网，固定回一句可读答复（不含密钥）。</summary>
    private sealed class StubAgentModelClient : TeachCraft.Core.Agent.IAgentModelClient
    {
        public Task<TeachCraft.Core.Agent.AgentChatResult> CompleteAsync(
            TeachCraft.Core.Agent.AgentChatRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(TeachCraft.Core.Agent.AgentChatResult.Ok("连接正常"));

        /// <summary>走查用合成模型列表：与 CC Switch 参考截图同款形状，不联网。</summary>
        public Task<TeachCraft.Core.Agent.AgentModelListResult> ListModelsAsync(
            TeachCraft.Core.Agent.AgentModelListRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(TeachCraft.Core.Agent.AgentModelListResult.Ok(
            [
                "cn:balanced-model", "cn:deep-model", "cn:deepseek-v4-pro", "cn:deepseek-v4.1-flash",
                "cn:fast-model", "cn:glm-5.2", "cn:glm-5.3", "cn:glm-5.3-flash", "cn:glm-5.4",
                "global:glm-5.3-flash", "global:hy4flash-free", "global:deepseek-v4.1-flash", "global:minimax-m4",
                "gpt-4o", "gpt-4o-mini", "qwen2.5:14b", "qwen2.5:7b", "deepseek-chat", "deepseek-reasoner", "deepseek-coder",
            ]));
    }

    /// <summary>
    /// 设计走查：「获取模型列表」后的「选择模型」弹窗截图。
    /// 注入合成的可用模型与已选模型（与 CC Switch 参考图同形），不联网、不写本机。
    /// </summary>
    private static bool CaptureAgentModelPickerIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--agent-model-picker-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await Task.Delay(300);

                var available = new[]
                {
                    "cn:balanced-model", "cn:deep-model", "cn:deepseek-v4-pro", "cn:deepseek-v4.1-flash",
                    "cn:fast-model", "cn:glm-5.2", "cn:glm-5.3", "cn:glm-5.3-flash", "cn:glm-5.4",
                    "global:glm-5.3-flash", "global:hy4flash-free", "global:deepseek-v4.1-flash", "global:minimax-m4",
                };
                var selected = new[]
                {
                    "cn:deepseek-v4.1-flash", "cn:glm-5.3-flash", "global:glm-5.3-flash",
                    "global:hy4flash-free", "global:deepseek-v4.1-flash", "global:minimax-m4",
                };

                var pickerVm = new TeachCraft.App.Agent.AgentModelPickerViewModel(available, selected);
                if (args.Contains("--agent-model-picker-search"))
                    pickerVm.SearchText = "glm";
                if (args.Contains("--agent-model-picker-only-selected"))
                    pickerVm.OnlySelected = true;

                var picker = new TeachCraft.App.Agent.AgentModelPickerWindow(
                    pickerVm,
                    _ => Task.FromResult(TeachCraft.Core.Agent.AgentModelListResult.Ok(available)))
                {
                    Width = 560,
                    Height = 620,
                };
                picker.Show();
                await Task.Delay(500);
                picker.UpdateLayout();
                picker.CaptureTo(target);
                File.WriteAllText(target + ".state.txt", picker.DescribeState());
                picker.Close();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });

        return true;
    }

    /// <summary>走查用合成流式+工具调用客户端：不联网，演示工具卡片细节与流式渐变尾迹。</summary>
    private sealed class DemoStreamingAgentClient(TaskCompletionSource streamGate)
        : TeachCraft.Core.Agent.IAgentModelClient
    {
        private int _step;

        public Task<TeachCraft.Core.Agent.AgentChatResult> CompleteAsync(
            TeachCraft.Core.Agent.AgentChatRequest request,
            CancellationToken cancellationToken = default)
            => StreamCompleteAsync(request, null, cancellationToken);

        public async Task<TeachCraft.Core.Agent.AgentChatResult> StreamCompleteAsync(
            TeachCraft.Core.Agent.AgentChatRequest request,
            Action<TeachCraft.Core.Agent.AgentStreamDelta>? onDelta = null,
            CancellationToken cancellationToken = default)
        {
            var step = Interlocked.Increment(ref _step);
            if (step == 1)
            {
                onDelta?.Invoke(new TeachCraft.Core.Agent.AgentStreamDelta(ReasoningDelta: "正在整理老师提到的周三教研会要求并拆解待办任务…"));
                return TeachCraft.Core.Agent.AgentChatResult.Ok(
                    null,
                    [
                        new TeachCraft.Core.Agent.AgentToolCall("demo_mem_1", "remember", """{"content":"周三下午教研会带上实验分组表","tags":["教研"],"pinned":true}"""),
                        new TeachCraft.Core.Agent.AgentToolCall("demo_task_1", "add_task", """{"titles":["准备教研发言提纲","清点物理实验分组名单"]}"""),
                    ],
                    "正在整理老师提到的周三教研会要求并拆解待办任务…");
            }

            if (step == 2)
            {
                const string reply = "已为你整理好 **周三下午教研会**（常驻记忆）与 2 项待办建议，请点击下方卡片确认写入：";
                onDelta?.Invoke(new TeachCraft.Core.Agent.AgentStreamDelta(TextDelta: reply));
                return TeachCraft.Core.Agent.AgentChatResult.Ok(reply);
            }

            if (step == 3)
            {
                onDelta?.Invoke(new TeachCraft.Core.Agent.AgentStreamDelta(ReasoningDelta: "先读取当前工作台记忆与任务状态…"));
                return TeachCraft.Core.Agent.AgentChatResult.Ok(
                    null,
                    [new TeachCraft.Core.Agent.AgentToolCall("demo_overview_1", "get_workspace_overview", """{"recentTurnLimit":6}""")],
                    "先读取当前工作台记忆与任务状态…");
            }

            var chunks = new[]
            {
                "### 教务准备节奏建议\n\n结合目前的常驻记忆与待办进度，建议按以下顺序推进：\n\n",
                "- **周三教研会**：提前导出 `实验分组表` 与发言提纲；\n",
                "- **课间器材复核**：核对物理分组仪器清单，避免",
            };
            foreach (var c in chunks)
            {
                onDelta?.Invoke(new TeachCraft.Core.Agent.AgentStreamDelta(TextDelta: c));
                await Task.Delay(35, cancellationToken);
            }

            await streamGate.Task.WaitAsync(cancellationToken);
            return TeachCraft.Core.Agent.AgentChatResult.Ok(string.Concat(chunks) + "开会前临时补表。");
        }
    }

    /// <summary>设计走查：打开「织序」窗口并截图。</summary>
    private static bool CaptureGradeWeaveIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--gradeweave-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];
        var source = index + 2 < args.Length && args[index + 2] != "-" ? args[index + 2] : null;
        var stepText = index + 3 < args.Length ? args[index + 3] : null;
        var lockText = index + 4 < args.Length ? args[index + 4] : null;

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(500);
                var window = new GradeWeave.App.GradeWeaveWindow
                {
                    Width = 1440,
                    Height = 920,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };

                window.Show();
                await Task.Delay(400);

                if (!string.IsNullOrWhiteSpace(source))
                {
                    if (!string.Equals(source, "empty", StringComparison.OrdinalIgnoreCase))
                        await window.LoadProjectFromFileAsync(source);
                }
                else
                {
                    window.LoadDemoProject();
                }

                if (int.TryParse(stepText, out var step))
                {
                    window.SetStepForCapture(step);
                    if (step == 5)
                    {
                        await window.GenerateForCaptureAsync();

                        // 走查锁课角标：给当前班级的所有普通课加锁。
                        if (string.Equals(lockText, "lock", StringComparison.OrdinalIgnoreCase) &&
                            window.DataContext is GradeWeave.App.GradeWeaveViewModel viewModel &&
                            viewModel.FilteredClasses.FirstOrDefault() is { } classItem)
                        {
                            viewModel.SetClassLessonsLocked(classItem.Class.Id, locked: true);
                        }
                    }
                }

                // 走查忙碌遮罩标题：按导出入口的真实顺序置忙，确认遮罩写的是这一次的动作。
                if (string.Equals(lockText, "busy", StringComparison.OrdinalIgnoreCase))
                {
                    window.SetStepForCapture(5);
                    await window.ShowBusyOverlayForCaptureAsync("正在导出 Excel 课表…");
                }

                await Task.Delay(900);
                window.UpdateLayout();

                var pixelSize = new PixelSize(
                    (int)Math.Max(1, window.Bounds.Width),
                    (int)Math.Max(1, window.Bounds.Height));
                using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
                bitmap.Render(window);

                using var stream = File.Create(target);
                bitmap.Save(stream, new PngBitmapEncoderOptions());
                // 遮罩状态下窗口拒绝关闭（正在处理中），先收遮罩再关，否则走查会挂在关窗守卫上。
                window.HideBusyOverlayForCapture();
                window.Close();
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>设计走查：打开织序「作息时间表」编辑窗口并截图。</summary>
    private static bool CaptureGradeWeaveTimetableIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--gradeweave-timetable-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];
        var source = index + 2 < args.Length && args[index + 2] != "-" ? args[index + 2] : null;

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(500);

                GradeWeave.Core.Models.WeaveProject project;
                if (source is not null)
                {
                    project = new GradeWeave.Core.Import.WeaveWorkbookImporter().Import(source).Project;
                    GradeWeave.Core.Timetable.TimetableService.Ensure(project);
                }
                else
                {
                    project = GradeWeave.Core.Models.WeaveSamples.CreateDemo();
                }

                var window = new GradeWeave.App.TimetableEditorWindow(project)
                {
                    Width = 1040,
                    Height = 800,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                window.Show();
                await Task.Delay(900);
                window.UpdateLayout();

                var pixelSize = new PixelSize(
                    (int)Math.Max(1, window.Bounds.Width),
                    (int)Math.Max(1, window.Bounds.Height));
                using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
                bitmap.Render(window);

                using var stream = File.Create(target);
                bitmap.Save(stream, new PngBitmapEncoderOptions());
                window.Close();
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>设计走查：打开织序「教师分工」窗口并截图。</summary>
    private static bool CaptureGradeWeaveAssignmentIfRequested(
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--gradeweave-assignment-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];
        var source = index + 2 < args.Length && args[index + 2] != "-" ? args[index + 2] : null;
        var viewText = index + 3 < args.Length ? args[index + 3] : null;
        var teacherName = index + 4 < args.Length ? args[index + 4] : null;

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(500);

                GradeWeave.Core.Models.WeaveProject project;
                if (source is null)
                {
                    project = GradeWeave.Core.Models.WeaveSamples.CreateDemo();
                }
                else if (string.Equals(Path.GetExtension(source), ".json", StringComparison.OrdinalIgnoreCase))
                {
                    project = GradeWeave.Core.Project.WeaveProjectIO.Load(source);
                }
                else
                {
                    project = new GradeWeave.Core.Import.WeaveWorkbookImporter().Import(source).Project;
                }

                var window = new GradeWeave.App.AssignmentEditorWindow(project)
                {
                    Width = 1120,
                    Height = 760,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                window.Show();
                await Task.Delay(300);
                if (int.TryParse(viewText, out var viewMode))
                    window.SetViewForCapture(viewMode, teacherName);

                await Task.Delay(900);
                window.UpdateLayout();

                var pixelSize = new PixelSize(
                    (int)Math.Max(1, window.Bounds.Width),
                    (int)Math.Max(1, window.Bounds.Height));
                using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
                bitmap.Render(window);

                using var stream = File.Create(target);
                bitmap.Save(stream, new PngBitmapEncoderOptions());
                window.Close();
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>
    /// 设计走查：打开织序「全新制作」窗口并截图。
    /// 用法：--gradeweave-new-shot &lt;png&gt; [课时合计]
    /// 课时合计用来取两种提示：超过 35 是超额红字，恰好 35 是满额中性灰（审计 P3-8）。
    /// </summary>
    private static bool CaptureGradeWeaveNewProjectIfRequested(
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--gradeweave-new-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];
        var hoursText = index + 2 < args.Length ? args[index + 2] : null;

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(500);
                var window = new GradeWeave.App.NewProjectWindow
                {
                    Width = 520,
                    Height = 720,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                window.Show();
                await Task.Delay(300);
                if (int.TryParse(hoursText, out var hours))
                    window.SetHoursForCapture(hours);

                await Task.Delay(900);
                window.UpdateLayout();

                var pixelSize = new PixelSize(
                    (int)Math.Max(1, window.Bounds.Width),
                    (int)Math.Max(1, window.Bounds.Height));
                using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
                bitmap.Render(window);

                using var stream = File.Create(target);
                bitmap.Save(stream, new PngBitmapEncoderOptions());
                window.Close();
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>设计走查：打开织序冲突聚合台并截图。</summary>
    private static bool CaptureGradeWeaveConflictIfRequested(
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--gradeweave-conflicts-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];
        var source = index + 2 < args.Length && args[index + 2] != "-" ? args[index + 2] : null;

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(500);
                var window = new GradeWeave.App.GradeWeaveWindow
                {
                    Width = 1440,
                    Height = 920,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                window.Show();
                await Task.Delay(300);

                if (source is not null) await window.LoadProjectFromFileAsync(source);
                else window.LoadDemoProject();

                window.SetStepForCapture(5);
                if (window.DataContext is not GradeWeave.App.GradeWeaveViewModel viewModel)
                    throw new InvalidOperationException("织序窗口没有可用的视图模型。");

                if (viewModel.Project.Lessons.Count == 0) await window.GenerateForCaptureAsync();
                await viewModel.RefreshConflictsAsync(quiet: true, announce: false);

                var center = new GradeWeave.App.ConflictCenterWindow(viewModel, _ => { })
                {
                    Width = 880,
                    Height = 700,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                };
                center.Show(window);
                await Task.Delay(900);
                center.UpdateLayout();

                var pixelSize = new PixelSize(
                    (int)Math.Max(1, center.Bounds.Width),
                    (int)Math.Max(1, center.Bounds.Height));
                using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
                bitmap.Render(center);

                using var stream = File.Create(target);
                bitmap.Save(stream, new PngBitmapEncoderOptions());
                center.Close();
                window.Close();
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>
    /// 设计走查：打开织序的导出设置弹窗并截图。
    /// 用法：--gradeweave-export-shot &lt;png&gt; [excel|png|pdf] [software|reference|seewo]
    /// </summary>
    private static bool CaptureGradeWeaveExportIfRequested(
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--gradeweave-export-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];
        var formatText = index + 2 < args.Length ? args[index + 2] : "excel";
        var styleText = index + 3 < args.Length ? args[index + 3] : "software";

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(500);
                var window = new GradeWeave.App.GradeWeaveWindow
                {
                    Width = 1440,
                    Height = 920,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                window.Show();
                await Task.Delay(300);

                window.LoadDemoProject();
                window.SetStepForCapture(5);
                if (window.DataContext is GradeWeave.App.GradeWeaveViewModel viewModel &&
                    viewModel.Project.Lessons.Count == 0)
                    await window.GenerateForCaptureAsync();

                var project = (window.DataContext as GradeWeave.App.GradeWeaveViewModel)?.Project
                              ?? new GradeWeave.Core.Models.WeaveProject();
                // PNG / PDF 导出当前选中的班级，走查时给第一个班，否则预览只能是「未选择」。
                var demoClass = project.Classes.FirstOrDefault();
                var dialog = new GradeWeave.App.ExportOptionsWindow(project, demoClass, null, false)
                {
                    Width = 1040,
                    Height = 760,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                };
                dialog.Show(window);
                await Task.Delay(300);

                if (dialog.DataContext is GradeWeave.App.ExportOptionsViewModel options)
                {
                    options.SelectedFormat = options.Formats.FirstOrDefault(f =>
                        string.Equals(f.Format.ToString(), formatText, StringComparison.OrdinalIgnoreCase))
                        ?? options.Formats[0];
                    options.SelectedStyle = options.Styles.FirstOrDefault(s =>
                        string.Equals(s.Style.ToString(), styleText, StringComparison.OrdinalIgnoreCase))
                        ?? options.Styles[0];

                    // 预览是后台渲染 + 200ms 防抖，等它画完再截。
                    options.RequestPreview();
                    await Task.Delay(1200);
                }

                dialog.UpdateLayout();
                var pixelSize = new PixelSize(
                    (int)Math.Max(1, dialog.Bounds.Width),
                    (int)Math.Max(1, dialog.Bounds.Height));
                using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
                bitmap.Render(dialog);

                using var stream = File.Create(target);
                bitmap.Save(stream, new PngBitmapEncoderOptions());
                dialog.Close();
                window.Close();
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>设计走查：打开「竞名」并截取报名界面。</summary>
    private static bool CaptureMeetRosterIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--meetroster-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];
        var view = index + 2 < args.Length ? args[index + 2] : null;
        var dayText = index + 3 < args.Length ? args[index + 3] : null;
        var category = index + 4 < args.Length ? args[index + 4] : null;
        var widthIndex = Array.IndexOf(args, "--meetroster-width");
        var heightIndex = Array.IndexOf(args, "--meetroster-height");
        var highlightIndex = Array.IndexOf(args, "--meetroster-highlight");
        var highlightClass = highlightIndex >= 0 && highlightIndex + 1 < args.Length
            ? args[highlightIndex + 1]
            : null;
        var registrationIndex = Array.IndexOf(args, "--meetroster-registration");
        var registrationPath = registrationIndex >= 0 && registrationIndex + 1 < args.Length
            ? args[registrationIndex + 1]
            : null;
        var scheduleIndex = Array.IndexOf(args, "--meetroster-schedule");
        var schedulePath = scheduleIndex >= 0 && scheduleIndex + 1 < args.Length
            ? args[scheduleIndex + 1]
            : null;
        var orderBookIndex = Array.IndexOf(args, "--meetroster-orderbook");
        var orderBookPath = orderBookIndex >= 0 && orderBookIndex + 1 < args.Length
            ? args[orderBookIndex + 1]
            : null;
        var showDemo = args.Contains("--meetroster-demo");
        var showEventDialog = args.Contains("--meetroster-dialog");
        var scaleIndex = Array.IndexOf(args, "--meetroster-scale");
        var scale = scaleIndex >= 0 && scaleIndex + 1 < args.Length &&
                    double.TryParse(args[scaleIndex + 1], out var parsedScale)
            ? parsedScale
            : 1;
        var dialogSlotIndex = Array.IndexOf(args, "--meetroster-dialog-slot");
        var dialogSlot = dialogSlotIndex >= 0 && dialogSlotIndex + 1 < args.Length
            ? args[dialogSlotIndex + 1]
            : MeetRoster.App.EventEditorViewModel.IndividualGroupKey;
        var width = widthIndex >= 0 && widthIndex + 1 < args.Length &&
                    int.TryParse(args[widthIndex + 1], out var parsedWidth)
            ? parsedWidth
            : 1400;
        var height = heightIndex >= 0 && heightIndex + 1 < args.Length &&
                     int.TryParse(args[heightIndex + 1], out var parsedHeight)
            ? parsedHeight
            : 900;

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(500);
                var window = new MeetRoster.App.MeetRosterWindow
                {
                    Width = width,
                    Height = height,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                window.Show();
                await Task.Delay(400);

                if (showDemo)
                {
                    window.LoadDemoForCapture();
                    await Task.Delay(400);
                }

                if (!string.IsNullOrWhiteSpace(registrationPath))
                {
                    await window.LoadRegistrationForCaptureAsync(registrationPath);
                    await Task.Delay(400);
                }

                if (!string.IsNullOrWhiteSpace(schedulePath))
                {
                    await window.LoadScheduleForCaptureAsync(schedulePath);
                    await Task.Delay(600);
                }

                if (!string.IsNullOrWhiteSpace(orderBookPath))
                {
                    await window.LoadOrderBookForCaptureAsync(orderBookPath);
                    await Task.Delay(800);
                }

                var teamRegIndex = Array.IndexOf(args, "--meetroster-team-registration");
                if (teamRegIndex >= 0 && teamRegIndex + 1 < args.Length)
                {
                    await window.LoadRegistrationForTeamCaptureAsync(args[teamRegIndex + 1]);
                    await Task.Delay(600);
                }

                var removeIndex = Array.IndexOf(args, "--meetroster-remove");
                if (removeIndex >= 0 && removeIndex + 1 < args.Length)
                {
                    window.SimulateRemoveForCapture(args[removeIndex + 1].Split(','));
                    await Task.Delay(300);
                }

                if (string.Equals(view, "schedule", StringComparison.OrdinalIgnoreCase))
                {
                    var dayIndex = int.TryParse(dayText, out var parsedDay) ? parsedDay : 1;
                    window.ShowScheduleForCapture(dayIndex, category, highlightClass);
                    window.ShowOnlyClassForCapture(args.Contains("--meetroster-only-class"));
                }

                if (args.Contains("--meetroster-export-dialog"))
                {
                    var layoutIndex = Array.IndexOf(args, "--meetroster-export-layout");
                    var layout = layoutIndex >= 0 && layoutIndex + 1 < args.Length
                        ? args[layoutIndex + 1]
                        : null;
                    var styleIndex = Array.IndexOf(args, "--meetroster-export-style");
                    var style = styleIndex >= 0 && styleIndex + 1 < args.Length
                        ? args[styleIndex + 1]
                        : null;
                    var dialog = window.OpenExportDialogForCapture(layout, style);
                    if (dialog is null)
                        throw new InvalidOperationException("导出弹窗走查需要先注入报名表或秩序册。");

                    dialog.Show();
                    await Task.Delay(900);
                    dialog.UpdateLayout();
                    dialog.CaptureTo(target);

                    // 下拉弹层是独立 popup，截图抓不到：把每项的可选状态写进同名 .log，
                    // 用来核对「全部班级 → 原表高亮置灰」真的生效（审计 P2-17）。
                    var styleMetricsIndex = Array.IndexOf(args, "--meetroster-style-metrics");
                    if (styleMetricsIndex >= 0 && styleMetricsIndex + 1 < args.Length)
                    {
                        await Task.Delay(200);
                        dialog.DumpStyleAvailability(args[styleMetricsIndex + 1]);
                    }

                    dialog.Close();
                    window.Close();
                    return;
                }

                if (showEventDialog)
                {
                    var dialog = window.OpenEventDialogForCapture(dialogSlot);
                    if (dialog is null)
                        throw new InvalidOperationException("弹窗走查需要先注入报名表（--meetroster-registration）。");

                    dialog.Show();
                    await Task.Delay(900);
                    dialog.UpdateLayout();
                    dialog.CaptureTo(target);
                    dialog.Close();
                    window.Close();
                    return;
                }

                if (args.Contains("--meetroster-busy"))
                    window.ShowBusyForCapture();

                await Task.Delay(1000);
                window.UpdateLayout();

                var metricsIndex = Array.IndexOf(args, "--meetroster-metrics");
                if (metricsIndex >= 0 && metricsIndex + 1 < args.Length)
                    window.DumpRowMetrics(args[metricsIndex + 1]);

                window.CaptureTo(target, scale);
                window.Close();
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>本地走查：打开一个已生成课表的织序窗口，便于人工检查拖拽与冲突（P1-B 取证）。</summary>
    private static bool ShowGradeWeaveDemoIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        if (!args.Contains("--gradeweave-demo")) return false;

        Dispatcher.UIThread.Post(async () =>
        {
            await Task.Delay(450);
            var window = new GradeWeave.App.GradeWeaveWindow
            {
                Width = 1440,
                Height = 920,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            window.LoadDemoProject();
            window.SetStepForCapture(5);
            window.Show();
            await window.GenerateForCaptureAsync();
        });

        return true;
    }

    /// <summary>本地走查：打开一个带演示名单的归位窗口，便于人工检查交互。</summary>
    private static bool ShowSeatGridDemoIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        if (!args.Contains("--seatgrid-demo")) return false;

        Dispatcher.UIThread.Post(async () =>
        {
            await Task.Delay(450);
            var window = new SeatGrid.App.SeatGridWindow();
            window.LoadDemoData();
            window.Show();
        });

        return true;
    }

    /// <summary>
    /// 滑块手感取证（P1-C）：--slider-bench &lt;md路径&gt;。在真实 Avalonia 运行时里
    /// 连续拖动布局滑块 60 帧，把每次实时刷新的 p50/p95 写入给定文件后退出。
    /// </summary>
    private static bool RunSliderBenchIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--slider-bench");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                File.WriteAllText(target, await SeatGrid.App.SeatGridDiagnostics.RunLayoutBenchAsync());
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>
    /// 性能基准走查：--perf-bench &lt;md路径&gt;。跑一遍 <see cref="Diagnostics.PerfBench"/> 里登记的自检基准，
    /// 把环境段与 p50 / p95 表写到给定文件后退出。与 --slider-bench 同构：
    /// 参数解析在 UI 线程之外完成，真正的采集与写文件放进 Dispatcher，异常落到
    /// 「目标 + .error.txt」，无论成败都在 finally 里关掉进程——
    /// 走查通道卡住不退出比报错更难排查。
    ///
    /// 与 --slider-bench 的两处差异都是为自动化服务的：目标目录不存在时先建出来
    /// （否则连 .error.txt 都写不下去、异常会直接掀掉进程）；写 .error.txt 本身失败也不再向外抛，
    /// finally 一定走到 Shutdown。成功是 0、失败是 2，与 --shot 的退出码契约一致。
    /// </summary>
    private static bool RunPerfBenchIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--perf-bench");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];

        Dispatcher.UIThread.Post(() =>
        {
            var exitCode = 0;
            try
            {
                // 目标必须是文件，不是目录。把目录当文件名传是走查里最容易犯的错，
                // 原来会抛 UnauthorizedAccessException，栈里全是 Win32 细节、看不出真正原因。
                var fullTarget = Path.GetFullPath(target);
                if (Directory.Exists(fullTarget))
                {
                    throw new InvalidOperationException(
                        $"--perf-bench 需要一个文件路径，但「{target}」是已存在的目录；" +
                        "请写成类似 outputs\\perf-bench-2026-11-10.md 的形式。");
                }

                var directory = Path.GetDirectoryName(fullTarget);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                File.WriteAllText(fullTarget, RunPerfBenchReport());
            }
            catch (Exception ex)
            {
                exitCode = 2;
                try
                {
                    File.WriteAllText(target + ".error.txt", ex.ToString());
                }
                catch (Exception)
                {
                    // 连错误文件都写不下去时已经没有更好的落点：让退出码说话。
                }
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });

        return true;
    }

    /// <summary>
    /// 组装一份完整的性能报告：先登记业务基准（竞名 / 时序 / 分晓），再驱动它们跑一遍，
    /// 最后渲染。抽成独立方法是为了让自检项与业务项走同一条路，报告里只有一张表。
    /// </summary>
    private static string RunPerfBenchReport()
    {
        Diagnostics.MeetRosterBench.Register();
        Diagnostics.ClassBlockBench.Register();
        Diagnostics.PerfBench.RunBusinessBenchmarks();
        return Diagnostics.PerfBench.RenderReport();
    }

    /// <summary>设计走查：打开「归位」并装载演示名单后截图。</summary>
    private static bool CaptureSeatGridIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--seatgrid-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];
        var mode = index + 2 < args.Length ? args[index + 2] : string.Empty;
        var empty = mode == "empty";

        // 导出走查：--seatgrid-chart-export <路径> [excel]
        // 截窗口的同时把「导出用的那一份文档」真渲染一遍。本次修复的缺陷正是在导出这一侧——
        // 界面网格一直是对的，只截界面看不出导出把后排切掉了。
        // 不指定格式时导出 PNG；路径为空则只截图。
        var exportIndex = Array.IndexOf(args, "--seatgrid-chart-export");
        var exportPath = exportIndex >= 0 && exportIndex + 1 < args.Length ? args[exportIndex + 1] : null;
        var exportExcel = exportIndex >= 0 && exportIndex + 2 < args.Length &&
                          string.Equals(args[exportIndex + 2], "excel", StringComparison.OrdinalIgnoreCase);

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(500);
                var window = new SeatGrid.App.SeatGridWindow();
                if (!empty) window.LoadDemoData();
                if (mode == "constraints") window.LoadDemoConstraints();
                if (mode == "canvas") window.LoadDemoCanvas();
                if (mode == "exam") window.LoadDemoExam();
                if (mode == "exam-packed") window.LoadDemoExamPacked();
                if (mode == "undo") window.LoadDemoUndoState("can-undo");
                if (mode == "ushape") window.LoadDemoClearCanvas("ushape");
                if (mode == "cleared") window.LoadDemoClearCanvas("cleared");

                // 顶栏宽度走查：--seatgrid-width <px>。专治「按钮在小窗口下被挤到一起」——
                // 1440 下永远看不出问题，1180（最小宽度）才照得出来。
                var widthIndex = Array.IndexOf(args, "--seatgrid-width");
                if (widthIndex >= 0 && widthIndex + 1 < args.Length &&
                    double.TryParse(args[widthIndex + 1], out var shotWidth) && shotWidth > 0)
                    window.Width = shotWidth;
                if (mode == "redo") window.LoadDemoUndoState("can-redo");
                window.Show();
                await Task.Delay(1600);
                window.CaptureTo(target);
                if (!string.IsNullOrWhiteSpace(exportPath)) window.ExportChartForCapture(exportPath!, exportExcel);
                window.Close();
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>
    /// 设计走查：--seatgrid-cloud-shot &lt;png&gt;。用内存假桥打开归位云端存档窗的共享名单页，
    /// 列出三份合成名单并选中其中一份后截图；不联网、不读真实凭据、不装配 CloudRuntime。
    /// </summary>
    private static bool CaptureSeatGridCloudIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--seatgrid-cloud-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var bridge = new CaptureSeatGridCloudBridge();
                var cloudWindow = SeatGridCloudWindow.CreateForCapture(bridge);
                cloudWindow.Show();
                await Task.Delay(300);
                // WindowFit.Clamp 在 Opened 时跑过一次；这里再定尺寸，确保截图尺寸就是预期值。
                cloudWindow.Width = 820;
                cloudWindow.Height = 740;
                await Task.Delay(400);
                cloudWindow.SelectRosterForCapture("高一(3)班");
                await Task.Delay(200);
                CaptureWindowTo(cloudWindow, target);
                File.WriteAllText(target + ".state.txt",
                    $"rosters={bridge.Rosters.Count}; selected=高一(3)班; window={cloudWindow.Bounds.Size}");
                cloudWindow.Close();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally { desktop.Shutdown(exitCode); }
        });
        return true;
    }

    /// <summary>
    /// 设计走查：--homework-roster-shot &lt;png&gt;。用内存假桥打开辑册共享名单拉取窗，
    /// 列出三份合成名单并选中两份后截图；不联网、不读真实凭据、不装配 CloudRuntime。
    /// </summary>
    private static bool CaptureHomeworkRosterIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--homework-roster-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var bridge = new CaptureHomeworkRosterBridge();
                var pickerViewModel = new HomeworkRosterPickerViewModel(bridge);
                await pickerViewModel.RefreshAsync(CancellationToken.None);
                pickerViewModel.Rows[0].IsSelected = true;
                pickerViewModel.Rows[1].IsSelected = true;
                var pickerWindow = new SharedRosterPickerWindow(pickerViewModel);
                pickerWindow.Show();
                await Task.Delay(300);
                // WindowFit.Clamp 在 Opened 时跑过一次；这里再定尺寸，确保截图尺寸就是预期值。
                pickerWindow.Width = 760;
                pickerWindow.Height = 620;
                await Task.Delay(400);
                CaptureWindowTo(pickerWindow, target);
                File.WriteAllText(target + ".state.txt",
                    $"rosters={bridge.Entries.Count}; selected={pickerViewModel.SelectedCount}; window={pickerWindow.Bounds.Size}");
                pickerWindow.Close();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally { desktop.Shutdown(exitCode); }
        });
        return true;
    }

    /// <summary>设计走查：只打开「分晓」窗口并截图，确认它能在工具箱里正常渲染。</summary>
    private static bool CaptureGradeStripIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--gradestrip-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = args[index + 1];

        // 截图参数之后的路径按顺序收集，遇到下一个 -- 参数即停止。
        var paths = new System.Collections.Generic.List<string>();
        for (var i = index + 2; i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal); i++)
        {
            if (File.Exists(args[i])) paths.Add(args[i]);
        }

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(500);
                var viewModel = new GradeStrip.App.ViewModels.MainViewModel();
                var window = new GradeStrip.App.Views.MainWindow { DataContext = viewModel };
                // 走查截图默认停在表格底部（滚到底才看得到分析报表入口）；
                // README 之类要的是表头，用 --gradestrip-height 调矮窗口即可露出。
                var shotHeightIndex = Array.IndexOf(args, "--gradestrip-height");
                var shotHeight = shotHeightIndex >= 0 && shotHeightIndex + 1 < args.Length &&
                                 int.TryParse(args[shotHeightIndex + 1], out var parsedShotHeight)
                    ? parsedShotHeight
                    : 860;
                if (paths.Count > 0) window.Height = shotHeight;
                window.Show();

                if (paths.Count > 0)
                {
                    // 与拖拽一致：成绩表建立会话，分析报表挂到当前会话
                    await viewModel.ImportDroppedFilesAsync(paths);

                    viewModel.Section = 0;
                    window.UpdateLayout();

                    // 默认滚到表格底部，是为了走查时能看到最下面的「分析报表」入口。
                    // README 之类要的是标题与表头，用 --gradestrip-top 停在顶部。
                    var stayAtTop = args.Contains("--gradestrip-top");
                    if (!stayAtTop &&
                        window.FindControl<ScrollViewer>("OverviewScrollViewer") is { } overview)
                    {
                        overview.UpdateLayout();
                        overview.Offset = new Vector(0, overview.Extent.Height);
                    }

                    await Task.Delay(600);
                }

                await Task.Delay(1200);

                // 截图走查：--busy-preview 强制显示分晓的忙碌遮罩，检查加载动画
                if (args.Contains("--busy-preview"))
                {
                    viewModel.BusyText = "正在解析成绩总表…";
                    viewModel.IsBusy = true;
                    await Task.Delay(500);
                }

                // 截图走查：--gradestrip-exam-manager 打开考试管理遮罩，检查五个操作按钮
                // 与忙碌置灰的观感（审计 P3-4）。置忙后再截一张，验证按钮确实变灰。
                if (args.Contains("--gradestrip-exam-manager"))
                {
                    viewModel.OpenExamManager();
                    await Task.Delay(300);

                    if (args.Contains("--gradestrip-busy-buttons"))
                    {
                        viewModel.IsBusy = true;
                        await Task.Delay(300);
                    }
                }

                // 截图走查：--gradestrip-remove-report 摘掉第一份报表（审计 P2-23）。
                // 摘完应看到空态 + 状态栏「已移除报表，可从概览重新挂载」。
                if (args.Contains("--gradestrip-remove-report") && viewModel.ReportCount > 0)
                {
                    viewModel.RemoveReport(viewModel.ReportCards[0].Report);
                    window.UpdateLayout();
                    await Task.Delay(300);
                }

                window.CaptureTo(target);
                window.Close();
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown();
            }
        });

        return true;
    }

    /// <summary>
    /// 安装包 / 绿色版替换共用的未保存前置：先扫描，再按需确认。
    ///
    /// 审计 P1-1：确认曾经排在安装包启动之后——点「暂不安装」时 Inno 已在后台跑，
    /// 遇到文件占用会弹自己的「自动关闭应用程序」对话框，绕过全部确认；绿色版路径则完全没接。
    /// 现在两条路径都必须先走这里：确认不通过就什么都不启动（安装包、重启帮手、替换助手）。
    /// 「有未保存才弹窗、拒绝即取消」这条判定由
    /// <see cref="Updating.UnsavedWindowGuard.DecideInstallGate"/> 纯函数锁住。
    /// </summary>
    private async Task<bool> ConfirmUnsavedBeforeInstall(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var unsaved = Updating.UnsavedWindowGuard.FindUnsaved(
            desktop.Windows.Select(w => (
                w.Title ?? "某个窗口",
                Updating.UnsavedWindowGuard.HasUnsavedWork(w.DataContext))));

        if (unsaved.Count == 0)
            return Updating.UnsavedWindowGuard.DecideInstallGate(hasUnsavedWindows: false, userConfirmed: false)
                == Updating.InstallGateOutcome.Proceed;

        var proceed = await TeachCraft.Shared.ConfirmDialog.ShowAsync(
            desktop.MainWindow ?? desktop.Windows.First(),
            "安装更新会关闭所有窗口",
            $"{string.Join("、", unsaved)} 还有未保存的内容。建议先导出或保存，再安装更新。仍要继续吗？",
            "继续安装",
            "暂不安装",
            danger: true);

        return Updating.UnsavedWindowGuard.DecideInstallGate(hasUnsavedWindows: true, userConfirmed: proceed)
            == Updating.InstallGateOutcome.Proceed;
    }

    /// <summary>
    /// 执行安装包：静默升级、装完重启。
    ///
    /// 三个必须守住的点：
    ///   1. **不能**先 Shutdown 再 await —— Dispatcher 关闭后续体永远不会跑。
    ///      正确做法是：先确认安装包能启动，再把「等待 + 重启」交给一个独立的助手进程，
    ///      本进程随后干净退出。
    ///   2. 必须用 UseShellExecute=false + 显式 WorkingDirectory：
    ///      ShellExecute 配 /SILENT 在 Win11 上会被静默忽略，安装根本不发生。
    ///   3. Inno 的 [Run] 带 skipifsilent，静默安装不会自己拉起程序，重启得由我们自己安排。
    /// </summary>
    private async Task<string> RunInstallerAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        string setupPath,
        InstallerPlan plan,
        MainViewModel viewModel,
        IPendingChangelogStore pendingChangelogStore)
    {
        try
        {
            if (!File.Exists(setupPath))
                return "安装包不见了，请重新下载。";

            // 守卫必须在安装包启动之前（审计 P1-1）：确认排在 Process.Start 之后时，
            // 点「暂不安装」拦不住已在后台运行的 Inno——它会弹自己的「自动关闭应用程序」
            // 对话框，把带着未保存工作的窗口一并关掉，UnsavedWindowGuard 形同虚设。
            if (!await ConfirmUnsavedBeforeInstall(desktop).ConfigureAwait(true))
                return "已取消安装。请先保存各窗口的工作，再重新点「下载并安装」。";

            var installerDir = Path.GetDirectoryName(setupPath) ?? ".";
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = setupPath,
                Arguments = plan.Arguments ?? string.Empty,
                // ShellExecute + /SILENT 会被系统忽略；必须直接创建进程。
                UseShellExecute = false,
                WorkingDirectory = installerDir,
            };

            using var installer = System.Diagnostics.Process.Start(startInfo);
            if (installer is null)
                return "安装程序没能启动，请手动运行下载好的安装包。";

            if (plan.RestartAfterwards && Environment.ProcessPath is { } exe)
            {
                // 助手进程负责：等安装包退出 → 等本进程退出 → 重启新版本。
                // 它看不见本进程的 Dispatcher，所以不会被 Shutdown 打断。
                // 必须等确认通过才安排——否则取消安装后帮手残留，等一个不会退出的进程。
                StartRestartHelper(installer.Id, Environment.ProcessId, exe);
            }

            if (viewModel.CreatePendingChangelogEntry() is { } pendingEntry)
                pendingChangelogStore.Save(pendingEntry);

            // 到这里安装包已经在跑，可以安全退出。
            // **必须先释放单实例锁**：帮手进程装完后会拉起新版本，
            // 若此时锁仍被本进程持有（Mutex 还没随进程销毁），新进程 TryAcquire 会失败并直接 Exit(0)，
            // 装完就再也起不来了。
            ReleaseSingleInstance();
            desktop.Shutdown();
            await Task.CompletedTask.ConfigureAwait(false);

            return plan.Guidance ?? "正在安装，完成后会自动重新打开。";
        }
        catch (Exception ex)
        {
            return UpdateErrorText.DescribeForUi(ex, "安装更新");
        }
    }

    /// <summary>
    /// 绿色版自替换：启动一个独立助手，等本进程退出后解压覆盖，再拉起新版本。
    ///
    /// 为什么不能自己干：运行中的映像不能自我替换（Windows 硬限制）。
    /// 助手是独立进程，不受这个限制；它等的就是本进程的 PID。
    ///
    /// 失败处理：助手把结果写进一个标记文件，新版本启动时读它并提示用户。
    /// 没有这一步，替换失败会表现成「点了更新，程序关了再没回来」。
    /// </summary>
    private async Task<string> RunPortableReplace(
        IClassicDesktopStyleApplicationLifetime desktop,
        string archivePath,
        InstallerPlan plan,
        MainViewModel viewModel,
        IPendingChangelogStore pendingChangelogStore)
    {
        if (Environment.ProcessPath is not { } exe)
            return "认不出当前程序的路径，无法自动替换，请手动解压更新包。";

        var targetDir = Path.GetDirectoryName(exe);
        if (string.IsNullOrEmpty(targetDir))
            return "认不出当前程序所在的文件夹，无法自动替换，请手动解压更新包。";

        try
        {
            // 与安装包路径共用同一条前置（审计 P1-1）：替换助手一旦启动，
            // 就会在本进程退出后覆盖文件，取消必须发生在助手启动之前。
            if (!await ConfirmUnsavedBeforeInstall(desktop).ConfigureAwait(true))
                return "已取消安装。请先保存各窗口的工作，再重新点「下载并安装」。";

            StartPortableReplaceHelper(archivePath, targetDir, exe, Environment.ProcessId);

            if (viewModel.CreatePendingChangelogEntry() is { } pendingEntry)
                pendingChangelogStore.Save(pendingEntry);

            // 与安装包路径同理：必须先释放单实例锁，否则重启的新版本 TryAcquire 失败会直接退出。
            ReleaseSingleInstance();
            desktop.Shutdown();

            return plan.Guidance ?? "正在替换为新版本，完成后会自动重新打开。";
        }
        catch (Exception ex)
        {
            return UpdateErrorText.DescribeForUi(ex, "替换更新");
        }
    }

    /// <summary>
    /// 启动「等退出 → 解压覆盖 → 重启」的助手进程。
    ///
    /// 用 PowerShell 的理由与 <see cref="StartRestartHelper"/> 一致：不引入新依赖。
    /// 脚本内联在 -EncodedCommand 里，路径含空格或中文都不会被拆坏。
    /// </summary>
    private static void StartPortableReplaceHelper(string archivePath, string targetDir, string exePath, int currentPid)
    {
        static string Ps(string s) => s.Replace("'", "''");

        var resultFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TeachCraft", "Update", "last-replace.txt");

        // 助手脚本：
        //   1. 等本进程退出（exe 被占用，必须等）
        //   2. 解压到临时目录
        //   3. 备份 → 覆盖 → 失败回滚
        //   4. 写结果标记，然后拉起新版本
        var script =
            $"Wait-Process -Id {currentPid} -ErrorAction SilentlyContinue; " +
            $"$staging = Join-Path $env:TEMP ('TeachCraft-Replace-' + [guid]::NewGuid().ToString('N').Substring(0,12)); " +
            $"$backup = $staging + '-bak'; " +
            $"$result = '{Ps(resultFile)}'; " +
            $"New-Item -ItemType Directory -Force -Path (Split-Path $result) | Out-Null; " +
            "try { " +
            $"  Expand-Archive -LiteralPath '{Ps(archivePath)}' -DestinationPath $staging -Force; " +
            $"  New-Item -ItemType Directory -Force -Path $backup | Out-Null; " +
            $"  Get-ChildItem -LiteralPath $staging -Recurse -File | ForEach-Object {{ " +
            $"    $rel = [System.IO.Path]::GetRelativePath($staging, $_.FullName); " +
            $"    $dst = Join-Path '{Ps(targetDir)}' $rel; " +
            $"    if (Test-Path -LiteralPath $dst) {{ $bak = Join-Path $backup $rel; " +
            "      New-Item -ItemType Directory -Force -Path (Split-Path $bak) | Out-Null; " +
            "      Copy-Item -LiteralPath $dst -Destination $bak -Force } " +
            "    New-Item -ItemType Directory -Force -Path (Split-Path $dst) | Out-Null; " +
            "    Copy-Item -LiteralPath $_.FullName -Destination $dst -Force }; " +
            "  'OK' | Set-Content -LiteralPath $result -Encoding UTF8 " +
            "} catch { " +
            "  if (Test-Path -LiteralPath $backup) { " +
            $"    Get-ChildItem -LiteralPath $backup -Recurse -File | ForEach-Object {{ " +
            $"      $rel = [System.IO.Path]::GetRelativePath($backup, $_.FullName); " +
            $"      Copy-Item -LiteralPath $_.FullName -Destination (Join-Path '{Ps(targetDir)}' $rel) -Force }} }}; " +
            "  ('FAIL ' + $_.Exception.Message) | Set-Content -LiteralPath $result -Encoding UTF8 } " +
            "finally { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue; " +
            "  Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue }; " +
            $"Start-Process -FilePath '{Ps(exePath)}'";

        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }

    /// <summary>
    /// 启动一个独立的等待/重启帮手。
    ///
    /// 用 PowerShell 而不是额外进程：不引入新依赖，且 .bat/.ps1 在 Windows 上到处都有。
    /// 帮手自己等待两个 PID，然后拉起新版本；任何一步失败都只影响重启，不影响已完成的安装。
    /// </summary>
    private static void StartRestartHelper(int installerPid, int currentPid, string exePath)
    {
        try
        {
            // 用 -EncodedCommand：路径里即使有双引号也不会把命令行拆坏，
            // 也不需要手动转义引号（之前用 -Command "..." 拼串会断）。
            var script =
                $"Wait-Process -Id {installerPid} -ErrorAction SilentlyContinue; " +
                $"Wait-Process -Id {currentPid} -ErrorAction SilentlyContinue; " +
                $"Start-Process -FilePath '{exePath.Replace("'", "''")}'";

            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            // 帮手起不来（企业策略禁用 PowerShell 等）时，安装仍会完成，
            // 但程序不会自动回来——必须留下痕迹，否则用户只会以为「装坏了」。
            WriteRestartFailure(ex);
        }
    }

    private enum PortableReplaceOutcome
    {
        None,
        Succeeded,
        Failed,
    }

    /// <summary>
    /// 读取上一次绿色版自替换的结果并显示给用户。
    ///
    /// 助手进程写 `last-replace.txt`：`OK` 或 `FAIL <原因>`。
    /// 成功时悄悄删掉，不打扰；失败时必须说出来——用户刚经历「程序关了又开回来」，
    /// 不说清楚他会以为更新没生效，反复点「下载并安装」。
    /// </summary>
    private static PortableReplaceOutcome ReportLastPortableReplace(MainViewModel viewModel)
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Update", "last-replace.txt");

            if (!File.Exists(path)) return PortableReplaceOutcome.None;

            var content = File.ReadAllText(path).Trim();
            File.Delete(path);

            if (content.StartsWith("FAIL", StringComparison.Ordinal))
            {
                var reason = content.Length > 5 ? content[5..].Trim() : "未知原因";
                viewModel.SetStatus($"上次自动替换没有成功：{reason}。请手动解压更新包覆盖旧文件。", error: true);
                return PortableReplaceOutcome.Failed;
            }
            if (content == "OK")
            {
                viewModel.SetStatus("已更新到新版本。");
                return PortableReplaceOutcome.Succeeded;
            }
        }
        catch (Exception)
        {
            // 读不到就算了，不能因为一条提示拦住启动。
        }

        return PortableReplaceOutcome.None;
    }

    private static void WireStartupChangelog(MainWindow window, MainViewModel viewModel)
    {
        void OnOpened(object? _, EventArgs __)
        {
            window.Opened -= OnOpened;

            void ShowNow()
            {
                if (viewModel.ConsumeStartupChangelog() is not { } doc) return;
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        var dialog = new UpdateChangelogWindow(doc);
                        await dialog.ShowDialog(window);
                    }
                    catch (Exception)
                    {
                        // 弹窗展示失败不阻断主界面使用；标记已在读取时清理，不再重复弹出。
                    }
                }, DispatcherPriority.ApplicationIdle);
            }

            if (viewModel.Oobe.IsOpen)
            {
                void OnOobeClosed()
                {
                    viewModel.Oobe.Closed -= OnOobeClosed;
                    ShowNow();
                }

                viewModel.Oobe.Closed += OnOobeClosed;
            }
            else
            {
                ShowNow();
            }
        }

        window.Opened += OnOpened;
    }

    /// <summary>
    /// 设计走查：--changelog-shot &lt;png&gt; [--changelog-from &lt;ver&gt;] [--changelog-to &lt;ver&gt;]。
    /// 全部使用内存存储与内置 CHANGELOG.md，不联网、不读写真实 %LOCALAPPDATA%。
    /// </summary>
    private static bool CaptureChangelogIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--changelog-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        var fromIndex = Array.IndexOf(args, "--changelog-from");
        var toIndex = Array.IndexOf(args, "--changelog-to");
        var fromText = fromIndex >= 0 && fromIndex + 1 < args.Length ? args[fromIndex + 1] : "1.44.0";
        var toText = toIndex >= 0 && toIndex + 1 < args.Length
            ? args[toIndex + 1]
            : BuildIdentity.Current(typeof(MainViewModel)).Version.ToString();

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var store = new CapturePendingChangelogStore(new PendingChangelogEntry(fromText, toText));
                var targetVersion = SemanticVersion.Parse(toText);
                var doc = UpdateChangelogPlanner.ResolveOnStartup(
                    store,
                    targetVersion,
                    portableReplaceFailed: false,
                    EmbeddedChangelogProvider.ReadOrNull())
                    ?? throw new InvalidOperationException("更新日志走查未能生成展示文档。");

                var dialog = new UpdateChangelogWindow(doc);
                dialog.Show();
                await Task.Delay(500);
                dialog.CaptureTo(target);
                File.WriteAllText(target + ".state.txt",
                    $"headline={doc.Headline}; releases={doc.Releases.Count}; fallback={doc.IsFallbackSummary}; window={dialog.Bounds.Size}");
                dialog.Close();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });
        return true;
    }

    private sealed class CapturePendingChangelogStore : IPendingChangelogStore
    {
        private PendingChangelogEntry? _entry;
        public CapturePendingChangelogStore(PendingChangelogEntry entry) => _entry = entry;
        public PendingChangelogEntry? Load() => _entry;
        public void Save(PendingChangelogEntry entry) => _entry = entry;
        public void Clear() => _entry = null;
    }

    /// <summary>重启帮手失败时留一条本机痕迹，供用户与支持者定位。</summary>
    /// <summary>
    /// 上一次安装后自动重启失败的痕迹。写完就读、读完即删——
    /// 程序关了没再回来，老师只看到「更新装完就没了」，而安装其实已经成功（审计 P3-19）。
    /// </summary>
    private static void ReportLastRestartFailure(MainViewModel viewModel)
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Update", "restart-failure.txt");
            if (!File.Exists(path)) return;

            var content = File.ReadAllText(path).Trim();
            File.Delete(path);

            var firstLine = content.Split('\n').FirstOrDefault()?.Trim();
            if (string.IsNullOrWhiteSpace(firstLine)) return;

            viewModel.SetStatus(
                $"上次更新安装完成后没能自动重新打开（{firstLine}）。安装本身可能已经成功，可手动打开知微确认。",
                error: true);
        }
        catch (Exception)
        {
            // 读不到就算了，不能因为一条提示拦住启动。
        }
    }

    private static void WriteRestartFailure(Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Update");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, "restart-failure.txt"),
                $"自动重启没能安排，请手动打开知微确认安装结果。{Environment.NewLine}" +
                $"{ErrorText.Describe(ex, "安排自动重启")}{Environment.NewLine}" +
                $"{DateTimeOffset.Now:O}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 连痕迹都写不了就只能放弃，不能再抛。
        }
    }

    /// <summary>
    /// <c>--check-update &lt;fixture.json|-&gt; [--out &lt;path&gt;] [--install-kind &lt;kind&gt;] [--install-root &lt;dir&gt;] [--print-version]</c>
    ///
    /// 退出码：0 = 无更新，1 = 有更新，2 = 失败。
    /// WinExe 没有控制台，所以结果一律写进 --out 文件，由调用方读取。
    /// 这条路径**不写** state.json（注入 NoopUpdateStateStore），也不起窗口。
    /// </summary>
    private static bool RunCheckUpdateIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? Array.Empty<string>();

        var index = Array.IndexOf(args, "--check-update");
        if (index < 0) return false;

        var printVersion = Array.IndexOf(args, "--print-version") >= 0;
        var outIndex = Array.IndexOf(args, "--out");
        var kindIndex = Array.IndexOf(args, "--install-kind");
        var rootIndex = Array.IndexOf(args, "--install-root");

        try
        {
            // 身份与安装形态都走生产检测路径——CLI 不能另开一套，
            // 否则「GUI 能选包、CLI 选不出」这种分裂会一直存在。
            var identity = BuildIdentity.Current(typeof(App));
            var detected = InstallKindDetector.Current(InstallRecordReader.ReadAll());

            // RID：优先用构建身份里的（CI 注入的最准），否则用运行时架构推出来的。
            // 注意不能用 ?? ：BuildIdentity 在无身份时给的是空串而不是 null。
            if (string.IsNullOrEmpty(identity.Rid))
            {
                var rid = string.IsNullOrEmpty(detected.Rid)
                    ? InstallKindDetector.InferCurrentRid()
                    : detected.Rid;
                if (!string.IsNullOrEmpty(rid)) identity = identity.WithRid(rid);
            }

            // 模式：优先用安装包的身份记录，其次允许走查显式指定。
            if (!string.IsNullOrEmpty(detected.Mode) && string.IsNullOrEmpty(identity.Mode))
                identity = identity.WithMode(detected.Mode);

            var modeIndex = Array.IndexOf(args, "--install-mode");
            if (modeIndex >= 0 && modeIndex + 1 < args.Length)
                identity = identity.WithMode(args[modeIndex + 1]);

            if (printVersion)
                Console.WriteLine($"identity={identity.Describe()} rid={identity.Rid ?? "-"} mode={identity.Mode ?? "-"}");

            // 没给 fixture 时只做身份打印。
            // 「只打印身份」：--check-update 后面没跟 fixture，或跟的是另一个 -- 开关。
            // 之前只判断 index + 1 >= Length，而 --print-version 恰好占那个位置，
            // 结果去 File.ReadAllText("--print-version")，把「找不到文件」报成网络失败、退出码 2。
            var hasSource = index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal);
            if (!hasSource)
            {
                Environment.Exit(0);
                return true;
            }

            var source = args[index + 1];

            // 默认形态必须来自生产检测结果，不能写死 PortableZip——
            // 否则 CLI 与 GUI 会给出不同结论，「有更新」也可能伴随 AssetName=null。
            var kind = kindIndex >= 0 && kindIndex + 1 < args.Length
                ? ParseKind(args[kindIndex + 1])
                : detected.Kind;

            List<ReleaseEntry> entries;
            var usedSource = "fixture";

            // `--check-update mirror`：真实打 SECTL 镜像。这条路径存在的意义是
            // 让镜像接入能在真实网络下取证，而不是只靠注入的 handler 自证。
            if (string.Equals(source, "mirror", StringComparison.OrdinalIgnoreCase))
            {
                var mirror = new SectlMirrorCheckService(SharedHandlers.Default);
                var check = mirror.CheckAsync(identity).GetAwaiter().GetResult();
                if (!check.IsSuccess)
                {
                    var failPayload = new
                    {
                        Identity = identity.Describe(),
                        IsUpdateAvailable = false,
                        Version = (string?)null,
                        AssetName = (string?)null,
                        Reason = check.Failure,
                        Status = "Failed",
                        Source = "sectl",
                    };
                    WriteResult(outIndex, args, failPayload);
                    Environment.Exit(2);
                    return true;
                }

                entries = check.Candidates.ToList();
                usedSource = "sectl";
            }
            else
            {
                var json = source == "-" ? Console.In.ReadToEnd() : File.ReadAllText(source);
                entries = UpdateFeed.Parse(json).ToList();
            }

            var candidates = UpdateFeed.SelectCandidates(entries, identity);
            var best = candidates.FirstOrDefault();
            var asset = best is null ? null : UpdateAssetSelector.Select(best.Assets, identity, kind);

            // 与 GUI 的 UpdatePlanner 对齐：有新版但选不出资产 = 失败，不是成功。
            var failed = best is not null && asset is null;
            var reason = failed
                ? $"新版本 {best!.Version} 暂未提供适合当前安装方式的安装包，请稍后再试或到发布页手动选择。"
                : null;

            var payload = new
            {
                Identity = identity.Describe(),
                IsUpdateAvailable = best is not null && asset is not null,
                Version = best?.Version.ToString(),
                AssetName = asset?.Name,
                Reason = reason,
                Status = failed ? "Failed" : best is null ? "UpToDate" : "UpdateAvailable",
                Source = usedSource,
            };

            WriteResult(outIndex, args, payload);
            Environment.Exit(failed ? 2 : best is null ? 0 : 1);
            return true;
        }
        catch (Exception ex)
        {
            // JSON 坏了 ≠ 网络坏了。之前两者都落进「请检查网络后重试」，
            // 用户被门禁页劫持时看到的话术与 fixture 写错时完全一样，没法区分。
            var reason = ex is System.Text.Json.JsonException
                ? UpdateErrorText.ForNonJsonBody("检查更新")
                : UpdateErrorText.DescribeForUi(ex, "检查更新");

            var payload = new
            {
                Identity = (string?)null,
                IsUpdateAvailable = false,
                Version = (string?)null,
                AssetName = (string?)null,
                Reason = reason,
                Status = "Failed",
            };
            WriteResult(outIndex, args, payload);
            Environment.Exit(2);
            return true;
        }
    }

    /// <summary>
    /// 把结果写到 --out 指定的文件。
    ///
    /// --out 来自命令行，属于外部输入，因此必须收窄：
    ///   - 只接受绝对路径（相对路径的基准是当前目录，会随调用方漂移）；
    ///   - 扩展名必须是 .json；
    ///   - 不许写进程序自身所在目录（会覆盖安装内容）；
    ///   - 不许写进本 App 的 %LOCALAPPDATA%\TeachCraft（会覆盖状态与下载缓存）。
    /// 任何一条不满足都拒绝写入，而不是「尽力而为」。
    /// </summary>
    private static void WriteResult(int outIndex, string[] args, object payload)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
        });

        if (outIndex < 0 || outIndex + 1 >= args.Length)
        {
            Console.WriteLine(json);
            return;
        }

        var target = ValidateOutPath(args[outIndex + 1]);
        if (target is null)
        {
            Console.WriteLine(json);
            return;
        }

        File.WriteAllText(target, json);
    }

    /// <summary>校验 --out；不合法返回 null（调用方退回 stdout）。</summary>
    private static string? ValidateOutPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw)) return null;
        if (!string.Equals(Path.GetExtension(raw), ".json", StringComparison.OrdinalIgnoreCase)) return null;

        var full = Path.GetFullPath(raw);

        var appDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrEmpty(appDir) && IsUnder(full, appDir)) return null;

        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeachCraft");
        if (IsUnder(full, appData)) return null;

        return full;
    }

    private static bool IsUnder(string path, string root)
    {
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        return path.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static InstallKind ParseKind(string text) => text.ToLowerInvariant() switch
    {
        "inno" => InstallKind.InnoInstall,
        "inno-legacy" => InstallKind.InnoInstallLegacy,
        "portable" => InstallKind.PortableZip,
        "mac" => InstallKind.MacBundle,
        "mac-portable" => InstallKind.MacBundlePortable,
        "linux" => InstallKind.LinuxPortable,
        _ => InstallKind.Unknown,
    };

    /// <summary>
    /// 全局唤起框走查：打开悬浮框并可预填查询，输出截图与状态串。
    /// 覆盖空查询、本地结果、无匹配与「询问知微 Agent」行四种状态。
    /// 走查通道不注册系统热键、不写本机设置与最近使用记录。
    /// </summary>
    private static bool CaptureGlobalSummonIfRequested(
        IClassicDesktopStyleApplicationLifetime desktop,
        GlobalSummonWindow window,
        GlobalSummonViewModel viewModel,
        GlobalSummonController controller)
    {
        var args = desktop.Args ?? Array.Empty<string>();

        var settingsIndex = Array.IndexOf(args, "--global-summon-settings-shot");
        if (settingsIndex >= 0 && settingsIndex + 1 < args.Length)
        {
            var settingsTarget = Path.GetFullPath(args[settingsIndex + 1]);

            Dispatcher.UIThread.Post(async () =>
            {
                var settingsExitCode = 0;
                GlobalSummonSettingsWindow? settingsWindow = null;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(settingsTarget)!);

                    var settingsViewModel = new GlobalSummonSettingsViewModel(controller);
                    settingsWindow = new GlobalSummonSettingsWindow(settingsViewModel);
                    settingsWindow.Show();
                    await Task.Delay(400);
                    settingsWindow.UpdateLayout();
                    CaptureWindowTo(settingsWindow, settingsTarget);
                    File.WriteAllText(
                        settingsTarget + ".state.txt",
                        $"enabled={settingsViewModel.IsEnabled}; gesture={settingsViewModel.GestureText}; " +
                        $"status={settingsViewModel.StatusText}; platform_supported={settingsViewModel.IsPlatformSupported}");
                }
                catch (Exception ex)
                {
                    settingsExitCode = 1;
                    File.WriteAllText(settingsTarget + ".error.txt", ex.ToString());
                }
                finally
                {
                    settingsWindow?.Close();
                    desktop.Shutdown(settingsExitCode);
                }
            });

            return true;
        }

        var index = Array.IndexOf(args, "--global-summon-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        var queryIndex = Array.IndexOf(args, "--global-summon-query");
        var query = queryIndex >= 0 && queryIndex + 1 < args.Length ? args[queryIndex + 1] : null;
        var selectAsk = args.Contains("--global-summon-select-ask");

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                window.ShowForSummon(new GlobalSummonRequestedEventArgs(null, 0, false, 0, 0));
                if (!string.IsNullOrEmpty(query)) viewModel.Query = query;

                if (selectAsk)
                {
                    for (var i = viewModel.Rows.Count - 1; i >= 0; i--)
                    {
                        if (!viewModel.Rows[i].IsAskAgent) continue;
                        viewModel.SelectRow(i);
                        break;
                    }
                }

                await Task.Delay(450);
                window.UpdateLayout();
                window.CaptureTo(target);
                File.WriteAllText(target + ".state.txt", window.DescribeState());
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally { desktop.Shutdown(exitCode); }
        });

        return true;
    }

    /// <summary>
    /// 设置中心走查：打开指定分类并截图。
    /// <c>--settings-shot &lt;png&gt; [--settings-section &lt;key&gt;] [--settings-all] [--width N] [--height N]</c>
    ///
    /// 一律注入内存名单库，绝不读写开发者本机的 %LOCALAPPDATA%\TeachCraft\Rosters；
    /// 打开账号 / 集控 / 更新 / WorkBuddy 分类本身也不联网、不登录。
    /// </summary>
    private static bool CaptureSettingsIfRequested(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window)
    {
        var args = desktop.Args ?? Array.Empty<string>();
        var index = Array.IndexOf(args, "--settings-shot");
        if (index < 0 || index + 1 >= args.Length) return false;

        var target = Path.GetFullPath(args[index + 1]);
        var sectionIndex = Array.IndexOf(args, "--settings-section");
        var sectionKey = sectionIndex >= 0 && sectionIndex + 1 < args.Length ? args[sectionIndex + 1] : "general";
        var all = args.Contains("--settings-all");

        var widthIndex = Array.IndexOf(args, "--width");
        var width = widthIndex >= 0 && widthIndex + 1 < args.Length
                    && double.TryParse(args[widthIndex + 1], out var parsedWidth)
            ? parsedWidth : 0;
        var heightIndex = Array.IndexOf(args, "--height");
        var height = heightIndex >= 0 && heightIndex + 1 < args.Length
                     && double.TryParse(args[heightIndex + 1], out var parsedHeight)
            ? parsedHeight : 0;

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                TeachCraft.Roster.RosterLibrary.UseInMemory();

                await Task.Delay(900);
                if (width > 0) window.Width = width;
                if (height > 0) window.Height = height;
                await Task.Delay(400);

                var keys = all
                    ? SettingsSectionCatalog.All.Select(info => info.Key).ToArray()
                    : new[] { sectionKey };

                foreach (var key in keys)
                {
                    if (!SettingsSectionCatalog.TryFromKey(key, out var section))
                        throw new InvalidOperationException($"未知的设置分类：{key}");

                    await window.OpenSettingsAsync(section);
                    await Task.Delay(500);
                    window.UpdateLayout();

                    var path = all
                        ? Path.Combine(
                            Path.GetDirectoryName(target)!,
                            Path.GetFileNameWithoutExtension(target) + "-" + key + Path.GetExtension(target))
                        : target;

                    CaptureWindowTo(window, path);
                    File.WriteAllText(
                        path + ".state.txt",
                        $"section={key}; title={SettingsSectionCatalog.For(section).Title}; " +
                        $"open={window.DataContextAsMainViewModel?.Settings.IsOpen}; " +
                        $"compact={window.SettingsView.IsCompactLayout}; window={window.Bounds.Size}");
                }
            }
            catch (Exception ex)
            {
                exitCode = 1;
                File.WriteAllText(target + ".error.txt", ex.ToString());
            }
            finally { desktop.Shutdown(exitCode); }
        });

        return true;
    }

    private static void CaptureIfRequested(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window)
    {
        var args = desktop.Args ?? Array.Empty<string>();

        // 动效机会计划取证：--motion-evidence <目录> [--motion-reduce]。
        // 在真实 Avalonia 运行时里对 7 处动效补充逐项采样中间帧，写出 task-<N>-happy/reduced.txt。
        // 全程内存假数据，不联网、不写本机状态。
        var motionEvidenceIndex = Array.IndexOf(args, "--motion-evidence");
        if (motionEvidenceIndex >= 0 && motionEvidenceIndex + 1 < args.Length)
        {
            var motionDir = Path.GetFullPath(args[motionEvidenceIndex + 1]);
            var reduceMotion = args.Contains("--motion-reduce");
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(motionDir);
                    // 与其它走查一致：注入内存名单库，不读开发者本机 %LOCALAPPDATA%\TeachCraft\Rosters。
                    TeachCraft.Roster.RosterLibrary.UseInMemory();
                    await Task.Delay(600);
                    await Diagnostics.MotionEvidenceProbe.RunAsync(motionDir, window, reduceMotion);
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(Path.Combine(motionDir, "motion-evidence.error.txt"), ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        // 全局命令面板走查：打开面板并可预填查询，输出截图与状态串。
        // 走查通道一律注入内存使用记录（MainWindow 按命令行判定），不写本机 %LOCALAPPDATA%。
        var paletteShotIndex = Array.IndexOf(args, "--palette-shot");
        if (paletteShotIndex >= 0 && paletteShotIndex + 1 < args.Length)
        {
            var paletteTarget = Path.GetFullPath(args[paletteShotIndex + 1]);
            var paletteQueryIndex = Array.IndexOf(args, "--palette-query");
            var paletteQuery = paletteQueryIndex >= 0 && paletteQueryIndex + 1 < args.Length
                ? args[paletteQueryIndex + 1]
                : null;
            var paletteWidthIndex = Array.IndexOf(args, "--width");
            var paletteWidth = paletteWidthIndex >= 0 && paletteWidthIndex + 1 < args.Length
                && double.TryParse(args[paletteWidthIndex + 1], out var parsedPaletteWidth)
                ? parsedPaletteWidth
                : 0;
            var paletteHeightIndex = Array.IndexOf(args, "--height");
            var paletteHeight = paletteHeightIndex >= 0 && paletteHeightIndex + 1 < args.Length
                && double.TryParse(args[paletteHeightIndex + 1], out var parsedPaletteHeight)
                ? parsedPaletteHeight
                : 0;
            var paletteKeys = args.Contains("--palette-keys");
            var paletteFocus = args.Contains("--palette-focus");
            var paletteClosed = args.Contains("--palette-closed");

            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(paletteTarget)!);
                    if (paletteWidth > 0) window.Width = paletteWidth;
                    if (paletteHeight > 0) window.Height = paletteHeight;
                    await Task.Delay(900);
                    // --palette-closed：只截启动态，证明遮罩在没按 Ctrl+K 时是藏着的。
                    if (!paletteClosed) await window.ShowPaletteForShotAsync(paletteQuery);
                    window.UpdateLayout();
                    CaptureWindowTo(window, paletteTarget);
                    File.WriteAllText(paletteTarget + ".state.txt", window.DescribePaletteState());
                    if (paletteKeys) await window.RecordPaletteKeysAsync(paletteTarget + ".keys.txt");
                    if (paletteFocus) await window.RecordPaletteFocusRestoreAsync(paletteTarget + ".focus.txt");
                    if (args.Contains("--palette-dump-querybox"))
                        File.WriteAllText(paletteTarget + ".querybox.txt", window.DumpQueryBoxTree());
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(paletteTarget + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        // 安全设置抽屉走查：只用内存配置，不碰真实 %LOCALAPPDATA% 也不弹窗。
        var securityShotIndex = Array.IndexOf(args, "--security-shot");
        if (securityShotIndex >= 0 && securityShotIndex + 1 < args.Length)
        {
            var securityTarget = Path.GetFullPath(args[securityShotIndex + 1]);
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(securityTarget)!);
                    await Task.Delay(900);
                    await window.ShowForShotAsync("security");
                    var demoAuth = new CaptureSecurityAuthenticator();
                    var demoSettings = new NoopSecuritySettingsStore();
                    var demoRuntime = new SecurityRuntime(
                        true,
                        new WorkspaceLockService(demoSettings, demoAuth),
                        demoSettings,
                        demoAuth,
                        new SecuritySettings(AutoLockEnabled: true, IdleTimeoutMinutes: 10, ObscureContentWhenLocked: false));
                    var demoVm = new SecurityViewModel(demoRuntime);
                    demoVm.ApplyCaptureState(
                        autoLockEnabled: true,
                        minutes: 10,
                        obscureContent: false,
                        availability: SystemAuthAvailability.WindowsHelloReady,
                        feedback: "Windows Hello 验证已就绪（演示状态）。");
                    window.SettingsView.SecurityPanel.DataContext = demoVm;
                    await Task.Delay(600);
                    window.UpdateLayout();
                    CaptureWindowTo(window, securityTarget);
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(securityTarget + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        // 只读锁定界面走查：clear / obscure / transition / multi（带归位窗口演示）。
        var securityLockShotIndex = Array.IndexOf(args, "--security-lock-shot");
        if (securityLockShotIndex >= 0 && securityLockShotIndex + 1 < args.Length)
        {
            var lockTarget = Path.GetFullPath(args[securityLockShotIndex + 1]);
            var lockMode = securityLockShotIndex + 2 < args.Length
                ? args[securityLockShotIndex + 2]
                : "clear";
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                SeatGrid.App.SeatGridWindow? seatWindow = null;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(lockTarget)!);
                    await Task.Delay(900);
                    if (string.Equals(lockMode, "multi", StringComparison.OrdinalIgnoreCase))
                    {
                        seatWindow = new SeatGrid.App.SeatGridWindow();
                        seatWindow.LoadDemoData();
                        seatWindow.Show();
                        await Task.Delay(650);
                        seatWindow.UpdateLayout();
                        MountCaptureLockOverlay(seatWindow, "clear");
                        await Task.Delay(250);
                        seatWindow.UpdateLayout();
                        CaptureWindowTo(seatWindow, lockTarget);

                        window.UpdateLayout();
                        MountCaptureLockOverlay(window, "clear");
                        await Task.Delay(150);
                        window.UpdateLayout();
                        CaptureWindowTo(window, lockTarget + ".main.png");
                    }
                    else
                    {
                        window.UpdateLayout();
                        MountCaptureLockOverlay(window, lockMode);
                        await Task.Delay(250);
                        window.UpdateLayout();
                        CaptureWindowTo(window, lockTarget);
                    }
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(lockTarget + ".error.txt", ex.ToString());
                }
                finally
                {
                    seatWindow?.Close();
                    desktop.Shutdown(exitCode);
                }
            });
            return;
        }

        // 账号页走查：只用假账号与内存偏好，绝不装配真实服务、绝不发请求。
        var accountShotIndex = Array.IndexOf(args, "--account-shot");
        if (accountShotIndex >= 0 && accountShotIndex + 1 < args.Length)
        {
            var accountTarget = Path.GetFullPath(args[accountShotIndex + 1]);
            var state = accountShotIndex + 2 < args.Length ? args[accountShotIndex + 2] : "signedout";
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(accountTarget)!);
                    var fakeAccount = new CaptureAccountService();
                    if (string.Equals(state, "signedin", StringComparison.OrdinalIgnoreCase))
                        fakeAccount.SetSignedIn("示例教师");
                    var settings = new CaptureSettingsStore();
                    var runtime = new CloudRuntime(true, fakeAccount, null, null, settings, settings.Load());
                    var accountViewModel = new AccountViewModel(runtime);
                    accountViewModel.ApplyCaptureState(state);

                    var dialog = AccountWindow.OpenForCapture(accountViewModel, window);
                    await Task.Delay(600);
                    dialog.UpdateLayout();
                    CaptureWindowTo(dialog, accountTarget);
                    dialog.Close();
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(accountTarget + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        var homeworkShotIndex = Array.IndexOf(args, "--homework-shot");
        if (homeworkShotIndex >= 0 && homeworkShotIndex + 1 < args.Length)
        {
            var homeworkTarget = Path.GetFullPath(args[homeworkShotIndex + 1]);
            var homeworkWidthIndex = Array.IndexOf(args, "--width");
            var homeworkWidth = homeworkWidthIndex >= 0 && homeworkWidthIndex + 1 < args.Length
                && double.TryParse(args[homeworkWidthIndex + 1], out var parsedHomeworkWidth)
                ? parsedHomeworkWidth : 1440;
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(homeworkTarget)!);
                    var homeworkWindow = new Homework.App.HomeworkWindow(
                        new Homework.App.HomeworkViewModel(), isWalkthrough: true) { Width = homeworkWidth };
                    homeworkWindow.Show();
                    await Task.Delay(500);
                    var viewModel = (Homework.App.HomeworkViewModel)homeworkWindow.DataContext!;
                    if (!args.Contains("--home"))
                    {
                        viewModel.BeginNewBatch();
                        await Task.Delay(500);
                        var workspace = viewModel.Workspace!;
                        using var homeworkCache = new Homework.Core.Pages.PageThumbnailCache();
                        if (args.Contains("--homework-demo"))
                        {
                            var (demoImages, demoPdf) = CreateHomeworkDemoInputs(
                                args.Contains("--homework-stress") ? 40 : 2,
                                annotatedMatchDemo: args.Contains("--homework-ai-match-demo")
                                    || args.Contains("--homework-ai-match-running"));
                            workspace.ApplyPaste(Homework.Core.Roster.RosterPasteParser.Parse(
                                "八年级1班,01,苏晚晴\n八年级1班,02,陈屿\n八年级2班,01,许砚", "八年级1班"));
                            workspace.ImportImages(demoImages, homeworkCache, null, CancellationToken.None);
                            workspace.ImportPdf(demoPdf, homeworkCache, 150, null, CancellationToken.None);
                            if (workspace.VisiblePages.Count > 0)
                            {
                                workspace.SelectPage(workspace.VisiblePages[0]);
                                if (workspace.Students.Count > 0) workspace.MatchStudent(workspace.Students[0]);
                            }
                            if (args.Contains("--homework-ai-match-demo") && workspace.Batch.Pages.Count >= 3)
                            {
                                var b = workspace.Batch;
                                b.SetMatchRegion(new Homework.Core.Recognition.NormalizedRect(0.08d, 0.06d, 0.36d, 0.10d));
                                b.Match(b.Pages[1].Id, b.Students[1].Id);
                                b.SetMatchSuggestion(b.Pages[1].Id, new Homework.Core.Models.PageMatchSuggestion(
                                    true, "WorkBuddy 视觉识别为「陈屿」(学号 02)，末笔较淡，请老师确认"));
                                b.SetMatchSuggestion(b.Pages[2].Id, new Homework.Core.Models.PageMatchSuggestion(
                                    false, "姓名框为空白，未匹配学生"));
                                var snap = b.Snapshot(DateTimeOffset.Now);
                                workspace.RefreshFromExternalSnapshot(snap,
                                    new Homework.Core.Persistence.ExternalBatchSyncSignal(
                                        b.Id, "workbuddy-mcp", "match", DateTimeOffset.UtcNow,
                                        "直接匹配 1 页 · 待确认 1 页 · 未匹配/说明 1 页",
                                        CompletedCount: 3, TotalCount: b.Pages.Count,
                                        MatchedCount: 1, SuggestedCount: 1, UnmatchedCount: 1,
                                        HighlightPageId: b.Pages[1].Id,
                                        Phase: "done",
                                        ParallelAgentCount: 8,
                                        CurrentStepTitle: "WorkBuddy AI 匹配已实时同步",
                                        CurrentFocusLabel: $"{b.Name} · 第 2 页（陈屿）",
                                        ToolName: "homework_apply_ai_matches",
                                        IsRunning: false,
                                        RecentEntries:
                                        [
                                            new("14:32:20", "AI建议", "第2页 → 陈屿", "末笔较淡，待老师确认", "warning", b.Pages[1].Id),
                                            new("14:32:18", "未匹配", "第3页", "姓名框为空白，未匹配学生", "neutral", b.Pages[2].Id),
                                            new("14:32:15", "匹配", "第1页 → 苏晚晴", "姓名框清楚写出「苏晚晴」", "success", b.Pages[0].Id),
                                        ],
                                        Workers:
                                        [
                                            new("W1", "第1页 · 苏晚晴", "已匹配确认", "done", b.Pages[0].Id),
                                            new("W2", "第2页 · 陈屿", "待老师确认", "warning", b.Pages[1].Id),
                                            new("W3", "第3页", "姓名框为空白", "done", b.Pages[2].Id),
                                        ]));
                            }
                            else if (args.Contains("--homework-ai-match-running") && workspace.Batch.Pages.Count >= 3)
                            {
                                var b = workspace.Batch;
                                b.SetMatchRegion(new Homework.Core.Recognition.NormalizedRect(0.08d, 0.06d, 0.36d, 0.10d));
                                workspace.ApplyExternalProgressSignal(new Homework.Core.Persistence.ExternalBatchSyncSignal(
                                    b.Id, "workbuddy-mcp", "match-progress", DateTimeOffset.UtcNow,
                                    "8 路子代理正在并发识别姓名区域：第 2、3 页分析中",
                                    CompletedCount: 2, TotalCount: b.Pages.Count,
                                    MatchedCount: 1, SuggestedCount: 1, UnmatchedCount: 0,
                                    HighlightPageId: b.Pages[1].Id,
                                    Phase: "matching",
                                    ParallelAgentCount: 8,
                                    CurrentStepTitle: "WorkBuddy 8 个子代理并行匹配中",
                                    CurrentFocusLabel: $"{b.Name} · 第 2 页",
                                    ToolName: "homework_report_external_progress",
                                    IsRunning: true,
                                    ActivePageIds: [b.Pages[1].Id, b.Pages[2].Id],
                                    RecentEntries:
                                    [
                                        new("14:32:18", "AI建议", "第2页 → 陈屿", "字迹略淡，疑似陈屿", "warning", b.Pages[1].Id),
                                        new("14:32:15", "匹配", "第1页 → 苏晚晴", "精确匹配", "success", b.Pages[0].Id),
                                    ],
                                    Workers:
                                    [
                                        new("W1", "第1页", "已完成 · 苏晚晴", "done", b.Pages[0].Id),
                                        new("W2", "第2页", "疑似陈屿，复核字迹", "warning", b.Pages[1].Id),
                                        new("W3", "第3页", "并发识别姓名区…", "running", b.Pages[2].Id),
                                    ]));
                            }
                            else
                            {
                                workspace.ShowOnlyMatchedStudents = true;
                                workspace.SelectedStudent = workspace.Students.FirstOrDefault();
                            }
                            await Task.Delay(800);
                            if (args.Contains("--homework-dialogs"))
                            {
                                var optionsViewModel = new Homework.App.ExportOptionsViewModel
                                {
                                    OutputDirectory = Path.GetTempPath(),
                                };
                                optionsViewModel.UpdatePreview(workspace.Batch, new Homework.App.FileProbe());
                                var exportDialog = new Homework.App.ExportOptionsWindow(optionsViewModel);
                                exportDialog.Show();
                                await Task.Delay(500);
                                CaptureWindowTo(exportDialog, homeworkTarget + ".export.png");
                                exportDialog.Close(null);

                                var rosterDialog = new Homework.App.RosterImportWindow();
                                rosterDialog.Show();
                                var rosterPath = Path.Combine(Path.GetDirectoryName(homeworkTarget)!, "homework-roster.csv");
                                File.WriteAllText(rosterPath,
                                    "班级,学号,姓名\n八年级1班,01,苏晚晴\n八年级1班,02,陈屿\n八年级2班,01,许砚\n",
                                    new System.Text.UTF8Encoding(true));
                                rosterDialog.LoadForCapture(rosterPath);
                                await Task.Delay(500);
                                File.WriteAllText(homeworkTarget + ".roster.state.txt",
                                    rosterDialog.DescribeSelectionsForCapture());
                                CaptureWindowTo(rosterDialog, homeworkTarget + ".roster.png");
                                rosterDialog.Close(false);
                            }
                        }
                        homeworkWindow.CaptureTo(homeworkTarget);
                        File.WriteAllText(homeworkTarget + ".state.txt",
                        $"batch={workspace.Batch.Name}; pages={workspace.Batch.Pages.Count}; " +
                        $"students={workspace.Batch.Students.Count}; pending={workspace.PendingCount}; " +
                        $"incomplete={workspace.IncompleteStudentsCount}; " +
                        $"matched={workspace.Batch.Students.Count - workspace.IncompleteStudentsCount}; " +
                        $"canCommit={workspace.CanCommit}; window={homeworkWindow.Bounds.Size}");
                    }
                    else
                    {
                        if (args.Contains("--homework-home-live"))
                        {
                            var b1 = Homework.Core.Models.HomeworkBatch.Create("物理周测 · 第五章");
                            var cls1 = new Homework.Core.Models.HomeworkClass(Guid.NewGuid(), "八年级1班");
                            var st1 = new Homework.Core.Models.HomeworkStudent(Guid.NewGuid(), cls1.Id, "01", "苏晚晴");
                            var st2 = new Homework.Core.Models.HomeworkStudent(Guid.NewGuid(), cls1.Id, "02", "陈屿");
                            b1.LoadRoster([cls1], [st1, st2]);
                            var (demoImgs, _) = CreateHomeworkDemoInputs(3, annotatedMatchDemo: true);
                            b1.TryAddPage(demoImgs[0], Homework.Core.Models.HomeworkPageKind.Image, 1, "未知1", 800, 1100, out var hp1, out _);
                            b1.TryAddPage(demoImgs[1], Homework.Core.Models.HomeworkPageKind.Image, 1, "未知2", 800, 1100, out var hp2, out _);
                            b1.TryAddPage(demoImgs[2], Homework.Core.Models.HomeworkPageKind.Image, 1, "未知3", 800, 1100, out _, out _);
                            b1.Match(hp1!.Id, st1.Id);
                            b1.Match(hp2!.Id, st2.Id);
                            b1.SetMatchSuggestion(hp2.Id, new Homework.Core.Models.PageMatchSuggestion(true, "疑似陈屿，请确认"));
                            var sum1 = new Homework.App.BatchSummaryViewModel(b1);
                            sum1.Refresh();
                            sum1.ApplyExternalSignal(new Homework.Core.Persistence.ExternalBatchSyncSignal(
                                b1.Id, "workbuddy-mcp", "match-progress", DateTimeOffset.UtcNow,
                                "8 个子代理并行识别中",
                                CompletedCount: 2, TotalCount: 3, MatchedCount: 1, SuggestedCount: 1, UnmatchedCount: 1,
                                Phase: "matching", ParallelAgentCount: 8, CurrentStepTitle: "WorkBuddy 8 子代理并行中",
                                IsRunning: true));
                            viewModel.Batches.Add(sum1);

                            var b2 = Homework.Core.Models.HomeworkBatch.Create("几何随堂练");
                            b2.LoadRoster([cls1], [st1, st2]);
                            b2.TryAddPage(demoImgs[0], Homework.Core.Models.HomeworkPageKind.Image, 1, "未知1", 800, 1100, out var bp1, out _);
                            b2.Match(bp1!.Id, st1.Id);
                            var sum2 = new Homework.App.BatchSummaryViewModel(b2);
                            sum2.Refresh();
                            viewModel.Batches.Add(sum2);
                            viewModel.SetStatus("WorkBuddy 正在协同处理「物理周测 · 第五章」");

                            await Task.Delay(350);
                        }
                        homeworkWindow.CaptureTo(homeworkTarget);
                        File.WriteAllText(homeworkTarget + ".state.txt",
                            $"home={viewModel.IsHomeVisible}; batches={viewModel.Batches.Count}; window={homeworkWindow.Bounds.Size}");
                    }
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(homeworkTarget + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        // AI 批改按钮走查：合成 1 页 1 题，注入内存设置 / 模板与计数引擎。
        // 状态串是验收对象；PNG 只作留档（仓库口径：图像读取不受支持，视觉验收 INCONCLUSIVE）。
        var homeworkGradingShotIndex = Array.IndexOf(args, "--homework-grading-shot");
        if (homeworkGradingShotIndex >= 0 && homeworkGradingShotIndex + 1 < args.Length)
        {
            var gradingTarget = Path.GetFullPath(args[homeworkGradingShotIndex + 1]);
            var gradingWidthIndex = Array.IndexOf(args, "--width");
            var gradingWidth = gradingWidthIndex >= 0 && gradingWidthIndex + 1 < args.Length
                && double.TryParse(args[gradingWidthIndex + 1], out var parsedGradingWidth)
                ? parsedGradingWidth : 1440;
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(gradingTarget)!);
                    var (demoImages, _) = CreateHomeworkDemoInputs(1);
                    var template = new Homework.Core.Grading.GradingTemplate(
                        Guid.NewGuid(), "演示布置作业", 800, 1100,
                        Homework.Core.Grading.GradingAnswerSource.TeacherAnswerSheet,
                        Homework.Core.Grading.GradingAnswerSheetForm.SameLayoutAsPaper,
                        Homework.Core.Grading.GradingScoreMode.Correctness,
                        [
                            new Homework.Core.Grading.GradingQuestion(
                                "1", "第 1 题",
                                new Homework.Core.Recognition.NormalizedRect(0.1, 0.1, 0.8, 0.3), "3", 5),
                        ]);
                    var settingsStore = new CaptureGradingSettingsStore(
                        new Homework.Core.Grading.HomeworkGradingSettings(
                            Enabled: true,
                            BaseUrl: "https://grader.example.test/v1",
                            Model: "walkthrough",
                            ApiKey: "sk-walkthrough",
                            ConfirmBeforeRun: false));
                    var templateStore = new CaptureGradingTemplateStore([template]);
                    var engine = new CaptureGradingEngine();

                    var gradingWindow = new Homework.App.HomeworkWindow(
                        new Homework.App.HomeworkViewModel(),
                        isWalkthrough: true,
                        gradingSettingsStore: settingsStore,
                        gradingTemplateStore: templateStore,
                        gradingEngine: engine)
                    { Width = gradingWidth };
                    gradingWindow.Show();
                    await Task.Delay(500);
                    var gradingViewModel = (Homework.App.HomeworkViewModel)gradingWindow.DataContext!;
                    gradingViewModel.BeginNewBatch();
                    await Task.Delay(300);
                    var gradingWorkspace = gradingViewModel.Workspace!;
                    gradingWorkspace.ApplyPaste(Homework.Core.Roster.RosterPasteParser.Parse(
                        "八年级1班,01,苏晚晴", "八年级1班"));
                    using var gradingCache = new Homework.Core.Pages.PageThumbnailCache();
                    gradingWorkspace.ImportImages(demoImages, gradingCache, null, CancellationToken.None);
                    if (gradingWorkspace.VisiblePages.Count > 0)
                    {
                        gradingWorkspace.SelectPage(gradingWorkspace.VisiblePages[0]);
                        if (gradingWorkspace.Students.Count > 0)
                            gradingWorkspace.MatchStudent(gradingWorkspace.Students[0]);
                    }
                    await Task.Delay(400);

                    var gradingButton = gradingWindow.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => string.Equals(
                            AutomationProperties.GetName(b), "AI 批改", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException("走查找不到 AI 批改按钮。");

                    // 主图是启用态：能看见模板选择与 AI 批改按钮；忙碌态另存一张。
                    gradingWindow.CaptureTo(gradingTarget);

                    // 第一次点击进入忙碌并停在第一次引擎调用上；忙碌中再点一次必须被闸门挡下。
                    gradingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!gradingViewModel.IsBusy && DateTime.UtcNow < deadline) await Task.Delay(20);
                    if (!gradingViewModel.IsBusy) throw new InvalidOperationException("批改未进入忙碌状态。");
                    var enabledWhileBusy = gradingButton.IsEnabled;
                    var busyTemplate = gradingWorkspace.SelectedGradingTemplate?.Name;
                    await Task.Delay(150);
                    gradingWindow.CaptureTo(gradingTarget + ".busy.png");

                    gradingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(200);
                    var callsAfterSecondClick = engine.CallCount;
                    engine.Release();
                    deadline = DateTime.UtcNow.AddSeconds(10);
                    while (gradingViewModel.IsBusy && DateTime.UtcNow < deadline) await Task.Delay(20);
                    var busyAfterFinish = gradingViewModel.IsBusy;

                    // —— todo 31：三条入口（布置作业 / 批改设置 / 云存档）——
                    var entryButtons = gradingWindow.GetVisualDescendants().OfType<Button>().ToList();
                    var templateEntryButton = entryButtons.FirstOrDefault(b => string.Equals(
                            AutomationProperties.GetName(b), "布置作业", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException("走查找不到「布置作业…」入口按钮。");
                    var settingsEntryButton = entryButtons.FirstOrDefault(b => string.Equals(
                            AutomationProperties.GetName(b), "批改设置", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException("走查找不到「批改设置」入口按钮。");
                    var archiveEntryButton = entryButtons.FirstOrDefault(b => string.Equals(
                            AutomationProperties.GetName(b), "云存档", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException("走查找不到「云存档…」入口按钮。");
                    var manualButton = entryButtons.FirstOrDefault(b => string.Equals(
                            AutomationProperties.GetName(b), "人工批改", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException("走查找不到「人工批改」按钮。");

                    // 批改设置：弹出独立双栏设置窗口 → 数出必填四字段 + 云存档开关 → 改地址保存 →
                    // 走查存储确实收到（走 TrySave 路径）→ AI 批改按钮保持可用。
                    settingsEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(250);
                    var settingsWindow = desktop.Windows
                        .OfType<Homework.App.Grading.GradingSettingsWindow>().FirstOrDefault()
                        ?? throw new InvalidOperationException("走查找不到批改设置窗口。");
                    string[] requiredSettingsFields = ["批改开关", "接口地址", "模型", "API 密钥"];
                    var settingsFields = settingsWindow.GetVisualDescendants()
                        .Select(AutomationProperties.GetName)
                        .Count(n => n is not null && requiredSettingsFields.Contains(n, StringComparer.Ordinal));
                    var archiveSwitchPresent = settingsWindow.GetVisualDescendants()
                        .Any(c => string.Equals(AutomationProperties.GetName(c), "云存档开关", StringComparison.Ordinal));
                    var keyBox = settingsWindow.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => string.Equals(AutomationProperties.GetName(t), "API 密钥", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException("走查找不到 API 密钥输入框。");
                    var keyMasked = keyBox.PasswordChar != '\0';
                    var urlBox = settingsWindow.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => string.Equals(AutomationProperties.GetName(t), "接口地址", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException("走查找不到接口地址输入框。");
                    urlBox.Text = "https://grader.example.test/v2";
                    var saveSettingsButton = settingsWindow.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => string.Equals(AutomationProperties.GetName(b), "保存批改设置", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException("走查找不到「保存批改设置」按钮。");
                    saveSettingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(250);
                    var settingsAfterSave = settingsStore.Settings;
                    var settingsSaved = string.Equals(settingsAfterSave.BaseUrl, "https://grader.example.test/v2", StringComparison.Ordinal);
                    var canRunAfterSave = gradingButton.IsEnabled;
                    settingsEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(150);

                    // 批改模板：清空模板让「人工批改」置灰 → 入口打开编辑器（导入回调必须已被宿主注入）→
                    // 框选并保存 → 回主窗口后下拉出现模板、人工批改 / 按题批解锁。
                    templateStore.Templates = [];
                    gradingWindow.ReloadGradingOptions();
                    await Task.Delay(150);
                    var manualBeforeTemplate = manualButton.IsEnabled;
                    templateEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    deadline = DateTime.UtcNow.AddSeconds(5);
                    Homework.App.Grading.GradingTemplateWindow? editorWindow = null;
                    while (editorWindow is null && DateTime.UtcNow < deadline)
                    {
                        editorWindow = desktop.Windows
                            .OfType<Homework.App.Grading.GradingTemplateWindow>()
                            .FirstOrDefault();
                        if (editorWindow is null) await Task.Delay(20);
                    }

                    if (editorWindow is null)
                        throw new InvalidOperationException("布置作业入口没有打开编辑器。");
                    var editorVm = editorWindow.ViewModel;
                    var importCallbackAssigned = editorVm.ImportAnswerSheetAsync is not null;
                    editorVm.AddRegion(new Homework.Core.Recognition.NormalizedRect(0.12, 0.12, 0.6, 0.2));
                    editorVm.Questions[0].Answer = "3";
                    var templateSaved = editorVm.SaveTemplate();
                    editorWindow.Close();
                    deadline = DateTime.UtcNow.AddSeconds(5);
                    while (manualButton.IsEnabled == manualBeforeTemplate && DateTime.UtcNow < deadline) await Task.Delay(20);
                    await Task.Delay(250);
                    var templateCombo = gradingWindow.GetVisualDescendants().OfType<ComboBox>()
                        .FirstOrDefault(c => string.Equals(AutomationProperties.GetName(c), "已布置作业", StringComparison.Ordinal));
                    var templateCount = templateCombo?.ItemsSource?
                        .OfType<Homework.Core.Grading.GradingTemplate>().Count() ?? 0;
                    // 这里必须先拍下解锁结果：后面的 noTemplate 探针会清空模板，把人工批改重新置灰。
                    var manualUnlockedAfterTemplate = manualButton.IsEnabled;
                    var questionMajorUnlocked = entryButtons.First(b => string.Equals(
                            AutomationProperties.GetName(b), "按题批", StringComparison.Ordinal)).IsEnabled;

                    // 云存档：开关关 → 入口置灰；开关开 → 可点且窗口打开并看到本批页数（零请求）。
                    settingsStore.Settings = settingsAfterSave with { CloudArchiveEnabled = false };
                    gradingWindow.ReloadGradingOptions();
                    await Task.Delay(150);
                    var archiveDisabledWhenOff = archiveEntryButton.IsEnabled;
                    settingsStore.Settings = settingsAfterSave with { CloudArchiveEnabled = true };
                    gradingWindow.ReloadGradingOptions();
                    await Task.Delay(150);
                    var archiveEnabledWhenOn = archiveEntryButton.IsEnabled;
                    archiveEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    deadline = DateTime.UtcNow.AddSeconds(5);
                    Homework.App.Cloud.CloudArchiveWindow? archiveWindow = null;
                    while (archiveWindow is null && DateTime.UtcNow < deadline)
                    {
                        archiveWindow = desktop.Windows
                            .OfType<Homework.App.Cloud.CloudArchiveWindow>()
                            .FirstOrDefault();
                        if (archiveWindow is null) await Task.Delay(20);
                    }

                    if (archiveWindow is null)
                        throw new InvalidOperationException("云存档入口没有打开云存档窗口。");
                    var archivePapers = archiveWindow.ViewModel.PaperCount;
                    var archiveRequests = archiveWindow.ViewModel.RequestCount;
                    archiveWindow.Close();
                    await Task.Delay(200);

                    // 关闭开关：按钮置灰且提示含「未启用」；即使事件被强行触发也不得调用引擎。
                    settingsStore.Settings = settingsStore.Settings with { Enabled = false };
                    gradingWindow.ReloadGradingOptions();
                    await Task.Delay(100);
                    var disabledEnabled = gradingButton.IsEnabled;
                    var disabledTip = ToolTip.GetTip(gradingButton) as string ?? "";
                    gradingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(100);
                    var callsAfterDisabledClick = engine.CallCount;

                    // 没有模板：同样置灰，提示说明先建模板。
                    settingsStore.Settings = settingsStore.Settings with { Enabled = true };
                    templateStore.Templates = [];
                    gradingWindow.ReloadGradingOptions();
                    await Task.Delay(100);
                    var noTemplateEnabled = gradingButton.IsEnabled;
                    var noTemplateTip = ToolTip.GetTip(gradingButton) as string ?? "";

                    var state =
                        $"button=AI 批改; enabled={enabledWhileBusy}; busy=True; template={busyTemplate}; " +
                        $"clicks=2; engineCalls={callsAfterSecondClick}; busyAfterFinish={busyAfterFinish}; " +
                        $"window={gradingWindow.Bounds.Size}\n" +
                        $"entries: templateEntry=True; settingsEntry=True; settingsFields={settingsFields}; " +
                        $"archiveSwitch={archiveSwitchPresent}; keyMasked={keyMasked}; " +
                        $"settingsSaved={settingsSaved}; canRunAfterSave={canRunAfterSave}; " +
                        $"importCallback={importCallbackAssigned}; templateSaved={templateSaved}; " +
                        $"manualUnlocked={manualUnlockedAfterTemplate}; questionMajorUnlocked={questionMajorUnlocked}; templates={templateCount}; " +
                        $"archiveEntry=True; archiveDisabledWhenOff={archiveDisabledWhenOff}; " +
                        $"archiveEnabledWhenOn={archiveEnabledWhenOn}; archivePapers={archivePapers}; " +
                        $"archiveRequests={archiveRequests}\n" +
                        $"disabled: enabled={disabledEnabled}; tooltip={disabledTip}; " +
                        $"engineCallsAfterClick={callsAfterDisabledClick}\n" +
                        $"noTemplate: enabled={noTemplateEnabled}; template=None; tooltip={noTemplateTip}";
                    if (state.Contains("sk-walkthrough", StringComparison.Ordinal))
                        throw new InvalidOperationException("走查状态串泄露了 API key。");
                    File.WriteAllText(gradingTarget + ".state.txt", state);
                    Console.WriteLine(state);
                    gradingWindow.Close();
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(gradingTarget + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        // AI 批改可视化增强走查：合成 3 名学生（苏晚晴 / 陈屿 / 许砚）与 4 题真实版面作业页，
        // 依次截取实时批改 HUD+扫光、完成摘要+画布选中呼出框+逐题复核、放大复核、1120 窄屏、班级进度表五态图。
        var vizShotIndex = Array.IndexOf(args, "--homework-grading-viz-shot");
        if (vizShotIndex >= 0 && vizShotIndex + 1 < args.Length)
        {
            var vizPrefix = Path.GetFullPath(args[vizShotIndex + 1]);
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(vizPrefix)!);
                    var demoImages = CreateRealisticWorksheetDemoInputs();
                    var q1Rect = new Homework.Core.Recognition.NormalizedRect(0.08, 0.14, 0.76, 0.14);
                    var q2Rect = new Homework.Core.Recognition.NormalizedRect(0.08, 0.32, 0.76, 0.16);
                    var q3Rect = new Homework.Core.Recognition.NormalizedRect(0.08, 0.52, 0.76, 0.18);
                    var q4Rect = new Homework.Core.Recognition.NormalizedRect(0.08, 0.74, 0.76, 0.16);
                    var template = new Homework.Core.Grading.GradingTemplate(
                        Guid.NewGuid(), "八年级数学第 3 次作业", 900, 1260,
                        Homework.Core.Grading.GradingAnswerSource.TeacherAnswerSheet,
                        Homework.Core.Grading.GradingAnswerSheetForm.SameLayoutAsPaper,
                        Homework.Core.Grading.GradingScoreMode.Points,
                        [
                            new Homework.Core.Grading.GradingQuestion("1", "第 1 题", q1Rect, "B", 3d),
                            new Homework.Core.Grading.GradingQuestion("2", "第 2 题", q2Rect, "x = ±2", 4d),
                            new Homework.Core.Grading.GradingQuestion("3", "第 3 题", q3Rect, "24", 5d),
                            new Homework.Core.Grading.GradingQuestion("4", "第 4 题", q4Rect, "12 cm", 6d),
                        ]);

                    var settingsStore = new CaptureGradingSettingsStore(
                        new Homework.Core.Grading.HomeworkGradingSettings(
                            Enabled: true,
                            BaseUrl: "https://grader.example.test/v1",
                            Model: "walkthrough",
                            ApiKey: "sk-walkthrough",
                            ConfirmBeforeRun: false));
                    var templateStore = new CaptureGradingTemplateStore([template]);
                    var vizEngine = new CaptureGradingVizEngine();

                    var vizWindow = new Homework.App.HomeworkWindow(
                        new Homework.App.HomeworkViewModel(),
                        isWalkthrough: true,
                        gradingSettingsStore: settingsStore,
                        gradingTemplateStore: templateStore,
                        gradingEngine: vizEngine)
                    { Width = 1440, Height = 920 };
                    vizWindow.Show();
                    await Task.Delay(500);

                    var vm = (Homework.App.HomeworkViewModel)vizWindow.DataContext!;
                    vm.BeginNewBatch();
                    await Task.Delay(300);
                    var ws = vm.Workspace!;
                    ws.ApplyPaste(Homework.Core.Roster.RosterPasteParser.Parse(
                        "八年级1班,01,苏晚晴\n八年级1班,02,陈屿\n八年级1班,03,许砚", "八年级1班"));
                    using var cache = new Homework.Core.Pages.PageThumbnailCache();
                    ws.ImportImages(demoImages, cache, null, CancellationToken.None);
                    for (var i = 0; i < 3 && ws.VisiblePages.Count > 0 && i < ws.Students.Count; i++)
                    {
                        ws.SelectPage(ws.VisiblePages[0]);
                        var nextStudent = ws.Students.FirstOrDefault(s => !s.IsComplete);
                        if (nextStudent is not null) ws.MatchStudent(nextStudent);
                    }
                    ws.ShowAllPages = true;
                    ws.SelectPage(ws.VisiblePages[0]);
                    await Task.Delay(400);

                    var aiBtn = vizWindow.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => string.Equals(
                            AutomationProperties.GetName(b), "AI 批改", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException("找不到 AI 批改按钮。");

                    // 1) 实时批改中（第 1 页第 3 题停在扫光扫描状态，前 2 题已出胶囊与分布条）
                    aiBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await vizEngine.WaitUntilPausedAtThirdAsync();
                    await Task.Delay(320);
                    vizWindow.CaptureTo(vizPrefix + ".live.png");

                    // 放行完成全部 3 页共 12 题
                    vizEngine.Release();
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    while (vm.IsBusy && DateTime.UtcNow < deadline) await Task.Delay(30);
                    await Task.Delay(300);

                    // 2) 批改完成：完成摘要条 + 画布选中第 2 题悬浮呼出卡 + 升级版逐题复核卡
                    ws.SelectPage(ws.VisiblePages[0]);
                    ws.SelectGradingQuestion("2");
                    await Task.Delay(250);
                    vizWindow.CaptureTo(vizPrefix + ".reviewed.png");

                    // 3) 放大逐题复核 + 窄屏 1120×680 验证不裁切
                    ws.IsReviewPanelExpanded = true;
                    await Task.Delay(220);
                    vizWindow.CaptureTo(vizPrefix + ".expanded.png");

                    ws.IsReviewPanelExpanded = false;
                    vizWindow.Width = 1120;
                    vizWindow.Height = 680;
                    await Task.Delay(280);
                    vizWindow.CaptureTo(vizPrefix + ".narrow.png");

                    // 4) 进入按题批 + 打开班级进度表（批改设置已独立为弹窗，不再占左栏）
                    vizWindow.Width = 1440;
                    vizWindow.Height = 920;
                    await Task.Delay(180);
                    vizWindow.CaptureTo(vizPrefix + ".settings.png");

                    ws.IsQuestionMajor = true;
                    await Task.Delay(250);
                    vizWindow.CaptureTo(vizPrefix + ".qmajor.png");

                    ws.IsQuestionMajor = false;
                    ws.IsProgressView = true;
                    await Task.Delay(260);
                    vizWindow.CaptureTo(vizPrefix + ".progress.png");

                    vizWindow.Close();
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(vizPrefix + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        // 成卷 · PaperCraft 走查：载入示例试卷并渲染 B4 横版双栏密封线、教师答案卷及配套答题卡。
        var papercraftShotIndex = Array.IndexOf(args, "--papercraft-shot");
        if (papercraftShotIndex >= 0 && papercraftShotIndex + 1 < args.Length)
        {
            var pcPrefix = Path.GetFullPath(args[papercraftShotIndex + 1]);
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(pcPrefix)!);
                    var pcVm = new PaperCraft.App.PaperCraftViewModel();
                    var pcWindow = new PaperCraft.App.PaperCraftWindow(
                        pcVm,
                        openWorkBuddyRequested: () => { },
                        gradingSettingsStore: new Homework.Core.Grading.NoopHomeworkGradingSettingsStore(),
                        isWalkthrough: true);
                    pcWindow.Show();
                    await Task.Delay(260);

                    // 构建接近真题印刷效果的 8K 物理组卷演示（含 4 栏/2×2 选项对齐、居中题图及图注、实验表格穿插）
                    byte[] MakeShotDiagram(string label)
                    {
                        using var bmp = new SkiaSharp.SKBitmap(640, 420);
                        using var c = new SkiaSharp.SKCanvas(bmp);
                        c.Clear(SkiaSharp.SKColors.White);
                        using var p = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#1F1D1A"), StrokeWidth = 4, Style = SkiaSharp.SKPaintStyle.Stroke, IsAntialias = true };
                        using var txt = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#1F1D1A"), IsAntialias = true };
                        using var tf = SkiaSharp.SKTypeface.FromFamilyName("Microsoft YaHei") ?? SkiaSharp.SKTypeface.Default;
                        using var font = new SkiaSharp.SKFont(tf, 36);
                        c.DrawRect(90, 80, 460, 260, p);
                        c.DrawCircle(320, 210, 68, p);
                        c.DrawLine(20, 210, 90, 210, p);
                        c.DrawLine(550, 210, 620, 210, p);
                        c.DrawText(label, 320, 224, SkiaSharp.SKTextAlign.Center, font, txt);
                        using var img = SkiaSharp.SKImage.FromBitmap(bmp);
                        return img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90).ToArray();
                    }

                    var d1 = MakeShotDiagram("R1 / R2");
                    var opts = new[] { "甲", "乙", "丙" }.Select(MakeShotDiagram).ToArray();
                    var shotPaper = new PaperCraft.Core.ParsedExamPaper(
                        null,
                        "2026—2027 学年度第一学期物理阶段测试卷",
                        "九年级第二次段考 · B4/8K 双栏标准排印",
                        [
                            new PaperCraft.Core.ParsedExamQuestion(
                                "1", "一、单项选择题（本大题共 3 小题，每小题 3 分，共 9 分）在每小题列出的四个选项中，只有一个是正确的。",
                                "以下描述中属于扩散现象的是（    ）",
                                "A. 水鸟齐飞    B. 花香四溢    C. 落叶纷飞    D. 白雪飞舞",
                                "B", "花香四溢属于分子热运动扩散现象。", 3d, PaperCraft.Core.ParsedQuestionKind.SingleChoice),
                            new PaperCraft.Core.ParsedExamQuestion(
                                "2", "一、单项选择题（本大题共 3 小题，每小题 3 分，共 9 分）在每小题列出的四个选项中，只有一个是正确的。",
                                "如图所示电路，闭合开关 S，定值电阻 R1 与 R2 两端电压关系正确的是（    ）",
                                "A. 电源总电压 6 V    B. 电压表测 R1 两端电压    C. 串联电流处处相等    D. 总电阻大于分电阻",
                                "C", "串联电路中电流处处相等。", 3d, PaperCraft.Core.ParsedQuestionKind.SingleChoice,
                                [d1], [new PaperCraft.Core.ParsedExamImage(d1, 200, 130)],
                                [new PaperCraft.Core.ExamTextBlock("如图所示电路，闭合开关 S，定值电阻 R1 与 R2 两端电压关系正确的是（    ）"), new PaperCraft.Core.ExamImageBlock([new PaperCraft.Core.ParsedExamImage(d1, 200, 130)], "第 2 题图")]),
                            new PaperCraft.Core.ParsedExamQuestion(
                                "3", "一、单项选择题（本大题共 3 小题，每小题 3 分，共 9 分）在每小题列出的四个选项中，只有一个是正确的。",
                                "比较甲、乙、丙三个探究电路实验装置，电流表均正常连接的是（    ）",
                                "A. 甲、乙正确    B. 仅甲正确    C. 乙、丙正确    D. 仅丙正确",
                                "A", "规范接法保证电流正入负出。", 3d, PaperCraft.Core.ParsedQuestionKind.SingleChoice,
                                opts, opts.Select(b => new PaperCraft.Core.ParsedExamImage(b, 140, 92)).ToArray(),
                                [new PaperCraft.Core.ExamTextBlock("比较甲、乙、丙三个探究电路实验装置，电流表均正常连接的是（    ）"), new PaperCraft.Core.ExamImageBlock(opts.Select(b => new PaperCraft.Core.ParsedExamImage(b, 140, 92)).ToArray(), "甲    乙    丙")]),
                            new PaperCraft.Core.ParsedExamQuestion(
                                "4", "二、实验探究题（共 6 分）",
                                "(1) 测量定值电阻阻值时记录下表实验数据：\n(2) 由表可知定值电阻阻值为 ________ Ω。",
                                null, "10.0", "根据欧姆定律 R=U/I 计算平均值。", 6d, PaperCraft.Core.ParsedQuestionKind.ShortAnswer,
                                ContentBlocks: [
                                    new PaperCraft.Core.ExamTextBlock("(1) 测量定值电阻阻值时记录下表实验数据："),
                                    new PaperCraft.Core.ExamTableBlock([["实验序号", "1", "2", "3"], ["电压 U / V", "1.0", "2.0", "2.5"], ["电流 I / A", "0.10", "0.20", "0.25"]]),
                                    new PaperCraft.Core.ExamTextBlock("(2) 由表可知该定值电阻阻值为 ________ Ω。"),
                                ]),
                            new PaperCraft.Core.ParsedExamQuestion(
                                "5", "三、作图题（第 5 题 3 分）",
                                "如图所示，请画出弹簧测力计挂钩对物块的拉力 F 的示意图。",
                                null, "略", "沿绳方向向上作带箭头的线段。", 3d, PaperCraft.Core.ParsedQuestionKind.ShortAnswer,
                                [d1], [new PaperCraft.Core.ParsedExamImage(d1, 200, 130)],
                                [new PaperCraft.Core.ExamTextBlock("如图所示，请画出弹簧测力计挂钩对物块的拉力 F 的示意图。"), new PaperCraft.Core.ExamImageBlock([new PaperCraft.Core.ParsedExamImage(d1, 200, 130)], "第 5 题图")]),
                            new PaperCraft.Core.ParsedExamQuestion(
                                "6", "四、计算题（第 6 题 6 分）",
                                "把质量为 5 kg、初温为 20 ℃ 的水加热到 70 ℃，消耗天然气 0.05 m³。求：(1) 水吸收的热量；(2) 燃气灶烧水的效率。",
                                null, "1.05×10⁶ J；52.5%", "Q吸=cmΔt。", 6d, PaperCraft.Core.ParsedQuestionKind.ShortAnswer),
                        ],
                        []);
                    pcVm.ApplyParsedPaper(shotPaper, "8K 精排物理演示卷");
                    await Task.Delay(260);
                    CaptureWindowTo(pcWindow, pcPrefix + ".student.png");

                    pcVm.PreviewKind = PaperCraft.App.PaperPreviewKind.TeacherAnswers;
                    await Task.Delay(220);
                    CaptureWindowTo(pcWindow, pcPrefix + ".teacher.png");

                    pcVm.PreviewKind = PaperCraft.App.PaperPreviewKind.AnswerCard;
                    await Task.Delay(220);
                    CaptureWindowTo(pcWindow, pcPrefix + ".answercard.png");

                    pcVm.AnswerCardStyle = PaperCraft.Core.ExamAnswerCardStyle.Zhixuewang;
                    await Task.Delay(240);
                    CaptureWindowTo(pcWindow, pcPrefix + ".zhixue.png");

                    var agentWin = pcWindow.OpenAgentWindow();
                    await Task.Delay(260);
                    CaptureWindowTo(agentWin, pcPrefix + ".agent.png");

                    // 合成离线走查态（零联网）：验证「上一步工具已自动收起 + 当前思考展开渐变流式输出」与「整轮完成自动收起」
                    var agentVm = agentWin.ViewModel;
                    agentVm.Messages.Add(new PaperCraft.App.Agent.PaperCraftTurnViewModel(
                        isUser: true,
                        text: "把配套答题卡切到智学网 1:1 样式（10 位考号），并检查一下分值合计。"));
                    var liveTurn = new PaperCraft.App.Agent.PaperCraftTurnViewModel(
                        isUser: false,
                        text: string.Empty,
                        isRunning: true,
                        modelName: "cn:hy4flash-free");
                    liveTurn.ActivePhaseText = "第 2 轮 · 正在深度思考并汇总修改结果…";
                    liveTurn.LiveElapsedText = "1.4s";
                    liveTurn.UpsertStep(new PaperCraft.App.Agent.PaperCraftAgentStep(
                        Round: 1, Kind: "tool", Title: "调整版面与答题卡设置",
                        Content: "答题卡样式=Zhixuewang、考号位数=10",
                        TimeLabel: "15:58:02", StepId: "walk-tool-1", Status: "done", DurationMs: 42,
                        ToolName: "update_settings",
                        ToolArgumentsJson: "{\n  \"answerCardStyle\": \"Zhixuewang\",\n  \"zhixueExamIdDigits\": 10\n}",
                        ToolResultJson: "{\n  \"ok\": true,\n  \"changedCount\": 2\n}",
                        Success: true, Tone: "success"));
                    liveTurn.UpsertStep(new PaperCraft.App.Agent.PaperCraftAgentStep(
                        Round: 2, Kind: "reasoning", Title: "第 2 轮深度思考",
                        Content: "已成功将答题卡切换为 1:1 智学网两栏 B4 版面并将准考证号调整为 10 位填涂格。接下来核对整卷 6 道题的分值合计：单选 3 题共 9 分，实验探究 6 分，作图 3 分，计算 6 分，总计 24 分，所有题号顺序完整无遗漏，可以整理简洁的修改清单回复老师。",
                        TimeLabel: "15:58:03", StepId: "walk-think-2", Status: "running", DurationMs: 820));
                    agentVm.Messages.Add(liveTurn);
                    await Task.Delay(380);
                    CaptureWindowTo(agentWin, pcPrefix + ".agent-live.png");

                    liveTurn.UpsertStep(new PaperCraft.App.Agent.PaperCraftAgentStep(
                        Round: 2, Kind: "reasoning", Title: "第 2 轮深度思考",
                        Content: "已核对整卷 6 题共 24 分，智学网 10 位考号设置完成。",
                        TimeLabel: "15:58:04", StepId: "walk-think-2", Status: "done", DurationMs: 910));
                    liveTurn.Complete(new PaperCraft.App.Agent.PaperCraftAgentRunResult(
                        AssistantText: "已为你完成以下修改并自动进入撤销栈：\n\n- **答题卡样式**：已切换为 **智学网 1:1 样式**，准考证号改为 **10 位**。\n- **分值体检**：整卷共 **6 题 · 24 分**（单选 9 分、实验探究 6 分、作图 3 分、计算 6 分），无漏答与重复题号。\n\n如需恢复原样式，可随时点击顶栏 **「撤销」**。",
                        Actions:
                        [
                            new PaperCraft.App.Agent.PaperCraftAgentActionBadge("update_settings", "已调设置", "答题卡样式=Zhixuewang、考号位数=10", "success", true, null, PaperCraft.App.PaperPreviewKind.AnswerCard, 1),
                        ],
                        TotalDurationMs: 1840,
                        TotalRounds: 2,
                        ModelName: "cn:hy4flash-free"));
                    await Task.Delay(340);
                    CaptureWindowTo(agentWin, pcPrefix + ".agent-done.png");
                    agentWin.Close();

                    var zxPdf = pcPrefix + ".zhixue.pdf";
                    PaperCraft.Core.ExamAnswerCardGenerator.SaveAnswerCardPdf(
                        zxPdf, shotPaper, pcVm.BuildSettings().EffectiveHeader,
                        PaperCraft.Core.ExamAnswerCardStyle.Zhixuewang,
                        pdfDpi: 600,
                        zhixueConfig: pcVm.BuildSettings().EffectiveZhixueCard);
                    if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
                    {
                        using var zxFs = File.OpenRead(zxPdf);
                        using var zxBmp = PDFtoImage.Conversion.ToImage(
                            zxFs, 0, leaveOpen: true, password: null,
                            options: new PDFtoImage.RenderOptions { Width = 2200, WithAspectRatio = true });
                        using var zxImg = SkiaSharp.SKImage.FromBitmap(zxBmp);
                        using var zxData = zxImg.Encode(SkiaSharp.SKEncodedImageFormat.Png, 95);
                        File.WriteAllBytes(pcPrefix + ".zhixue-card.png", zxData.ToArray());
                    }

                    var pdfOut = pcPrefix + ".student.pdf";
                    PaperCraft.Core.ExamPaperPdfRenderer.SavePdf(pdfOut, shotPaper, pcVm.BuildSettings(), teacherAnswerEdition: false);
                    if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
                    {
                        using var pdfFs = File.OpenRead(pdfOut);
                        using var pdfPageBmp = PDFtoImage.Conversion.ToImage(
                            pdfFs, 0, leaveOpen: true, password: null,
                            options: new PDFtoImage.RenderOptions { Width = 2400, WithAspectRatio = true });
                        using var pdfImg = SkiaSharp.SKImage.FromBitmap(pdfPageBmp);
                        using var pdfData = pdfImg.Encode(SkiaSharp.SKEncodedImageFormat.Png, 95);
                        File.WriteAllBytes(pcPrefix + ".pdf600.png", pdfData.ToArray());
                    }

                    pcWindow.Close();
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(pcPrefix + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        // 布置作业窗口 UI 走查（含原卷作答 + 答题卡模式）：生成合成答题卡样页并截取两种形态，验证版面无裁切。
        var assignShotIndex = Array.IndexOf(args, "--homework-assignment-shot");
        if (assignShotIndex >= 0 && assignShotIndex + 1 < args.Length)
        {
            var assignPrefix = Path.GetFullPath(args[assignShotIndex + 1]);
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(assignPrefix)!);
                    var sampleDir = Path.Combine(Path.GetTempPath(), "TeachCraft", "assign-shot", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(sampleDir);
                    var cardPath = Path.Combine(sampleDir, "answer-card.png");
                    using (var bmp = new SkiaSharp.SKBitmap(900, 1260))
                    using (var canvas = new SkiaSharp.SKCanvas(bmp))
                    using (var tf = SkiaSharp.SKFontManager.Default.MatchCharacter('答')
                        ?? SkiaSharp.SKTypeface.FromFamilyName("Microsoft YaHei")
                        ?? SkiaSharp.SKTypeface.Default)
                    using (var titleFont = new SkiaSharp.SKFont(tf, 24))
                    using (var bodyFont = new SkiaSharp.SKFont(tf, 20))
                    using (var penFont = new SkiaSharp.SKFont(tf, 22))
                    using (var ink = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#1F1D1A"), IsAntialias = true })
                    using (var border = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#B8B2A6"), Style = SkiaSharp.SKPaintStyle.Stroke, StrokeWidth = 2, IsAntialias = true })
                    using (var fillDark = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#1F3A5F"), Style = SkiaSharp.SKPaintStyle.Fill, IsAntialias = true })
                    using (var pen = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#23447A"), IsAntialias = true })
                    {
                        canvas.Clear(SkiaSharp.SKColor.Parse("#FFFDF9"));
                        canvas.DrawText("八年级数学周测 · 学生答题卡（示例）", 70, 82, SkiaSharp.SKTextAlign.Left, titleFont, ink);
                        canvas.DrawRect(64, 130, 772, 160, border);
                        canvas.DrawText("1.   [A]   [B]   [C]   [D]", 96, 218, SkiaSharp.SKTextAlign.Left, bodyFont, ink);
                        canvas.DrawRect(210, 198, 34, 24, fillDark);

                        canvas.DrawRect(64, 326, 772, 160, border);
                        canvas.DrawText("2.   [A]   [B]   [C]   [D]", 96, 414, SkiaSharp.SKTextAlign.Left, bodyFont, ink);
                        canvas.DrawRect(272, 394, 34, 24, fillDark);

                        canvas.DrawRect(64, 522, 772, 310, border);
                        canvas.DrawText("3. 解答题答题区：", 96, 562, SkiaSharp.SKTextAlign.Left, bodyFont, ink);
                        canvas.DrawText("解：当 x = 2 时，原式 = 2×(2+3)-4 = 6", 118, 650, SkiaSharp.SKTextAlign.Left, penFont, pen);

                        using var img = SkiaSharp.SKImage.FromBitmap(bmp);
                        using var enc = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 95);
                        using var fs = File.Create(cardPath);
                        enc.SaveTo(fs);
                    }

                    var tpl = new Homework.Core.Grading.GradingTemplate(
                        Guid.NewGuid(),
                        "八年级数学第 3 次作业",
                        900, 1260,
                        Homework.Core.Grading.GradingAnswerSource.TeacherAnswerSheet,
                        Homework.Core.Grading.GradingAnswerSheetForm.SameLayoutAsPaper,
                        Homework.Core.Grading.GradingScoreMode.Points,
                        [
                            new Homework.Core.Grading.GradingQuestion("1", "下列一次函数图像经过第一、二、四象限的是（ ）。A. y=x+1  B. y=-x+2  C. y=x-1  D. y=-x-2",
                                new Homework.Core.Recognition.NormalizedRect(0.07, 0.10, 0.86, 0.13), "B", 3d, "涂黑 B 得 3 分"),
                            new Homework.Core.Grading.GradingQuestion("2", "解方程 x² - 4 = 0，方程的解为（ ）。A. 2  B. -2  C. ±2  D. 4",
                                new Homework.Core.Recognition.NormalizedRect(0.07, 0.26, 0.86, 0.13), "C", 4d, "漏选不得分"),
                        ]);
                    var store = new CaptureGradingTemplateStore([tpl]);
                    var sample = new Homework.App.Grading.GradingSamplePage(cardPath, 900, 1260, "第 1 页 · 作业样例");
                    var vm = new Homework.App.Grading.GradingTemplateViewModel(store, sample);
                    var editor = new Homework.App.Grading.GradingTemplateWindow(vm);
                    editor.Show();
                    await Task.Delay(260);
                    CaptureWindowTo(editor, assignPrefix + ".types.png");

                    vm.OpenTemplate(tpl.Id);
                    vm.SelectRegion(vm.Questions[0]);
                    await Task.Delay(200);
                    CaptureWindowTo(editor, assignPrefix + ".paper.png");

                    vm.WorkMode = Homework.Core.Grading.GradingWorkMode.AnswerCard;
                    vm.ApplyReferenceExtraction(
                        new Homework.Core.Grading.ReferencePaperExtraction(
                            "八年级数学期中周测原卷：1-2题为单选涂卡题，第3题为化简求值解答题（6分）。",
                            [
                                new Homework.Core.Grading.ExtractedReferenceQuestion(
                                    "1", "（单选）下列一次函数经过一、二、四象限的是（ ）。A. y=x+1  B. y=-x+2  C. y=x-1  D. y=-x-2",
                                    "B", 3d, "涂对B得3分"),
                                new Homework.Core.Grading.ExtractedReferenceQuestion(
                                    "2", "（单选）方程 x²-4=0 的解为（ ）。A. 2  B. -2  C. ±2  D. 4",
                                    "C", 4d, "选C得4分"),
                                new Homework.Core.Grading.ExtractedReferenceQuestion(
                                    "3", "化简并求值：2a(a+3)-a²，当 a=2 时求值。",
                                    "6", 6d, "展开化简得a²+6a"),
                            ]),
                        "八年级数学周测原卷.pdf");
                    await Task.Delay(200);
                    CaptureWindowTo(editor, assignPrefix + ".answercard.png");

                    vm.NewTemplate();
                    vm.SelectWorkModeAndEnterSettings(Homework.Core.Grading.GradingWorkMode.Essay);
                    vm.Name = "九年级语文期中作文《微光》";
                    vm.EssayGenre = "记叙文";
                    vm.EssayTotalScore = 50d;
                    vm.EssayMinWordCount = 600;
                    vm.EssayRequirements = "结合自身经历写出真情实感，叙事完整、细节生动，不少于 600 字。";
                    await Task.Delay(200);
                    CaptureWindowTo(editor, assignPrefix + ".essay.png");

                    vm.NewTemplate();
                    vm.SelectWorkModeAndEnterSettings(Homework.Core.Grading.GradingWorkMode.Dictation);
                    vm.Name = "九上古诗文名句默写";
                    vm.DictationTopic = "九年级上册第三单元古诗文默写";
                    vm.DictationInputText = "床前明月光 -> 疑是地上霜\n长风破浪会有时 -> 直挂云帆济沧海\n沉舟侧畔千帆过 -> 病树前头万木春";
                    vm.ParseDictationInputLines();
                    await Task.Delay(200);
                    CaptureWindowTo(editor, assignPrefix + ".dictation.png");

                    editor.Close();
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(assignPrefix + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        // 填涂识别走查：合成 3 名学号 001/002/003 的学生与 3 张已知数字的填涂页，
        // 框选数字格区域、列数 3，运行识别后截主窗口，并生成模板 PNG/PDF 校验几何。
        // 与 --width 组合；--homework-fillin-demo 为显式演示开关（本分支默认即演示）。
        var homeworkFillInShotIndex = Array.IndexOf(args, "--homework-fillin-shot");
        if (homeworkFillInShotIndex >= 0 && homeworkFillInShotIndex + 1 < args.Length)
        {
            var fillInTarget = Path.GetFullPath(args[homeworkFillInShotIndex + 1]);
            var fillInWidthIndex = Array.IndexOf(args, "--width");
            var fillInWidth = fillInWidthIndex >= 0 && fillInWidthIndex + 1 < args.Length
                && double.TryParse(args[fillInWidthIndex + 1], out var parsedFillInWidth)
                ? parsedFillInWidth : 1440;
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(fillInTarget)!);
                    var fillInWindow = new Homework.App.HomeworkWindow(
                        new Homework.App.HomeworkViewModel(), isWalkthrough: true) { Width = fillInWidth };
                    fillInWindow.Show();
                    await Task.Delay(500);
                    var viewModel = (Homework.App.HomeworkViewModel)fillInWindow.DataContext!;
                    viewModel.BeginNewBatch();
                    await Task.Delay(300);
                    var workspace = viewModel.Workspace!;
                    var batch = workspace.Batch;

                    var classId = Guid.NewGuid();
                    var syntheticClass = new Homework.Core.Models.HomeworkClass(classId, "八年级1班");
                    var syntheticStudents = new[]
                    {
                        new Homework.Core.Models.HomeworkStudent(Guid.NewGuid(), classId, "001", "苏晚晴"),
                        new Homework.Core.Models.HomeworkStudent(Guid.NewGuid(), classId, "002", "陈屿"),
                        new Homework.Core.Models.HomeworkStudent(Guid.NewGuid(), classId, "003", "许砚"),
                    };
                    batch.LoadRoster(new[] { syntheticClass }, syntheticStudents);

                    var pageDir = Path.Combine(Path.GetTempPath(), "TeachCraft", "homework-fillin-shot",
                        Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(pageDir);
                    using var fillInCache = new Homework.Core.Pages.PageThumbnailCache();
                    var pagePaths = new List<string>();
                    foreach (var number in new[] { "001", "002", "003" })
                        pagePaths.Add(CreateFillInDemoPage(number, pageDir));
                    // 走生产导入路径：PageThumbnailCache 生成缩略图，预览才有内容。
                    // 走查 lambda 已在 UI 线程，UI 绑定的集合不能切到 Task.Run。
                    workspace.ImportImages(pagePaths, fillInCache, null, CancellationToken.None);

                    var region = new Homework.Core.Recognition.NormalizedRect(
                        100 / 900.0, 100 / 1200.0, 600 / 900.0, 1000 / 1200.0);
                    batch.SetFillInRegion(region);
                    batch.SetFillInColumns(3);

                    // 经 VM 公开 API 应用区域：内部写回批次并触发 Refresh，让页/名单进入界面集合。
                    workspace.DraftFillInRegion = region;
                    workspace.ApplyFillInRegion(false);
                    if (workspace.VisiblePages.Count > 0)
                        workspace.SelectPage(workspace.VisiblePages[0]);

                    await workspace.RunFillInRecognitionAsync();
                    await Task.Delay(300);

                    var templateDir = Path.Combine(Path.GetTempPath(), "TeachCraft", "homework-fillin-shot",
                        Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(templateDir);
                    var templateOptions = new Homework.Core.Recognition.FillInTemplateOptions(
                        "作业填涂卡", "八年级1班", 3);
                    var pngBytes = Homework.Core.Recognition.FillInTemplateRenderer.RenderPng(templateOptions);
                    var templatePngPath = Path.Combine(templateDir, "template.png");
                    File.WriteAllBytes(templatePngPath, pngBytes);
                    int templatePngWidth, templatePngHeight;
                    using (var decoded = SkiaSharp.SKBitmap.Decode(pngBytes))
                    {
                        templatePngWidth = decoded.Width;
                        templatePngHeight = decoded.Height;
                    }
                    var pdfBytes = Homework.Core.Recognition.FillInTemplateRenderer.RenderPdf(templateOptions);
                    var templatePdfPath = Path.Combine(templateDir, "template.pdf");
                    File.WriteAllBytes(templatePdfPath, pdfBytes);
                    int templatePdfPages;
                    using (var pdf = PdfSharp.Pdf.IO.PdfReader.Open(
                               templatePdfPath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import))
                        templatePdfPages = pdf.PageCount;

                    fillInWindow.CaptureTo(fillInTarget);
                    var recognized = batch.Pages.Count(p => p.Recognition is not null);
                    var matched = batch.Pages.Count(p => p.StudentId is not null);
                    File.WriteAllText(fillInTarget + ".state.txt",
                        $"pages={batch.Pages.Count}; recognized={recognized}; matched={matched}; " +
                        $"pending={workspace.PendingCount}; columns={workspace.FillInColumns}; " +
                        $"templatePng={templatePngWidth}x{templatePngHeight}; " +
                        $"templatePdfPages={templatePdfPages}; window={fillInWindow.Bounds.Size}");
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(fillInTarget + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        var homeworkScanShotIndex = Array.IndexOf(args, "--homework-scan-shot");
        if (homeworkScanShotIndex >= 0 && homeworkScanShotIndex + 1 < args.Length)
        {
            var scanTarget = Path.GetFullPath(args[homeworkScanShotIndex + 1]);
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(scanTarget)!);
                    var demoRoot = Path.Combine(Path.GetTempPath(), "TeachCraft", "homework-scan-shot",
                        Guid.NewGuid().ToString("N"));
                    var inbox = Path.Combine(demoRoot, "扫描收件");
                    Directory.CreateDirectory(inbox);

                    var preferences = new Homework.Core.Scanning.ScanTaskPreferences
                    {
                        InboxFolder = inbox,
                        Source = Homework.Core.Scanning.ScanSource.FeederDuplex,
                        PageSize = Homework.Core.Scanning.ScanPageSize.A4,
                        ResolutionDpi = 300,
                        ColorMode = Homework.Core.Scanning.ScanColorMode.BlackWhite,
                        PageLimit = Homework.Core.Scanning.ScanPageLimit.All,
                        ImportToCurrent = true,
                    };
                    var viewModel = new Homework.App.Scanning.ScanTaskViewModel(
                        new ScanDemoScannerService(),
                        new ScanDemoImportSink(),
                        preferences);
                    var window = new Homework.App.ScanTaskWindow(
                        viewModel,
                        new Homework.Core.Scanning.ScanTaskPreferencesStore(
                            Path.Combine(demoRoot, "scan-task.json")))
                    {
                        Width = 820,
                        Height = 740,
                    };
                    window.Show();
                    await Task.Delay(500);
                    await viewModel.RefreshScannersAsync();
                    await viewModel.ImportIncomingAsync("扫描件-001.pdf");
                    await viewModel.ImportIncomingAsync("扫描件-002.pdf");
                    viewModel.AddIncomingFailure(
                        "扫描件-003.jpg",
                        "文件仍在写入或无法读取，稍后可点「导入现有文件」重试。");
                    await Task.Delay(300);

                    CaptureWindowTo(window, scanTarget);
                    var capabilities = viewModel.Capabilities;
                    var capabilityText = capabilities is null
                        ? "capabilities=unknown"
                        : $"sources={string.Join("/", capabilities.Sources)}; " +
                          $"pages={string.Join("/", capabilities.PageSizes)}; " +
                          $"resolutions={string.Join("/", capabilities.Resolutions)}; " +
                          $"colors={string.Join("/", capabilities.ColorModes)}";
                    File.WriteAllText(scanTarget + ".state.txt",
                        $"scanners={viewModel.Scanners.Count}; selected={viewModel.SelectedScanner?.Name}; " +
                        $"direct={viewModel.IsDirectMode}; received={viewModel.ReceivedFiles.Count}; " +
                        $"{capabilityText}; window={window.Bounds.Size}");

                    viewModel.SwitchToInbox();
                    viewModel.SetWatching(true);
                    await Task.Delay(300);
                    CaptureWindowTo(window, scanTarget + ".inbox.png");
                    File.WriteAllText(scanTarget + ".inbox.state.txt",
                        $"inbox={viewModel.InboxFolder}; watching={viewModel.IsWatching}; " +
                        $"received={viewModel.ReceivedFiles.Count}; window={window.Bounds.Size}");
                    window.Close();
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(scanTarget + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        var homeworkReportShotIndex = Array.IndexOf(args, "--homework-report-shot");
        if (homeworkReportShotIndex >= 0 && homeworkReportShotIndex + 1 < args.Length)
        {
            var reportTarget = Path.GetFullPath(args[homeworkReportShotIndex + 1]);
            var modeIdx = Array.IndexOf(args, "--report-mode");
            var reportMode = modeIdx >= 0 && modeIdx + 1 < args.Length
                ? args[modeIdx + 1].Trim().ToLowerInvariant()
                : "paper";
            var widthIdx = Array.IndexOf(args, "--width");
            var reportWinW = widthIdx >= 0 && widthIdx + 1 < args.Length && int.TryParse(args[widthIdx + 1], out var parsedW)
                ? Math.Clamp(parsedW, 980, 1800)
                : 1220;

            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(reportTarget)!);
                    var demoRoot = Path.Combine(Path.GetTempPath(), "TeachCraft", "homework-report-shot", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(demoRoot);

                    var (demoBatch, demoTemplate, refPaths, initialTab, initialKind) =
                        BuildHomeworkReportDemo(demoRoot, reportMode);
                    var vm = new Homework.App.Reporting.BatchReportViewModel(
                        demoBatch,
                        demoTemplate,
                        refPaths,
                        printerService: new ReportDemoPrinterService(),
                        renderPreviewBitmap: true,
                        initialTab: initialTab,
                        initialHandoutKind: initialKind);
                    var window = new Homework.App.Reporting.BatchReportWindow(vm)
                    {
                        Width = reportWinW,
                        Height = 820,
                    };
                    window.Show();
                    await Task.Delay(500);

                    CaptureWindowTo(window, reportTarget);

                    // 另存第 1 页全分辨率样张，便于逐像素视觉核查印刷排版质量
                    var samplePagePath = Path.ChangeExtension(reportTarget, ".page1.png");
                    var opts = vm.BuildOptions();
                    IReadOnlyList<SkiaSharp.SKBitmap> fullPages = initialTab == Homework.Core.Reporting.HomeworkReportTab.ScoreSheet
                        ? Homework.Core.Reporting.ScoreSheetRenderer.RenderPages(vm.ReportData.ScoreSheet, opts, renderScale: 1f)
                        : initialKind == Homework.Core.Reporting.HomeworkReportHandoutKind.Essay
                            ? Homework.Core.Reporting.EssayHandoutRenderer.RenderPages(vm.ReportData, opts, renderScale: 1f)
                            : Homework.Core.Reporting.PaperHandoutRenderer.RenderPages(vm.ReportData, opts, refPaths, renderScale: 1f);
                    try
                    {
                        using var fs = File.Create(samplePagePath);
                        using var skImg = SkiaSharp.SKImage.FromBitmap(fullPages[0]);
                        using var skData = skImg.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                        skData.SaveTo(fs);
                        if (fullPages.Count > 1)
                        {
                            var page2Path = Path.ChangeExtension(reportTarget, ".page2.png");
                            using var fs2 = File.Create(page2Path);
                            using var skImg2 = SkiaSharp.SKImage.FromBitmap(fullPages[1]);
                            using var skData2 = skImg2.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                            skData2.SaveTo(fs2);
                        }
                    }
                    finally
                    {
                        foreach (var p in fullPages) p.Dispose();
                    }

                    File.WriteAllText(reportTarget + ".state.txt",
                        $"mode={reportMode}; tab={vm.ActiveTab}; kind={vm.SelectedHandoutKind}; " +
                        $"pages={fullPages.Count}; students={vm.ReportData.PaperHandout.TotalStudents}; " +
                        $"submitted={vm.ReportData.PaperHandout.SubmittedCount}; " +
                        $"selectedLecture={vm.ReportData.PaperHandout.SelectedLectureQuestions.Count}; " +
                        $"window={window.Bounds.Size}");
                    window.Close();
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(reportTarget + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        var scanCapsIndex = Array.IndexOf(args, "--homework-scan-caps");
        if (scanCapsIndex >= 0 && scanCapsIndex + 1 < args.Length)
        {
            var capsTarget = Path.GetFullPath(args[scanCapsIndex + 1]);
            Dispatcher.UIThread.Post(() =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(capsTarget)!);
                    var service = Homework.App.Scanning.ScannerServiceFactory.Create();
                    var scanners = service.GetScannersAsync(CancellationToken.None)
                        .GetAwaiter().GetResult();
                    if (scanners.Count == 0)
                    {
                        File.WriteAllText(capsTarget, "未找到扫描仪。请确认 WIA 驱动已安装。");
                    }
                    else
                    {
                        var scannerIdIndex = Array.IndexOf(args, "--scanner-id");
                        var wantedId = scannerIdIndex >= 0 && scannerIdIndex + 1 < args.Length
                            ? args[scannerIdIndex + 1]
                            : null;
                        var selected = wantedId is null
                            ? scanners[0]
                            : scanners.FirstOrDefault(scanner =>
                                string.Equals(scanner.Id, wantedId, StringComparison.OrdinalIgnoreCase))
                              ?? scanners[0];
                        var caps = service.GetCapabilitiesAsync(selected, CancellationToken.None)
                            .GetAwaiter().GetResult();
                        File.WriteAllText(
                            capsTarget,
                            string.IsNullOrWhiteSpace(caps.RawDump)
                                ? $"scanner: {selected.Name}\nparsed: {caps.Summary()}\nreported: {caps.IsReported}\n未读到驱动属性原文（连接失败或驱动未暴露 WIA 属性）。"
                                : caps.RawDump);
                    }
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(capsTarget, ex.ToString());
                }
                finally
                {
                    desktop.Shutdown(exitCode);
                }
            });
            return;
        }

        var masterAgentShotIndex = Array.IndexOf(args, "--master-agent-shot");
        if (masterAgentShotIndex >= 0 && masterAgentShotIndex + 1 < args.Length)
        {
            var agentTarget = Path.GetFullPath(args[masterAgentShotIndex + 1]);
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(agentTarget)!);
                    var batch = Homework.Core.Models.HomeworkBatch.Create("物理周测 · 第五章");
                    var cls = new Homework.Core.Models.HomeworkClass(Guid.NewGuid(), "八年级1班");
                    var st1 = new Homework.Core.Models.HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
                    var st2 = new Homework.Core.Models.HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
                    batch.LoadRoster([cls], [st1, st2]);
                    var (demoImages, _) = CreateHomeworkDemoInputs(2, annotatedMatchDemo: true);
                    batch.TryAddPage(demoImages[0], Homework.Core.Models.HomeworkPageKind.Image, 1, "未知1", 800, 1100, out var hp1, out _);
                    batch.TryAddPage(demoImages[1], Homework.Core.Models.HomeworkPageKind.Image, 1, "未知2", 800, 1100, out var hp2, out _);
                    batch.Match(hp1!.Id, st1.Id);
                    batch.Match(hp2!.Id, st2.Id);

                    var workspace = new Homework.App.BatchWorkspaceViewModel(batch);
                    var template = new Homework.Core.Grading.GradingTemplate(
                        Guid.NewGuid(), "物理周测", 800, 1100,
                        Homework.Core.Grading.GradingAnswerSource.TeacherAnswerSheet,
                        Homework.Core.Grading.GradingAnswerSheetForm.SameLayoutAsPaper,
                        Homework.Core.Grading.GradingScoreMode.Points,
                        [
                            new Homework.Core.Grading.GradingQuestion("1", "第 1 题", new Homework.Core.Recognition.NormalizedRect(0.1, 0.12, 0.8, 0.2), "A", 4),
                            new Homework.Core.Grading.GradingQuestion("2", "第 2 题", new Homework.Core.Recognition.NormalizedRect(0.1, 0.36, 0.8, 0.2), "B", 4),
                        ]);
                    var settingsStore = new CaptureGradingSettingsStore(
                        new Homework.Core.Grading.HomeworkGradingSettings(
                            Enabled: true,
                            BaseUrl: "https://grader.example.test/v1",
                            Model: "vision-grading",
                            ApiKey: "sk-walkthrough",
                            ConfirmBeforeRun: false,
                            DoublePass: true,
                            MaxParallelism: 16));
                    var templateStore = new CaptureGradingTemplateStore([template]);
                    workspace.ConfigureGrading(settingsStore.Load(), [template]);
                    workspace.ApplyExternalMutation("设置批改结果", b =>
                    {
                        b.SetGrading(hp1.Id, new Dictionary<string, Homework.Core.Grading.GradingResult>(StringComparer.Ordinal)
                        {
                            ["1"] = new(Homework.Core.Grading.GradingVerdict.Correct, "A", "A", "A", 0.99, "与标准答案一致", "vision-grading", DateTimeOffset.UtcNow, new Homework.Core.Recognition.NormalizedRect(0.1, 0.12, 0.8, 0.2), 4),
                            ["2"] = new(Homework.Core.Grading.GradingVerdict.Correct, "B", "B", "B", 0.96, "等价答案已判对", "vision-grading", DateTimeOffset.UtcNow, new Homework.Core.Recognition.NormalizedRect(0.1, 0.36, 0.8, 0.2), 4),
                        });
                        b.SetGrading(hp2.Id, new Dictionary<string, Homework.Core.Grading.GradingResult>(StringComparer.Ordinal)
                        {
                            ["1"] = new(Homework.Core.Grading.GradingVerdict.Correct, "A", "A", "A", 0.99, "与标准答案一致", "vision-grading", DateTimeOffset.UtcNow, new Homework.Core.Recognition.NormalizedRect(0.1, 0.12, 0.8, 0.2), 4),
                            ["2"] = new(Homework.Core.Grading.GradingVerdict.Correct, "B", "B", "B", 0.98, "双遍复核一致", "vision-grading", DateTimeOffset.UtcNow, new Homework.Core.Recognition.NormalizedRect(0.1, 0.36, 0.8, 0.2), 4),
                        });
                    });

                    var agentVm = new Homework.App.Agent.MasterAgentViewModel(
                        workspace: workspace,
                        settingsStore: settingsStore,
                        templateStore: templateStore,
                        createAgentClient: s => Homework.App.Grading.HomeworkGradingWiring.CreateMasterAgent(isWalkthrough: true, s),
                        createGradingEngine: s => Homework.App.Grading.HomeworkGradingWiring.Create(isWalkthrough: true, s),
                        createRosterReader: s => Homework.App.Grading.HomeworkGradingWiring.CreateRosterReader(isWalkthrough: true, s),
                        reloadGradingOptions: () => { });
                    if (args.Contains("--master-agent-live"))
                        agentVm.SeedLiveThinkingDemo();
                    else if (args.Contains("--master-agent-demo"))
                        agentVm.SeedDemoConversation(expandDetails: args.Contains("--master-agent-expand"));

                    var agentWindow = new Homework.App.Agent.MasterAgentWindow(agentVm);
                    agentWindow.Show();
                    await Task.Delay(450);
                    CaptureWindowTo(agentWindow, agentTarget);
                    File.WriteAllText(agentTarget + ".state.txt",
                        $"messages={agentVm.Messages.Count}; traces={agentVm.TraceEntries.Count}; " +
                        $"workers={agentVm.LiveWorkers.Count}; configured={agentVm.IsAiConfigured}; " +
                        $"canUndo={agentVm.CanUndoWorkspace}; window={agentWindow.Bounds.Size}");
                    agentWindow.Close();
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(agentTarget + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        var certificateShotIndex = Array.IndexOf(args, "--certificate-shot");
        if (certificateShotIndex >= 0 && certificateShotIndex + 1 < args.Length)
        {
            var certificateTarget = Path.GetFullPath(args[certificateShotIndex + 1]);
            var certificateWidthIndex = Array.IndexOf(args, "--width");
            var certificateWidth = certificateWidthIndex >= 0 && certificateWidthIndex + 1 < args.Length
                && double.TryParse(args[certificateWidthIndex + 1], out var certificateParsedWidth) ? certificateParsedWidth : 1440;
            var portrait = args.Contains("--certificate-portrait");
            Dispatcher.UIThread.Post(async () =>
            {
                var exitCode = 0;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(certificateTarget)!);
                    window.Width = certificateWidth;
                    var heightIndex = Array.IndexOf(args, "--certificate-height");
                    if (heightIndex >= 0 && heightIndex + 1 < args.Length
                        && double.TryParse(args[heightIndex + 1], out var certificateHeight))
                        window.Height = certificateHeight;
                    await window.ShowForShotAsync("certificate-batch");
                    var tool = ((MainViewModel)window.DataContext!).FindTool("certificate-batch")!;
                    var draft = tool.Certificate!;

                    async Task CaptureCertificateAsync(string state)
                    {
                        await Task.Delay(500);
                        if (args.Contains("--certificate-scroll-bottom"))
                        {
                            window.ScrollCertificateSettingsToEnd();
                            await Task.Delay(50);
                        }
                        window.CaptureTo(certificateTarget);
                        File.WriteAllText(certificateTarget + ".layout.json",
                            System.Text.Json.JsonSerializer.Serialize(window.CaptureCertificateLayoutMetrics()));
                        File.WriteAllText(certificateTarget + ".state.txt", state);
                    }

                    if (args.Contains("--certificate-empty"))
                    {
                        await CaptureCertificateAsync(
                            $"tool={tool.Id}; state=empty; canRun={tool.CanRun}; " +
                            $"preview={tool.HasCertificatePreview}; showEmpty={tool.ShowCertificatePreviewEmpty}; window={window.Bounds.Size}");
                        return;
                    }
                    var inputs = await Task.Run(() => CreateCertificateShotInputs(portrait));
                    var (applied, error) = await draft.AssignPathsAsync(new[] { inputs.Template, inputs.Roster });
                    if (!applied) throw new InvalidOperationException(error ?? draft.StatusText);
                    draft.SelectedWorksheetName = draft.WorksheetNames[0];
                    draft.SelectedNameColumn = draft.NameColumnChoices[0];
                    draft.SelectedAwardColumn = args.Contains("--certificate-no-award")
                        ? CertificateColumnOption.NoAward : draft.AwardColumnChoices[1];
                    draft.NameX = 48;
                    draft.NameY = 48;
                    draft.AwardY = 65;
                    if (args.Contains("--certificate-preview-error"))
                    {
                        var missingTemplate = Path.Combine(Path.GetDirectoryName(inputs.Template)!, "missing-template.png");
                        draft.AssignTemplate(missingTemplate);
                        for (var attempt = 0; attempt < 100 && !tool.HasCertificatePreviewError; attempt++)
                            await Task.Delay(100);
                        if (!tool.HasCertificatePreviewError || tool.ShowCertificatePreviewEmpty || tool.HasCertificatePreview)
                            throw new InvalidOperationException("缺失底图未进入预览失败状态：" + tool.CertificatePreviewStatus);
                        await CaptureCertificateAsync(
                            $"tool={tool.Id}; state=preview-error; previewError={tool.HasCertificatePreviewError}; " +
                            $"preview={tool.HasCertificatePreview}; showEmpty={tool.ShowCertificatePreviewEmpty}; " +
                            $"records={draft.Records.Count}; canRun={tool.CanRun}; window={window.Bounds.Size}");
                        return;
                    }

                    for (var attempt = 0; attempt < 100 && !tool.HasCertificatePreview; attempt++)
                        await Task.Delay(100);
                    if (!tool.HasCertificatePreview) throw new InvalidOperationException(draft.StatusText);
                    var exportIndex = Array.IndexOf(args, "--certificate-export");
                    var exportPath = exportIndex >= 0 && exportIndex + 1 < args.Length
                        ? Path.GetFullPath(args[exportIndex + 1]) : null;
                    var alternate = args.Contains("--certificate-interact")
                        ? await Task.Run(() => CreateCertificateShotInputs(!portrait)) : inputs;
                    var evidence = await window.ProbeCertificateAsync(alternate.Template, exportPath,
                        args.Contains("--certificate-interact"));
                    await CaptureCertificateAsync(
                        $"tool={tool.Id}; records={draft.Records.Count}; canRun={tool.CanRun}; " +
                        $"name={draft.NameX},{draft.NameY}; award={draft.AwardX},{draft.AwardY}; " +
                        $"preview={tool.CertificatePreviewImage!.PixelSize}; template={inputs.Template}; roster={inputs.Roster}" +
                        Environment.NewLine + evidence);
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    File.WriteAllText(certificateTarget + ".error.txt", ex.ToString());
                }
                finally { desktop.Shutdown(exitCode); }
            });
            return;
        }

        if (CaptureOobeIfRequested(desktop, window, args)) return;

        var selfTestIndex = Array.IndexOf(args, "--selftest");
        if (selfTestIndex >= 0 && selfTestIndex + 4 < args.Length)
        {
            var toolId = args[selfTestIndex + 1];
            var input = args[selfTestIndex + 2];
            var output = args[selfTestIndex + 3];
            var shot = args[selfTestIndex + 4];

            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await Task.Delay(900);
                    await window.RunForShotAsync(toolId, input, output);
                    await Task.Delay(700);
                    window.CaptureTo(shot);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(shot + ".error.txt", ex.ToString());
                }
                finally
                {
                    desktop.Shutdown();
                }
            });
            return;
        }

        var shotIndex = Array.IndexOf(args, "--shot");
        if (shotIndex < 0 || shotIndex + 1 >= args.Length) return;

        var target = args[shotIndex + 1];
        var panelIndex = Array.IndexOf(args, "--panel");
        var panel = panelIndex >= 0 && panelIndex + 1 < args.Length ? args[panelIndex + 1] : null;
        if (args.Contains("--account-panel")) panel = "account";
        var expandIndex = Array.IndexOf(args, "--expand");
        var expand = expandIndex >= 0 && expandIndex + 1 < args.Length ? args[expandIndex + 1] : null;
        var scrollIndex = Array.IndexOf(args, "--scroll");
        var scrollTo = scrollIndex >= 0 && scrollIndex + 1 < args.Length &&
                       double.TryParse(args[scrollIndex + 1], out var parsedOffset)
            ? parsedOffset
            : double.NaN;
        var animIndex = Array.IndexOf(args, "--expand-anim");
        var animTool = animIndex >= 0 && animIndex + 1 < args.Length ? args[animIndex + 1] : null;
        var widthIndex = Array.IndexOf(args, "--width");
        var width = widthIndex >= 0 && widthIndex + 1 < args.Length &&
                    double.TryParse(args[widthIndex + 1], out var parsedWidth)
            ? parsedWidth
            : double.NaN;

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                await Task.Delay(1100);

                // 走查窄窗：钳到最小宽度附近，确认双列卡片与说明区不横向溢出
                if (!double.IsNaN(width))
                {
                    window.Width = width;
                    await Task.Delay(400);
                }

                if (panel is not null)
                {
                    await window.ShowForShotAsync(panel);
                    await Task.Delay(600);
                }

                if (args.Contains("--workbuddy-live") && window.DataContextAsMainViewModel is { } wbVm)
                {
                    wbVm.WorkBuddy.ApplyLiveActivity(new Homework.Core.Persistence.ExternalBatchSyncSignal(
                        BatchId: Guid.NewGuid(),
                        Source: "workbuddy-mcp",
                        Action: "match-progress",
                        UpdatedAtUtc: DateTimeOffset.UtcNow,
                        SummaryText: "正在并发视觉识别姓名框，已识别 6/12 页，2 页标为待确认",
                        CompletedCount: 6,
                        TotalCount: 12,
                        MatchedCount: 4,
                        SuggestedCount: 2,
                        UnmatchedCount: 0,
                        Phase: "matching",
                        ParallelAgentCount: 8,
                        CurrentStepTitle: "WorkBuddy 8 个子代理并行匹配中",
                        CurrentFocusLabel: "周测一 · 第 6 页",
                        ToolName: "homework_report_external_progress",
                        IsRunning: true,
                        RecentEntries:
                        [
                            new("14:32:18", "AI建议", "第6页 → 陈屿", "字迹较淡疑似陈屿，待老师确认", "warning"),
                            new("14:32:16", "匹配", "第5页 → 苏晚晴", "姓名框清楚写出「苏晚晴」", "success"),
                            new("14:32:12", "裁图", "周测一 (matchRegion)", "完成 12 张姓名区高清裁剪图", "success"),
                        ],
                        Workers:
                        [
                            new("W1", "第1–4页", "完成 · 直接匹配 4 页", "done"),
                            new("W2", "第5页", "苏晚晴 · 精确确认", "done"),
                            new("W3", "第6页", "陈屿 · 待老师核对", "warning"),
                            new("W4", "第7–12页", "并发识别姓名区…", "running"),
                        ]));
                    await Task.Delay(300);
                }

                // 走查展开说明：等动画跑完再截，确认揭示后的静态版式
                if (expand is not null && window.ExpandForShot(expand))
                {
                    await Task.Delay(500);
                }

                // 走查动画：逐帧采样，证明高度是渐变的而不是一步到位
                if (animTool is not null &&
                    args.IndexOf("--shot-metrics") is var metricsForAnim && metricsForAnim >= 0)
                {
                    await window.RecordExpandAnimationAsync(args[metricsForAnim + 1] + ".anim.txt", animTool);
                }

                var interactIndex = Array.IndexOf(args, "--interact");
                if (interactIndex >= 0 && interactIndex + 1 < args.Length &&
                    args.IndexOf("--shot-metrics") is var metricsForInteract && metricsForInteract >= 0)
                {
                    await window.RecordInteractionAsync(args[metricsForInteract + 1] + ".interact.txt",
                        args[interactIndex + 1]);
                }

                if (args.Contains("--app-interact") &&
                    args.IndexOf("--shot-metrics") is var metricsForApp && metricsForApp >= 0)
                {
                    window.RecordAppInteraction(args[metricsForApp + 1] + ".app.txt");
                }

                if (args.Contains("--expand-visual") &&
                    args.IndexOf("--shot-metrics") is var metricsForVisual && metricsForVisual >= 0)
                {
                    await window.RecordExpandVisualsAsync(args[metricsForVisual + 1] + ".visual.txt");
                }

                if (args.Contains("--title-click") &&
                    args.IndexOf("--shot-metrics") is var metricsForTitle && metricsForTitle >= 0)
                {
                    window.RecordTitleClickBubbling(args[metricsForTitle + 1] + ".title.txt");
                }

                if (args.Contains("--reduced-motion") &&
                    args.IndexOf("--shot-metrics") is var metricsForReduced && metricsForReduced >= 0)
                {
                    await window.RecordReducedMotionAsync(args[metricsForReduced + 1] + ".reduced.txt");
                }

                var repeatIndex = Array.IndexOf(args, "--repeat-toggle");
                if (repeatIndex >= 0 && repeatIndex + 1 < args.Length &&
                    int.TryParse(args[repeatIndex + 1], out var rounds) &&
                    args.IndexOf("--shot-metrics") is var metricsForRepeat && metricsForRepeat >= 0)
                {
                    await window.RecordRepeatedToggleAsync(
                        args[metricsForRepeat + 1] + ".repeat.txt", rounds);
                }

                var resizeIndex = Array.IndexOf(args, "--expand-resize");
                if (resizeIndex >= 0 && resizeIndex + 1 < args.Length &&
                    double.TryParse(args[resizeIndex + 1], out var resizeTo) &&
                    args.IndexOf("--shot-metrics") is var metricsForResize && metricsForResize >= 0)
                {
                    await window.RecordExpandResizeAsync(
                        args[metricsForResize + 1] + ".resize.txt", resizeTo);
                }

                if (args.Contains("--search-expand") &&
                    args.IndexOf("--shot-metrics") is var metricsForSearch && metricsForSearch >= 0)
                {
                    await window.RecordSearchExpandAsync(args[metricsForSearch + 1] + ".search.txt");
                }

                if (args.Contains("--binding-audit") &&
                    args.IndexOf("--shot-metrics") is var metricsForBind && metricsForBind >= 0)
                {
                    window.RecordDescriptionBinding(args[metricsForBind + 1] + ".binding.txt");
                }

                var searchIndex = Array.IndexOf(args, "--search");
                if (searchIndex >= 0 && searchIndex + 1 < args.Length &&
                    window.DataContext is MainViewModel viewModel)
                {
                    viewModel.SearchText = args[searchIndex + 1];
                    await Task.Delay(250);
                }

                if (args.Contains("--shot-bottom") &&
                    window.FindControl<ScrollViewer>("MainScroll") is { } scroll)
                {
                    scroll.UpdateLayout();
                    scroll.Offset = new Vector(0, scroll.Extent.Height);
                    await Task.Delay(300);
                }

                if (!double.IsNaN(scrollTo) &&
                    window.FindControl<ScrollViewer>("MainScroll") is { } sized)
                {
                    sized.UpdateLayout();
                    sized.Offset = new Vector(0, scrollTo);
                    await Task.Delay(300);
                }

                // 走查缝：把「有新版」的界面状态构造出来，否则全新进程里徽章永远为空，
                // 「提示条正确显示」这件事根本无从取证。只影响走查，不落盘、不改状态文件。
                var badgeIndex = Array.IndexOf(args, "--preview-update-badge");
                if (badgeIndex >= 0 && badgeIndex + 1 < args.Length)
                {
                    window.DataContextAsMainViewModel?.ArmPreviewBadge(args[badgeIndex + 1]);
                    // 绑定刷新与抽屉动画都需要时间；不等就会截到半透明的中间态。
                    await Task.Delay(400);
                }

                // 走查缝：把「正在下载 + 速度行」摆出来。
                // 真跑去下 60MB 不现实，这里只喂一段假进度给界面，不联网、不落盘。
                var speedIndex = Array.IndexOf(args, "--preview-update-speed");
                if (speedIndex >= 0 && window.DataContextAsMainViewModel is { } updateVm)
                {
                    updateVm.IsUpdateBusy = true;
                    updateVm.UpdateProgress = 45;
                    updateVm.UpdateStateText = "正在下载… 45%";
                    updateVm.UpdateProgressDetail = TeachCraft.Core.Updating.DownloadText.AmountLine(
                        new TeachCraft.Core.Updating.DownloadProgress(
                            Percent: 45,
                            BytesReceived: (long)(26.2 * 1024 * 1024),
                            TotalBytes: (long)(58.2 * 1024 * 1024),
                            BytesPerSecond: 1.42 * 1024 * 1024,
                            IsSizeKnown: true));
                    await Task.Delay(300);
                }

                var metricsIndex = Array.IndexOf(args, "--shot-metrics");
                if (metricsIndex >= 0 && metricsIndex + 1 < args.Length)
                    window.DumpCardLayout(args[metricsIndex + 1]);

                window.CaptureTo(target);
            }
            catch (Exception ex)
            {
                File.WriteAllText(target + ".error.txt", ex.ToString());
                exitCode = 2;
            }
            finally
            {
                // 带退出码：这是为自动化补的确定契约（0 成功 / 2 失败）。
                // 注意这不是「修复卡死」——该分支本来就会退出，缺的只是可控退出码。
                desktop.Shutdown(exitCode);
            }
        });
    }

    /// <summary>走查专用归位云端假桥：三份合成名单，全部内存数据，不联网、不读凭据。</summary>
    private sealed class CaptureSeatGridCloudBridge : ISeatGridCloudBridge
    {
        public IReadOnlyList<SeatGridRosterEntry> Rosters { get; } = new[]
        {
            new SeatGridRosterEntry("demo-1", "高一(1)班", 1,
                new DateTimeOffset(2026, 11, 24, 9, 0, 0, TimeSpan.Zero), 42, SeatGridRosterFields.None),
            new SeatGridRosterEntry("demo-2", "高一(2)班", 2,
                new DateTimeOffset(2026, 11, 24, 9, 5, 0, TimeSpan.Zero), 40, SeatGridRosterFields.None),
            new SeatGridRosterEntry("demo-3", "高一(3)班", 3,
                new DateTimeOffset(2026, 11, 24, 9, 10, 0, TimeSpan.Zero), 45, SeatGridRosterFields.None),
        };

        public bool IsAvailable => true;
        public bool IsSignedIn => true;
        public string StatusText => "已登录（演示数据 · 不联网）";
        public string RosterConsentText => "共享名单默认只含姓名、性别、学号（演示）";
        public bool IsAutoSyncEnabled => false;
        public void SetAutoSyncEnabled(bool value) { }
        public SeatGridRosterFields LastRosterFields => SeatGridRosterFields.None;
        public void RememberRosterFields(SeatGridRosterFields fields) { }

        public string BuildSeatConsentText(string rosterName, int rosterVersion, string fieldsSummary)
            => $"{rosterName} v{rosterVersion} {fieldsSummary}";

        public event EventHandler? StateChanged { add { } remove { } }

        public Task<bool> EnsureSignedInAsync(Window owner) => Task.FromResult(true);
        public void OpenAccountSettings(Window owner) { }

        public Task<IReadOnlyList<SeatGridRosterEntry>> ListRostersAsync(CancellationToken ct)
            => Task.FromResult(Rosters);
        public Task<SeatGridRosterPick?> DownloadRosterAsync(string rosterId, CancellationToken ct)
            => Task.FromResult<SeatGridRosterPick?>(null);
        public Task<SeatGridRosterEntry> UploadRosterAsync(
            string name, IReadOnlyList<SeatGridRosterStudent> projectedStudents, SeatGridRosterFields fields,
            string? existingId, int expectedVersion, CancellationToken ct)
            => Task.FromResult(new SeatGridRosterEntry(
                existingId ?? "demo-new", name, expectedVersion + 1, DateTimeOffset.UtcNow,
                projectedStudents.Count, fields));
        public Task DeleteRosterAsync(string rosterId, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<SeatGridCloudEntry>> ListDocumentsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SeatGridCloudEntry>>(Array.Empty<SeatGridCloudEntry>());
        public Task<SeatGridCloudPull?> DownloadDocumentAsync(string documentId, CancellationToken ct)
            => Task.FromResult<SeatGridCloudPull?>(null);
        public Task<SeatGridCloudSaveResult> UploadDocumentAsync(
            SeatGridCloudDocument document, string? replacingId, int expectedRevision, CancellationToken ct)
            => Task.FromResult(new SeatGridCloudSaveResult(
                new SeatGridCloudEntry(replacingId ?? "demo-new", document.Name, DateTimeOffset.UtcNow, 100, 1),
                expectedRevision > 0));
        public Task DeleteDocumentAsync(string documentId, CancellationToken ct) => Task.CompletedTask;
        public void RememberDocument(string? id, int revision) { }
    }

    /// <summary>走查专用辑册共享名单假桥：三份合成名单，只读、不联网、不读凭据。</summary>
    private sealed class CaptureHomeworkRosterBridge : IHomeworkRosterBridge
    {
        public IReadOnlyList<HomeworkRosterEntry> Entries { get; } = new[]
        {
            new HomeworkRosterEntry("demo-1", "高一(1)班", 1,
                new DateTimeOffset(2026, 11, 24, 9, 0, 0, TimeSpan.Zero), 42, "姓名、性别、学号"),
            new HomeworkRosterEntry("demo-2", "高一(2)班", 2,
                new DateTimeOffset(2026, 11, 24, 9, 5, 0, TimeSpan.Zero), 40, "姓名、性别、学号"),
            new HomeworkRosterEntry("demo-3", "高一(3)班", 3,
                new DateTimeOffset(2026, 11, 24, 9, 10, 0, TimeSpan.Zero), 45, "姓名、性别、学号"),
        };

        public bool IsAvailable => true;
        public event EventHandler? StateChanged { add { } remove { } }

        public Task<bool> EnsureSignedInAsync(Window owner) => Task.FromResult(true);
        public Task<IReadOnlyList<HomeworkRosterEntry>> ListRostersAsync(CancellationToken ct)
            => Task.FromResult(Entries);
        public Task<RosterImportResult> DownloadAsync(IReadOnlyList<string> rosterIds, CancellationToken ct)
            => Task.FromResult(new RosterImportResult([], [], [], 0));
        public void OpenAccountSettings(Window owner) { }
    }

    private static void MountCaptureLockOverlay(Window target, string mode)
    {
        var layer = OverlayLayer.GetOverlayLayer(target)
                    ?? throw new InvalidOperationException("走查窗口缺少 OverlayLayer。");
        var overlay = new WindowLockOverlay();
        Canvas.SetLeft(overlay, 0);
        Canvas.SetTop(overlay, 0);
        overlay.ZIndex = 10000;
        var w = layer.Bounds.Width > 1 ? layer.Bounds.Width : target.ClientSize.Width;
        var h = layer.Bounds.Height > 1 ? layer.Bounds.Height : target.ClientSize.Height;
        overlay.Width = Math.Max(1, w);
        overlay.Height = Math.Max(1, h);
        layer.Children.Add(overlay);

        var lockedAt = DateTimeOffset.Now;
        var title = target.Title ?? "知微 · TeachCraft";
        if (string.Equals(mode, "transition", StringComparison.OrdinalIgnoreCase))
        {
            overlay.ShowTransitionMidFrameForDiagnostics(false, lockedAt, title,
                "已超过 10 分钟无操作，已自动进入只读保护模式");
        }
        else if (string.Equals(mode, "obscure", StringComparison.OrdinalIgnoreCase))
        {
            overlay.ShowLockedImmediate(true, lockedAt, title);
        }
        else
        {
            overlay.ShowLockedImmediate(false, lockedAt, title);
        }

        target.UpdateLayout();
    }

    private sealed class CaptureSecurityAuthenticator : ISystemUserAuthenticator
    {
        public Task<SystemAuthAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(SystemAuthAvailability.WindowsHelloReady);

        public Task<SystemAuthResult> VerifyCurrentUserAsync(
            nint ownerWindowHandle,
            string promptMessage,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(SystemAuthResult.Verified("Windows Hello 验证已通过（演示）。", "Windows Hello"));
    }

    private static void CaptureWindowTo(Window target, string path)
    {
        var size = new PixelSize((int)target.Bounds.Width, (int)target.Bounds.Height);
        using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
        bitmap.Render(target);
        using var stream = File.Create(path);
        bitmap.Save(stream, new PngBitmapEncoderOptions());
    }

    /// <summary>
    /// 走查专用（--motion-reduce）：把每个内嵌 TeachCraft.Shared 的 App 程序集里的
    /// <c>MotionPreference.OverrideForDiagnostics(true)</c> 都钉成减弱动效。
    /// 共享源文件以 linked Compile 编进各 App 程序集，各有一份 internal 的 MotionPreference；
    /// 只在宿主里覆盖一份，子窗口所在程序集仍会按系统设置探测（这里通常是「未减弱」），
    /// 走查就测不到 0ms 落位分支。必须在任何走查窗口构造之前调用。
    /// </summary>
    private static void ApplyReducedMotionForWalkthrough()
    {
        var assemblies = new[]
        {
            typeof(App).Assembly,
            typeof(Homework.App.HomeworkWindow).Assembly,
            typeof(SeatGrid.App.SeatGridWindow).Assembly,
            typeof(MeetRoster.App.MeetRosterWindow).Assembly,
            typeof(ClassBlock.App.ClassBlockWindow).Assembly,
            typeof(GradeWeave.App.GradeWeaveWindow).Assembly,
            typeof(GradeStrip.App.Views.MainWindow).Assembly,
            typeof(PaperCraft.App.PaperCraftWindow).Assembly,
            typeof(FormLedger.App.FormLedgerWindow).Assembly,
            typeof(RetryBook.App.RetryBookWindow).Assembly,
            typeof(TeachCraft.Roster.App.RosterLibraryWindow).Assembly,
        };

        foreach (var assembly in assemblies.Distinct())
        {
            var preference = assembly.GetType("TeachCraft.Shared.MotionPreference", throwOnError: false);
            preference?.GetMethod(
                    "OverrideForDiagnostics",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                ?.Invoke(null, [true]);
        }
    }

    private static (string[] Images, string Pdf) CreateHomeworkDemoInputs(int imageCount = 2, bool annotatedMatchDemo = false)
    {
        var directory = Path.Combine(Path.GetTempPath(), "TeachCraft", "homework-shot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var images = new List<string>();
        for (var index = 1; index <= Math.Max(1, imageCount); index++)
        {
            var path = Path.Combine(directory, $"scan_{index}.png");
            using var bitmap = new SkiaSharp.SKBitmap(800, 1100);
            using (var canvas = new SkiaSharp.SKCanvas(bitmap))
            {
                canvas.Clear(SkiaSharp.SKColor.Parse("#FBF7EE"));
                using var borderPaint = new SkiaSharp.SKPaint
                {
                    Color = SkiaSharp.SKColor.Parse("#D97757"),
                    Style = annotatedMatchDemo ? SkiaSharp.SKPaintStyle.Stroke : SkiaSharp.SKPaintStyle.Fill,
                    StrokeWidth = 3,
                    IsAntialias = true,
                };
                canvas.DrawRect(new SkiaSharp.SKRect(40, 40, 760, 1060), borderPaint);

                if (annotatedMatchDemo)
                {
                    using var inkPaint = new SkiaSharp.SKPaint
                    {
                        Color = SkiaSharp.SKColor.Parse("#2B2925"),
                        IsAntialias = true,
                    };
                    using var rulePaint = new SkiaSharp.SKPaint
                    {
                        Color = SkiaSharp.SKColor.Parse("#DFDBD0"),
                        Style = SkiaSharp.SKPaintStyle.Stroke,
                        StrokeWidth = 1.5f,
                        IsAntialias = true,
                    };
                    for (var y = 210; y <= 980; y += 70)
                        canvas.DrawLine(64, y, 736, y, rulePaint);

                    using var headerFont = new SkiaSharp.SKFont(
                        SkiaSharp.SKTypeface.FromFamilyName("Microsoft YaHei") ?? SkiaSharp.SKTypeface.Default,
                        28);
                    var label = index switch
                    {
                        1 => "姓名：苏晚晴  学号：01",
                        2 => "姓名：陈 屿  学号：02",
                        _ => $"物理周测 · 第 {index} 页",
                    };
                    canvas.DrawText(label, 72, 128, headerFont, inkPaint);
                }
            }
            using var stream = File.Create(path);
            bitmap.Encode(stream, SkiaSharp.SKEncodedImageFormat.Png, 100);
            images.Add(path);
        }

        var pdf = Path.Combine(directory, "scan.pdf");
        using (var document = new PdfSharp.Pdf.PdfDocument())
        {
            for (var index = 0; index < 2; index++)
            {
                var page = document.AddPage();
                page.Size = PdfSharp.PageSize.A4;
                using var graphics = PdfSharp.Drawing.XGraphics.FromPdfPage(page);
                graphics.DrawRectangle(PdfSharp.Drawing.XBrushes.LightGray, 40, 40, 160, 80);
            }
            document.Save(pdf);
        }
        return (images.ToArray(), pdf);
    }

    private static string CreateFillInDemoPage(string number, string directory)
    {
        const int gridX = 100, gridY = 100, gridWidth = 600, gridHeight = 1000;
        const int columns = 3, rows = 10;
        const double fillRatio = 0.60;

        var path = Path.Combine(directory, $"fillin-{number}.png");
        using var bitmap = new SkiaSharp.SKBitmap(900, 1200);
        using (var canvas = new SkiaSharp.SKCanvas(bitmap))
        {
            canvas.Clear(SkiaSharp.SKColors.White);
            using var grid = new SkiaSharp.SKPaint
            {
                Color = SkiaSharp.SKColors.Black,
                Style = SkiaSharp.SKPaintStyle.Stroke,
                StrokeWidth = 1,
                IsAntialias = false,
            };
            var cellWidth = gridWidth / columns;
            var cellHeight = gridHeight / rows;
            for (var c = 0; c <= columns; c++)
            {
                var x = gridX + c * cellWidth;
                canvas.DrawLine(x, gridY, x, gridY + gridHeight, grid);
            }
            for (var r = 0; r <= rows; r++)
            {
                var y = gridY + r * cellHeight;
                canvas.DrawLine(gridX, y, gridX + gridWidth, y, grid);
            }

            using var ink = new SkiaSharp.SKPaint
            {
                Color = SkiaSharp.SKColors.Black,
                Style = SkiaSharp.SKPaintStyle.Fill,
                IsAntialias = false,
            };
            for (var c = 0; c < number.Length && c < columns; c++)
            {
                var digit = number[c] - '0';
                if (digit is < 0 or > 9) continue;
                var cellX = gridX + c * cellWidth;
                var cellY = gridY + digit * cellHeight;
                var fillWidth = cellWidth * fillRatio;
                var fillHeight = cellHeight * fillRatio;
                var fillX = cellX + (cellWidth - fillWidth) / 2;
                var fillY = cellY + (cellHeight - fillHeight) / 2;
                canvas.DrawRect(new SkiaSharp.SKRect(
                    (float)fillX, (float)fillY,
                    (float)(fillX + fillWidth), (float)(fillY + fillHeight)), ink);
            }
        }
        using var stream = File.Create(path);
        bitmap.Encode(stream, SkiaSharp.SKEncodedImageFormat.Png, 100);
        return path;
    }

    private sealed class CaptureGradingSettingsStore : Homework.Core.Grading.IHomeworkGradingSettingsStore
    {
        public CaptureGradingSettingsStore(Homework.Core.Grading.HomeworkGradingSettings settings) =>
            Settings = settings;

        public Homework.Core.Grading.HomeworkGradingSettings Settings { get; set; }

        public Homework.Core.Grading.HomeworkGradingSettings Load() => Settings;

        public void Save(Homework.Core.Grading.HomeworkGradingSettings settings) => Settings = settings;

        public string Path => "";
    }

    private sealed class CaptureGradingTemplateStore : Homework.Core.Grading.IGradingTemplateStore
    {
        public CaptureGradingTemplateStore(
            IReadOnlyList<Homework.Core.Grading.GradingTemplate> templates) => Templates = templates;

        public IReadOnlyList<Homework.Core.Grading.GradingTemplate> Templates { get; set; }

        public IReadOnlyList<Homework.Core.Grading.GradingTemplate> List() => Templates;

        public Homework.Core.Grading.GradingTemplate? Load(Guid id) =>
            Templates.FirstOrDefault(t => t.Id == id);

        // 走查要验证「编辑器里新建 / 保存 → 主窗口下拉出现该模板」这条真实链路，
        // 所以 Save 必须落到内存列表（按 Id 覆盖或追加），不能像以前那样丢弃。
        public void Save(Homework.Core.Grading.GradingTemplate t)
        {
            var list = Templates.ToList();
            var index = list.FindIndex(x => x.Id == t.Id);
            if (index >= 0) list[index] = t;
            else list.Add(t);
            Templates = list;
        }

        public void Delete(Guid id) => Templates = Templates.Where(t => t.Id != id).ToList();

        public string? LastError => null;
    }

    /// <summary>走查用计数引擎：第一次调用停在闸门上，便于验证忙碌中的重复点击。</summary>
    private sealed class CaptureGradingEngine : Homework.Core.Grading.IGradingEngine
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public async Task<Homework.Core.Grading.GradingResult> GradeAsync(
            SkiaSharp.SKBitmap crop,
            Homework.Core.Grading.GradingQuestion question,
            Homework.Core.Grading.GradingAnswerSource source,
            CancellationToken token)
        {
            Interlocked.Increment(ref _callCount);
            await _gate.Task.WaitAsync(token).ConfigureAwait(false);
            return Homework.Core.Grading.GradingResult.Unreadable("走查占位");
        }

        public void Release() => _gate.TrySetResult();
    }

    private sealed class CaptureGradingVizEngine : Homework.Core.Grading.IGradingEngine
    {
        private readonly TaskCompletionSource _pausedAtThird = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;

        public Task WaitUntilPausedAtThirdAsync() => _pausedAtThird.Task;

        public void Release() => _release.TrySetResult();

        public async Task<Homework.Core.Grading.GradingResult> GradeAsync(
            SkiaSharp.SKBitmap crop,
            Homework.Core.Grading.GradingQuestion question,
            Homework.Core.Grading.GradingAnswerSource source,
            CancellationToken token)
        {
            var call = Interlocked.Increment(ref _callCount);
            if (call == 3)
            {
                _pausedAtThird.TrySetResult();
                await _release.Task.WaitAsync(token).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(25, token).ConfigureAwait(false);
            }

            return call switch
            {
                1 => new(Homework.Core.Grading.GradingVerdict.Correct, "B", question.Answer, null, 0.96,
                    "选项 B 与标准答案完全一致。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, question.Score,
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.11, 0.45, 0.12, 0.24)),
                2 => new(Homework.Core.Grading.GradingVerdict.Partial, "x = 2", question.Answer, "x = ±2", 0.72,
                    "求得正根 2，漏解负根 -2。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, 2d,
                    NeedsManualReview: true, ReviewReason: "仅写出正根，建议人工核对扣分。",
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.10, 0.42, 0.18, 0.22)),
                3 => new(Homework.Core.Grading.GradingVerdict.Partial, "(1) 3x   (2) a²+3a   (3) 18", "(1) 3x   (2) a²+3a   (3) 24", "(1) 3x   (2) a²+3a   (3) 24", 0.92,
                    "第 (1)(2) 小题正确，第 (3) 小题代入计算有误，应为 24。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, 4d,
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.14, 0.42, 0.48, 0.22),
                    SubMarks:
                    [
                        new Homework.Core.Grading.GradingSubMark("(1)", Homework.Core.Grading.GradingVerdict.Correct, new Homework.Core.Recognition.NormalizedRect(0.14, 0.42, 0.13, 0.22)),
                        new Homework.Core.Grading.GradingSubMark("(2)", Homework.Core.Grading.GradingVerdict.Correct, new Homework.Core.Recognition.NormalizedRect(0.32, 0.42, 0.15, 0.22)),
                        new Homework.Core.Grading.GradingSubMark("(3)", Homework.Core.Grading.GradingVerdict.Incorrect, new Homework.Core.Recognition.NormalizedRect(0.51, 0.42, 0.12, 0.22))
                    ]),
                4 => new(Homework.Core.Grading.GradingVerdict.Correct, "12 cm", question.Answer, null, 0.95,
                    "推导完整且单位准确。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, question.Score,
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.14, 0.42, 0.36, 0.22)),
                5 => new(Homework.Core.Grading.GradingVerdict.Correct, "B", question.Answer, null, 0.94,
                    "选择正确。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, question.Score,
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.11, 0.45, 0.12, 0.24)),
                6 => new(Homework.Core.Grading.GradingVerdict.Incorrect, "x = -2", question.Answer, null, 0.88,
                    "符号漏写 ±。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, 0d,
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.10, 0.42, 0.18, 0.22)),
                7 => new(Homework.Core.Grading.GradingVerdict.Partial, "(1) 3x   (2) a²+3a   (3) 20", "(1) 3x   (2) a²+3a   (3) 24", "(1) 3x   (2) a²+3a   (3) 24", 0.91,
                    "前两小题正确，第 (3) 小题计算偏差。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, 4d,
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.14, 0.42, 0.48, 0.22),
                    SubMarks:
                    [
                        new Homework.Core.Grading.GradingSubMark("(1)", Homework.Core.Grading.GradingVerdict.Correct, new Homework.Core.Recognition.NormalizedRect(0.14, 0.42, 0.13, 0.22)),
                        new Homework.Core.Grading.GradingSubMark("(2)", Homework.Core.Grading.GradingVerdict.Correct, new Homework.Core.Recognition.NormalizedRect(0.32, 0.42, 0.15, 0.22)),
                        new Homework.Core.Grading.GradingSubMark("(3)", Homework.Core.Grading.GradingVerdict.Incorrect, new Homework.Core.Recognition.NormalizedRect(0.51, 0.42, 0.12, 0.22))
                    ]),
                8 => new(Homework.Core.Grading.GradingVerdict.Partial, "12", question.Answer, null, 0.76,
                    "缺少长度单位 cm。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, 4d,
                    NeedsManualReview: true, ReviewReason: "漏写单位，请确认是否扣 2 分。",
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.14, 0.42, 0.28, 0.22)),
                9 => new(Homework.Core.Grading.GradingVerdict.Correct, "B", question.Answer, null, 0.97,
                    "选择正确。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, question.Score,
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.11, 0.45, 0.12, 0.24)),
                10 => new(Homework.Core.Grading.GradingVerdict.Correct, "x = ±2", question.Answer, null, 0.93,
                    "两根齐全。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, question.Score,
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.10, 0.42, 0.18, 0.22)),
                11 => new(Homework.Core.Grading.GradingVerdict.Partial, "24", question.Answer, "24", 0.61,
                    "结果正确但中间化简跳步。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, 3d,
                    Unstable: true, NeedsManualReview: true, ReviewReason: "两遍复核结果不一致，建议人工查看。",
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.14, 0.38, 0.22, 0.22)),
                _ => new(Homework.Core.Grading.GradingVerdict.Correct, "12 cm", question.Answer, null, 0.96,
                    "解答规范。", "walkthrough", DateTimeOffset.UtcNow, question.Rect, question.Score,
                    AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.14, 0.42, 0.36, 0.22)),
            };
        }
    }

    private static IReadOnlyList<string> CreateRealisticWorksheetDemoInputs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "TeachCraft", "homework-viz-shot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var typeface = SkiaSharp.SKTypeface.FromFamilyName("Microsoft YaHei") ?? SkiaSharp.SKTypeface.Default;
        var paths = new List<string>(3);
        string[] labels = ["卷一（合成示例）", "卷二（合成示例）", "卷三（合成示例）"];
        string[] q2Answers = ["x = 2", "x = -2", "x = ±2"];
        string[] q3Answers = ["(1) 3x        (2) a²+3a        (3) 18", "(1) 3x        (2) a²+3a        (3) 20", "(1) 3x        (2) a²+3a        (3) 24"];
        string[] q4Answers = ["答：矩形周长为 12 cm。", "答：周长 = 12", "答：周长为 12 cm。"];

        for (var i = 0; i < 3; i++)
        {
            var path = Path.Combine(dir, $"worksheet_{i + 1}.png");
            using var bitmap = new SkiaSharp.SKBitmap(900, 1260);
            using var canvas = new SkiaSharp.SKCanvas(bitmap);
            canvas.Clear(SkiaSharp.SKColor.Parse("#FCFAF6"));

            using var borderPaint = new SkiaSharp.SKPaint
            {
                Color = SkiaSharp.SKColor.Parse("#DCD6C8"),
                Style = SkiaSharp.SKPaintStyle.Stroke,
                StrokeWidth = 2,
                IsAntialias = true,
            };
            using var inkPaint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#1D1C19"), IsAntialias = true };
            using var mutedPaint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#6F6A5E"), IsAntialias = true };
            using var penPaint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#2B3D5B"), IsAntialias = true };

            using var titleFont = new SkiaSharp.SKFont(typeface, 28);
            using var stemFont = new SkiaSharp.SKFont(typeface, 19);
            using var answerFont = new SkiaSharp.SKFont(typeface, 22);

            canvas.DrawText($"八年级数学课堂练习 · {labels[i]}", 72, 92, SkiaSharp.SKTextAlign.Left, titleFont, inkPaint);
            canvas.DrawLine(72, 118, 828, 118, borderPaint);

            var boxes = new (float y, float h, string stem, string ans)[]
            {
                (176, 176, "1. 下列一次函数图象经过第一、二、四象限的是（    ）", "  B"),
                (403, 202, "2. 解方程 x² - 4 = 0，则方程的解为：", $"  {q2Answers[i]}"),
                (655, 227, "3. 化简与求值：(1) x + 2x   (2) a(a + 3)   (3) 当 a = 3 时求 2a(a + 3) - a²。", $"  {q3Answers[i]}"),
                (932, 202, "4. 已知矩形一边长 4 cm，面积 8 cm²，求该矩形周长。", $"  {q4Answers[i]}"),
            };
            foreach (var (y, h, stem, ans) in boxes)
            {
                canvas.DrawRect(72, y, 684, h, borderPaint);
                canvas.DrawText(stem, 90, y + 38, SkiaSharp.SKTextAlign.Left, stemFont, inkPaint);
                canvas.DrawLine(90, y + 58, 738, y + 58, borderPaint);
                canvas.DrawText("解：" + ans, 106, y + 112, SkiaSharp.SKTextAlign.Left, answerFont, penPaint);
            }
            canvas.DrawText("合成示例试卷 · 仅供本地可视化验证", 72, 1212, SkiaSharp.SKTextAlign.Left, stemFont, mutedPaint);

            using var img = SkiaSharp.SKImage.FromBitmap(bitmap);
            using var encoded = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 95);
            using var fs = File.Create(path);
            encoded.SaveTo(fs);
            paths.Add(path);
        }
        return paths;
    }

    private static (string Template, string Roster) CreateCertificateShotInputs(bool portrait)
    {
        var directory = Path.Combine(Path.GetTempPath(), "TeachCraft", "certificate-shot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var template = Path.Combine(directory, "synthetic-template.png");
        var roster = Path.Combine(directory, "synthetic-roster.xlsx");
        using (var bitmap = new SkiaSharp.SKBitmap(portrait ? 800 : 1400, portrait ? 1200 : 800))
        using (var canvas = new SkiaSharp.SKCanvas(bitmap))
        using (var line = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#D97757"),
                   Style = SkiaSharp.SKPaintStyle.Stroke, StrokeWidth = 4, IsAntialias = true })
        using (var font = new SkiaSharp.SKFont(SkiaSharp.SKTypeface.Default, 56))
        using (var ink = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#141413"), IsAntialias = true })
        {
            canvas.Clear(SkiaSharp.SKColor.Parse("#FAF9F5"));
            canvas.DrawRect(new SkiaSharp.SKRect(32, 32, bitmap.Width - 32, bitmap.Height - 32), line);
            canvas.DrawText("CERTIFICATE", bitmap.Width / 2f, bitmap.Height * 0.25f, SkiaSharp.SKTextAlign.Center, font, ink);
            using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            using var stream = File.Create(template);
            data.SaveTo(stream);
        }
        using (var workbook = new ClosedXML.Excel.XLWorkbook())
        {
            var sheet = workbook.Worksheets.Add("合成名单");
            sheet.Cell(1, 1).Value = "姓名";
            sheet.Cell(1, 2).Value = "奖项";
            sheet.Cell(2, 1).Value = "示例甲";
            sheet.Cell(2, 2).Value = "学习进步奖";
            sheet.Cell(3, 1).Value = "示例乙";
            sheet.Cell(3, 2).Value = "阅读之星";
            sheet.Cell(4, 1).Value = "示例甲";
            sheet.Cell(4, 2).Value = "积极参与奖";
            workbook.SaveAs(roster);
        }
        return (template, roster);
    }

    /// <summary>
    /// 首次引导的走查通道：
    ///   --oobe-shot &lt;png&gt;      截图（配合 --oobe-step 指定页）
    ///   --oobe-step &lt;n&gt;        指定页，1–4，越界钳制
    ///   --oobe-metrics &lt;txt&gt;   回读版式数值（卡宽 / 是否裁切 / 滚动条数 / 内容区是否禁用）
    ///   --oobe-interact &lt;txt&gt;  回读输入隔离五项
    ///   --oobe-reset            删除本机引导状态后退出（唯一允许碰真实状态的参数）
    /// 参数不存在时返回 false，交回既有的走查分支。
    /// </summary>
    private static bool CaptureOobeIfRequested(
        IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window,
        string[] args)
    {
        var resetIndex = Array.IndexOf(args, "--oobe-reset");
        if (resetIndex >= 0)
        {
            try
            {
                var path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TeachCraft", "Oobe", "state.json");
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
                // 删不掉就当作本来就没有；退出码仍为 0。
            }

            Environment.Exit(0);
            return true;
        }

        var shotIndex = Array.IndexOf(args, "--oobe-shot");
        var metricsIndex = Array.IndexOf(args, "--oobe-metrics");
        var interactIndex = Array.IndexOf(args, "--oobe-interact");
        var keysIndex = Array.IndexOf(args, "--oobe-keys");
        var motionIndex = Array.IndexOf(args, "--oobe-motion");
        var hasStep = Array.IndexOf(args, "--oobe-step") >= 0;
        var forceOpen = args.Contains("--oobe");

        if (shotIndex < 0 && metricsIndex < 0 && interactIndex < 0 && keysIndex < 0 &&
            motionIndex < 0 && !forceOpen && !hasStep)
            return false;

        var shot = shotIndex >= 0 && shotIndex + 1 < args.Length ? args[shotIndex + 1] : null;
        var metrics = metricsIndex >= 0 && metricsIndex + 1 < args.Length ? args[metricsIndex + 1] : null;
        var interact = interactIndex >= 0 && interactIndex + 1 < args.Length ? args[interactIndex + 1] : null;
        var keys = keysIndex >= 0 && keysIndex + 1 < args.Length ? args[keysIndex + 1] : null;
        var motion = motionIndex >= 0 && motionIndex + 1 < args.Length ? args[motionIndex + 1] : null;

        var stepIndex = Array.IndexOf(args, "--oobe-step");
        var step = 1;
        if (stepIndex >= 0 && stepIndex + 1 < args.Length)
            int.TryParse(args[stepIndex + 1], out step);
        step = Math.Clamp(step, 1, 4);

        var widthIndex = Array.IndexOf(args, "--oobe-width");
        var heightIndex = Array.IndexOf(args, "--oobe-height");

        Dispatcher.UIThread.Post(async () =>
        {
            var exitCode = 0;
            try
            {
                await Task.Delay(900);
                // 走查要能缩到比窗口最小尺寸更小（1366×768 @125% 的工作区只有约 590 DIP 高）：
                // 先放开最小尺寸，否则给定的高度会被 MinHeight 顶回去，量出来的永远是同一个值。
                if (widthIndex >= 0 && widthIndex + 1 < args.Length &&
                    double.TryParse(args[widthIndex + 1], out var w) && w > 0)
                {
                    window.MinWidth = Math.Min(window.MinWidth, w);
                    window.Width = w;
                }
                if (heightIndex >= 0 && heightIndex + 1 < args.Length &&
                    double.TryParse(args[heightIndex + 1], out var h) && h > 0)
                {
                    window.MinHeight = Math.Min(window.MinHeight, h);
                    window.Height = h;
                }
                if (widthIndex >= 0 || heightIndex >= 0) await Task.Delay(400);

                var respectDecision = metrics is not null && shot is null && !args.Contains("--oobe");
                window.ShowOobeForShot(step, force: !respectDecision);
                // 焦点是在 IsVisible 变 true 之后异步抢的，读数前要让它落定。
                await Task.Delay(700);
                window.UpdateLayout();

                if (metrics is not null) window.DumpOobeMetrics(metrics);
                if (interact is not null) window.DumpOobeInteraction(interact);
                if (keys is not null) window.DumpOobeKeys(keys);
                if (motion is not null) await window.DumpOobeMotionAsync(motion);
                if (shot is not null) window.CaptureTo(shot);
            }
            catch (Exception ex)
            {
                exitCode = 2;
                try
                {
                    File.WriteAllText((shot ?? metrics ?? interact ?? "oobe") + ".error.txt", ex.ToString());
                }
                catch (Exception) { }
            }
            finally
            {
                desktop.Shutdown(exitCode);
            }
        });

        return true;
    }

    private sealed class ScanDemoScannerService : Homework.App.Scanning.IScannerService
    {
        public bool IsSupported => true;

        public Task<IReadOnlyList<Homework.App.Scanning.ScannerInfo>> GetScannersAsync(
            CancellationToken token) =>
            Task.FromResult<IReadOnlyList<Homework.App.Scanning.ScannerInfo>>(
                new[]
                {
                    new Homework.App.Scanning.ScannerInfo("canon-c5560i", "Canon iR-ADV C5560i"),
                    new Homework.App.Scanning.ScannerInfo("canon-lide-400", "Canon LiDE 400"),
                });

        public Task<Homework.Core.Scanning.ScannerCapabilities> GetCapabilitiesAsync(
            Homework.App.Scanning.ScannerInfo scanner,
            CancellationToken token) =>
            Task.FromResult(scanner.Id == "canon-c5560i"
                ? new Homework.Core.Scanning.ScannerCapabilities(
                    [
                        Homework.Core.Scanning.ScanSource.FeederSingle,
                        Homework.Core.Scanning.ScanSource.FeederDuplex,
                    ],
                    [
                        Homework.Core.Scanning.ScanPageSize.A4,
                        Homework.Core.Scanning.ScanPageSize.A3,
                    ],
                    [200, 300, 600],
                    [
                        Homework.Core.Scanning.ScanColorMode.BlackWhite,
                        Homework.Core.Scanning.ScanColorMode.Grayscale,
                    ],
                    100,
                    true)
                : Homework.Core.Scanning.ScannerCapabilities.All);

        public Task<Homework.App.Scanning.ScanOutput> AcquireWithDriverUiAsync(
            CancellationToken token) =>
            Task.FromResult(new Homework.App.Scanning.ScanOutput(
                ["driver-ui-demo.png"], string.Empty));

        public Task<Homework.App.Scanning.ScanOutput> ScanAsync(
            Homework.App.Scanning.ScannerInfo scanner,
            Homework.Core.Scanning.ScanSettings settings,
            IProgress<int>? progress,
            CancellationToken token) =>
            Task.FromResult(new Homework.App.Scanning.ScanOutput(
                Array.Empty<string>(), string.Empty));
    }

    private sealed class ScanDemoImportSink : Homework.App.Scanning.IScanImportSink
    {
        public bool HasCurrentBatch => true;

        public Guid? CurrentBatchId => null;

        public Task<Homework.App.Scanning.ScanImportOutcome> ImportAsync(
            IReadOnlyList<string> paths,
            bool createNewBatch,
            Guid? expectedBatchId,
            CancellationToken token) =>
            Task.FromResult(Homework.App.Scanning.ScanImportOutcome.Ok(3, "批次1"));
    }

    private sealed class ReportDemoPrinterService : Homework.Core.Export.ISystemPrinterService
    {
        public IReadOnlyList<Homework.Core.Export.SystemPrinterInfo> ListPrinters() =>
            [new Homework.Core.Export.SystemPrinterInfo("示例办公打印机 PCL", true)];

        public int PrintBatch(
            Homework.Core.Models.HomeworkBatch batch,
            Homework.Core.Grading.GradingMarkStyle? markStyle,
            Homework.Core.Export.ScanOrderPrintOptions options,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) => 0;
    }

    private static (
        Homework.Core.Models.HomeworkBatch Batch,
        Homework.Core.Grading.GradingTemplate Template,
        IReadOnlyList<string> RefPaths,
        Homework.Core.Reporting.HomeworkReportTab InitialTab,
        Homework.Core.Reporting.HomeworkReportHandoutKind InitialKind)
        BuildHomeworkReportDemo(string root, string mode)
    {
        var imgPath = Path.Combine(root, "demo.png");
        using (var bmp = new SkiaSharp.SKBitmap(1000, 1400))
        using (var c = new SkiaSharp.SKCanvas(bmp))
        {
            c.Clear(SkiaSharp.SKColors.White);
            using var img = SkiaSharp.SKImage.FromBitmap(bmp);
            using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 85);
            File.WriteAllBytes(imgPath, data.ToArray());
        }

        string MakeCopy(string name)
        {
            var p = Path.Combine(root, name);
            File.Copy(imgPath, p, overwrite: true);
            return p;
        }

        var names = new[]
        {
            "苏晚晴", "陈屿", "许砚", "林知夏", "周明远", "宋清欢", "陆川", "沈星",
            "江辞", "白露", "顾予安", "温言", "程南", "叶微", "傅景行", "唐梨",
            "徐知遥", "韩清", "孟昭", "杜若", "季临", "秦舒", "谢安", "方禾",
            "严澈", "夏沫", "贺凛", "虞初"
        };

        if (mode == "essay")
        {
            var batch = Homework.Core.Models.HomeworkBatch.Create("初三语文作文11月23日");
            var cls = new Homework.Core.Models.HomeworkClass(Guid.NewGuid(), "九年级19班");
            var students = names.Select((n, i) =>
                new Homework.Core.Models.HomeworkStudent(Guid.NewGuid(), cls.Id, $"202619{i + 1:00}", n)).ToList();
            batch.LoadRoster([cls], students);
            var template = new Homework.Core.Grading.GradingTemplate(
                Guid.NewGuid(), "初三语文作文11月23日(周一)", 1000, 1400,
                Homework.Core.Grading.GradingAnswerSource.AiSolved,
                Homework.Core.Grading.GradingAnswerSheetForm.SameLayoutAsPaper,
                Homework.Core.Grading.GradingScoreMode.Points,
                [new Homework.Core.Grading.GradingQuestion("1", "半命题作文《那束光》", new Homework.Core.Recognition.NormalizedRect(0.05, 0.05, 0.9, 0.9), null, 50, IsEssay: true)],
                WorkMode: Homework.Core.Grading.GradingWorkMode.Essay,
                EssayConfig: new Homework.Core.Grading.EssayGradingConfig(Homework.Core.Grading.EssaySubject.Chinese, "记叙文", Homework.Core.Grading.EssayGradingStrictness.Strict, 50));

            double[] scores = [46, 45, 45, 44, 44, 43, 41, 40, 40, 39, 38, 38, 37, 37, 36, 35, 34, 34, 33, 32, 31, 30];
            var quotes = new[]
            {
                ("门缝漏进一缕暖黄的灯光，像她心里不曾熄灭的火把。", "【修辞有新意】将灯光喻为火把，巧妙勾连外部环境与人物内心，反衬寒夜中的坚定。"),
                ("一架纸飞机划过天空，携着秋日的飒爽，飞回那棵枫树下。", "【意象独特】以纸飞机为线索起笔，赋予静物动态，打通现实与回忆的时空壁垒。"),
                ("没等笔落下，他便轻轻搁下，匆匆转身离开。", "【动作传神】连用两个动词刻画内心的挣扎，为后文情感转折埋下伏笔。"),
                ("他看见我，赶紧拍拍身上的尘，尽力把腰直起来。", "【细节生动】掸尘与挺身交织，含蓄传递深沉父爱，感染力强。"),
                ("窗台那株薄荷在风雨后竟抽出一片新绿，安静却倔强。", "【托物言志】借植物生长状态映照主人公心境变化，自然真切。"),
            };

            for (var i = 0; i < scores.Length; i++)
            {
                var p = MakeCopy($"e_{i}.png");
                batch.TryAddPage(p, Homework.Core.Models.HomeworkPageKind.Image, 1, $"eh{i}", 1000, 1400, out var page, out _);
                batch.Match(page!.Id, students[i].Id);
                var sc = scores[i];
                var r = sc / 50d;
                var dims = new[]
                {
                    new Homework.Core.Grading.EssayDimensionRating("篇章结构", Math.Round(15 * Math.Clamp(r - 0.04 + (i % 3) * 0.03, 0.52, 1), 1), 15, Math.Clamp((int)Math.Round(r * 5), 1, 5)),
                    new Homework.Core.Grading.EssayDimensionRating("语言表达", Math.Round(25 * Math.Clamp(r - 0.02 + (i % 4) * 0.02, 0.55, 1), 1), 25, Math.Clamp((int)Math.Round(r * 5), 1, 5)),
                    new Homework.Core.Grading.EssayDimensionRating("文章选材", Math.Round(15 * Math.Clamp(r + 0.02 - (i % 3) * 0.03, 0.56, 1), 1), 15, Math.Clamp((int)Math.Round(r * 5), 1, 5)),
                    new Homework.Core.Grading.EssayDimensionRating("内容情感", Math.Round(25 * Math.Clamp(r - 0.03 + (i % 5) * 0.03, 0.50, 1), 1), 25, Math.Clamp((int)Math.Round(r * 5), 1, 5)),
                    new Homework.Core.Grading.EssayDimensionRating("中心立意", Math.Round(20 * Math.Clamp(r + 0.04 - (i % 4) * 0.04, 0.52, 1), 1), 20, Math.Clamp((int)Math.Round(r * 5), 1, 5)),
                };
                var qPair = quotes[i % quotes.Length];
                var er = new Homework.Core.Grading.EssayEvaluationReport(
                    Homework.Core.Grading.EssaySubject.Chinese, sc, 50,
                    DetectedGenre: "记叙文", Dimensions: dims,
                    GoodSentences: i < 5 ? [new Homework.Core.Grading.EssayMarginNote(qPair.Item1, qPair.Item2)] : []);
                batch.SetGrading(page.Id, new Dictionary<string, Homework.Core.Grading.GradingResult>
                {
                    ["1"] = new(Homework.Core.Grading.GradingVerdict.Partial, null, null, null, 0.92, "完成评阅", "ai", DateTimeOffset.UtcNow,
                        new Homework.Core.Recognition.NormalizedRect(0.05, 0.05, 0.9, 0.9), sc, MaxScore: 50, IsEssay: true, EssayReport: er),
                });
            }
            batch.Commit();
            return (batch, template, [], Homework.Core.Reporting.HomeworkReportTab.Handout, Homework.Core.Reporting.HomeworkReportHandoutKind.Essay);
        }
        else
        {
            var batch = Homework.Core.Models.HomeworkBatch.Create("数学作业11月27日");
            var cls = new Homework.Core.Models.HomeworkClass(Guid.NewGuid(), "九年级10班");
            var students = names.Take(16).Select((n, i) =>
                new Homework.Core.Models.HomeworkStudent(Guid.NewGuid(), cls.Id, $"{i + 1:00}", n)).ToList();
            batch.LoadRoster([cls], students);

            var qs = new[]
            {
                new Homework.Core.Grading.GradingQuestion("1", "下列实数中属于无理数的是（ ）A. 0  B. 1/3  C. √2  D. -5", new Homework.Core.Recognition.NormalizedRect(0.08, 0.08, 0.84, 0.1), "C", 3),
                new Homework.Core.Grading.GradingQuestion("2", "若方程 x² - 4x + k = 0 有两个相等实数根，则 k 的值为（ ）", new Homework.Core.Recognition.NormalizedRect(0.08, 0.18, 0.84, 0.1), "4", 3),
                new Homework.Core.Grading.GradingQuestion("3", "已知一次函数 y = -2x + 3 经过第几象限？", new Homework.Core.Recognition.NormalizedRect(0.08, 0.28, 0.84, 0.1), "一、二、四象限", 3),
                new Homework.Core.Grading.GradingQuestion("4", "计算：√12 - √3 + |1 - √3| 的值。", new Homework.Core.Recognition.NormalizedRect(0.08, 0.38, 0.84, 0.1), "2√3 - 1", 4),
                new Homework.Core.Grading.GradingQuestion("5", "解不等式组：{ 2x - 1 > 3, x + 4 ≤ 10 }。", new Homework.Core.Recognition.NormalizedRect(0.08, 0.48, 0.84, 0.1), "2 < x ≤ 6", 4),
                new Homework.Core.Grading.GradingQuestion("6", "如图，在 Rt△ABC 中，∠C=90°，AC=6，BC=8，求斜边 AB 上的高。", new Homework.Core.Recognition.NormalizedRect(0.08, 0.58, 0.84, 0.1), "4.8（或 24/5）", 5, "列出面积等式 +2 分，算对结果 +3 分"),
                new Homework.Core.Grading.GradingQuestion("7", "反比例函数 y = k/x 过点 (2, -3)，求 x > 0 时 y 随 x 增大的变化。", new Homework.Core.Recognition.NormalizedRect(0.08, 0.68, 0.84, 0.1), "y 随 x 的增大而增大", 4),
                new Homework.Core.Grading.GradingQuestion("8", "抛物线 y = x² - 2x - 3 的顶点坐标与对称轴分别是多少？", new Homework.Core.Recognition.NormalizedRect(0.08, 0.78, 0.84, 0.1), "顶点 (1, -4)，对称轴 x = 1", 5),
                new Homework.Core.Grading.GradingQuestion("9", "二次函数综合：求动点 P 使 △PAB 面积最大时 P 的坐标。", new Homework.Core.Recognition.NormalizedRect(0.08, 0.85, 0.84, 0.1), "(3/2, 9/4)", 8, "表示铅垂高 +3 分，配方求最值 +3 分，写坐标 +2 分"),
                new Homework.Core.Grading.GradingQuestion("10", "几何压轴：证明 △ADE ∽ △ABC 并求线段 DE 的长。", new Homework.Core.Recognition.NormalizedRect(0.08, 0.85, 0.84, 0.1), "DE = 3√2", 10),
                new Homework.Core.Grading.GradingQuestion("11", "统计：计算该组数据的中位数与方差。", new Homework.Core.Recognition.NormalizedRect(0.08, 0.85, 0.84, 0.1), "中位数 8，方差 1.6", 5),
                new Homework.Core.Grading.GradingQuestion("12", "概率：从两白一红三球中无放回摸两球，求一白一红概率。", new Homework.Core.Recognition.NormalizedRect(0.08, 0.85, 0.84, 0.1), "2/3", 5),
                new Homework.Core.Grading.GradingQuestion("13", "解分式方程：1/(x-2) + 2 = (x-1)/(x-2)。", new Homework.Core.Recognition.NormalizedRect(0.08, 0.85, 0.84, 0.1), "无解（x=2 为增根）", 6, "忘记检验增根扣 2 分"),
            };
            var template = Homework.Core.Grading.GradingTemplate.CreateDefault(
                Guid.NewGuid(), "数学作业11月27日(周五)", 1000, 1400, qs);

            // 前 11 位学生提交，后 5 位未提交
            for (var i = 0; i < 11; i++)
            {
                var p = MakeCopy($"p_{i}.png");
                batch.TryAddPage(p, Homework.Core.Models.HomeworkPageKind.Image, 1, $"ph{i}", 1000, 1400, out var page, out _);
                batch.Match(page!.Id, students[i].Id);
                var dict = new Dictionary<string, Homework.Core.Grading.GradingResult>();
                foreach (var q in qs)
                {
                    var verdict = (q.Id, i) switch
                    {
                        ("9", < 3) => Homework.Core.Grading.GradingVerdict.Correct,
                        ("9", < 5) => Homework.Core.Grading.GradingVerdict.Partial,
                        ("9", _) => Homework.Core.Grading.GradingVerdict.Incorrect,
                        ("10", < 2) => Homework.Core.Grading.GradingVerdict.Correct,
                        ("10", _) => Homework.Core.Grading.GradingVerdict.Incorrect,
                        ("13", < 4) => Homework.Core.Grading.GradingVerdict.Correct,
                        ("13", _) => Homework.Core.Grading.GradingVerdict.Incorrect,
                        ("6", >= 6) => Homework.Core.Grading.GradingVerdict.Incorrect,
                        ("3", >= 9) => Homework.Core.Grading.GradingVerdict.Incorrect,
                        ("4", >= 8) => Homework.Core.Grading.GradingVerdict.Partial,
                        _ => Homework.Core.Grading.GradingVerdict.Correct,
                    };
                    var earned = verdict == Homework.Core.Grading.GradingVerdict.Correct ? q.Score
                        : verdict == Homework.Core.Grading.GradingVerdict.Partial ? Math.Round(q.Score * 0.5, 1)
                        : 0d;
                    dict[q.Id] = new(verdict, "作答", q.Answer, null, 0.94, null, "ai", DateTimeOffset.UtcNow, q.Rect, earned, MaxScore: q.Score);
                }
                batch.SetGrading(page.Id, dict);
            }
            batch.Commit();
            var tab = mode == "scoresheet"
                ? Homework.Core.Reporting.HomeworkReportTab.ScoreSheet
                : Homework.Core.Reporting.HomeworkReportTab.Handout;
            return (batch, template, [], tab, Homework.Core.Reporting.HomeworkReportHandoutKind.Paper);
        }
    }

    private sealed class CaptureAccountService : ICloudAccountService
    {
        public bool IsSignedIn => Current is not null;
        public CloudAccount? Current { get; private set; }
        public event EventHandler? StateChanged;

        public void SetSignedIn(string displayName)
        {
            Current = new CloudAccount("capture-user", displayName, Array.Empty<string>(),
                SectlPlatformDefaults.ClientId, DateTimeOffset.UtcNow);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public CloudSignInRequest CreateSignInRequest() => new(
            new Uri("https://example.invalid/oauth/authorize"), "capture-state", "capture-verifier",
            SectlPlatformDefaults.RedirectUri, DateTimeOffset.UtcNow);

        public Task<CloudAccount> CompleteSignInAsync(
            CloudSignInRequest request, string code, string state, CancellationToken cancellationToken)
            => throw new NotSupportedException("走查不执行登录。");

        public Task<string> GetValidAccessTokenAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException("走查不取令牌。");

        public Task SignOutAsync(CancellationToken cancellationToken)
        {
            Current = null;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }
    }

    private sealed class CaptureSettingsStore : ICloudSyncSettingsStore
    {
        private CloudSyncSettings _settings = CloudSyncSettings.Default;
        public CloudSyncSettings Load() => _settings;
        public void Save(CloudSyncSettings settings) => _settings = settings;
        public string Path => "";
    }
}
