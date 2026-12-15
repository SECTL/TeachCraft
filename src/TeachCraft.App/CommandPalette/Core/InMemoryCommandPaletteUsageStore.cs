namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 内存版使用记录。走查通道（<c>--shot</c> 家族）一律注入它：
/// 一次截图也不能写进开发者本机的 <c>%LOCALAPPDATA%</c>。
/// </summary>
public sealed class InMemoryCommandPaletteUsageStore : ICommandPaletteUsageStore
{
    private CommandPaletteUsage _usage;

    public InMemoryCommandPaletteUsageStore(CommandPaletteUsage? initial = null)
    {
        _usage = initial ?? CommandPaletteUsage.Empty;
    }

    public string FilePath => "(memory)";

    public string? LastError => null;

    public string? CorruptBackupPath => null;

    public int SaveCount { get; private set; }

    public CommandPaletteUsage Load() => _usage;

    public bool Save(CommandPaletteUsage usage)
    {
        _usage = usage;
        SaveCount++;
        return true;
    }
}
