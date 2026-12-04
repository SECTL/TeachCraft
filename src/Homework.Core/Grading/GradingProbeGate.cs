namespace Homework.Core.Grading;

/// <summary>
/// 并行检测的门禁（纯函数）：走查、未启用批改或连接信息不全时拒绝探测，
/// 一个请求都不发；返回 null 表示允许。
/// </summary>
public static class GradingProbeGate
{
    public static string? Refusal(bool isWalkthrough, HomeworkGradingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (isWalkthrough) return "走查模式不联网，不执行并行检测。";
        if (!settings.Enabled && !settings.AiMatchingEnabled)
            return "未启用 AI 批改或 AI 匹配：请先在批改设置里打开开关再检测。";
        if (string.IsNullOrWhiteSpace(settings.BaseUrl)) return "接口地址为空：请先在批改设置里填写并保存。";
        if (string.IsNullOrWhiteSpace(settings.Model)) return "模型为空：请先在批改设置里填写并保存。";
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) return "API key 为空：请先在批改设置里填写并保存。";
        return null;
    }
}
