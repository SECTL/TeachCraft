using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.App.CommandPalette;

/// <summary>
/// 结果列表里的一行（界面绑定用）。扁平列表 + 行内分组标题：
/// 键盘导航只需要一个从 0 开始的序号，分组标题跟着行走，不必再维护两套集合。
/// </summary>
public sealed partial class CommandPaletteRowViewModel : ObservableObject
{
    public CommandPaletteRowViewModel(CommandPaletteResultEntry entry, bool showGroupHeader)
    {
        Entry = entry;
        ShowGroupHeader = showGroupHeader;
    }

    public CommandPaletteResultEntry Entry { get; }

    public CommandPaletteItem Item => Entry.Item;

    public bool ShowGroupHeader { get; }

    public string GroupTitle => CommandPaletteGroups.DisplayName(Entry.Group);

    public string Title => Item.Title;

    public string Subtitle => Item.Subtitle;

    public string Glyph => Item.Glyph;

    /// <summary>没有行首标记就不画那个小方块：空方块看起来像没加载出来。</summary>
    public bool HasGlyph => !string.IsNullOrWhiteSpace(Item.Glyph);

    public bool IsEnabled => Item.IsEnabled;

    public bool IsDisabled => !Item.IsEnabled;

    public string? DisabledReason => Item.DisabledReason;

    /// <summary>读屏名称：命令名 + 副标题，禁用项把原因也读出来。</summary>
    public string AccessibleName => Item.IsEnabled
        ? $"{Item.Title}，{Item.Subtitle}"
        : $"{Item.Title}，不可用：{Item.DisabledReason}";

    [ObservableProperty] private bool _isSelected;
}
