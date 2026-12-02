namespace Homework.Core.Grading;

/// <summary>云存档动作门控。纯函数，界面与测试共用同一份口径。</summary>
public static class CloudArchivePolicy
{
    /// <summary>关闭时连确认弹窗都不弹；没有页或正在导出时同样不可点。</summary>
    public static bool CanExport(HomeworkGradingSettings settings, bool hasPapers, bool isBusy)
        => settings.CloudArchiveEnabled && hasPapers && !isBusy;
}
