namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 一次命令执行的结果。三件事各占一个字段，缺一不可：
/// 是否成功、给老师看的一句话、面板是否随之关闭。
///
/// <see cref="ReturnFocus"/> 为 false 表示「焦点交给刚打开的窗口」——
/// 打开常备应用后把焦点抢回主窗口的搜索框，会让新窗口看起来像没打开。
/// </summary>
public sealed record CommandPaletteOutcome(
    bool Succeeded,
    string Message,
    bool ClosePalette,
    bool ReturnFocus = true)
{
    /// <summary>执行成功并关闭面板。</summary>
    public static CommandPaletteOutcome Ok(string message = "", bool returnFocus = true) =>
        new(true, message, true, returnFocus);

    /// <summary>执行成功但面板保持打开（例如只是清空查询）。</summary>
    public static CommandPaletteOutcome KeepOpen(string message = "") =>
        new(true, message, false, false);

    /// <summary>没执行：命令不可用或执行失败，面板保持打开并把原因摆在界面上。</summary>
    public static CommandPaletteOutcome Stay(string message) =>
        new(false, message, false, false);
}
