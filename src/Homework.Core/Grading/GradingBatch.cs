using System.Text.Json.Serialization;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>批量请求的单位：每 X 道题、每 X 页或每 X 份试卷合一个 AI 请求，默认按题。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingBatchUnit
{
    /// <summary>每 X 道题一个请求，默认。</summary>
    Question,

    /// <summary>每 X 页一个请求。</summary>
    Page,

    /// <summary>每 X 份试卷一个请求。</summary>
    Paper,
}

/// <summary>
/// 批量批改的一个待批项：页身份 + 题目定义 + 裁切图。
/// 只把 <see cref="Crop"/> 发给模型；整页图由 App 留在本地，绝不进入请求。
/// </summary>
public sealed record GradingBatchItem(Guid PageId, int PageIndex, GradingQuestion Question, SKBitmap Crop);

/// <summary>批量批改的一个结论：页身份 + 题号 + 判定，供 App 按 (页, 题) 回填。</summary>
public sealed record GradingBatchResult(Guid PageId, string QuestionId, GradingResult Result);
