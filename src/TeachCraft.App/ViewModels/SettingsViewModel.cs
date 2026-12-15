using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.Core.Agent;
using TeachCraft.IO;
using TeachCraft.Roster;

namespace TeachCraft.App.ViewModels;

/// <summary>设置页导航里的一行。</summary>
public sealed partial class SettingsSectionRow : ObservableObject
{
    public SettingsSectionRow(SettingsSectionInfo info)
    {
        Info = info;
    }

    public SettingsSectionInfo Info { get; }

    public SettingsSection Section => Info.Section;

    public string Title => Info.Title;

    public string Subtitle => Info.Subtitle;

    public string Glyph => Info.Glyph;

    [ObservableProperty] private bool _isSelected;
}

/// <summary>
/// 设置中心的状态机：当前分类、是否打开、分类导航与「本机数据」的类别摘要。
///
/// 它**不做任何业务**：账号 / 集控 / WorkBuddy / 安全 / 更新的状态机仍是各自原有的 ViewModel，
/// 这里只负责「现在显示哪一栏」。打开分类时由 <see cref="MainViewModel"/> 去刷新对应状态机，
/// 绝不在这里顺手登录、连接或联网。
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly Func<IRosterLibraryStore> _rosterStore;
    private readonly Func<string> _agentWorkspaceDirectory;
    private readonly Func<string> _outputRecoveryDirectory;

    public SettingsViewModel(
        Func<IRosterLibraryStore>? rosterStore = null,
        Func<string>? agentWorkspaceDirectory = null,
        Func<string>? outputRecoveryDirectory = null)
    {
        // 名单库只读摘要；注入工厂是为了让测试与走查不去碰开发者真实的 %LOCALAPPDATA%。
        _rosterStore = rosterStore ?? (() => RosterLibrary.Current);
        _agentWorkspaceDirectory = agentWorkspaceDirectory ?? (() => new FileAgentWorkspaceStore().RootDirectory);
        _outputRecoveryDirectory = outputRecoveryDirectory ?? (() => OutputTransactionJournal.DefaultDirectory);

        Rows = SettingsSectionCatalog.All.Select(info => new SettingsSectionRow(info)).ToArray();
        SyncSelection();
    }

    /// <summary>固定顺序的分类导航行。</summary>
    public IReadOnlyList<SettingsSectionRow> Rows { get; }

    [ObservableProperty] private bool _isOpen;

    [ObservableProperty] private SettingsSection _currentSection = SettingsSection.General;

    public SettingsSectionInfo CurrentInfo => SettingsSectionCatalog.For(CurrentSection);

    public bool IsGeneralSection => CurrentSection == SettingsSection.General;
    public bool IsLocalDataSection => CurrentSection == SettingsSection.LocalData;
    public bool IsAccountSyncSection => CurrentSection == SettingsSection.AccountSync;
    public bool IsControlDeviceSection => CurrentSection == SettingsSection.ControlDevice;
    public bool IsCollaborationSection => CurrentSection == SettingsSection.Collaboration;
    public bool IsSecurityPrivacySection => CurrentSection == SettingsSection.SecurityPrivacy;
    public bool IsUpdateAboutSection => CurrentSection == SettingsSection.UpdateAbout;

    // ---- 本机数据摘要：只有数量、时间与位置，绝不把学生姓名 / 成绩 / 完整名单摆到页面上 ----

    /// <summary>名单库里有几份名单。</summary>
    [ObservableProperty] private string _rosterCountText = "还没有读取名单库";

    /// <summary>名单库最后一次变动的时间。</summary>
    [ObservableProperty] private string _rosterUpdatedText = "尚未读取";

    /// <summary>名单库的存储位置（只读说明）。</summary>
    [ObservableProperty] private string _rosterDirectoryText = string.Empty;

    /// <summary>Agent 工作区目录（只读说明）。</summary>
    [ObservableProperty] private string _agentWorkspaceDirectoryText = string.Empty;

    /// <summary>输出恢复记录目录（只读说明）。</summary>
    [ObservableProperty] private string _outputRecoveryDirectoryText = string.Empty;

    /// <summary>
    /// 打开设置页并切到指定分类。返回 true 表示分类真的变了
    /// （调用方据此决定要不要把内容区滚回顶部——重复点同一分类不该让页面跳一下）。
    /// </summary>
    public bool Open(SettingsSection section)
    {
        var changed = CurrentSection != section || !IsOpen;
        IsOpen = true;
        CurrentSection = section;
        SyncSelection();
        NotifySectionChanged();
        return changed;
    }

    /// <summary>切换分类。设置页没打开时等同 <see cref="Open"/>。</summary>
    public bool Select(SettingsSection section)
    {
        if (IsOpen && CurrentSection == section) return false;
        return Open(section);
    }

    /// <summary>退出设置页，回到进入前的工作台位置。</summary>
    public void Close() => IsOpen = false;

    /// <summary>
    /// 刷新「本机数据」的类别摘要。只读名单库自己的文件夹、只取摘要
    /// （份数 / 最后更新时间 / 存储位置），不加载任何一份名单的条目。
    /// </summary>
    public void RefreshLocalDataSummary()
    {
        RosterDirectoryText = _rosterStore().RootDirectory;
        AgentWorkspaceDirectoryText = _agentWorkspaceDirectory();
        OutputRecoveryDirectoryText = _outputRecoveryDirectory();

        try
        {
            var result = _rosterStore().Load();
            RosterCountText = result.Rosters.Count == 0
                ? "名单库为空"
                : $"共 {result.Rosters.Count} 份名单";

            var latest = result.Rosters
                .OrderByDescending(roster => roster.UpdatedAtUtc)
                .FirstOrDefault();
            RosterUpdatedText = latest is null
                ? "还没有名单"
                : $"最后更新：{latest.UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        }
        catch (Exception ex)
        {
            // 摘要只是说明文字：读不到就如实说读不到，绝不让设置页因此打不开。
            RosterCountText = "名单库暂时读不出来";
            RosterUpdatedText = ex.Message;
        }
    }

    partial void OnCurrentSectionChanged(SettingsSection value)
    {
        SyncSelection();
        NotifySectionChanged();
    }

    private void SyncSelection()
    {
        foreach (var row in Rows) row.IsSelected = row.Section == CurrentSection;
    }

    private void NotifySectionChanged()
    {
        OnPropertyChanged(nameof(CurrentInfo));
        OnPropertyChanged(nameof(IsGeneralSection));
        OnPropertyChanged(nameof(IsLocalDataSection));
        OnPropertyChanged(nameof(IsAccountSyncSection));
        OnPropertyChanged(nameof(IsControlDeviceSection));
        OnPropertyChanged(nameof(IsCollaborationSection));
        OnPropertyChanged(nameof(IsSecurityPrivacySection));
        OnPropertyChanged(nameof(IsUpdateAboutSection));
    }
}
