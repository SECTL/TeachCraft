using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// AI 对一页裁切区域读到的班级 / 姓名 / 学号。所有业务字段都可能为 null——读不到就是读不到，
/// 由 <see cref="RosterMatchResolver"/> 决定落点，本记录绝不猜测。Model / ReadAt 记录读数来源与时间。
/// </summary>
public sealed record RosterMatchReading(
    string? Name,
    string? StudentNumber,
    double? Confidence,
    bool Ambiguous,
    string? Reason,
    string Model,
    DateTimeOffset ReadAt,
    string? ClassName = null)
{
    /// <summary>什么都没读到的空读数：字段全空，不抛错。</summary>
    public static RosterMatchReading Empty(string model) =>
        new(null, null, null, false, null, model, DateTimeOffset.UtcNow);
}

/// <summary>
/// 名单匹配读取器。输入是已经按老师框选区域（<see cref="Models.HomeworkBatch.MatchRegion"/>）
/// 裁好的位图，读取器不知道也不需要知道整页——Core 绝不自行猜位置、绝不发送整页。
/// </summary>
public interface IRosterMatchReader
{
    Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token);

    /// <summary>
    /// 复读班级：仅在全校多班名单中首轮按班级未命中或未识别出班级时调用。
    /// 默认回退到 <see cref="ReadAsync"/>，保证既有实现与测试替身无需改动即可兼容。
    /// </summary>
    Task<RosterMatchReading> ReadClassAsync(SKBitmap crop, string? previousClassName, CancellationToken token) =>
        ReadAsync(crop, token);
}
