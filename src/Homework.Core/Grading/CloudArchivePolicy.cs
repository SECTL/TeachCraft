namespace Homework.Core.Grading;

/// <summary>云存档动作门控。纯函数，界面与测试共用同一份口径。</summary>
public static class CloudArchivePolicy
{
    /// <summary>默认保留天数。降级分支没有云端副本与到期清理，这个值只作界面提示，不驱动删除。</summary>
    public const int DefaultRetentionDays = 14;

    /// <summary>保留天数合法区间。只做范围保护，不引入定时器或清理逻辑。</summary>
    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 365;

    /// <summary>关闭时连确认弹窗都不弹；没有页或正在导出时同样不可点。</summary>
    public static bool CanExport(HomeworkGradingSettings settings, bool hasPapers, bool isBusy)
        => settings.CloudArchiveEnabled && hasPapers && !isBusy;

    /// <summary>
    /// 把设置里的保留天数夹到 1..365。原设置记录本身不带 Normalize()，
    /// 校验放在这里，界面与测试共用同一份口径；不改动其它字段。
    /// </summary>
    public static int NormalizeRetentionDays(int days)
        => Math.Clamp(days, MinRetentionDays, MaxRetentionDays);

    /// <summary>返回一份保留天数已夹取的设置副本；输入为 null 时回落到默认设置。</summary>
    public static HomeworkGradingSettings Normalize(HomeworkGradingSettings? settings)
        => settings is null
            ? HomeworkGradingSettings.Default
            : settings with { CloudArchiveRetentionDays = NormalizeRetentionDays(settings.CloudArchiveRetentionDays) };
}
