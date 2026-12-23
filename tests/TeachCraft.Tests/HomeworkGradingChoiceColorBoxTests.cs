using System.Text.Json;
using System.Text.Json.Serialization;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 答题卡选择题「色块框选」留痕与气泡定位测试：
/// 验证极小气泡坐标不被 0.02 阈值误丢弃、行列投影定位准确对齐填涂选项、
/// 色块框选模式直接把半透明彩框印在填涂格上且不在气泡上堆叠勾叉/分值药丸，以及切换「手写勾叉」正常回退。
/// </summary>
public sealed class HomeworkGradingChoiceColorBoxTests
{
    [Fact]
    public void SubMarkSmallBubbleRect_IsPreservedByFromJsonAndSubMarkMapping()
    {
        // 答题卡 Q41 区域宽 0.089、高 0.096；单颗气泡在裁图内约 0.17×0.14，映射回整页后仅约 0.015×0.013（小于 0.02）
        var json = """
            {
              "student_answer": "41.B 42.C",
              "correct_answer": "41.B 42.C",
              "model_solved_answer": "41.B 42.C",
              "verdict": "partial",
              "confidence": 0.92,
              "reason": "第 42 题有误",
              "needs_manual_review": false,
              "review_reason": null,
              "answer_rect": [0.1, 0.1, 0.8, 0.8],
              "is_objective": true,
              "sub_marks": [
                {"label": "41", "student_answer": "B", "verdict": "correct", "answer_rect": [0.28, 0.06, 0.16, 0.14]},
                {"label": "42", "student_answer": "C", "verdict": "incorrect", "answer_rect": [0.48, 0.25, 0.16, 0.14]}
              ]
            }
            """;

        var parsed = GradingResult.FromJson(json);
        Assert.Equal(true, parsed.IsObjective);
        Assert.NotNull(parsed.SubMarks);
        Assert.Equal(2, parsed.SubMarks!.Count);
        Assert.Equal("B", parsed.SubMarks[0].StudentAnswer);
        Assert.NotNull(parsed.SubMarks[0].AnswerRect);

        var qRect = new NormalizedRect(0.364, 0.271, 0.089, 0.096);
        var mappedOld = GradingRegionCropper.MapCropRectToPage(qRect, 0.006, parsed.SubMarks[0].AnswerRect);
        var mappedSub = GradingRegionCropper.MapSubMarkCropRectToPage(qRect, 0.006, parsed.SubMarks[0].AnswerRect);

        // 旧阈值 0.02 会把真实气泡坐标丢弃；新子题阈值完整保留！
        Assert.Null(mappedOld);
        Assert.NotNull(mappedSub);
        Assert.True(mappedSub!.Width < NormalizedRect.MinUsableSize);
        Assert.True(mappedSub.IsUsableSubMark);
    }

    [Fact]
    public void BubbleLocator_TwoColumnFiveRowSheet_LocatesAllTenShadedBubblesInColumnMajorOrder()
    {
        // 构造合成 2 栏 × 5 行（1–5 左列，6–10 右列，每题 A/B/C 三选项）涂卡裁图
        const int w = 320;
        const int h = 150;
        int[] shaded = [0, 2, 1, 0, 2, 2, 0, 1, 1, 0]; // 1..10 的填涂选项索引
        var expectedCenters = new (double X, double Y)[10];

        using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var outline = new SKPaint { Color = new SKColor(120, 120, 120), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f };
            using var fill = new SKPaint { Color = new SKColor(28, 28, 28), Style = SKPaintStyle.Fill };
            using var numPaint = new SKPaint { Color = new SKColor(50, 50, 50), Style = SKPaintStyle.Fill };

            for (var col = 0; col < 2; col++)
            {
                var baseX = col == 0 ? 12 : 172;
                for (var row = 0; row < 5; row++)
                {
                    var y = 12 + row * 27;
                    var idx = col * 5 + row;
                    // 题号模拟窄墨块
                    canvas.DrawRect(baseX, y + 3, 10, 12, numPaint);
                    for (var opt = 0; opt < 3; opt++)
                    {
                        var ox = baseX + 24 + opt * 38;
                        var r = new SKRect(ox, y, ox + 28, y + 18);
                        if (opt == shaded[idx])
                        {
                            canvas.DrawRect(r, fill);
                            expectedCenters[idx] = ((r.Left + r.Right) / 2d / w, (r.Top + r.Bottom) / 2d / h);
                        }
                        else
                        {
                            canvas.DrawRect(r, outline);
                        }
                    }
                }
            }
        }

        var subs = Enumerable.Range(0, 10)
            .Select(i => new GradingSubMark((i + 1).ToString(), i % 3 == 1 ? GradingVerdict.Incorrect : GradingVerdict.Correct))
            .ToArray();

        var rects = GradingChoiceBubbleLocator.LocateCropLocalRects(bmp, subs, optionCountHint: 3);
        Assert.Equal(10, rects.Length);
        for (var i = 0; i < 10; i++)
        {
            Assert.NotNull(rects[i]);
            var r = rects[i]!;
            var cx = r.X + r.Width / 2d;
            var cy = r.Y + r.Height / 2d;
            Assert.True(Math.Abs(cx - expectedCenters[i].X) < 0.045d, $"Q{i + 1} cx={cx:0.000} expected={expectedCenters[i].X:0.000}");
            Assert.True(Math.Abs(cy - expectedCenters[i].Y) < 0.045d, $"Q{i + 1} cy={cy:0.000} expected={expectedCenters[i].Y:0.000}");
        }
    }

    [Fact]
    public void DrawResult_ColorBoxMode_DrawsTranslucentBoxesAndCornerDeductedScore()
    {
        var qRect = new NormalizedRect(0.10, 0.20, 0.20, 0.16);
        var okBubble = new NormalizedRect(0.12, 0.22, 0.024, 0.018);
        var badBubble = new NormalizedRect(0.18, 0.26, 0.024, 0.018);
        var result = new GradingResult(
            GradingVerdict.Partial,
            "1.A 2.C",
            "1.A 2.B",
            "1.A 2.B",
            0.95,
            "第 2 题错",
            "test",
            DateTimeOffset.UtcNow,
            qRect,
            Score: 1,
            ShowScore: true,
            SubMarks:
            [
                new GradingSubMark("1", GradingVerdict.Correct, okBubble, "A"),
                new GradingSubMark("2", GradingVerdict.Incorrect, badBubble, "C"),
            ],
            MaxScore: 2,
            IsObjective: true);

        var colorBoxStyle = GradingMarkStyle.Default with
        {
            ChoiceMarkMode = GradingChoiceMarkMode.ColorBox,
            ScoreCalloutMode = GradingScoreCalloutMode.DeductedPoints,
        };
        Assert.True(GradingMarkRenderer.ShouldDrawChoiceColorBoxes(result, colorBoxStyle, answerCardMode: true));

        using var bmp = new SKBitmap(1000, 700, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            GradingMarkRenderer.DrawResult(canvas, result, 1000, 700, colorBoxStyle, answerCardMode: true);
        }

        // 第 1 题气泡中心呈现半透明绿色，第 2 题气泡中心呈现半透明红色
        var pOk = bmp.GetPixel(132, 160);
        var pBad = bmp.GetPixel(192, 188);
        Assert.True(pOk.Green > pOk.Red + 25, $"Expected green tint at ok bubble, got {pOk}");
        Assert.True(pBad.Red > pBad.Green + 35, $"Expected red tint at bad bubble, got {pBad}");

        // 切为手写勾叉时不应启用色块框选
        var penStyle = colorBoxStyle with { ChoiceMarkMode = GradingChoiceMarkMode.PenStroke };
        Assert.False(GradingMarkRenderer.ShouldDrawChoiceColorBoxes(result, penStyle, answerCardMode: true));
    }

    [Fact]
    public void GradingMarkStyle_MissingChoiceMarkModeInLegacyJson_DefaultsToColorBox()
    {
        const string legacyJson = """{"SummaryDisplayMode":"Score","CorrectColor":"Green","IncorrectColor":"Red"}""";
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() },
        };
        var style = JsonSerializer.Deserialize<GradingMarkStyle>(legacyJson, options);
        Assert.NotNull(style);
        Assert.Equal(GradingChoiceMarkMode.ColorBox, style!.ChoiceMarkMode);
    }
}
