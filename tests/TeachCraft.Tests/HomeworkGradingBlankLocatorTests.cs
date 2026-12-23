using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 填空题 / 简答横线题精准定位与逐空补全测试：
/// 验证短单词坐标不被 0.02 阈值丢弃、AI 遗漏/漂移坐标自动吸合到横线上方手写答案、
/// 多空填空题确保「每个非空白填空都有留痕且空白空不画多余标记」、以及紧凑单行填空格自动收小笔锋不串行。
/// </summary>
public sealed class HomeworkGradingBlankLocatorTests
{
    [Fact]
    public void CompactSingleBlankShortWord_PreservesSmallAnswerRectAndSnapsWhenDrifted()
    {
        // 模拟答题卡 Q72（0.078 × 0.030），左侧题号 "72."，下方横线，中间写短词 "to"
        const int cw = 160;
        const int ch = 60;
        using var crop = new SKBitmap(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(crop))
        {
            c.Clear(SKColors.White);
            using var pen = new SKPaint { Color = new SKColor(40, 40, 40), StrokeWidth = 2f, Style = SKPaintStyle.Stroke };
            using var ink = new SKPaint { Color = new SKColor(24, 28, 36), Style = SKPaintStyle.Fill };
            // 印刷题号区（左侧）
            c.DrawRect(8, 28, 18, 16, ink);
            // 填空横线
            c.DrawLine(34, 48, 146, 48, pen);
            // 手写短词 "to" 写在横线偏左 (x=46..78, y=24..43)
            c.DrawRect(46, 24, 32, 18, ink);
        }

        var qRect = new NormalizedRect(0.130, 0.772, 0.078, 0.030);
        var question = new GradingQuestion("72", "五、短文填空（72）：What belongs (72) ______ our nation", qRect, "to", 1.5);

        // 情形 1：AI 返回了紧贴短词的极小坐标（映射到整页宽/高均 < 0.02），绝不能被丢弃
        var accurateJson = """
            {
              "student_answer": "to",
              "correct_answer": "to",
              "model_solved_answer": "to",
              "verdict": "correct",
              "confidence": 0.96,
              "reason": "正确",
              "needs_manual_review": false,
              "review_reason": null,
              "answer_rect": [0.28, 0.38, 0.22, 0.34],
              "sub_marks": []
            }
            """;
        var parsed = GradingResult.FromJson(accurateJson);
        Assert.NotNull(parsed.AnswerRect);

        var mappedAccurate = BatchWorkspaceViewModel.WithMappedAnswerRect(parsed, qRect, 0.006, crop, question, answerCardMode: true);
        Assert.NotNull(mappedAccurate.AnswerRect);
        Assert.True(mappedAccurate.AnswerRect!.Height < NormalizedRect.MinUsableSize);
        Assert.True(mappedAccurate.AnswerRect.IsUsableSubMark);

        // 情形 2：AI 忘了给 answer_rect（null）或标偏到了最右侧空处，自动吸合到真实手写 "to" 上方
        var drifted = parsed with { AnswerRect = new NormalizedRect(0.88, 0.02, 0.10, 0.15) };
        var mappedSnapped = BatchWorkspaceViewModel.WithMappedAnswerRect(drifted, qRect, 0.006, crop, question, answerCardMode: true);
        Assert.NotNull(mappedSnapped.AnswerRect);
        // 手写 "to" 中心大约在裁图 x ≈ 62/160 = 0.3875 → 整页应落在 qRect 左半偏中处
        var expectedPageX = (qRect.X - 0.006) + (62d / cw) * (qRect.Width + 0.012);
        var actualCenterX = mappedSnapped.AnswerRect!.X + mappedSnapped.AnswerRect.Width / 2d;
        Assert.True(Math.Abs(actualCenterX - expectedPageX) < 0.012d, $"actual={actualCenterX:0.000}, expected={expectedPageX:0.000}");
    }

    [Fact]
    public void MultiBlankFillIn_WhenAiForgetsSubMarks_SynthesizesMarksForFilledBlanksAndSkipsEmptyBlank()
    {
        // 一行 3 个填空横线：第 1 空有手写，第 2 空完全空白，第 3 空有手写
        const int cw = 600;
        const int ch = 80;
        using var crop = new SKBitmap(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(crop))
        {
            c.Clear(SKColors.White);
            using var line = new SKPaint { Color = new SKColor(45, 45, 45), StrokeWidth = 2f, Style = SKPaintStyle.Stroke };
            using var ink = new SKPaint { Color = new SKColor(22, 26, 34), Style = SKPaintStyle.Fill };

            // 3 条横线
            c.DrawLine(30, 62, 180, 62, line);
            c.DrawLine(225, 62, 375, 62, line);
            c.DrawLine(420, 62, 570, 62, line);

            // 仅在第 1 空和第 3 空上方画手写字迹，第 2 空留白
            c.DrawRect(65, 34, 64, 22, ink);
            c.DrawRect(455, 34, 68, 22, ink);
        }

        var slots = GradingBlankAnswerLocator.DetectBlankSlots(crop);
        Assert.Equal(3, slots.Count);
        Assert.True(slots[0].HasHandwriting);
        Assert.False(slots[1].HasHandwriting);
        Assert.True(slots[2].HasHandwriting);

        var qRect = new NormalizedRect(0.08, 0.30, 0.80, 0.08);
        var question = new GradingQuestion("12", "12. 速度为____m/s，路程为____m，时间为____s", qRect, "4；12；3", 3d);

        // AI 未输出 sub_marks（只给了整题 verdict=Correct），本机定位器应补出 2 个非空白空精准坐标 + 1 个空白占位
        var aiResult = new GradingResult(
            GradingVerdict.Correct, "4; ; 3", "4；12；3", "4；12；3", 0.9, null, "ai", DateTimeOffset.UtcNow,
            qRect, 3d, AnswerRect: null, SubMarks: null);

        var mapped = BatchWorkspaceViewModel.WithMappedAnswerRect(aiResult, qRect, 0.006, crop, question, answerCardMode: false);
        Assert.NotNull(mapped.SubMarks);
        Assert.Equal(3, mapped.SubMarks!.Count);
        Assert.Equal(GradingVerdict.Correct, mapped.SubMarks[0].Verdict);
        Assert.NotNull(mapped.SubMarks[0].AnswerRect);
        Assert.Equal(GradingVerdict.Blank, mapped.SubMarks[1].Verdict);
        Assert.Null(mapped.SubMarks[1].AnswerRect);
        Assert.Equal(GradingVerdict.Correct, mapped.SubMarks[2].Verdict);
        Assert.NotNull(mapped.SubMarks[2].AnswerRect);

        // 渲染验证：第 1、3 空各自画出绿色对勾，中间空白第 2 空不画任何多余标记
        using var page = new SKBitmap(1000, 1000, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(page))
        {
            canvas.Clear(SKColors.White);
            GradingMarkRenderer.DrawResult(canvas, mapped, 1000, 1000, GradingMarkStyle.Default);
        }

        Assert.True(HasGreenInRect(page, 130, 300, 290, 380), "第 1 空应有绿色对勾");
        Assert.False(HasNonWhiteInRect(page, 400, 315, 560, 370), "第 2 空为空白，不应画多余标记");
        Assert.True(HasGreenInRect(page, 650, 300, 840, 380), "第 3 空应有绿色对勾");
    }

    [Fact]
    public void MultiBlankFillIn_WhenAiMissesOneFilledSubMark_BackfillsMissingBlankMark()
    {
        const int cw = 600;
        const int ch = 80;
        using var crop = new SKBitmap(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(crop))
        {
            c.Clear(SKColors.White);
            using var line = new SKPaint { Color = new SKColor(45, 45, 45), StrokeWidth = 2f, Style = SKPaintStyle.Stroke };
            using var ink = new SKPaint { Color = new SKColor(22, 26, 34), Style = SKPaintStyle.Fill };
            c.DrawLine(30, 62, 180, 62, line);
            c.DrawLine(225, 62, 375, 62, line);
            c.DrawLine(420, 62, 570, 62, line);
            // 3 个空全部有作答
            c.DrawRect(65, 34, 60, 22, ink);
            c.DrawRect(260, 34, 60, 22, ink);
            c.DrawRect(455, 34, 60, 22, ink);
        }

        var qRect = new NormalizedRect(0.08, 0.30, 0.80, 0.08);
        var question = new GradingQuestion("13", "13. ____，____，____", qRect, "A；B；C", 3d);

        // AI 只返回了前 2 空的 sub_marks，漏掉了第 3 空
        var aiResult = new GradingResult(
            GradingVerdict.Partial, "A; X; C", "A；B；C", "A；B；C", 0.9, "第 2 空错", "ai", DateTimeOffset.UtcNow,
            qRect, 2d, SubMarks:
            [
                new GradingSubMark("(1)", GradingVerdict.Correct, new NormalizedRect(0.10, 0.40, 0.12, 0.30)),
                new GradingSubMark("(2)", GradingVerdict.Incorrect, new NormalizedRect(0.43, 0.40, 0.12, 0.30)),
            ]);

        var mapped = BatchWorkspaceViewModel.WithMappedAnswerRect(aiResult, qRect, 0.006, crop, question, answerCardMode: false);
        Assert.NotNull(mapped.SubMarks);
        Assert.Equal(3, mapped.SubMarks!.Count);
        Assert.All(mapped.SubMarks, s => Assert.NotNull(s.AnswerRect));
        Assert.Equal(GradingVerdict.Correct, mapped.SubMarks[0].Verdict);
        Assert.Equal(GradingVerdict.Incorrect, mapped.SubMarks[1].Verdict);
        Assert.Equal(GradingVerdict.Partial, mapped.SubMarks[2].Verdict);
        Assert.True(mapped.SubMarks[0].AnswerRect!.X < mapped.SubMarks[1].AnswerRect!.X);
        Assert.True(mapped.SubMarks[1].AnswerRect!.X < mapped.SubMarks[2].AnswerRect!.X);
    }

    [Fact]
    public void SingleBlankWithBrokenScannedUnderline_NeverDuplicatesSubMarks()
    {
        // 单空题的横线中间有 10px 扫描淡断，绝不能误拆成两个勾叉
        const int cw = 180;
        const int ch = 60;
        using var crop = new SKBitmap(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(crop))
        {
            c.Clear(SKColors.White);
            using var line = new SKPaint { Color = new SKColor(45, 45, 45), StrokeWidth = 2f, Style = SKPaintStyle.Stroke };
            using var ink = new SKPaint { Color = new SKColor(22, 26, 34), Style = SKPaintStyle.Fill };
            c.DrawLine(30, 48, 86, 48, line);
            c.DrawLine(98, 48, 162, 48, line);
            c.DrawRect(48, 22, 72, 20, ink);
        }

        var qRect = new NormalizedRect(0.048, 0.684, 0.078, 0.032);
        var question = new GradingQuestion("21", "一、D 听填信息（21）：The classes are lively and (21) ______", qRect, "relaxing", 1d);
        var aiResult = new GradingResult(
            GradingVerdict.Correct, "relaxing", "relaxing", "relaxing", 0.95, null, "ai", DateTimeOffset.UtcNow,
            qRect, 1d, AnswerRect: null, SubMarks: null);

        var mapped = BatchWorkspaceViewModel.WithMappedAnswerRect(aiResult, qRect, 0.006, crop, question, answerCardMode: true);
        Assert.Null(mapped.SubMarks);
        Assert.NotNull(mapped.AnswerRect);
    }

    private static bool HasGreenInRect(SKBitmap bmp, int x0, int y0, int x1, int y1)
    {
        for (var y = Math.Max(0, y0); y <= Math.Min(bmp.Height - 1, y1); y++)
        for (var x = Math.Max(0, x0); x <= Math.Min(bmp.Width - 1, x1); x++)
        {
            var p = bmp.GetPixel(x, y);
            if (p.Green > 110 && p.Green > p.Red + 25) return true;
        }
        return false;
    }

    private static bool HasNonWhiteInRect(SKBitmap bmp, int x0, int y0, int x1, int y1)
    {
        for (var y = Math.Max(0, y0); y <= Math.Min(bmp.Height - 1, y1); y++)
        for (var x = Math.Max(0, x0); x <= Math.Min(bmp.Width - 1, x1); x++)
        {
            if (bmp.GetPixel(x, y) != SKColors.White) return true;
        }
        return false;
    }
}
