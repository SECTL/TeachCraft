using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using TeachCraft.App.CommandPalette.Commands;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ViewModels;
using TeachCraft.App.Views;
using TeachCraft.Core.Tools;
using TeachCraft.Shared;

namespace TeachCraft.App.CommandPalette;

/// <summary>
/// 应用级窗口协调器的真实实现：两层命令入口共用的执行器。
///
/// 每条命令最终都落到**已经存在**的入口上：常备应用走主窗口的单实例开窗方法，
/// 侧栏抽屉走 <c>ViewModel.Open*Panel</c>，工具走 <c>FindTool + OpenTool</c>。
/// 全局唤起框可能在主窗口被最小化或躲在后台时出现，所以抽屉 / 工具 / 主窗口内的动作
/// 会先把主窗口唤回前台，否则「命令执行了但什么都没发生」。
///
/// 这里不新增任何联网路径：打开更新页只是滑出抽屉，联网仍然只能由老师在页面里点「检查更新」。
/// 也不调用模型、不起外部进程；预填 Agent 只是把文字放进输入框。
/// </summary>
internal sealed class AppWindowCoordinator : IAppWindowCoordinator
{
    private static readonly HashSet<string> AppKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ToolDescriptionCatalog.GradeStripKey,
        ToolDescriptionCatalog.SeatGridKey,
        ToolDescriptionCatalog.ClassBlockKey,
        ToolDescriptionCatalog.GradeWeaveKey,
        ToolDescriptionCatalog.MeetRosterKey,
        ToolDescriptionCatalog.HomeworkKey,
        ToolDescriptionCatalog.PaperCraftKey,
        ToolDescriptionCatalog.FormLedgerKey,
        ToolDescriptionCatalog.RetryBookKey,
        ToolDescriptionCatalog.SubmitBoardKey,
        CommandPaletteKeys.AgentApp,
        CommandPaletteKeys.RosterLibraryApp,
        CommandPaletteKeys.ClassroomLinkApp,
    };

    private static readonly HashSet<string> PanelKeys =
        new(CommandPaletteKeys.PanelKeys, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ActionKeys =
        new(CommandPaletteKeys.ActionKeys, StringComparer.OrdinalIgnoreCase);

    private readonly MainWindow _window;
    private readonly MainViewModel _viewModel;

    public AppWindowCoordinator(MainWindow window, MainViewModel viewModel, ICommandPaletteUsageStore usageStore)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        UsageStore = usageStore ?? throw new ArgumentNullException(nameof(usageStore));
    }

    public ICommandPaletteUsageStore UsageStore { get; }

    public Task<bool> ShowMainWindowAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!_window.IsVisible) _window.Show();
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;

            // 应用内面板开着时主窗口本来就是活动窗口：再 Activate 一次会把焦点从面板上抢走。
            if (!_window.IsActive) _window.Activate();
            return Task.FromResult(true);
        }
        catch (Exception)
        {
            // 唤回失败不该把命令判成失败：能开的东西照开，只是主窗口没抢到前台。
            return Task.FromResult(false);
        }
    }

    public async Task<CommandPaletteOutcome> OpenAppAsync(string appKey, CancellationToken cancellationToken = default)
    {
        try
        {
            switch (appKey)
            {
                case ToolDescriptionCatalog.GradeStripKey:
                    _window.EnsureGradeStripWindowOpen();
                    break;
                case ToolDescriptionCatalog.SeatGridKey:
                    _window.EnsureSeatGridWindowOpen();
                    break;
                case ToolDescriptionCatalog.ClassBlockKey:
                    _window.EnsureClassBlockWindowOpen();
                    break;
                case ToolDescriptionCatalog.GradeWeaveKey:
                    _window.EnsureGradeWeaveWindowOpen();
                    break;
                case ToolDescriptionCatalog.MeetRosterKey:
                    _window.EnsureMeetRosterWindowOpen();
                    break;
                case ToolDescriptionCatalog.HomeworkKey:
                    _window.EnsureHomeworkWindowOpen(bringToFront: true);
                    break;
                case ToolDescriptionCatalog.PaperCraftKey:
                    _window.EnsurePaperCraftWindowOpen(bringToFront: true);
                    break;
                case ToolDescriptionCatalog.FormLedgerKey:
                    _window.EnsureFormLedgerWindowOpen();
                    break;
                case ToolDescriptionCatalog.RetryBookKey:
                    _window.EnsureRetryBookWindowOpen();
                    break;
                case ToolDescriptionCatalog.SubmitBoardKey:
                    _window.EnsureSubmitBoardWindowOpen();
                    break;
                case CommandPaletteKeys.AgentApp:
                    _window.EnsureAgentWindowOpen();
                    break;
                case CommandPaletteKeys.RosterLibraryApp:
                    _window.EnsureRosterLibraryWindowOpen();
                    break;
                case CommandPaletteKeys.ClassroomLinkApp:
                    _window.EnsureClassroomLinkWindowOpen();
                    break;
                default:
                    return CommandPaletteOutcome.Stay("本机没有这个应用。");
            }

            await Task.CompletedTask.ConfigureAwait(true);

            // 焦点交给刚打开的窗口：抢回主窗口会让新窗口看起来像没打开。
            return CommandPaletteOutcome.Ok(string.Empty, returnFocus: false);
        }
        catch (Exception ex)
        {
            return CommandPaletteOutcome.Stay(ErrorText.Describe(ex, "打开应用"));
        }
    }

    public async Task<CommandPaletteOutcome> OpenToolAsync(string toolId, CancellationToken cancellationToken = default)
    {
        if (_viewModel.FindTool(toolId) is null)
            return CommandPaletteOutcome.Stay("找不到这件工具。");

        try
        {
            await ShowMainWindowAsync(cancellationToken).ConfigureAwait(true);
            await _window.OpenToolByIdAsync(toolId).ConfigureAwait(true);
            return CommandPaletteOutcome.Ok();
        }
        catch (Exception ex)
        {
            return CommandPaletteOutcome.Stay(ErrorText.Describe(ex, "打开工具"));
        }
    }

    public async Task<CommandPaletteOutcome> OpenPanelAsync(string panelKey, CancellationToken cancellationToken = default)
    {
        try
        {
            // 设置中心的七个分类：统一经 OpenSettingsAsync 进主内容区，
            // 深链、点击入口与命令面板因此是同一条路径。
            if (SettingsSectionCatalog.TryFromKey(panelKey, out _))
            {
                await ShowMainWindowAsync(cancellationToken).ConfigureAwait(true);
                await _window.OpenSidebarPanelAsync(panelKey).ConfigureAwait(true);
                return CommandPaletteOutcome.Ok();
            }

            switch (panelKey)
            {
                case "project":
                    await ShowMainWindowAsync(cancellationToken).ConfigureAwait(true);
                    await _window.OpenSidebarPanelAsync(panelKey).ConfigureAwait(true);
                    return CommandPaletteOutcome.Ok();

                case "privacy":
                    await ShowMainWindowAsync(cancellationToken).ConfigureAwait(true);
                    _window.ShowPrivacyPopoverFromPalette();
                    return CommandPaletteOutcome.Ok();

                case "oobe":
                    await ShowMainWindowAsync(cancellationToken).ConfigureAwait(true);
                    // 引导遮罩自己会抢焦点并禁用底层内容，面板不跟它抢。
                    _window.OpenOobeFromPalette();
                    return CommandPaletteOutcome.Ok(string.Empty, returnFocus: false);

                default:
                    return CommandPaletteOutcome.Stay("没有这个入口。");
            }
        }
        catch (Exception ex)
        {
            return CommandPaletteOutcome.Stay(ErrorText.Describe(ex, "打开设置"));
        }
    }

    public async Task<CommandPaletteOutcome> RunActionAsync(string actionKey, CancellationToken cancellationToken = default)
    {
        try
        {
            switch (actionKey)
            {
                case "lock-now":
                    await _window.LockAllWindowsAsync().ConfigureAwait(true);
                    // 锁定覆层自己抢焦点并拦截全部输入，面板不把焦点抢回来。
                    return CommandPaletteOutcome.Ok(string.Empty, returnFocus: false);

                case "clear-search":
                    await ShowMainWindowAsync(cancellationToken).ConfigureAwait(true);
                    _viewModel.SearchText = string.Empty;
                    return CommandPaletteOutcome.KeepOpen("已清空搜索。");

                case "show-all-apps":
                    await ShowMainWindowAsync(cancellationToken).ConfigureAwait(true);
                    _window.ShowAllAppsFromPalette();
                    return CommandPaletteOutcome.Ok();

                default:
                    return CommandPaletteOutcome.Stay("没有这个动作。");
            }
        }
        catch (Exception ex)
        {
            return CommandPaletteOutcome.Stay(ErrorText.Describe(ex, "执行命令"));
        }
    }

    public async Task<CommandPaletteOutcome> PrefillAgentAsync(
        string question,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(question))
            return CommandPaletteOutcome.Stay("没有要询问的内容。");

        try
        {
            var agentWindow = _window.EnsureAgentWindowOpen();
            agentWindow.PrefillInput(question);
            await Task.CompletedTask.ConfigureAwait(true);

            // 焦点交给 Agent 窗口：问题已经在那儿等着老师确认，不能被唤起框抢回去。
            return CommandPaletteOutcome.Ok(string.Empty, returnFocus: false);
        }
        catch (Exception ex)
        {
            return CommandPaletteOutcome.Stay(ErrorText.Describe(ex, "打开 Agent"));
        }
    }

    public string? GetUnavailableReason(CommandPaletteTarget target)
    {
        if (target is null || string.IsNullOrWhiteSpace(target.Key)) return "这个命令没有指向任何入口。";

        switch (target.Kind)
        {
            case CommandPaletteTargetKind.App:
                return AppKeys.Contains(target.Key) ? null : "本机没有这个应用。";

            case CommandPaletteTargetKind.Tool:
                return _viewModel.FindTool(target.Key) is null ? "找不到这件工具。" : null;

            case CommandPaletteTargetKind.Panel:
                if (!PanelKeys.Contains(target.Key)) return "没有这个入口。";
                // 更新正在进行时再开一个更新页只会让人以为点错了。
                if (string.Equals(target.Key, CommandPaletteKeys.UpdatePanel, StringComparison.OrdinalIgnoreCase)
                    && _viewModel.IsUpdateBusy)
                    return "更新正在进行，请稍候再打开。";
                return null;

            case CommandPaletteTargetKind.Action:
                if (!ActionKeys.Contains(target.Key)) return "没有这个动作。";
                if (string.Equals(target.Key, CommandPaletteKeys.LockNowAction, StringComparison.OrdinalIgnoreCase)
                    && _viewModel.SecurityPanel.IsLocked)
                    return "已经处于只读锁定状态。";
                return null;

            default:
                return "这个命令的入口类型无法识别。";
        }
    }

    public object? GetOpenAppWindow(string appKey) => _window.GetOpenAppWindow(appKey);
}
