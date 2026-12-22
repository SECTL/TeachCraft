using System;
using System.Collections.Generic;
using System.Linq;

namespace TeachCraft.App.ViewModels;

/// <summary>
/// 设置中心的分类标识。**不使用字符串散落在窗口里**：侧栏入口、设置页导航、
/// 命令面板与子窗口深链都只认这一份枚举，分类增删时编译器会先把漏改的地方点红。
/// </summary>
public enum SettingsSection
{
    /// <summary>常规与唤起：全局唤起开关、组合键与应用行为。</summary>
    General,

    /// <summary>本机数据：名单库摘要、只读目录说明与管理入口。</summary>
    LocalData,

    /// <summary>账号与同步：SECTL 账号、同意记录、共享名单与云同步。</summary>
    AccountSync,

    /// <summary>集控与设备：SECTL 集控接入。</summary>
    ControlDevice,

    /// <summary>协同与扩展：WorkBuddy 安装、启动、移除、配置目录与 MCP 片段。</summary>
    Collaboration,

    /// <summary>安全与隐私：只读锁定、自动锁定、系统验证与隐私说明。</summary>
    SecurityPrivacy,

    /// <summary>更新与关于：当前版本、检查更新、更新源、更新记录与跳过恢复。</summary>
    UpdateAbout,
}

/// <summary>一个分类的静态信息：标题、副标题、图标与稳定 key。</summary>
public sealed record SettingsSectionInfo(
    SettingsSection Section,
    string Key,
    string Title,
    string Subtitle,
    string Glyph);

/// <summary>
/// 设置分类的固定目录。顺序即导航顺序，改这里就同时改了设置页与命令面板的展示顺序。
/// </summary>
public static class SettingsSectionCatalog
{
    private static readonly SettingsSectionInfo[] Items =
    {
        new(
            SettingsSection.General,
            "general",
            "常规与唤起",
            "全局唤起、组合键与应用行为",
            // 三条滑杆：常规设置
            "M 2.5,4.5 H 13.5 M 2.5,8 H 13.5 M 2.5,11.5 H 13.5 M 5.5,2.8 V 6.2 M 10.5,6.3 V 9.7 M 7,9.8 V 13.2"),
        new(
            SettingsSection.LocalData,
            "local-data",
            "本机数据",
            "名单库摘要、存储位置与管理入口",
            // 圆柱：本机存储
            "M 3,4.5 C 3,3.1 5.2,2.2 8,2.2 C 10.8,2.2 13,3.1 13,4.5 C 13,5.9 10.8,6.8 8,6.8 C 5.2,6.8 3,5.9 3,4.5 Z M 3,4.5 V 11.5 C 3,12.9 5.2,13.8 8,13.8 C 10.8,13.8 13,12.9 13,11.5 V 4.5 M 3,8 C 3,9.4 5.2,10.3 8,10.3 C 10.8,10.3 13,9.4 13,8"),
        new(
            SettingsSection.AccountSync,
            "account",
            "账号与同步",
            "SECTL 账号、同意记录与共享名单",
            "M 8,1.8 A 3,3 0 1 1 8,7.8 A 3,3 0 1 1 8,1.8 M 2,14 C 2.4,11 4.8,9.2 8,9.2 C 11.2,9.2 13.6,11 14,14"),
        new(
            SettingsSection.ControlDevice,
            "control",
            "集控与设备",
            "SECTL 集控接入、官方云同步与局域网联动",
            "M 2,3.2 L 14,3.2 L 14,10.8 L 2,10.8 Z M 5.8,13.4 L 10.2,13.4 M 8,10.8 L 8,13.4"),
        new(
            SettingsSection.Collaboration,
            "workbuddy",
            "协同与扩展",
            "WorkBuddy 接入、配置目录与 MCP 片段",
            "M 6.6,9.4 L 9.4,6.6 M 5.8,7.2 L 4.6,8.4 A 2.6,2.6 0 0 0 8.2,12 L 9.4,10.8 M 10.2,8.8 L 11.4,7.6 A 2.6,2.6 0 0 0 7.8,4 L 6.6,5.2"),
        new(
            SettingsSection.SecurityPrivacy,
            "security",
            "安全与隐私",
            "只读锁定、自动锁定、系统验证与联网说明",
            "M 4.6,7 V 4.9 A 3.4,3.4 0 0 1 11.4,4.9 V 7 M 3.2,7 H 12.8 A 1.2,1.2 0 0 1 14,8.2 V 13.8 A 1.2,1.2 0 0 1 12.8,15 H 3.2 A 1.2,1.2 0 0 1 2,13.8 V 8.2 A 1.2,1.2 0 0 1 3.2,7 Z"),
        new(
            SettingsSection.UpdateAbout,
            "update",
            "更新与关于",
            "当前版本、检查更新、更新源与更新记录",
            "M 13.5,8 A 5.5,5.5 0 1 1 12.21,4.46 M 12.21,1.9 L 12.21,4.46 L 9.65,4.46"),
    };

    /// <summary>固定顺序的七个分类。</summary>
    public static IReadOnlyList<SettingsSectionInfo> All { get; } = Items;

    public static SettingsSectionInfo For(SettingsSection section) =>
        Items.First(item => item.Section == section);

    /// <summary>
    /// 命令面板 / 深链用的稳定 key → 分类。旧抽屉 key（account / update / security /
    /// control / workbuddy）刻意保持不变：改名等于换一条新命令，老师攒下的「最近使用」会被清空。
    /// </summary>
    public static bool TryFromKey(string? key, out SettingsSection section)
    {
        section = SettingsSection.General;
        if (string.IsNullOrWhiteSpace(key)) return false;

        var hit = Items.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
        if (hit is null) return false;

        section = hit.Section;
        return true;
    }
}
