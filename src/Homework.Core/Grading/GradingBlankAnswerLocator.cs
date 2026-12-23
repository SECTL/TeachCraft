using System.Text.RegularExpressions;
using Homework.Core.Recognition;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// 填空题 / 简答横线题的纯本机手写定位器（SkiaSharp，零联网）：
/// 1) 在单题裁图内检测印刷填空横线（_____），并定位每条横线上方的真实手写墨迹外接框；
/// 2) 单空题当 AI 省略坐标或坐标漂移到空白/题干区时，自动吸合到横线上方的真实手写字迹处；
/// 3) 多空填空题确保「每一个非空白的空」都有独立留痕与精准落点，绝不漏标或堆叠在一起，空白未写空不强加标记。
/// </summary>
public static class GradingBlankAnswerLocator
{
    private static readonly Regex BlankTokenPattern = new(
        @"_{2,}|＿{2,}|（\s*）|\(\s*\)|【\s*】",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MultiAnswerSepPattern = new(
        @"[;；\n]|(?:^|\s)(?:\(\d+\)|（\d+）|[①②③④⑤⑥⑦⑧⑨⑩]|\d+[.、:：])\s*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>检测到的一条填空横线及其上方手写墨迹定位结果（裁图像素坐标系）。</summary>
    public readonly record struct DetectedBlankSlot(
        int LineX0,
        int LineX1,
        int LineY,
        bool HasHandwriting,
        NormalizedRect CropLocalRect);

    /// <summary>判断一道题是否像多空填空题（题干含 ≥2 处横线/括号，或标准答案含多空分隔）。</summary>
    public static int EstimateExpectedBlankCount(GradingQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        var labelBlanks = string.IsNullOrWhiteSpace(question.Label)
            ? 0
            : BlankTokenPattern.Matches(question.Label).Count;

        var answerParts = 0;
        if (!string.IsNullOrWhiteSpace(question.Answer))
        {
            var trimmed = question.Answer.Trim();
            if (trimmed.Contains('；') || trimmed.Contains(';') || trimmed.Contains('\n') ||
                trimmed.Contains('①') || trimmed.Contains("(1)") || trimmed.Contains("（1）"))
            {
                answerParts = MultiAnswerSepPattern
                    .Split(trimmed)
                    .Count(s => !string.IsNullOrWhiteSpace(s));
            }
        }

        return Math.Max(labelBlanks, answerParts);
    }

    /// <summary>
    /// 结合单题裁图对填空/简答结果做位置纠偏与多空补全：
    /// - 保留已有有效定位且落在墨迹处的坐标；
    /// - 当单空坐标缺失或漂移离墨迹区时，自动定位到横线上方手写答案处；
    /// - 当多空填空题 AI 漏掉部分非空子项或遗漏坐标时，按横线与手写墨迹补齐每个非空白空的留痕与坐标。
    /// </summary>
    public static (NormalizedRect? MappedTop, IReadOnlyList<GradingSubMark>? MappedSubs) RefineAndMapFillInMarks(
        SKBitmap crop,
        GradingQuestion question,
        double marginRatio,
        GradingResult result)
    {
        ArgumentNullException.ThrowIfNull(crop);
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(result);

        if (result.IsEssay || result.Verdict == GradingVerdict.Blank || crop.Width < 24 || crop.Height < 12)
        {
            return (MapTopDefault(result, question.Rect, marginRatio),
                MapSubsDefault(result.SubMarks, question.Rect, marginRatio));
        }

        var slots = DetectBlankSlots(crop);
        var expectedBlanks = EstimateExpectedBlankCount(question);

        // 1) 多子项结果（已有 sub_marks）
        if (result.SubMarks is { Count: >= 2 } subs)
        {
            var aligned = AlignSubMarksToBlankSlots(subs, slots, result.Verdict, question.Rect, marginRatio);
            var top = ResolveSingleTopRect(result, slots, crop, question.Rect, marginRatio);
            return (top, aligned);
        }

        // 2) 多空填空题但 AI 忘了输出 sub_marks（或仅返回 0/1 条）：
        // 严格要求题干/答案确属多空题（expectedBlanks >= 2），避免单空填空因扫描断线被误拆成两个勾叉。
        if (slots.Count >= 2 && expectedBlanks >= 2)
        {
            var filledSlots = slots.Where(s => s.HasHandwriting).ToList();
            if (filledSlots.Count >= 2 || (filledSlots.Count >= 1 && filledSlots.Count < slots.Count))
            {
                var synthesized = new List<GradingSubMark>(slots.Count);
                for (var i = 0; i < slots.Count; i++)
                {
                    var slot = slots[i];
                    if (!slot.HasHandwriting)
                    {
                        synthesized.Add(new GradingSubMark($"({i + 1})", GradingVerdict.Blank, null));
                        continue;
                    }

                    var subVerdict = result.Verdict switch
                    {
                        GradingVerdict.Correct => GradingVerdict.Correct,
                        GradingVerdict.Incorrect => GradingVerdict.Incorrect,
                        GradingVerdict.Unreadable => GradingVerdict.Unreadable,
                        _ => GradingVerdict.Partial,
                    };
                    var pageRect = GradingRegionCropper.MapSubMarkCropRectToPage(question.Rect, marginRatio, slot.CropLocalRect);
                    synthesized.Add(new GradingSubMark($"({i + 1})", subVerdict, pageRect));
                }

                // 若至少有 2 条（含空白空占位）且非空白空都拿到了精准坐标，直接产出逐空留痕。
                if (synthesized.Any(s => s.Verdict != GradingVerdict.Blank && s.AnswerRect is { IsUsableSubMark: true }))
                {
                    var top = ResolveSingleTopRect(result, slots, crop, question.Rect, marginRatio);
                    return (top, synthesized);
                }
            }
        }

        // 3) 单空填空 / 单行作答：纠偏漂移或缺失的 AnswerRect，优先吸合到横线上方手写字迹处
        var effectiveSingleSlots = expectedBlanks <= 1 && slots.Count > 1
            ? CollapseSingleBlankSlots(slots, crop)
            : slots;
        var singleTop = ResolveSingleTopRect(result, effectiveSingleSlots, crop, question.Rect, marginRatio);
        return (singleTop, MapSubsDefault(result.SubMarks, question.Rect, marginRatio));
    }

    /// <summary>在裁图内检测所有填空印刷横线，并判断每条横线上方是否存在手写墨迹及其紧密边界框。</summary>
    public static IReadOnlyList<DetectedBlankSlot> DetectBlankSlots(SKBitmap crop)
    {
        ArgumentNullException.ThrowIfNull(crop);
        var w = crop.Width;
        var h = crop.Height;
        if (w < 24 || h < 12) return [];

        var luma = GradingRegionLayoutSplitter.ExtractLuma(crop);
        var paper = EstimatePaperLuma(luma);
        var lineCutoff = (byte)Math.Clamp((int)Math.Round(paper * 0.86d), 85, 232);
        var inkCutoff = (byte)Math.Clamp((int)Math.Round(paper * 0.80d), 75, 224);

        var rawLines = FindHorizontalUnderlines(luma, w, h, lineCutoff);
        if (rawLines.Count == 0) return [];

        // 按阅读顺序排序：先分行（容差为裁图高度的 12% 或 8px），行内从左到右。
        var rowTol = Math.Max(8, (int)Math.Round(h * 0.12d));
        rawLines.Sort((a, b) =>
        {
            if (Math.Abs(a.Y - b.Y) <= rowTol)
                return a.X0.CompareTo(b.X0);
            return a.Y.CompareTo(b.Y);
        });

        // 估算行间距，用于确定每条横线上方的手写搜索带高度。
        var uniqueRowYs = new List<int>();
        foreach (var l in rawLines)
        {
            if (uniqueRowYs.Count == 0 || Math.Abs(l.Y - uniqueRowYs[^1]) > rowTol)
                uniqueRowYs.Add(l.Y);
        }

        var defaultBandH = uniqueRowYs.Count >= 2
            ? Math.Clamp((uniqueRowYs[^1] - uniqueRowYs[0]) / Math.Max(1, uniqueRowYs.Count - 1) - 4, 12, h)
            : Math.Clamp((int)Math.Round(h * 0.72d), 12, h);

        var slots = new List<DetectedBlankSlot>(rawLines.Count);
        foreach (var (x0, x1, lineY) in rawLines)
        {
            // 若上方存在另一条横线，不要越过上一条横线去借上面的字迹。
            var prevRowY = 0;
            foreach (var ry in uniqueRowYs)
            {
                if (ry < lineY - rowTol && ry > prevRowY)
                    prevRowY = ry;
            }

            var bandTop = prevRowY > 0
                ? Math.Clamp(prevRowY + 2, 0, Math.Max(0, lineY - 4))
                : Math.Clamp(lineY - defaultBandH, 0, Math.Max(0, lineY - 4));
            var bandBot = Math.Clamp(lineY - 2, bandTop + 1, h);

            var lineLen = Math.Max(1, x1 - x0);
            var padX = Math.Clamp((int)Math.Round(lineLen * 0.06d), 2, 10);
            var sx0 = Math.Clamp(x0 - padX, 0, w - 1);
            var sx1 = Math.Clamp(x1 + padX, sx0 + 1, w);

            var (hasInk, hx0, hy0, hx1, hy1) = MeasureHandwritingBox(luma, w, sx0, sx1, bandTop, bandBot, inkCutoff, lineLen);
            NormalizedRect cropRect;
            if (hasInk)
            {
                cropRect = new NormalizedRect(
                    hx0 / (double)w,
                    hy0 / (double)h,
                    Math.Max(2, hx1 - hx0) / (double)w,
                    Math.Max(2, hy1 - hy0) / (double)h).Clamp();
            }
            else
            {
                // 无墨迹时也保留横线上方中心区域，供单空或浅笔迹兜底。
                var fallbackTop = Math.Clamp(lineY - Math.Max(8, (bandBot - bandTop) * 2 / 3), 0, h - 2);
                var fx0 = x0 + (int)Math.Round(lineLen * 0.12d);
                var fx1 = x1 - (int)Math.Round(lineLen * 0.12d);
                cropRect = new NormalizedRect(
                    fx0 / (double)w,
                    fallbackTop / (double)h,
                    Math.Max(4, fx1 - fx0) / (double)w,
                    Math.Max(4, lineY - fallbackTop) / (double)h).Clamp();
            }

            slots.Add(new DetectedBlankSlot(x0, x1, lineY, hasInk, cropRect));
        }

        return slots;
    }

    private static NormalizedRect? ResolveSingleTopRect(
        GradingResult result,
        IReadOnlyList<DetectedBlankSlot> slots,
        SKBitmap crop,
        NormalizedRect questionRect,
        double marginRatio)
    {
        if (result.Verdict == GradingVerdict.Blank) return null;

        NormalizedRect? chosenLocal = result.AnswerRect is { IsUsableSubMark: true } aiRect
            ? aiRect.Clamp()
            : null;

        if (slots.Count == 1)
        {
            var slot = slots[0];
            if (chosenLocal is null || !RectsOverlapOrNear(chosenLocal, slot.CropLocalRect, pad: 0.08d))
            {
                // AI 漏给坐标，或者把坐标标偏到了题号/空白边缘：直接贴到横线上方的真实手写字迹处。
                chosenLocal = slot.CropLocalRect;
            }
            else if (slot.HasHandwriting && chosenLocal.Width > slot.CropLocalRect.Width * 1.9d)
            {
                // AI 框得过宽（把一整行空白横线全框了进去），收紧到真实手写字迹范围，使 ✓/✕ 紧贴答案末尾。
                chosenLocal = slot.CropLocalRect;
            }
        }
        else if (chosenLocal is null && slots.Count > 1)
        {
            var firstFilled = slots.FirstOrDefault(s => s.HasHandwriting);
            chosenLocal = firstFilled.CropLocalRect.IsUsableSubMark ? firstFilled.CropLocalRect : slots[0].CropLocalRect;
        }
        else if (chosenLocal is null && slots.Count == 0)
        {
            // 极淡扫描导致未检出横线时，仍在跳过左侧题号前缀后的作答区里搜寻真实手写字迹框。
            chosenLocal = LocateFallbackSingleHandwriting(crop);
        }

        return chosenLocal is { IsUsableSubMark: true } local
            ? GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, local)
            : null;
    }

    private static NormalizedRect? LocateFallbackSingleHandwriting(SKBitmap crop)
    {
        var w = crop.Width;
        var h = crop.Height;
        if (w < 24 || h < 12) return null;

        var luma = GradingRegionLayoutSplitter.ExtractLuma(crop);
        var paper = EstimatePaperLuma(luma);
        var inkCutoff = (byte)Math.Clamp((int)Math.Round(paper * 0.80d), 75, 224);
        var sx0 = Math.Clamp((int)Math.Round(w * 0.20d), 0, w - 1);
        var sx1 = Math.Clamp((int)Math.Round(w * 0.96d), sx0 + 1, w);
        var sy0 = Math.Clamp((int)Math.Round(h * 0.08d), 0, h - 1);
        var sy1 = Math.Clamp((int)Math.Round(h * 0.88d), sy0 + 1, h);

        var (hasInk, hx0, hy0, hx1, hy1) = MeasureHandwritingBox(luma, w, sx0, sx1, sy0, sy1, inkCutoff, sx1 - sx0);
        if (!hasInk) return null;

        var rect = new NormalizedRect(
            hx0 / (double)w,
            hy0 / (double)h,
            Math.Max(2, hx1 - hx0) / (double)w,
            Math.Max(2, hy1 - hy0) / (double)h).Clamp();
        return rect.IsUsableSubMark ? rect : null;
    }

    private static IReadOnlyList<GradingSubMark> AlignSubMarksToBlankSlots(
        IReadOnlyList<GradingSubMark> subs,
        IReadOnlyList<DetectedBlankSlot> slots,
        GradingVerdict parentVerdict,
        NormalizedRect questionRect,
        double marginRatio)
    {
        if (slots.Count == 0)
            return MapSubsDefault(subs, questionRect, marginRatio)!;

        // 1) 数量一致：一一对齐；凡非空白项若缺坐标或偏离该空横线，自动吸合到该空手写字迹。
        if (slots.Count == subs.Count)
        {
            var mapped = new List<GradingSubMark>(subs.Count);
            for (var i = 0; i < subs.Count; i++)
            {
                var sub = subs[i];
                if (sub.Verdict == GradingVerdict.Blank)
                {
                    mapped.Add(sub with { AnswerRect = null });
                    continue;
                }

                var slot = slots[i];
                var local = sub.AnswerRect is { IsUsableSubMark: true } ai &&
                            RectsOverlapOrNear(ai.Clamp(), slot.CropLocalRect, pad: 0.10d)
                    ? ai.Clamp()
                    : slot.CropLocalRect;
                var pageRect = GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, local);
                mapped.Add(sub with { AnswerRect = pageRect });
            }
            return mapped;
        }

        // 2) AI 漏标了部分空（slots.Count > subs.Count）：先把已有 sub 匹配到最近横线，再把其余有字迹的空补上留痕。
        if (slots.Count > subs.Count)
        {
            var slotAssignment = new GradingSubMark?[slots.Count];
            var usedSlot = new bool[slots.Count];

            for (var i = 0; i < subs.Count; i++)
            {
                var sub = subs[i];
                var targetSlot = FindBestMatchingSlot(sub, i, slots, usedSlot);
                if (targetSlot < 0) continue;
                usedSlot[targetSlot] = true;

                if (sub.Verdict == GradingVerdict.Blank)
                {
                    slotAssignment[targetSlot] = sub with { AnswerRect = null };
                    continue;
                }

                var slot = slots[targetSlot];
                var local = sub.AnswerRect is { IsUsableSubMark: true } ai &&
                            RectsOverlapOrNear(ai.Clamp(), slot.CropLocalRect, pad: 0.12d)
                    ? ai.Clamp()
                    : slot.CropLocalRect;
                var pageRect = GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, local);
                slotAssignment[targetSlot] = sub with { AnswerRect = pageRect };
            }

            var resultList = new List<GradingSubMark>(slots.Count);
            for (var si = 0; si < slots.Count; si++)
            {
                if (slotAssignment[si] is { } assigned)
                {
                    resultList.Add(assigned);
                    continue;
                }

                var slot = slots[si];
                if (!slot.HasHandwriting)
                {
                    resultList.Add(new GradingSubMark($"({si + 1})", GradingVerdict.Blank, null));
                    continue;
                }

                var fillVerdict = parentVerdict switch
                {
                    GradingVerdict.Correct => GradingVerdict.Correct,
                    GradingVerdict.Incorrect => GradingVerdict.Incorrect,
                    GradingVerdict.Unreadable => GradingVerdict.Unreadable,
                    _ => GradingVerdict.Partial,
                };
                var pageRect = GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, slot.CropLocalRect);
                resultList.Add(new GradingSubMark($"({si + 1})", fillVerdict, pageRect));
            }
            return resultList;
        }

        // 3) subs 多于检测到的横线数：仍尽量为缺少坐标的非空项绑定最近的空位，其余保留原坐标。
        return MapSubsDefault(subs, questionRect, marginRatio)!;
    }

    private static int FindBestMatchingSlot(
        GradingSubMark sub, int subIndex, IReadOnlyList<DetectedBlankSlot> slots, bool[] usedSlot)
    {
        // 若 AI 给出了有效坐标，优先匹配中心距最近的未占横线。
        if (sub.AnswerRect is { IsUsableSubMark: true } ai)
        {
            var c = ai.Clamp();
            var cx = c.X + c.Width / 2d;
            var cy = c.Y + c.Height / 2d;
            var bestIdx = -1;
            var bestDist = double.MaxValue;
            for (var i = 0; i < slots.Count; i++)
            {
                if (usedSlot[i]) continue;
                var sr = slots[i].CropLocalRect;
                var dx = cx - (sr.X + sr.Width / 2d);
                var dy = cy - (sr.Y + sr.Height / 2d);
                var d = dx * dx + dy * dy;
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }
            if (bestIdx >= 0) return bestIdx;
        }

        // 其次按顺序取同下标或首个未占横线。
        if (subIndex < slots.Count && !usedSlot[subIndex]) return subIndex;
        for (var i = 0; i < slots.Count; i++)
            if (!usedSlot[i]) return i;
        return -1;
    }

    private static List<(int X0, int X1, int Y)> FindHorizontalUnderlines(byte[] luma, int w, int h, byte lineCutoff)
    {
        var minLen = Math.Max(14, (int)Math.Round(w * 0.12d));
        var maxGap = Math.Clamp(w / 55, 2, 5);
        var yStart = Math.Max(2, (int)Math.Round(h * 0.14d));
        var yEnd = Math.Min(h - 2, (int)Math.Round(h * 0.96d));

        var candidates = new List<(int X0, int X1, int Y)>();
        for (var y = yStart; y <= yEnd; y++)
        {
            var row = y * w;
            var prev = (y - 1) * w;
            var next = (y + 1) * w;

            var x = 0;
            while (x < w)
            {
                if (!IsLinePixel(luma, row, prev, next, x, lineCutoff))
                {
                    x++;
                    continue;
                }

                var start = x;
                var lastHit = x;
                var hits = 0;
                var gap = 0;
                while (x < w)
                {
                    if (IsLinePixel(luma, row, prev, next, x, lineCutoff))
                    {
                        hits++;
                        lastHit = x;
                        gap = 0;
                    }
                    else
                    {
                        gap++;
                        if (gap > maxGap) break;
                    }
                    x++;
                }

                var len = lastHit - start + 1;
                if (len >= minLen && hits / (double)len >= 0.72d)
                {
                    // 排除外框顶/底整幅黑框线（仅当紧贴裁图极边缘且跨度 > 94% 宽度时排除）。
                    var isEdgeBorder = len > w * 0.94d && (y < h * 0.18d || y > h * 0.94d);
                    if (!isEdgeBorder && IsThinRule(luma, w, h, start, lastHit, y, lineCutoff))
                        candidates.Add((start, lastHit + 1, y));
                }
            }
        }

        // 合并垂直相邻（1–3px 线宽）且水平高度重叠的同一条横线。
        var merged = new List<(int X0, int X1, int Y)>();
        foreach (var cand in candidates)
        {
            var foundIdx = -1;
            for (var i = 0; i < merged.Count; i++)
            {
                var m = merged[i];
                if (Math.Abs(m.Y - cand.Y) <= 3 &&
                    Math.Min(m.X1, cand.X1) - Math.Max(m.X0, cand.X0) >= Math.Min(m.X1 - m.X0, cand.X1 - cand.X0) * 0.55d)
                {
                    foundIdx = i;
                    break;
                }
            }
            if (foundIdx >= 0)
            {
                var m = merged[foundIdx];
                merged[foundIdx] = (Math.Min(m.X0, cand.X0), Math.Max(m.X1, cand.X1), Math.Max(m.Y, cand.Y));
            }
            else
            {
                merged.Add(cand);
            }
        }

        return merged;
    }

    private static bool IsLinePixel(byte[] luma, int row, int prev, int next, int x, byte cutoff) =>
        luma[row + x] < cutoff || luma[prev + x] < cutoff || luma[next + x] < cutoff;

    /// <summary>确认是细横线而不是一整块实心黑框/印刷黑条（线上下 3–4px 处不能全是实心黑）。</summary>
    private static bool IsThinRule(byte[] luma, int w, int h, int x0, int x1, int y, byte cutoff)
    {
        var span = Math.Max(1, x1 - x0 + 1);
        var aboveY = y - 4;
        var belowY = y + 4;
        var darkAbove = 0;
        var darkBelow = 0;
        if (aboveY >= 0)
        {
            var off = aboveY * w;
            for (var x = x0; x <= x1; x++)
                if (luma[off + x] < cutoff) darkAbove++;
        }
        if (belowY < h)
        {
            var off = belowY * w;
            for (var x = x0; x <= x1; x++)
                if (luma[off + x] < cutoff) darkBelow++;
        }
        return darkAbove / (double)span < 0.70d && darkBelow / (double)span < 0.70d;
    }

    private static IReadOnlyList<DetectedBlankSlot> CollapseSingleBlankSlots(
        IReadOnlyList<DetectedBlankSlot> slots, SKBitmap crop)
    {
        if (slots.Count <= 1) return slots;
        // 单空题若同一横线因扫描淡断被切成多段，按主行合并为 1 条完整横线并重算手写边界。
        var dominantY = slots.OrderByDescending(s => s.LineX1 - s.LineX0).First().LineY;
        var tol = Math.Max(6, (int)Math.Round(crop.Height * 0.14d));
        var sameRow = slots.Where(s => Math.Abs(s.LineY - dominantY) <= tol).ToList();
        var mergedX0 = sameRow.Min(s => s.LineX0);
        var mergedX1 = sameRow.Max(s => s.LineX1);
        var mergedY = sameRow.Max(s => s.LineY);

        var w = crop.Width;
        var h = crop.Height;
        var luma = GradingRegionLayoutSplitter.ExtractLuma(crop);
        var paper = EstimatePaperLuma(luma);
        var inkCutoff = (byte)Math.Clamp((int)Math.Round(paper * 0.80d), 75, 224);
        var bandTop = Math.Clamp(mergedY - Math.Clamp((int)Math.Round(h * 0.72d), 12, h), 0, Math.Max(0, mergedY - 4));
        var bandBot = Math.Clamp(mergedY - 2, bandTop + 1, h);
        var lineLen = Math.Max(1, mergedX1 - mergedX0);
        var padX = Math.Clamp((int)Math.Round(lineLen * 0.06d), 2, 10);
        var sx0 = Math.Clamp(mergedX0 - padX, 0, w - 1);
        var sx1 = Math.Clamp(mergedX1 + padX, sx0 + 1, w);

        var (hasInk, hx0, hy0, hx1, hy1) = MeasureHandwritingBox(luma, w, sx0, sx1, bandTop, bandBot, inkCutoff, lineLen);
        var rect = hasInk
            ? new NormalizedRect(hx0 / (double)w, hy0 / (double)h, Math.Max(2, hx1 - hx0) / (double)w, Math.Max(2, hy1 - hy0) / (double)h).Clamp()
            : sameRow.First().CropLocalRect;
        return [new DetectedBlankSlot(mergedX0, mergedX1, mergedY, hasInk, rect)];
    }

    private static (bool HasInk, int X0, int Y0, int X1, int Y1) MeasureHandwritingBox(
        byte[] luma, int w, int x0, int x1, int y0, int y1, byte inkCutoff, int lineLen)
    {
        var spanW = x1 - x0;
        if (spanW <= 0 || y1 <= y0) return (false, 0, 0, 0, 0);

        // 先按列统计墨点并过滤孤立 1px 扫纸噪点，避免行尾单个灰点把答案框拉偏到远处空白。
        var colCounts = new int[spanW];
        var total = 0;
        for (var y = y0; y < y1; y++)
        {
            var off = y * w;
            for (var x = 0; x < spanW; x++)
            {
                if (luma[off + x0 + x] < inkCutoff)
                {
                    colCounts[x]++;
                    total++;
                }
            }
        }

        var minPixels = Math.Max(8, Math.Min(28, (int)Math.Round(lineLen * 0.14d)));
        if (total < minPixels) return (false, 0, 0, 0, 0);

        // 有效列：本身 ≥2 墨点，或其左右 2px 内有 ≥2 墨点的邻列。
        var minX = int.MaxValue;
        var maxX = int.MinValue;
        for (var x = 0; x < spanW; x++)
        {
            if (colCounts[x] == 0) continue;
            var dense = colCounts[x] >= 2 ||
                        (x > 0 && colCounts[x - 1] >= 2) ||
                        (x + 1 < spanW && colCounts[x + 1] >= 2);
            if (!dense) continue;
            var gx = x0 + x;
            if (gx < minX) minX = gx;
            if (gx > maxX) maxX = gx;
        }

        if (minX > maxX || maxX - minX < 3) return (false, 0, 0, 0, 0);

        var minY = int.MaxValue;
        var maxY = int.MinValue;
        var filteredPixels = 0;
        for (var y = y0; y < y1; y++)
        {
            var off = y * w;
            for (var gx = minX; gx <= maxX; gx++)
            {
                if (luma[off + gx] >= inkCutoff) continue;
                filteredPixels++;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        if (filteredPixels < minPixels || maxY - minY < 3)
            return (false, 0, 0, 0, 0);

        return (true, minX, minY, maxX + 1, maxY + 1);
    }

    private static bool RectsOverlapOrNear(NormalizedRect a, NormalizedRect b, double pad) =>
        a.X <= b.X + b.Width + pad &&
        a.X + a.Width + pad >= b.X &&
        a.Y <= b.Y + b.Height + pad &&
        a.Y + a.Height + pad >= b.Y;

    private static byte EstimatePaperLuma(byte[] luma)
    {
        if (luma.Length == 0) return 255;
        Span<int> hist = stackalloc int[256];
        hist.Clear();
        for (var i = 0; i < luma.Length; i++) hist[luma[i]]++;
        var target = (int)(luma.Length * 0.90d);
        var sum = 0;
        for (var v = 0; v < 256; v++)
        {
            sum += hist[v];
            if (sum >= target) return (byte)Math.Max(120, v);
        }
        return 255;
    }

    private static NormalizedRect? MapTopDefault(GradingResult result, NormalizedRect questionRect, double marginRatio) =>
        result.Verdict == GradingVerdict.Blank || result.AnswerRect is not { IsUsableSubMark: true } ans
            ? null
            : GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, ans);

    private static IReadOnlyList<GradingSubMark>? MapSubsDefault(
        IReadOnlyList<GradingSubMark>? subs, NormalizedRect questionRect, double marginRatio)
    {
        if (subs is not { Count: > 0 }) return null;
        return subs
            .Select(sub => sub.Verdict == GradingVerdict.Blank || sub.AnswerRect is not { IsUsableSubMark: true } subAns
                ? sub with { AnswerRect = null }
                : sub with { AnswerRect = GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, subAns) })
            .ToArray();
    }
}
