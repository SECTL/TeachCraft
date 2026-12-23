using System.Text.RegularExpressions;
using Homework.Core.Recognition;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// 答题卡集中选择题涂卡区纯本机定位器（SkiaSharp，零联网）：
/// 基于行列墨迹投影切出各题行与栏，再在每栏内对齐印刷选项格或最深填涂墨块，
/// 为每道小题返回精准紧贴原填涂框的整页归一化坐标，彻底消除模型省略坐标或微偏导致错位。
/// </summary>
public static class GradingChoiceBubbleLocator
{
    private static readonly Regex NumberedChoicePairPattern = new(
        @"(?:^|[\s,，;；])(\d{1,3})\s*[.、:：)\]]?\s*([A-Ga-g])(?=$|[\s,，;；])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex OptionRangePattern = new(
        @"[AＡ]\s*[-–—~～至到]\s*([C-Gc-gＣ-Ｇ])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>判断模板题目是否属于答题卡集中选择题涂卡块（含 ≥2 道编号单选答案或显式涂卡区说明）。</summary>
    public static bool LooksLikeChoiceBlock(GradingQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (CountNumberedChoiceAnswers(question.Answer) >= 2)
            return true;
        var text = $"{question.Label} {question.Rubric}";
        return text.Contains("涂卡区", StringComparison.Ordinal) ||
               text.Contains("集中涂卡", StringComparison.Ordinal);
    }

    /// <summary>判断批改结果本身是否像集中选择题涂卡块（供未显式传 workMode 的旧导出路径兜底）。</summary>
    public static bool LooksLikeChoiceResult(GradingResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.SubMarks is not { Count: >= 2 } subs) return false;
        if (CountNumberedChoiceAnswers(result.CorrectAnswer) >= 2) return true;
        var letterCount = subs.Count(s => ParseChoiceLetterIndex(s.StudentAnswer) is not null);
        return letterCount >= 2;
    }

    /// <summary>
    /// 在裁图 <paramref name="crop"/> 中为答题卡选择题 <paramref name="subMarks"/> 定位精准气泡框，
    /// 并映射到整页归一化坐标（非选择题或无法安全识别行列时安全回退为 <see cref="GradingRegionCropper.MapSubMarkCropRectToPage"/>）。
    /// </summary>
    public static IReadOnlyList<GradingSubMark> LocateAndMapSubMarks(
        SKBitmap crop,
        GradingQuestion question,
        double marginRatio,
        IReadOnlyList<GradingSubMark> subMarks)
    {
        ArgumentNullException.ThrowIfNull(crop);
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(subMarks);
        if (subMarks.Count < 2 || crop.Width < 32 || crop.Height < 20)
            return FallbackMap(question.Rect, marginRatio, subMarks);

        var optionCount = InferOptionCount(question, subMarks);
        var localized = LocateCropLocalRects(crop, subMarks, optionCount);
        var mapped = new List<GradingSubMark>(subMarks.Count);
        for (var i = 0; i < subMarks.Count; i++)
        {
            var sub = subMarks[i];
            if (sub.Verdict == GradingVerdict.Blank)
            {
                mapped.Add(sub with { AnswerRect = null });
                continue;
            }

            var candidateLocal = localized[i] ?? sub.AnswerRect;
            var pageRect = candidateLocal is { IsUsableSubMark: true } local
                ? GradingRegionCropper.MapSubMarkCropRectToPage(question.Rect, marginRatio, local)
                : null;
            mapped.Add(sub with { AnswerRect = pageRect });
        }
        return mapped;
    }

    /// <summary>在裁图内计算每个小题对应填涂气泡的局部归一化矩形（0..1）；失败项返回 null。</summary>
    public static NormalizedRect?[] LocateCropLocalRects(
        SKBitmap crop,
        IReadOnlyList<GradingSubMark> subMarks,
        int? optionCountHint = null)
    {
        ArgumentNullException.ThrowIfNull(crop);
        ArgumentNullException.ThrowIfNull(subMarks);

        var result = new NormalizedRect?[subMarks.Count];
        var w = crop.Width;
        var h = crop.Height;
        if (subMarks.Count < 2 || w < 32 || h < 20) return result;

        var luma = GradingRegionLayoutSplitter.ExtractLuma(crop);
        var paper = EstimatePaperLuma(luma);
        var darkCutoff = (byte)Math.Clamp((int)Math.Round(paper * 0.78d), 60, 220);

        var rowBands = DetectRowBands(luma, w, h, darkCutoff);
        int rows;
        int cols;
        if (rowBands.Count >= 2 && subMarks.Count % rowBands.Count == 0 && subMarks.Count / rowBands.Count <= 6)
        {
            rows = rowBands.Count;
            cols = subMarks.Count / rows;
        }
        else if (subMarks.Count % 5 == 0 && subMarks.Count / 5 <= 6)
        {
            rows = 5;
            cols = subMarks.Count / 5;
            rowBands = BuildUniformRowBands(luma, w, h, darkCutoff, rows);
        }
        else
        {
            return result;
        }

        if (rowBands.Count != rows || cols < 1) return result;

        var colBands = DetectColumnBands(luma, w, h, darkCutoff, cols);
        var effectiveOpts = optionCountHint is >= 2 and <= 10 ? optionCountHint.Value : (int?)null;

        // 判断小题顺序：中文答题卡通常按列优先（1..5 左列，6..10 右列），若题号严格横排递增则按行优先。
        var isRowMajor = DetectRowMajorOrder(subMarks, rows, cols);

        for (var ci = 0; ci < cols; ci++)
        {
            var (cx0, cx1) = colBands[ci];
            var cellW = cx1 - cx0;
            if (cellW < 12) continue;

            var colOptions = DetectColumnOptionIntervals(luma, w, cx0, cx1, rowBands, darkCutoff, effectiveOpts);

            for (var ri = 0; ri < rows; ri++)
            {
                var idx = isRowMajor ? ri * cols + ci : ci * rows + ri;
                if (idx < 0 || idx >= subMarks.Count) continue;

                var sub = subMarks[idx];
                if (sub.Verdict == GradingVerdict.Blank) continue;

                var (ry0, ry1) = rowBands[ri];
                var cellH = ry1 - ry0;
                if (cellH < 3) continue;

                var letterIdx = ParseChoiceLetterIndex(sub.StudentAnswer);
                (int X0, int X1)? chosenInterval = null;

                // 1) 如果模型给出了涂选字母且选项格数对齐，直接精确落在该字母对应印刷格上。
                if (letterIdx is int li && colOptions.Count > 0 && li < colOptions.Count &&
                    (effectiveOpts is null || colOptions.Count == effectiveOpts.Value))
                {
                    chosenInterval = colOptions[li];
                }
                // 2) 如果检测出了整齐的选项格列，则选当前行墨迹最深的一格（填涂项远深于空框）。
                else if (colOptions.Count >= 2 && (effectiveOpts is null || colOptions.Count >= Math.Min(effectiveOpts.Value, 2)))
                {
                    var pool = effectiveOpts is { } optN && colOptions.Count > optN
                        ? colOptions.Skip(colOptions.Count - optN).ToList()
                        : colOptions;
                    chosenInterval = PickDarkestInterval(luma, w, ry0, ry1, paper, pool);
                }

                // 3) 兜底：若印刷选项格未能切出独立白缝，则在跳过左侧题号前缀后按滑动墨迹窗口定位最深填涂处。
                if (chosenInterval is null)
                {
                    var skipX = Math.Max(4, (int)Math.Round(cellW * 0.12d));
                    var optN = effectiveOpts ?? 4;
                    var estBw = Math.Max(6, (int)Math.Round((cellW - skipX) * 0.80d / optN));
                    if (cx0 + skipX + estBw <= cx1)
                    {
                        var bestX = FindDarkestSlidingWindow(luma, w, cx0 + skipX, cx1, ry0, ry1, paper, estBw);
                        chosenInterval = (bestX, Math.Min(cx1, bestX + estBw));
                    }
                }

                if (chosenInterval is not { } picked) continue;
                var bx0 = Math.Clamp(picked.X0, 0, w - 1);
                var bx1 = Math.Clamp(picked.X1, bx0 + 1, w);
                var by0 = Math.Clamp(ry0, 0, h - 1);
                var by1 = Math.Clamp(ry1, by0 + 1, h);

                var local = new NormalizedRect(
                    bx0 / (double)w,
                    by0 / (double)h,
                    (bx1 - bx0) / (double)w,
                    (by1 - by0) / (double)h).Clamp();
                if (local.IsUsableSubMark)
                    result[idx] = local;
            }
        }

        return result;
    }

    /// <summary>按 (questionRect, marginRatio) 做基础映射，不改动已有坐标。</summary>
    private static IReadOnlyList<GradingSubMark> FallbackMap(
        NormalizedRect questionRect, double marginRatio, IReadOnlyList<GradingSubMark> subMarks)
    {
        return subMarks
            .Select(sub => sub.Verdict == GradingVerdict.Blank || sub.AnswerRect is not { IsUsableSubMark: true } subAns
                ? sub with { AnswerRect = null }
                : sub with { AnswerRect = GradingRegionCropper.MapSubMarkCropRectToPage(questionRect, marginRatio, subAns) })
            .ToArray();
    }

    private static int? InferOptionCount(GradingQuestion question, IReadOnlyList<GradingSubMark> subMarks)
    {
        var maxIdx = -1;
        if (!string.IsNullOrWhiteSpace(question.Answer))
        {
            foreach (Match m in NumberedChoicePairPattern.Matches(question.Answer))
            {
                var li = ParseChoiceLetterIndex(m.Groups[2].Value);
                if (li is int idx && idx > maxIdx) maxIdx = idx;
            }
        }

        foreach (var sub in subMarks)
        {
            var li = ParseChoiceLetterIndex(sub.StudentAnswer);
            if (li is int idx && idx > maxIdx) maxIdx = idx;
        }

        var meta = $"{question.Label} {question.Rubric}";
        var rangeMatch = OptionRangePattern.Match(meta);
        if (rangeMatch.Success)
        {
            var endChar = rangeMatch.Groups[1].Value[0];
            var normalized = endChar >= 'Ａ' && endChar <= 'Ｇ' ? (char)(endChar - 'Ａ' + 'A') : char.ToUpperInvariant(endChar);
            var endIdx = normalized - 'A';
            if (endIdx > maxIdx) maxIdx = endIdx;
        }

        if (maxIdx < 0) return null;
        // 答案中出现 D 时至少是 4 选；若最大仅 A/B 仍默认至少 3 选（避免误判）。
        return Math.Clamp(maxIdx + 1, 3, 7);
    }

    private static int CountNumberedChoiceAnswers(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return 0;
        return NumberedChoicePairPattern.Matches(answer).Count;
    }

    internal static int? ParseChoiceLetterIndex(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.Length != 1) return null;
        var c = s[0];
        if (c is >= 'Ａ' and <= 'Ｇ') c = (char)(c - 'Ａ' + 'A');
        if (c is >= 'ａ' and <= 'ｇ') c = (char)(c - 'ａ' + 'A');
        c = char.ToUpperInvariant(c);
        return c is >= 'A' and <= 'G' ? c - 'A' : null;
    }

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

    private static List<(int Y0, int Y1)> DetectRowBands(byte[] luma, int w, int h, byte darkCutoff)
    {
        var rowCounts = new int[h];
        var maxCount = 0;
        for (var y = 0; y < h; y++)
        {
            var off = y * w;
            var cnt = 0;
            for (var x = 0; x < w; x++)
                if (luma[off + x] < darkCutoff) cnt++;
            rowCounts[y] = cnt;
            if (cnt > maxCount) maxCount = cnt;
        }

        if (maxCount < 4) return [];
        var thresh = Math.Max(2, (int)Math.Round(maxCount * 0.18d));
        var minBandH = Math.Max(4, (int)Math.Round(h * 0.04d));

        var bands = new List<(int Y0, int Y1)>();
        var inBand = false;
        var start = 0;
        for (var y = 0; y < h; y++)
        {
            if (rowCounts[y] >= thresh)
            {
                if (!inBand)
                {
                    start = y;
                    inBand = true;
                }
            }
            else if (inBand)
            {
                if (y - start >= minBandH)
                    bands.Add((start, y));
                inBand = false;
            }
        }
        if (inBand && h - start >= minBandH)
            bands.Add((start, h));
        return bands;
    }

    private static List<(int Y0, int Y1)> BuildUniformRowBands(byte[] luma, int w, int h, byte darkCutoff, int rows)
    {
        var minDark = Math.Max(2, (int)Math.Round(w * 0.03d));
        var yTop = 0;
        while (yTop < h - 1 && CountDarkRow(luma, w, yTop, darkCutoff) < minDark) yTop++;
        var yBot = h - 1;
        while (yBot > yTop && CountDarkRow(luma, w, yBot, darkCutoff) < minDark) yBot--;
        if (yBot - yTop < rows * 3)
        {
            yTop = 0;
            yBot = h - 1;
        }

        var list = new List<(int, int)>(rows);
        var span = yBot - yTop + 1;
        for (var r = 0; r < rows; r++)
        {
            var r0 = yTop + (int)Math.Round(span * (r / (double)rows));
            var r1 = yTop + (int)Math.Round(span * ((r + 1) / (double)rows));
            list.Add((r0, Math.Max(r0 + 1, r1)));
        }
        return list;
    }

    private static List<(int X0, int X1)> DetectColumnBands(byte[] luma, int w, int h, byte darkCutoff, int cols)
    {
        if (cols <= 1) return [(0, w)];

        var colCounts = new int[w];
        for (var x = 0; x < w; x++)
        {
            var cnt = 0;
            for (var y = 0; y < h; y++)
                if (luma[y * w + x] < darkCutoff) cnt++;
            colCounts[x] = cnt;
        }

        var splits = new int[cols + 1];
        splits[0] = 0;
        splits[cols] = w;
        var windowRadius = Math.Max(4, (int)Math.Round(w * 0.10d / cols));

        for (var k = 1; k < cols; k++)
        {
            var expected = (int)Math.Round(w * (k / (double)cols));
            var lo = Math.Clamp(expected - windowRadius, splits[k - 1] + 4, w - 4);
            var hi = Math.Clamp(expected + windowRadius, lo, w - 4);
            var bestX = expected;
            var bestVal = int.MaxValue;
            for (var x = lo; x <= hi; x++)
            {
                if (colCounts[x] < bestVal)
                {
                    bestVal = colCounts[x];
                    bestX = x;
                }
            }
            splits[k] = bestX;
        }

        var bands = new List<(int, int)>(cols);
        for (var k = 0; k < cols; k++)
            bands.Add((splits[k], splits[k + 1]));
        return bands;
    }

    /// <summary>
    /// 在单栏内沿所有行带做垂直投影，切出对齐的印刷选项方格 [A] [B] [C] ... 的左右边界；
    /// 自动过滤最左侧的题号前缀（仅保留右侧的 optionCount 个选项格）。
    /// </summary>
    private static List<(int X0, int X1)> DetectColumnOptionIntervals(
        byte[] luma, int w, int cx0, int cx1, IReadOnlyList<(int Y0, int Y1)> rowBands, byte darkCutoff, int? optionCount)
    {
        var cw = cx1 - cx0;
        var counts = new int[cw];
        var maxCount = 0;
        var totalBandH = 0;
        foreach (var (ry0, ry1) in rowBands)
            totalBandH += Math.Max(0, ry1 - ry0);
        if (totalBandH < 4) return [];

        for (var x = 0; x < cw; x++)
        {
            var gx = cx0 + x;
            var cnt = 0;
            foreach (var (ry0, ry1) in rowBands)
            {
                for (var y = ry0; y < ry1; y++)
                    if (luma[y * w + gx] < darkCutoff) cnt++;
            }
            counts[x] = cnt;
            if (cnt > maxCount) maxCount = cnt;
        }

        if (maxCount < 2) return [];
        var thresh = Math.Max(3, (int)Math.Round(totalBandH * 0.25d));
        var minOptW = Math.Max(4, (int)Math.Round(cw * 0.045d));

        var raw = new List<(int X0, int X1)>();
        var inRun = false;
        var start = 0;
        for (var x = 0; x < cw; x++)
        {
            if (counts[x] >= thresh)
            {
                if (!inRun)
                {
                    start = x;
                    inRun = true;
                }
            }
            else if (inRun)
            {
                if (x - start >= minOptW)
                    raw.Add((cx0 + start, cx0 + x));
                inRun = false;
            }
        }
        if (inRun && cw - start >= minOptW)
            raw.Add((cx0 + start, cx1));

        if (raw.Count == 0) return [];

        // 用中位数单格宽度拆分因 1px 扫描粘连而被并在一起的双格/三格，并裁掉首格左侧粘连的题号细边。
        var sortedWidths = raw.Select(r => r.X1 - r.X0).OrderBy(v => v).ToArray();
        var unitW = Math.Max(4, sortedWidths[sortedWidths.Length / 2]);
        var normalized = new List<(int X0, int X1)>(raw.Count + 2);
        for (var i = 0; i < raw.Count; i++)
        {
            var seg = raw[i];
            var segW = seg.X1 - seg.X0;
            if (segW >= unitW * 1.65d)
            {
                var pieces = Math.Max(2, (int)Math.Round(segW / (double)unitW));
                for (var p = 0; p < pieces; p++)
                {
                    var px0 = seg.X0 + (int)Math.Round(segW * (p / (double)pieces));
                    var px1 = seg.X0 + (int)Math.Round(segW * ((p + 1) / (double)pieces));
                    if (px1 > px0) normalized.Add((px0, px1));
                }
            }
            else if (i == 0 && segW > unitW * 1.15d && segW < unitW * 1.65d)
            {
                // 首格若略宽于单格中位数，通常是右侧题号与 A 格粘连，仅保留右侧单格宽度。
                normalized.Add((seg.X1 - unitW, seg.X1));
            }
            else
            {
                normalized.Add(seg);
            }
        }

        // 过滤明显属于题号前缀（通常宽度窄于选项格均值）的左侧段，并仅保留右侧 optionCount 个选项格。
        if (optionCount is { } n && normalized.Count > n)
        {
            return normalized.Skip(normalized.Count - n).ToList();
        }
        if (normalized.Count >= 3 && (normalized[0].X1 - normalized[0].X0) < unitW * 0.72d)
            normalized.RemoveAt(0);
        return normalized;
    }

    private static (int X0, int X1) PickDarkestInterval(
        byte[] luma, int w, int ry0, int ry1, byte paper, IReadOnlyList<(int X0, int X1)> intervals)
    {
        var best = intervals[0];
        var bestInk = -1d;
        foreach (var interval in intervals)
        {
            var ink = MeasureAverageInk(luma, w, interval.X0, interval.X1, ry0, ry1, paper);
            if (ink > bestInk)
            {
                bestInk = ink;
                best = interval;
            }
        }
        return best;
    }

    private static int FindDarkestSlidingWindow(
        byte[] luma, int w, int xStart, int xEnd, int ry0, int ry1, byte paper, int windowW)
    {
        var bestX = xStart;
        var bestInk = -1d;
        var limit = Math.Max(xStart, xEnd - windowW);
        for (var x = xStart; x <= limit; x++)
        {
            var ink = MeasureAverageInk(luma, w, x, x + windowW, ry0, ry1, paper);
            if (ink > bestInk)
            {
                bestInk = ink;
                bestX = x;
            }
        }
        return bestX;
    }

    private static double MeasureAverageInk(byte[] luma, int w, int x0, int x1, int y0, int y1, byte paper)
    {
        var cw = x1 - x0;
        var ch = y1 - y0;
        if (cw <= 0 || ch <= 0 || paper == 0) return 0d;

        var sum = 0d;
        for (var y = y0; y < y1; y++)
        {
            var row = y * w;
            for (var x = x0; x < x1; x++)
            {
                var v = luma[row + x];
                if (v < paper)
                    sum += (paper - v) / (double)paper;
            }
        }
        return sum / (cw * ch);
    }

    private static bool DetectRowMajorOrder(IReadOnlyList<GradingSubMark> subMarks, int rows, int cols)
    {
        if (cols <= 1 || subMarks.Count < rows + 1) return false;
        // 若所有标签都是纯数字（如 1..10），中文涂卡区默认列优先（1–5 左列、6–10 右列）。
        // 仅当明确给出坐标且第 0、1 项横向间距显著大于纵向间距时判定为行优先。
        var a = subMarks[0].AnswerRect;
        var b = subMarks[1].AnswerRect;
        if (a is { IsUsableSubMark: true } r0 && b is { IsUsableSubMark: true } r1)
        {
            var dx = Math.Abs((r1.X + r1.Width / 2d) - (r0.X + r0.Width / 2d));
            var dy = Math.Abs((r1.Y + r1.Height / 2d) - (r0.Y + r0.Height / 2d));
            if (dx > dy * 1.8d && dx > 0.18d)
                return true;
        }
        return false;
    }

    private static int CountDarkRow(byte[] luma, int w, int y, byte darkCutoff)
    {
        var off = y * w;
        var cnt = 0;
        for (var x = 0; x < w; x++)
            if (luma[off + x] < darkCutoff) cnt++;
        return cnt;
    }
}
