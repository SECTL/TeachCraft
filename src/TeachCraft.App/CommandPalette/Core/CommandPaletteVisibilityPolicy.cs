namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 面板遮罩该不该显示。纯函数，界面层只负责把两个事实喂进来。
///
/// 「没有状态机就隐藏」是这一条存在的原因：<c>IsVisible</c> 的默认值是 true，
/// 把可见性直接绑在 <c>IsOpen</c> 上的话，DataContext 还没接上（刚启动、还没按过 Ctrl+K）时
/// 绑定取不到值，整层遮罩会按默认值盖住主窗口，而且 Esc 关不掉——那时还没有状态机可关。
/// </summary>
public static class CommandPaletteVisibilityPolicy
{
    public static bool ShouldShow(bool hasViewModel, bool isOpen) => hasViewModel && isOpen;
}
