using System.Collections.Generic;

namespace TeachCraft.App.CommandPalette.Commands;

/// <summary>
/// 内置命令用到的稳定 key。宿主按这些 key 分发到真实入口，Provider 只声明
/// 「点这条命令要去哪」——两边共用这一份常量，任何一边改了名都会先在这里对不上，
/// 而不是等到界面上点了没反应才发现。
///
/// key 也是使用记录的间接契约：命令 ID 由它拼出来（见 <see cref="Core.CommandPaletteIds"/>），
/// 改名等于换了一条新命令，老师攒下的「最近使用」会悄悄清空。
/// </summary>
public static class CommandPaletteKeys
{
    /// <summary>
    /// 知微 Agent 本机工作台。它不是 8 件常备应用之一，但同样是一个窗口入口，
    /// 所以走 App 目标（宿主在 <c>OpenAppAsync</c> 里单独认它）。
    /// </summary>
    public const string AgentApp = "agent";

    /// <summary>
    /// 本机班级名单库。它是一个窗口而不是抽屉，同样走 App 目标；
    /// 打开它不读任何学生内容、不联网，只把名单库窗口摆到老师面前。
    /// </summary>
    public const string RosterLibraryApp = "rosters";

    /// <summary>教室端联动窗口（官方 SECTL 云传输 + 局域网直连兜底）。</summary>
    public const string ClassroomLinkApp = "classroom-link";

    public const string AccountPanel = "account";
    public const string UpdatePanel = "update";
    public const string SecurityPanel = "security";
    public const string ControlPanel = "control";
    public const string WorkBuddyPanel = "workbuddy";
    /// <summary>设置中心 · 常规与唤起。</summary>
    public const string SettingsPanel = "general";
    /// <summary>设置中心 · 本机数据。</summary>
    public const string LocalDataPanel = "local-data";
    public const string PrivacyPanel = "privacy";
    public const string OobePanel = "oobe";
    public const string ProjectPanel = "project";

    public const string LockNowAction = "lock-now";
    public const string ClearSearchAction = "clear-search";
    public const string ShowAllAppsAction = "show-all-apps";

    /// <summary>主窗口侧栏抽屉与浮层。声明顺序即「设置与操作」分组里的展示顺序。</summary>
    public static IReadOnlyList<string> PanelKeys { get; } = new[]
    {
        SettingsPanel,
        LocalDataPanel,
        AccountPanel,
        UpdatePanel,
        SecurityPanel,
        ControlPanel,
        WorkBuddyPanel,
        PrivacyPanel,
        OobePanel,
        ProjectPanel,
    };

    /// <summary>主窗口内的一次性动作。</summary>
    public static IReadOnlyList<string> ActionKeys { get; } = new[]
    {
        LockNowAction,
        ClearSearchAction,
        ShowAllAppsAction,
    };
}
