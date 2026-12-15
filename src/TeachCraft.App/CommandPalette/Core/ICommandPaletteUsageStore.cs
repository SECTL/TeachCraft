namespace TeachCraft.App.CommandPalette.Core;

/// <summary>使用记录的读写面。读取永远不抛：记录坏了也只按空记录处理。</summary>
public interface ICommandPaletteUsageStore
{
    /// <summary>读取记录。文件缺失或损坏都返回 <see cref="CommandPaletteUsage.Empty"/>。</summary>
    CommandPaletteUsage Load();

    /// <summary>写盘。成功返回 true；失败不抛，只把原因放进 <see cref="LastError"/>。</summary>
    bool Save(CommandPaletteUsage usage);

    string? LastError { get; }

    string FilePath { get; }

    /// <summary>读到损坏文件后、下次保存时备份出来的路径（没有则 null）。</summary>
    string? CorruptBackupPath { get; }
}
