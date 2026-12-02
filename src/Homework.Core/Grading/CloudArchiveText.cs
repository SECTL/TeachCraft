namespace Homework.Core.Grading;

/// <summary>
/// 云存档文案单点维护。探查结论为「没有对象存储端点」，所有文案必须如实说明
/// 没有云端副本、没有到期清理，不得宣称自动删除。
/// </summary>
public static class CloudArchiveText
{
    public const string Title = "云存档 · 试卷与批改结果";
    public const string ActionLabel = "导出到本机…";
    public const string UnsupportedNotice = "当前云服务不支持试卷存储，已改为导出到本机。";
    public const string ConfirmContainsPii = "导出内容含学生姓名与笔迹，只会写到这台电脑，不会上传。确定继续吗？";
    public const string DisabledHint = "云存档默认关闭，需在设置里开启后才能导出到本机。";
    public const string NoPapers = "当前批次还没有可导出的试卷页。";
    public const string Busy = "正在导出，请稍候。";
    public const string Cancelled = "已取消导出，没有留下任何文件。";
    public const string FolderCancelled = "未选择文件夹，已取消导出。";
    public const string SourceOverlap = "导出目录不能是试卷源文件所在目录，请另选一个文件夹。";
    public const string MissingFolder = "请先选择导出文件夹。";
    public const string MissingPage = "找不到试卷页文件，无法导出。";
    public const string RetentionNote = "本机导出没有云端副本，也不设到期时间；请自行保管。";
    public const string GradingSidecarName = "批改结果.json";

    public static string Success(int papers, int gradings, string directory) =>
        $"已导出 {papers} 页试卷与 {gradings} 份批改结果到本机：{directory}";
}
