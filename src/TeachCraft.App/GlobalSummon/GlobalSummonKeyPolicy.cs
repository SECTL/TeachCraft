using Avalonia.Input;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.App.GlobalSummon;

/// <summary>悬浮框对一次按键的判定结果。</summary>
public enum GlobalSummonKeyIntent
{
    None,
    MoveUp,
    MoveDown,
    PageUp,
    PageDown,
    Activate,
    Close,
}

/// <summary>
/// 悬浮框的键位表。上 / 下 / 回车 / Esc 直接复用内嵌面板的
/// <see cref="CommandPaletteKeyPolicy"/>——两层入口的键位语义必须一致，
/// 这里只多认翻页两个键。
///
/// 输入法组字期间一律放行：组字时按 Enter 是「上屏」，按 Esc 是「取消组字」。
/// </summary>
public static class GlobalSummonKeyPolicy
{
    public static GlobalSummonKeyIntent Decide(Key key, KeyModifiers modifiers, bool isComposing)
    {
        var shared = CommandPaletteKeyPolicy.Decide(key, modifiers, isComposing, isOpen: true);
        switch (shared)
        {
            case CommandPaletteKeyIntent.MoveUp: return GlobalSummonKeyIntent.MoveUp;
            case CommandPaletteKeyIntent.MoveDown: return GlobalSummonKeyIntent.MoveDown;
            case CommandPaletteKeyIntent.Activate: return GlobalSummonKeyIntent.Activate;
            case CommandPaletteKeyIntent.Close: return GlobalSummonKeyIntent.Close;
            case CommandPaletteKeyIntent.Toggle: return GlobalSummonKeyIntent.Close;
        }

        if (isComposing) return GlobalSummonKeyIntent.None;
        if (modifiers != KeyModifiers.None) return GlobalSummonKeyIntent.None;

        return key switch
        {
            Key.PageUp => GlobalSummonKeyIntent.PageUp,
            Key.PageDown => GlobalSummonKeyIntent.PageDown,
            _ => GlobalSummonKeyIntent.None,
        };
    }
}
