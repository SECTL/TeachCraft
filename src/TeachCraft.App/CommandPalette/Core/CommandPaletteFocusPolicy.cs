namespace TeachCraft.App.CommandPalette.Core;

/// <summary>面板关闭后焦点该回哪里。</summary>
public enum CommandPaletteFocusReturn
{
    /// <summary>还给打开面板前的那个控件。</summary>
    Origin,

    /// <summary>原控件已经不在了（被收进抽屉、被禁用），退到搜索框。</summary>
    Fallback,

    /// <summary>哪儿也回不去：保持现状。</summary>
    None,
}

/// <summary>
/// 焦点归还判定。纯函数：界面层只负责把「原控件现在还能不能聚焦」问出来。
///
/// 关闭面板后焦点不能凭空消失——键盘用户会直接失去方向。
/// 但也不能硬把焦点塞回一个已经隐藏或被禁用的控件，那样焦点会被静默丢弃。
/// </summary>
public static class CommandPaletteFocusPolicy
{
    public static CommandPaletteFocusReturn Decide(
        bool wantsFocusReturn,
        bool hasOrigin,
        bool originCanFocus,
        bool fallbackCanFocus)
    {
        if (!wantsFocusReturn) return CommandPaletteFocusReturn.None;
        if (hasOrigin && originCanFocus) return CommandPaletteFocusReturn.Origin;
        return fallbackCanFocus ? CommandPaletteFocusReturn.Fallback : CommandPaletteFocusReturn.None;
    }
}
