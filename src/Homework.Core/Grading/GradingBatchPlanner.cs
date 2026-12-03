namespace Homework.Core.Grading;

/// <summary>
/// 批改分组规划（纯函数）：把「已匹配页 × 题」按请求单位分成批。
/// 执行与花费估算共用同一份口径——确认弹窗里的调用次数才不会和实际请求脱节。
/// <para>
/// 单元：Question = 每道题一个单元（全部 (页, 题) 拉平）；Page = 每页一个单元（单元项数 = 题数）；
/// Paper = 每份试卷一个单元（单元项数 = 该试卷页数 × 题数）。
/// 切分：单元按 <paramref name="batchSize"/> 连续分组，组内拉平后按
/// <see cref="GradingOptions.MaxImagesPerRequest"/>（10 张）拆成子批。
/// </para>
/// </summary>
public static class GradingBatchPlanner
{
    /// <summary>
    /// 给出每个单元的裁图数（顺序即执行顺序）：
    /// Question 单元每项 1 张；Page 单元每页 <paramref name="questionCount"/> 张；
    /// Paper 单元按 <paramref name="pagesPerPaper"/>（每份试卷的页数）× 题数。
    /// 页数或题数非正时按 0 处理，不产出空单元。
    /// </summary>
    public static IReadOnlyList<int> ItemsPerUnit(
        int pageCount, int questionCount, IReadOnlyList<int>? pagesPerPaper, GradingBatchUnit unit)
    {
        var pages = Math.Max(0, pageCount);
        var questions = Math.Max(0, questionCount);
        return unit switch
        {
            GradingBatchUnit.Page => Enumerable.Repeat(questions, pages).ToList(),
            GradingBatchUnit.Paper => (pagesPerPaper ?? [])
                .Select(p => Math.Max(0, p) * questions)
                .ToList(),
            _ => Enumerable.Repeat(1, pages * questions).ToList(),
        };
    }

    /// <summary>
    /// 把单元按批大小分组、组内拉平并按每请求上限拆小，返回每批的裁图数（顺序即执行顺序）。
    /// 批大小夹回 1–50；零项单元不产出空批。
    /// </summary>
    public static IReadOnlyList<int> PlanBatchSizes(IReadOnlyList<int> itemsPerUnit, int batchSize)
    {
        ArgumentNullException.ThrowIfNull(itemsPerUnit);
        var size = Math.Clamp(batchSize, HomeworkGradingSettings.BatchSizeMin, HomeworkGradingSettings.BatchSizeMax);
        var sizes = new List<int>();
        for (var start = 0; start < itemsPerUnit.Count; start += size)
        {
            var end = Math.Min(start + size, itemsPerUnit.Count);
            var pending = 0;
            for (var unit = start; unit < end; unit++)
            {
                var count = Math.Max(0, itemsPerUnit[unit]);
                for (var i = 0; i < count; i++)
                {
                    pending++;
                    if (pending == GradingOptions.MaxImagesPerRequest)
                    {
                        sizes.Add(pending);
                        pending = 0;
                    }
                }
            }
            if (pending > 0) sizes.Add(pending);
        }
        return sizes;
    }

    /// <summary>批数：执行端实际会发出的批量请求数，供确认弹窗估算调用次数。</summary>
    public static int CountBatches(
        int pageCount, int questionCount, IReadOnlyList<int>? pagesPerPaper, GradingBatchUnit unit, int batchSize)
        => PlanBatchSizes(ItemsPerUnit(pageCount, questionCount, pagesPerPaper, unit), batchSize).Count;

    /// <summary>确认弹窗里的计划说明，如「每页 1 个 AI · 最高 8 并行」；越界值夹回安全范围。</summary>
    public static string DescribePlan(GradingBatchUnit unit, int batchSize, int maxParallelism)
    {
        var noun = unit switch
        {
            GradingBatchUnit.Page => "页",
            GradingBatchUnit.Paper => "份试卷",
            _ => "道题",
        };
        var size = Math.Clamp(batchSize, HomeworkGradingSettings.BatchSizeMin, HomeworkGradingSettings.BatchSizeMax);
        var parallel = Math.Clamp(
            maxParallelism, HomeworkGradingSettings.MaxParallelismMin, HomeworkGradingSettings.MaxParallelismMax);
        var group = size <= 1 ? $"每{noun}" : $"每 {size} {noun}";
        return $"{group} 1 个 AI · 最高 {parallel} 并行";
    }
}
