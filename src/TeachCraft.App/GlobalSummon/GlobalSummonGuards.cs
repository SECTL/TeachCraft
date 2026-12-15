namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 唤起那一刻的守卫事实。全局唤起框是主窗口之外的第二条入口，
/// 它必须和内嵌面板认同一批规则，否则就成了绕过锁定的后门。
/// </summary>
public readonly record struct GlobalSummonGuardState(
    bool IsWorkspaceLocked,
    bool IsOnboardingOpen,
    bool IsPrivacyPopoverOpen,
    bool IsRunDialogOpen);

/// <summary>守卫事实的来源。界面层把真实状态喂进来，测试注入假事实。</summary>
public interface IGlobalSummonGuardSource
{
    GlobalSummonGuardState GetState();
}

/// <summary>守卫判定：纯函数。返回 null 表示可以唤起，否则是一句给老师看的中文原因。</summary>
public static class GlobalSummonGuardPolicy
{
    public static string? BlockReason(GlobalSummonGuardState state)
    {
        if (state.IsWorkspaceLocked)
            return "当前处于只读锁定状态，验证身份解锁后才能唤起命令。";
        if (state.IsOnboardingOpen)
            return "首次引导正在显示，结束引导后才能唤起命令。";
        if (state.IsPrivacyPopoverOpen)
            return "隐私说明浮层正在显示，先关掉它再唤起命令。";
        if (state.IsRunDialogOpen)
            return "有任务或对话框正在进行，结束后再唤起命令。";
        return null;
    }

    public static bool CanSummon(GlobalSummonGuardState state) => BlockReason(state) is null;
}

/// <summary>永远放行的守卫：只给走查通道与单测用。</summary>
public sealed class AlwaysOpenGlobalSummonGuardSource : IGlobalSummonGuardSource
{
    public GlobalSummonGuardState GetState() => default;
}
