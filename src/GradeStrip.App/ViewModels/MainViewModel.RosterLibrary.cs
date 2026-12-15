using System;
using System.Collections.Generic;
using GradeStrip.Core.Roster;
using TeachCraft.Roster;

namespace GradeStrip.App.ViewModels;

/// <summary>
/// 分晓与本机名单库的接线：存入（把成绩表里的学生写进名单库）与核对（只读比对缺漏）。
/// 名单库只读写它自己的文件夹，这里不读其它应用的数据，也不发起网络请求。
/// </summary>
public partial class MainViewModel
{
    public bool CanSaveRosterToLibrary => HasData && !IsBusy;

    /// <summary>要存入名单库的学生：与成绩条页的班级筛选一致（「全年级」即整张成绩表）。</summary>
    public IReadOnlyList<RosterEntry> BuildRosterLibraryEntries() =>
        _data is null
            ? Array.Empty<RosterEntry>()
            : GradeStripRosterBridge.ToEntries(_data, SelectedStripClass);

    public string RosterLibraryDefaultName =>
        _data is null ? string.Empty : GradeStripRosterBridge.SuggestRosterName(_data, SelectedStripClass);

    public string RosterLibraryDefaultClassName =>
        _data is null ? string.Empty : GradeStripRosterBridge.SuggestClassName(_data, SelectedStripClass);

    /// <summary>存入名单库成功：登记引用并写状态栏。</summary>
    public void ReportRosterSave(RosterSnapshot saved)
    {
        ArgumentNullException.ThrowIfNull(saved);

        RosterLibrary.Current.Link(GradeStripRosterBridge.AppKey, saved.ToLink());
        SetRosterStatus($"已存入名单库「{saved.Name}」第 {saved.Revision} 版 · {saved.EntryCount} 人");
    }

    /// <summary>与名单库核对：只读比对，结果写进状态栏；不改成绩表，也不改名单库。</summary>
    public void ReportRosterCheck(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (_data is null)
        {
            SetRosterStatus("先导入成绩总表，再与名单库核对", error: true);
            return;
        }

        var diff = GradeStripRosterBridge.Compare(_data, snapshot, SelectedStripClass);
        SetRosterStatus(
            $"与「{snapshot.Name}」第 {snapshot.Revision} 版核对 · " + GradeStripRosterBridge.Describe(diff),
            error: diff.HasChanges);
    }

    public void ReportRosterError(Exception ex, string action)
    {
        Status = FriendlyError(ex, action + "失败");
        StatusBrush = Palette.Seal;
    }

    /// <summary>名单库相关的一句话状态：正常用绿色，核对出差异或失败用红色。</summary>
    public void SetRosterStatus(string text, bool error = false)
    {
        Status = text;
        StatusBrush = error ? Palette.Seal : Palette.Moss;
    }
}
