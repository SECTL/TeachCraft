using Avalonia.Input;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>面板对一次按键的判定结果。</summary>
public enum CommandPaletteKeyIntent
{
    /// <summary>不归面板管，照常交给控件。</summary>
    None,

    MoveUp,
    MoveDown,
    Activate,
    Close,

    /// <summary>Ctrl/Cmd+K：关闭时打开、打开时关闭。</summary>
    Toggle,
}

/// <summary>
/// 键位表。纯函数，界面只负责把真实按键喂进来。
///
/// 输入法组字期间（<paramref name="isComposing"/> 为真）一律放行：
/// 组字时按 Enter 是「上屏」，按 Esc 是「取消组字」，都被面板抢走的话，
/// 老师用拼音输入法根本打不出字，也退不出组字。
/// </summary>
public static class CommandPaletteKeyPolicy
{
    public static CommandPaletteKeyIntent Decide(
        Key key,
        KeyModifiers modifiers,
        bool isComposing,
        bool isOpen)
    {
        var command = (modifiers & KeyModifiers.Control) != 0 || (modifiers & KeyModifiers.Meta) != 0;

        // 组字期间只有「非命令键」会被放行；Ctrl+K 仍然有效（那不是输入法会拦的组合）。
        if (command && key == Key.K)
            return CommandPaletteKeyIntent.Toggle;

        if (isComposing) return CommandPaletteKeyIntent.None;
        if (!isOpen) return CommandPaletteKeyIntent.None;

        var plain = modifiers == KeyModifiers.None;

        return key switch
        {
            Key.Up when plain => CommandPaletteKeyIntent.MoveUp,
            Key.Down when plain => CommandPaletteKeyIntent.MoveDown,
            Key.Enter when plain => CommandPaletteKeyIntent.Activate,
            Key.Escape when plain => CommandPaletteKeyIntent.Close,
            _ => CommandPaletteKeyIntent.None,
        };
    }
}
