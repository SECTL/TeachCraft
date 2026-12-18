using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Homework.App.Scanning;
using TeachCraft.App.Agent;
using TeachCraft.App.Cloud;
using TeachCraft.App.ViewModels;
using TeachCraft.App.Views;
using TeachCraft.Core.Agent;
using TeachCraft.Core.Cloud;
using TeachCraft.Shared;

namespace TeachCraft.App.Diagnostics;

/// <summary>
/// 动效机会计划的走查取证探针（<c>--motion-evidence &lt;目录&gt; [--motion-reduce]</c>）：
/// 在真实 Avalonia 运行时里对 7 处补充动效逐项采集中间帧样本，写出
/// <c>task-&lt;N&gt;-happy.txt</c>（正常动效）或 <c>task-&lt;N&gt;-reduced.txt</c>（<c>--motion-reduce</c> 注入减弱动效后）。
/// 只用于设计走查，不参与产品逻辑；正常启动不会进入这里。所有窗口均为内存假数据，不联网、不写本机状态。
/// </summary>
internal static class MotionEvidenceProbe
{
    public static async Task RunAsync(string directory, Window owner, bool reduceMotion)
    {
        var suffix = reduceMotion ? "reduced" : "happy";

        await WriteAsync(directory, $"task-1-{suffix}.txt",
            "task-1 账号页共享名单列表 / 空态 PaperSectionReveal（0.16s / SlideOffset 4）", reduceMotion,
            () => RunAccountPanelAsync(owner));

        await WriteAsync(directory, $"task-2-{suffix}.txt",
            "task-2 辑册首页 / 工作区 view-transition（180ms CubicEaseOut Opacity 淡入）", reduceMotion,
            RunHomeworkAsync);

        await WriteAsync(directory, $"task-3-{suffix}.txt",
            "task-3 归位考场摘要 chip 与「返回日常座位」view-transition", reduceMotion,
            RunSeatGridExamAsync);

        await WriteAsync(directory, $"task-4-{suffix}.txt",
            "task-4 归位 / 竞名状态点 StatusDot 的 BrushTransition Fill（0.15s / 0.18s）", reduceMotion,
            RunStatusDotsAsync);

        await WriteAsync(directory, $"task-5-{suffix}.txt",
            "task-5 模型选择器重新获取成功后的 RunSoftFade(0.72, 0.13)", reduceMotion,
            () => RunModelPickerAsync(writeFailureFile: !reduceMotion, directory));

        await WriteAsync(directory, $"task-7-{suffix}.txt",
            "task-7 扫描任务收件页单张新行 RunSlideFade(0, 6, 0.14) 与连发抑制", reduceMotion,
            () => RunScanTaskAsync(writeFailureFile: !reduceMotion, directory));
    }

    private static async Task WriteAsync(
        string directory,
        string fileName,
        string title,
        bool reduceMotion,
        Func<Task<List<string>>> run)
    {
        List<string> lines;
        try
        {
            lines = await run();
        }
        catch (Exception ex)
        {
            lines = [$"ERROR: {ex.GetType().Name}: {ex.Message}"];
        }

        var output = new List<string>
        {
            $"# {title}",
            $"# requestedMotionReduce={reduceMotion}; hostReduceMotion={MotionPreference.ReduceMotion}",
        };
        output.AddRange(lines);
        File.WriteAllLines(Path.Combine(directory, fileName), output);
    }

    // ----------------------------- Task 1：账号页名单列表 / 空态 -----------------------------

    private static async Task<List<string>> RunAccountPanelAsync(Window owner)
    {
        var lines = new List<string>();
        var settings = new ProbeSettingsStore();
        settings.Save(new CloudSyncSettings(Enabled: true, ConsentVersion: AccountViewModel.CurrentConsentVersion));
        var account = new ProbeAccountService();
        account.SignIn("示例教师");
        var rosters = new ProbeRosterSource();
        rosters.Items.Add(new SharedRosterInfo(
            "demo-roster", "八年级1班名单", 1, DateTimeOffset.UtcNow, 42, 1024, RosterFieldPresence.None));

        var runtime = new CloudRuntime(true, account, null, rosters, settings, settings.Load());
        var viewModel = new AccountViewModel(runtime);
        var dialog = AccountWindow.OpenForCapture(viewModel, owner);
        await Task.Delay(300);
        dialog.UpdateLayout();

        lines.Add($"window.allow-motion={HasAllowMotion(dialog)}");
        var reveals = dialog.GetVisualDescendants().OfType<PaperSectionReveal>().ToList();
        var listReveal = reveals.Single(r => r.Child is ItemsControl);
        var emptyReveal = reveals.Single(r => r.Child is Border border && border.Classes.Contains("settings-tile"));
        lines.Add($"reveals={reveals.Count}; hasRosters={viewModel.HasRosters}");
        lines.Add($"initial: list.expanded={listReveal.IsExpanded} list.visible={listReveal.IsVisible} " +
                  $"list.progress={listReveal.Progress:0.00} | empty.expanded={emptyReveal.IsExpanded} " +
                  $"empty.visible={emptyReveal.IsVisible} empty.progress={emptyReveal.Progress:0.00}");

        await viewModel.RefreshRostersAsync();
        var afterRefresh = await SampleRevealPairAsync(listReveal, emptyReveal);
        lines.Add($"refresh->rosters: rows={viewModel.Rosters.Count} " +
                  $"midFrames(list)={afterRefresh.MidList} midFrames(empty)={afterRefresh.MidEmpty} " +
                  $"minProgress(list)={afterRefresh.MinList:0.00} minProgress(empty)={afterRefresh.MinEmpty:0.00} " +
                  $"samples(bothVisible)={afterRefresh.BothVisible} samples(neitherVisible)={afterRefresh.NeitherVisible} " +
                  $"settled(list.visible={afterRefresh.ListVisible} list.progress={afterRefresh.FinalListProgress:0.00} " +
                  $"empty.visible={afterRefresh.EmptyVisible} empty.progress={afterRefresh.FinalEmptyProgress:0.00})");

        await viewModel.DeleteRosterAsync("demo-roster");
        var afterDelete = await SampleRevealPairAsync(listReveal, emptyReveal);
        lines.Add($"delete->empty: rows={viewModel.Rosters.Count} " +
                  $"midFrames(list)={afterDelete.MidList} midFrames(empty)={afterDelete.MidEmpty} " +
                  $"minProgress(list)={afterDelete.MinList:0.00} minProgress(empty)={afterDelete.MinEmpty:0.00} " +
                  $"samples(bothVisible)={afterDelete.BothVisible} samples(neitherVisible)={afterDelete.NeitherVisible} " +
                  $"settled(list.visible={afterDelete.ListVisible} list.progress={afterDelete.FinalListProgress:0.00} " +
                  $"empty.visible={afterDelete.EmptyVisible} empty.progress={afterDelete.FinalEmptyProgress:0.00})");
        return lines;
    }

    private sealed record RevealPairSample(
        int MidList, int MidEmpty, int BothVisible, int NeitherVisible,
        double MinList, double MinEmpty,
        double FinalListProgress, bool ListVisible, double FinalEmptyProgress, bool EmptyVisible);

    private static async Task<RevealPairSample> SampleRevealPairAsync(
        PaperSectionReveal list, PaperSectionReveal empty, int frames = 14)
    {
        var midList = 0;
        var midEmpty = 0;
        var bothVisible = 0;
        var neitherVisible = 0;
        var minList = 1.0;
        var minEmpty = 1.0;
        for (var i = 0; i < frames; i++)
        {
            await Task.Delay(16);
            var lp = list.Progress;
            var ep = empty.Progress;
            if (lp > 0.0005 && lp < 0.9995) midList++;
            if (ep > 0.0005 && ep < 0.9995) midEmpty++;
            if (list.IsVisible && empty.IsVisible) bothVisible++;
            if (!list.IsVisible && !empty.IsVisible) neitherVisible++;
            minList = Math.Min(minList, lp);
            minEmpty = Math.Min(minEmpty, ep);
        }

        await Task.Delay(320);
        return new RevealPairSample(
            midList, midEmpty, bothVisible, neitherVisible, minList, minEmpty,
            list.Progress, list.IsVisible, empty.Progress, empty.IsVisible);
    }

    // ----------------------------- Task 2：辑册首页 / 工作区 -----------------------------

    private static async Task<List<string>> RunHomeworkAsync()
    {
        var lines = new List<string>();
        var viewModel = new Homework.App.HomeworkViewModel();
        var window = new Homework.App.HomeworkWindow(viewModel, isWalkthrough: true) { Width = 1120 };
        window.Show();
        await Task.Delay(400);
        window.UpdateLayout();

        lines.Add($"window.allow-motion={HasAllowMotion(window)}");
        var transitionGrids = window.GetVisualDescendants().OfType<Grid>()
            .Where(g => g.Classes.Contains("view-transition")).ToList();
        lines.Add($"view-transition grids={transitionGrids.Count}");
        var home = transitionGrids.FirstOrDefault(g => g.IsVisible);
        var workspace = transitionGrids.FirstOrDefault(g => !g.IsVisible);
        if (home is null || workspace is null)
        {
            lines.Add("ERROR: 找不到首页 / 工作区两个 view-transition Grid。");
            return lines;
        }

        lines.Add($"initial: home.visible={home.IsVisible} workspace.visible={workspace.IsVisible}");

        viewModel.BeginNewBatch();
        var openedImmediately = workspace.IsVisible && !home.IsVisible;
        var openSamples = await SampleOpacitiesAsync([workspace, home], 14);
        lines.Add($"open-batch->workspace: visibleImmediately={openedImmediately} " +
                  $"workspace.midFrames={openSamples[0].MidFrames} minOpacity={openSamples[0].Min:0.00} " +
                  $"finalOpacity={openSamples[0].Final:0.00} workspace.visible={workspace.IsVisible} home.visible={home.IsVisible} " +
                  $"home.midFrames={openSamples[1].MidFrames}");
        await Task.Delay(120);

        viewModel.BackToHome();
        var backImmediately = home.IsVisible && !workspace.IsVisible;
        var backSamples = await SampleOpacitiesAsync([home, workspace], 14);
        lines.Add($"back-to-home: visibleImmediately={backImmediately} " +
                  $"home.midFrames={backSamples[0].MidFrames} minOpacity={backSamples[0].Min:0.00} " +
                  $"finalOpacity={backSamples[0].Final:0.00} home.visible={home.IsVisible} workspace.visible={workspace.IsVisible} " +
                  $"workspace.midFrames={backSamples[1].MidFrames}");
        return lines;
    }

    // ----------------------------- Task 3：归位考场摘要 / 返回按钮 -----------------------------

    private static async Task<List<string>> RunSeatGridExamAsync()
    {
        var lines = new List<string>();
        var window = new SeatGrid.App.SeatGridWindow();
        window.Show();
        await Task.Delay(400);
        window.UpdateLayout();
        lines.Add($"window.allow-motion={HasAllowMotion(window)}");

        var viewModel = (SeatGrid.App.SeatGridViewModel)window.DataContext!;
        var examChip = window.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("chip") && b.Classes.Contains("view-transition"));
        var leaveButton = window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("view-transition"));
        if (examChip is null || leaveButton is null)
        {
            lines.Add("ERROR: 找不到考场摘要 chip 或返回按钮。");
            return lines;
        }

        lines.Add($"initial: isExamMode={viewModel.IsExamMode} chip.visible={examChip.IsVisible} button.visible={leaveButton.IsVisible} " +
                  $"chipTransform={DescribeRenderTransform(examChip)} buttonTransform={DescribeRenderTransform(leaveButton)}");

        window.LoadDemoData();
        await Task.Delay(600);
        window.UpdateLayout();
        viewModel.EnterExamMode(new SeatGrid.Core.Exam.ExamLayoutOptions());
        var enterImmediately = examChip.IsVisible && leaveButton.IsVisible;
        var enterSamples = await SampleOpacitiesAsync([examChip, leaveButton], 14);
        lines.Add($"enter-exam: summary={viewModel.ExamSummary} visibleImmediately={enterImmediately} " +
                  $"chip.midFrames={enterSamples[0].MidFrames} chip.minOpacity={enterSamples[0].Min:0.00} " +
                  $"chip.finalOpacity={enterSamples[0].Final:0.00} chip.visible={examChip.IsVisible} " +
                  $"button.midFrames={enterSamples[1].MidFrames} button.minOpacity={enterSamples[1].Min:0.00} " +
                  $"button.finalOpacity={enterSamples[1].Final:0.00} button.visible={leaveButton.IsVisible}");
        lines.Add($"enter-exam: chipTransform={DescribeRenderTransform(examChip)} " +
                  $"buttonTransform={DescribeRenderTransform(leaveButton)} " +
                  $"button.enabled={leaveButton.IsEnabled} button.effectivelyEnabled={leaveButton.IsEffectivelyEnabled} " +
                  $"button.hitTestVisible={leaveButton.IsHitTestVisible}");
        await Task.Delay(120);

        leaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var leftImmediately = !examChip.IsVisible && !leaveButton.IsVisible && !viewModel.IsExamMode;
        var leaveSamples = await SampleOpacitiesAsync([examChip, leaveButton], 6);
        lines.Add($"leave-exam(click): isExamMode={viewModel.IsExamMode} hiddenImmediately={leftImmediately} " +
                  $"chip.visible={examChip.IsVisible} button.visible={leaveButton.IsVisible} " +
                  $"chip.midFrames={leaveSamples[0].MidFrames} button.midFrames={leaveSamples[1].MidFrames} " +
                  $"status={viewModel.StatusText}");
        return lines;
    }

    // ----------------------------- Task 4：状态点 -----------------------------

    private static async Task<List<string>> RunStatusDotsAsync()
    {
        var lines = new List<string>();

        // 归位：Success #5A7A4B / Error #C6613F，BrushTransition Fill 0.15s。
        var seatWindow = new SeatGrid.App.SeatGridWindow();
        seatWindow.Show();
        await Task.Delay(400);
        seatWindow.UpdateLayout();
        var seatViewModel = (SeatGrid.App.SeatGridViewModel)seatWindow.DataContext!;
        var seatDot = seatWindow.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>()
            .FirstOrDefault(e => e.Name == "StatusDot");
        lines.Add($"seatgrid: allow-motion={HasAllowMotion(seatWindow)} dot={seatDot is not null}");
        if (seatDot is not null)
        {
            lines.Add($"seatgrid: initialFill={FillHex(seatDot)}");
            seatViewModel.SetStatus("走查：错误状态", error: true);
            var errorSample = await SampleDotAsync(seatDot, "#C6613F");
            lines.Add($"seatgrid error: statusText=\"{seatViewModel.StatusText}\" " +
                      $"midFrames={errorSample.MidFrames} finalFill={errorSample.FinalHex}");
            seatViewModel.SetStatus("走查：成功状态", error: false);
            var successSample = await SampleDotAsync(seatDot, "#5A7A4B");
            lines.Add($"seatgrid success: statusText=\"{seatViewModel.StatusText}\" " +
                      $"midFrames={successSample.MidFrames} finalFill={successSample.FinalHex}");
        }

        // 竞名：Success #5A7A4B / Neutral #6F6A5E / Error #A34A36，BrushTransition Fill 0.18s。
        var meetWindow = new MeetRoster.App.MeetRosterWindow();
        meetWindow.Show();
        await Task.Delay(400);
        meetWindow.UpdateLayout();
        var meetViewModel = (MeetRoster.App.MeetRosterViewModel)meetWindow.DataContext!;
        var meetDot = meetWindow.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>()
            .FirstOrDefault(e => e.Name == "StatusDot");
        lines.Add($"meetroster: allow-motion={HasAllowMotion(meetWindow)} dot={meetDot is not null}");
        if (meetDot is not null)
        {
            lines.Add($"meetroster: initialFill={FillHex(meetDot)}");
            meetViewModel.SetStatus("走查：错误状态", error: true, detail: null, success: false);
            var errorSample = await SampleDotAsync(meetDot, "#A34A36");
            lines.Add($"meetroster error: statusText=\"{meetViewModel.StatusText}\" " +
                      $"midFrames={errorSample.MidFrames} finalFill={errorSample.FinalHex}");
            meetViewModel.SetStatus("走查：成功状态", error: false, detail: null, success: true);
            var successSample = await SampleDotAsync(meetDot, "#5A7A4B");
            lines.Add($"meetroster success: statusText=\"{meetViewModel.StatusText}\" " +
                      $"midFrames={successSample.MidFrames} finalFill={successSample.FinalHex}");
            meetViewModel.SetStatus("走查：中性状态", error: false, detail: null, success: false);
            var neutralSample = await SampleDotAsync(meetDot, "#6F6A5E");
            lines.Add($"meetroster neutral: statusText=\"{meetViewModel.StatusText}\" " +
                      $"midFrames={neutralSample.MidFrames} finalFill={neutralSample.FinalHex}");
        }

        return lines;
    }

    private static async Task<(int MidFrames, string FinalHex)> SampleDotAsync(Avalonia.Controls.Shapes.Ellipse dot, string expectedHex, int frames = 14)
    {
        var expected = ParseHex(expectedHex);
        var mid = 0;
        for (var i = 0; i < frames; i++)
        {
            await Task.Delay(16);
            if (!SameColor(CurrentFill(dot), expected)) mid++;
        }

        await Task.Delay(320);
        return (mid, FillHex(dot));
    }

    private static Color CurrentFill(Avalonia.Controls.Shapes.Ellipse dot) =>
        dot.Fill is ISolidColorBrush solid ? solid.Color : default;

    private static string FillHex(Avalonia.Controls.Shapes.Ellipse dot) =>
        $"#{CurrentFill(dot).R:X2}{CurrentFill(dot).G:X2}{CurrentFill(dot).B:X2}";

    private static Color ParseHex(string hex) => Color.Parse(hex);

    private static bool SameColor(Color left, Color right) =>
        left.A == right.A && left.R == right.R && left.G == right.G && left.B == right.B;

    // ----------------------------- Task 5：模型选择器重新获取 -----------------------------

    private static async Task<List<string>> RunModelPickerAsync(bool writeFailureFile, string directory)
    {
        var lines = new List<string>();
        var available = new[]
        {
            "cn:balanced-model", "cn:deep-model", "cn:deepseek-v4-pro", "cn:fast-model",
        };
        var picked = new[] { "cn:balanced-model" };
        var refreshed = new[] { "cn:balanced-model", "cn:glm-5.4", "global:minimax-m4" };

        var viewModel = new AgentModelPickerViewModel(available, picked);
        var window = new AgentModelPickerWindow(
            viewModel, _ => Task.FromResult(AgentModelListResult.Ok(refreshed)));
        window.Show();
        await Task.Delay(300);
        window.UpdateLayout();

        var scroll = window.FindControl<ScrollViewer>("ModelListScroll");
        var refreshButton = window.FindControl<Button>("RefreshButton");
        var statusText = window.FindControl<TextBlock>("RefreshStatusText");
        lines.Add($"window.allow-motion={HasAllowMotion(window)} scroll={scroll is not null} refresh={refreshButton is not null}");
        if (scroll is null || refreshButton is null)
        {
            lines.Add("ERROR: 找不到 ModelListScroll 或 RefreshButton。");
            return lines;
        }

        var rowsBefore = viewModel.VisibleRows.Count;
        refreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var rowsAfter = viewModel.VisibleRows.Count;
        var samples = await SampleOpacitiesAsync([scroll], 10);
        lines.Add($"refetch-success: rowsBefore={rowsBefore} rowsAfter={rowsAfter} " +
                  $"status=\"{statusText?.Text}\" listOpacity.midFrames={samples[0].MidFrames} " +
                  $"minOpacity={samples[0].Min:0.00} finalOpacity={samples[0].Final:0.00} " +
                  $"describeState={window.DescribeState()}");

        // 失败分支：错误文案出现，列表不做淡入（不调用 RunSoftFade）。
        var failLines = new List<string>();
        var failViewModel = new AgentModelPickerViewModel(available, picked);
        var failWindow = new AgentModelPickerWindow(
            failViewModel,
            _ => Task.FromResult(AgentModelListResult.Fail("获取模型列表失败：演示接口无法连接。")));
        failWindow.Show();
        await Task.Delay(300);
        failWindow.UpdateLayout();
        var failScroll = failWindow.FindControl<ScrollViewer>("ModelListScroll");
        var failButton = failWindow.FindControl<Button>("RefreshButton");
        var failStatus = failWindow.FindControl<TextBlock>("RefreshStatusText");
        failLines.Add($"failure handler allow-motion={HasAllowMotion(failWindow)} scroll={failScroll is not null}");
        if (failScroll is not null && failButton is not null)
        {
            failButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var failSamples = await SampleOpacitiesAsync([failScroll], 8);
            failLines.Add($"refetch-failure: status=\"{failStatus?.Text}\" " +
                          $"listOpacity.midFrames={failSamples[0].MidFrames} minOpacity={failSamples[0].Min:0.00} " +
                          $"finalOpacity={failSamples[0].Final:0.00} " +
                          $"rows={failViewModel.VisibleRows.Count} refreshEnabledAgain={failButton.IsEnabled}");
        }
        else
        {
            failLines.Add("ERROR: 失败分支找不到 ModelListScroll / RefreshButton。");
        }

        // 空列表分支：Ok 但 0 个模型（服务端 {"data":[]}）——列表清空、空态文案出现，不做淡入。
        var emptyViewModel = new AgentModelPickerViewModel(available, picked);
        var emptyWindow = new AgentModelPickerWindow(
            emptyViewModel,
            _ => Task.FromResult(AgentModelListResult.Ok(Array.Empty<string>())));
        emptyWindow.Show();
        await Task.Delay(300);
        emptyWindow.UpdateLayout();
        var emptyScroll = emptyWindow.FindControl<ScrollViewer>("ModelListScroll");
        var emptyButton = emptyWindow.FindControl<Button>("RefreshButton");
        var emptyStatus = emptyWindow.FindControl<TextBlock>("RefreshStatusText");
        failLines.Add($"empty-list handler allow-motion={HasAllowMotion(emptyWindow)} scroll={emptyScroll is not null}");
        if (emptyScroll is not null && emptyButton is not null)
        {
            emptyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var emptySamples = await SampleOpacitiesAsync([emptyScroll], 8);
            failLines.Add($"refetch-empty-ok: status=\"{emptyStatus?.Text}\" " +
                          $"listOpacity.midFrames={emptySamples[0].MidFrames} minOpacity={emptySamples[0].Min:0.00} " +
                          $"finalOpacity={emptySamples[0].Final:0.00} " +
                          $"rows={emptyViewModel.VisibleRows.Count} isEmpty={emptyViewModel.IsEmpty}");
        }
        else
        {
            failLines.Add("ERROR: 空列表分支找不到 ModelListScroll / RefreshButton。");
        }

        if (writeFailureFile)
        {
            File.WriteAllLines(Path.Combine(directory, "task-5-failure.txt"),
                new[] { "# task-5 失败 handler：无动画且错误文案出现" }.Concat(failLines));
        }
        else
        {
            lines.AddRange(failLines);
        }

        return lines;
    }

    // ----------------------------- Task 7：扫描任务单张新行 -----------------------------

    private static async Task<List<string>> RunScanTaskAsync(bool writeFailureFile, string directory)
    {
        var lines = new List<string>();
        var demoRoot = Path.Combine(Path.GetTempPath(), "TeachCraft", "motion-evidence", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(demoRoot);

        var preferences = new Homework.Core.Scanning.ScanTaskPreferences
        {
            InboxFolder = demoRoot,
            Source = Homework.Core.Scanning.ScanSource.FeederSingle,
            PageSize = Homework.Core.Scanning.ScanPageSize.A4,
            ResolutionDpi = 300,
            ColorMode = Homework.Core.Scanning.ScanColorMode.BlackWhite,
            PageLimit = Homework.Core.Scanning.ScanPageLimit.All,
            ImportToCurrent = true,
        };
        var viewModel = new ScanTaskViewModel(new ProbeScannerService(), new ProbeImportSink(), preferences);
        var window = new Homework.App.ScanTaskWindow(
            viewModel,
            new Homework.Core.Scanning.ScanTaskPreferencesStore(Path.Combine(demoRoot, "scan-task.json")))
        {
            Width = 820,
            Height = 740,
        };
        window.Show();
        await Task.Delay(400);
        window.UpdateLayout();
        lines.Add($"window.allow-motion={HasAllowMotion(window)}");

        viewModel.SwitchToInbox();
        await Task.Delay(250);
        var notified = 0;
        viewModel.SingleIncomingRowAdded += () => notified++;

        await viewModel.ImportIncomingAsync("扫描件-001.pdf");
        await Task.Delay(40);
        window.UpdateLayout();
        var items = window.FindControl<ItemsControl>("ReceivedItems");
        var top = items?.ContainerFromIndex(0) as Control;
        lines.Add($"single-arrival: notified={notified} rows={viewModel.ReceivedFiles.Count} " +
                  $"container={top?.GetType().Name ?? "null"}");
        if (top is not null)
        {
            var samples = await SampleOpacitiesAsync([top], 10);
            lines.Add($"single-arrival top row: midFrames={samples[0].MidFrames} " +
                      $"minOpacity={samples[0].Min:0.00} finalOpacity={samples[0].Final:0.00} " +
                      $"transform={DescribeRenderTransform(top)}");
        }

        // 批量 50 行连发：行不丢，滑入通知至多 1 次。用一扇新窗口避免与上面的单行互相影响。
        var burstLines = new List<string>();
        var burstRoot = Path.Combine(Path.GetTempPath(), "TeachCraft", "motion-evidence", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(burstRoot);
        var burstPreferences = new Homework.Core.Scanning.ScanTaskPreferences
        {
            InboxFolder = burstRoot,
            Source = Homework.Core.Scanning.ScanSource.FeederSingle,
            PageSize = Homework.Core.Scanning.ScanPageSize.A4,
            ResolutionDpi = 300,
            ColorMode = Homework.Core.Scanning.ScanColorMode.BlackWhite,
            PageLimit = Homework.Core.Scanning.ScanPageLimit.All,
            ImportToCurrent = true,
        };
        var burstViewModel = new ScanTaskViewModel(new ProbeScannerService(), new ProbeImportSink(), burstPreferences);
        var burstWindow = new Homework.App.ScanTaskWindow(
            burstViewModel,
            new Homework.Core.Scanning.ScanTaskPreferencesStore(Path.Combine(burstRoot, "scan-task.json")))
        {
            Width = 820,
            Height = 740,
        };
        burstWindow.Show();
        await Task.Delay(300);
        burstViewModel.SwitchToInbox();
        await Task.Delay(150);
        var burstNotified = 0;
        burstViewModel.SingleIncomingRowAdded += () => burstNotified++;
        for (var i = 1; i <= 50; i++)
            await burstViewModel.ImportIncomingAsync($"批量-{i:000}.pdf");
        await Task.Delay(60);
        burstWindow.UpdateLayout();
        var burstItems = burstWindow.FindControl<ItemsControl>("ReceivedItems");
        burstLines.Add($"burst-50: rows={burstViewModel.ReceivedFiles.Count} " +
                       $"notified={burstNotified} top={burstViewModel.ReceivedFiles[0].FileName} " +
                       $"oldest={burstViewModel.ReceivedFiles[^1].FileName} " +
                       $"itemsControlRows={burstItems?.ItemCount ?? -1}");
        await Task.Delay(320);
        await burstViewModel.ImportIncomingAsync("批量-051.pdf");
        await Task.Delay(40);
        burstLines.Add($"after-burst quiet single arrival: notified={burstNotified} rows={burstViewModel.ReceivedFiles.Count}");

        if (writeFailureFile)
        {
            File.WriteAllLines(Path.Combine(directory, "task-7-failure.txt"),
                new[] { "# task-7 批量 50 行连发不丢行且滑入通知 ≤1 次" }.Concat(burstLines));
        }
        else
        {
            lines.AddRange(burstLines);
        }

        return lines;
    }

    // ----------------------------- 共用采样 -----------------------------

    private sealed record OpacitySample(int MidFrames, double Min, double Max, double Final);

    private static async Task<OpacitySample[]> SampleOpacitiesAsync(IReadOnlyList<Control> targets, int frames = 14)
    {
        var mid = new int[targets.Count];
        var min = Enumerable.Repeat(1.0, targets.Count).ToArray();
        var max = new double[targets.Count];
        for (var i = 0; i < frames; i++)
        {
            await Task.Delay(16);
            for (var t = 0; t < targets.Count; t++)
            {
                var opacity = targets[t].Opacity;
                if (opacity < 0.999) mid[t]++;
                min[t] = Math.Min(min[t], opacity);
                max[t] = Math.Max(max[t], opacity);
            }
        }

        await Task.Delay(320);
        return targets.Select((control, index) =>
            new OpacitySample(mid[index], min[index], max[index], control.Opacity)).ToArray();
    }

    private static bool HasAllowMotion(Window window) => window.Classes.Contains("allow-motion");

    private static string DescribeRenderTransform(Control control)
    {
        var transform = control.RenderTransform;
        if (transform is null) return "none";
        if (transform is TranslateTransform translate) return $"translate({translate.X:0.00},{translate.Y:0.00})";
        if (transform is ScaleTransform scale) return $"scale({scale.ScaleX:0.000},{scale.ScaleY:0.000})";
        if (transform is TransformGroup group)
        {
            var parts = group.Children.Select(child => child switch
            {
                TranslateTransform t => $"translate({t.X:0.00},{t.Y:0.00})",
                ScaleTransform s => $"scale({s.ScaleX:0.000},{s.ScaleY:0.000})",
                _ => child.GetType().Name,
            });
            return string.Join("+", parts);
        }

        return transform.GetType().Name;
    }

    // ----------------------------- 走查假件（纯内存，不联网、不写本机） -----------------------------

    private sealed class ProbeSettingsStore : ICloudSyncSettingsStore
    {
        private CloudSyncSettings _settings = CloudSyncSettings.Default;
        public CloudSyncSettings Load() => _settings;
        public void Save(CloudSyncSettings settings) => _settings = settings;
        public string Path => "";
    }

    private sealed class ProbeAccountService : ICloudAccountService
    {
        public bool IsSignedIn => Current is not null;
        public CloudAccount? Current { get; private set; }
        public event EventHandler? StateChanged;

        public void SignIn(string displayName)
        {
            Current = new CloudAccount("probe-user", displayName, Array.Empty<string>(),
                SectlPlatformDefaults.ClientId, DateTimeOffset.UtcNow);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public CloudSignInRequest CreateSignInRequest() => new(
            new Uri("https://example.invalid/oauth/authorize"), "probe-state", "probe-verifier",
            SectlPlatformDefaults.RedirectUri, DateTimeOffset.UtcNow);

        public Task<CloudAccount> CompleteSignInAsync(
            CloudSignInRequest request, string code, string state, CancellationToken cancellationToken) =>
            throw new NotSupportedException("走查不执行登录。");

        public Task<string> GetValidAccessTokenAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException("走查不取令牌。");

        public Task SignOutAsync(CancellationToken cancellationToken)
        {
            Current = null;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }
    }

    private sealed class ProbeRosterSource : ISharedRosterSource
    {
        public List<SharedRosterInfo> Items { get; } = [];

        public Task<IReadOnlyList<SharedRosterInfo>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SharedRosterInfo>>(Items.ToArray());

        public Task<SharedRosterDocument?> GetAsync(string rosterId, CancellationToken ct) =>
            Task.FromResult<SharedRosterDocument?>(null);

        public Task<SharedRosterInfo> SaveAsync(
            SharedRosterDocument roster, RosterFieldSelection selection,
            string? existingId, int expectedVersion, CancellationToken ct) =>
            throw new NotSupportedException("走查只读。");

        public Task DeleteAsync(string rosterId, CancellationToken ct)
        {
            Items.RemoveAll(item => string.Equals(item.RosterId, rosterId, StringComparison.Ordinal));
            return Task.CompletedTask;
        }
    }

    private sealed class ProbeScannerService : IScannerService
    {
        public bool IsSupported => true;

        public Task<IReadOnlyList<ScannerInfo>> GetScannersAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ScannerInfo>>(new[] { new ScannerInfo("probe-1", "走查演示扫描仪") });

        public Task<Homework.Core.Scanning.ScannerCapabilities> GetCapabilitiesAsync(
            ScannerInfo scanner, CancellationToken token) =>
            Task.FromResult(Homework.Core.Scanning.ScannerCapabilities.All);

        public Task<ScanOutput> AcquireWithDriverUiAsync(CancellationToken token) =>
            Task.FromResult(new ScanOutput(["driver-ui-probe.png"], string.Empty));

        public Task<ScanOutput> ScanAsync(
            ScannerInfo scanner,
            Homework.Core.Scanning.ScanSettings settings,
            IProgress<int>? progress,
            CancellationToken token) =>
            Task.FromResult(new ScanOutput(Array.Empty<string>(), string.Empty));
    }

    private sealed class ProbeImportSink : IScanImportSink
    {
        public bool HasCurrentBatch => true;
        public Guid? CurrentBatchId => null;

        public Task<ScanImportOutcome> ImportAsync(
            IReadOnlyList<string> paths,
            bool createNewBatch,
            Guid? expectedBatchId,
            CancellationToken token) =>
            Task.FromResult(ScanImportOutcome.Ok(1, "批次1"));
    }
}
