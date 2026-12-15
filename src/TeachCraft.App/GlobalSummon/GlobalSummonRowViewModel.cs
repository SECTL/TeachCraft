using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 全局唤起框里的一行。本地命令行原样复用 <see cref="CommandPaletteRowViewModel"/>，
/// 只多出一种「询问知微 Agent」行——它不是索引里的命令，没有命令 ID，
/// 因此永远不会进最近使用记录。
/// </summary>
public sealed partial class GlobalSummonRowViewModel : ObservableObject
{
    private GlobalSummonRowViewModel(
        CommandPaletteRowViewModel? command,
        string askAgentQuery,
        bool showGroupHeader)
    {
        Command = command;
        IsAskAgent = command is null;
        AskAgentQuery = askAgentQuery;
        ShowGroupHeader = showGroupHeader;
    }

    /// <summary>本地命令行。</summary>
    public static GlobalSummonRowViewModel ForCommand(CommandPaletteResultEntry entry, bool showGroupHeader) =>
        new(new CommandPaletteRowViewModel(entry, showGroupHeader), string.Empty, showGroupHeader);

    /// <summary>「询问知微 Agent」行：显示原始查询，只预填、不发送。</summary>
    public static GlobalSummonRowViewModel ForAskAgent(string query) =>
        new(null, query, showGroupHeader: true);

    public CommandPaletteRowViewModel? Command { get; }

    public bool IsAskAgent { get; }

    /// <summary>进入 Agent 流程时原样带过去的那句话。</summary>
    public string AskAgentQuery { get; }

    public bool ShowGroupHeader { get; }

    public string GroupTitle => IsAskAgent ? "知微 Agent" : Command!.GroupTitle;

    public string Title => IsAskAgent
        ? $"询问知微 Agent：{AskAgentQuery}"
        : Command!.Title;

    public string Subtitle => IsAskAgent
        ? "只把问题填进 Agent 输入框，不会自动发送"
        : Command!.Subtitle;

    public string Glyph => IsAskAgent ? "问" : Command!.Glyph;

    public bool HasGlyph => IsAskAgent || Command!.HasGlyph;

    public bool IsEnabled => IsAskAgent || Command!.IsEnabled;

    public bool IsDisabled => !IsEnabled;

    public string? DisabledReason => IsAskAgent ? null : Command!.DisabledReason;

    /// <summary>读屏名称：命令名 + 副标题，禁用项把原因也读出来。</summary>
    public string AccessibleName => IsAskAgent
        ? $"{Title}，{Subtitle}"
        : Command!.AccessibleName;

    [ObservableProperty] private bool _isSelected;
}
