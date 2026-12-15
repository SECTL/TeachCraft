using System.Collections.Generic;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 一组命令的来源。每个常备应用 / 系统入口各写一个 Provider，
/// 互不共享实现文件；集成时由 <c>CommandPaletteIndex</c> 合并去重。
/// </summary>
public interface ICommandPaletteProvider
{
    /// <summary>Provider 的稳定标识（诊断重复注册时用）。</summary>
    string ProviderId { get; }

    /// <summary>声明本 Provider 的全部命令。不得触碰窗口、磁盘或网络。</summary>
    IReadOnlyList<CommandPaletteItem> GetItems();
}
