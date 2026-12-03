using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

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
    Dictionary<string, GradingResult>? Grading);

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
    IReadOnlyList<HomeworkPageSnapshot> Pages)
{
    public const int CurrentFormatVersion = 1;
}
