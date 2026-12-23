using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using TeachCraft.Roster;

namespace Homework.Core.Persistence;

/// <summary>
/// 一页作业在本机归档里的完整快照。页面 Id 原样保留，恢复后撤销栈、座号与
/// 识别 / 批改结果都还能对上；Grading 使用具体字典类型，避免 JSON 反序列化
/// 落到只读接口时丢字段。
/// </summary>
public sealed record HomeworkPageSnapshot(
    Guid Id,
    string SourcePath,
    HomeworkPageKind Kind,
    int SourcePageNumber,
    int Index,
    Guid? StudentId,
    string UnknownLabel,
    string ContentHash,
    int PixelWidth,
    int PixelHeight,
    bool IsDuplicateHint,
    PageRecognition? Recognition,
    PageMatchSuggestion? MatchSuggestion,
    NormalizedRect? FillInRegionOverride,
    Dictionary<string, GradingResult>? Grading,
    EssayEvaluationPageMeta? EssayEvaluationMeta = null);

/// <summary>
/// 一个辑册批次的本机归档。只存本机数据，不上传；姓名 / 学号随名单一起保存在
/// <c>%LOCALAPPDATA%\TeachCraft\Homework\batches</c> 下，便于下次打开继续处理。
/// </summary>
public sealed record HomeworkBatchSnapshot(
    int FormatVersion,
    Guid Id,
    string Name,
    HomeworkBatchState State,
    int ExpectedPagesPerStudent,
    NormalizedRect? FillInRegion,
    NormalizedRect? MatchRegion,
    int? FillInColumns,
    int UnknownCounter,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<HomeworkClass> Classes,
    IReadOnlyList<HomeworkStudent> Students,
    IReadOnlyList<HomeworkPageSnapshot> Pages,
    /// <summary>
    /// 归档版本号：每次落盘在**读到的磁盘版本**上加一。存储层只接受「磁盘版本 + 1」的写入，
    /// 别的进程（或本进程里另一份内存副本）在中间写过就拒绝——盲写会把对方刚写进去的
    /// AI 匹配 / 批改结果或老师的手工改动整份盖掉（审计 P1-1）。
    /// 旧格式归档没有这个字段，读出来是 0，第一次写入写成 1。
    /// </summary>
    long Revision = 0,
    /// <summary>
    /// 本批次名单引用的名单库版本；null 表示名单不是从名单库来的。
    /// 只记「哪一份、哪一版」：名单库之后怎么改，这份名单都不会跟着变。
    /// 旧格式归档没有这个字段，读出来是 null；坏掉的引用由 <see cref="HomeworkBatch.Restore"/> 丢掉，不拒绝整份归档。
    /// </summary>
    RosterLink? RosterLink = null,
    /// <summary>
    /// 所属「布置作业」模板 Id；null 表示旧版未归类历史批次。
    /// 旧格式归档缺字段时按 null 读入，始终可在「未归类历史批次」中访问。
    /// </summary>
    Guid? TemplateId = null,
    /// <summary>本批次使用的作文评价留痕设置；旧归档缺字段时按 null 读入。</summary>
    EssayEvaluationTraceSettings? EssayTraceSettings = null)
{
    public const int CurrentFormatVersion = 1;
}
