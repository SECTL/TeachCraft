using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.App.CommandPalette.Commands;

/// <summary>
/// 设置中心的七个分类，外加隐私说明、首次引导与项目详情。
///
/// 每条命令都只是「把已经存在的入口再走一遍」：命中设置分类就直接进设置页的对应分类，
/// 打开更新栏不触发联网检查，打开账号栏不登录，启用集控仍然只能在页面里由老师开启。
/// </summary>
public sealed class PanelCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "panels";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        CommandPaletteItems.Panel(
            CommandPaletteKeys.SettingsPanel,
            "打开设置 · 常规与唤起",
            "全局唤起开关 · 组合键 · 应用行为",
            new[] { "设置", "常规", "唤起", "组合键", "快捷键", "热键" },
            order: 15),
        CommandPaletteItems.Panel(
            CommandPaletteKeys.LocalDataPanel,
            "打开设置 · 本机数据",
            "名单库摘要 · 存储位置 · 管理名单",
            new[] { "本机数据", "存储", "名单摘要", "数据目录" },
            order: 18),
        CommandPaletteItems.Panel(
            CommandPaletteKeys.AccountPanel,
            "账号与同步",
            "SECTL 登录 · 发布与拉取共享名单",
            new[] { "账号", "登录", "云同步", "共享名单", "sectl" },
            order: 20),
        CommandPaletteItems.Panel(
            CommandPaletteKeys.UpdatePanel,
            "检查更新",
            "版本更新 · 更新源与通道",
            new[] { "更新", "升级", "新版本", "下载", "镜像" },
            order: 30),
        CommandPaletteItems.Panel(
            CommandPaletteKeys.SecurityPanel,
            "安全与隐私",
            "多窗口只读锁定 · 解锁方式",
            // 刻意不写「锁定」：那是「立即锁定」这条动作的词，写在这里会让两条命令同分，
            // 结果老师搜「锁定」先看到设置页、而不是他此刻想做的那个动作。
            new[] { "安全", "解锁", "只读", "密码", "指纹", "hello" },
            order: 40),
        CommandPaletteItems.Panel(
            CommandPaletteKeys.ControlPanel,
            "SECTL 集控与设备",
            "大屏展示 · 只读摘要指令",
            new[] { "集控", "大屏", "展示", "投屏", "sectl" },
            order: 50),
        CommandPaletteItems.Panel(
            CommandPaletteKeys.WorkBuddyPanel,
            "协同与扩展 · WorkBuddy",
            "MCP 接入与配置片段",
            new[] { "workbuddy", "mcp", "接入", "配置" },
            order: 60),
        CommandPaletteItems.Panel(
            CommandPaletteKeys.PrivacyPanel,
            "隐私说明",
            "五处联网边界 · 本机处理承诺",
            new[] { "隐私", "联网", "本机处理", "数据" },
            order: 70),
        CommandPaletteItems.Panel(
            CommandPaletteKeys.OobePanel,
            "首次引导",
            "从第一页重新看一遍",
            new[] { "引导", "教程", "新手", "帮助", "上手" },
            order: 80),
        CommandPaletteItems.Panel(
            CommandPaletteKeys.ProjectPanel,
            "分晓项目详情",
            "案头常备 · 截图与规格",
            new[] { "项目", "项目详情" },
            order: 90),
    };
}
