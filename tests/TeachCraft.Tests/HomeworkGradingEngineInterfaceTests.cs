using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 批改引擎接口契约：签名含答案来源、选项脱敏、常量与 Noop 引擎的取消语义。
/// 全部使用合成数据，不联网、不落盘。
/// </summary>
public sealed class HomeworkGradingEngineInterfaceTests
{
    private static readonly NormalizedRect Rect = new(0.1d, 0.2d, 0.3d, 0.4d);

    private static GradingQuestion Question => new("15.2", "求 x", Rect, "x=3", 5d);

    [Fact]
    public void Interface_SignatureIncludesAnswerSource()
    {
        var method = typeof(IGradingEngine).GetMethod(nameof(IGradingEngine.GradeAsync));

        Assert.NotNull(method);
        var parameters = method!.GetParameters();
        Assert.Equal(4, parameters.Length);
        Assert.Equal("crop", parameters[0].Name);
        Assert.Equal("question", parameters[1].Name);
        Assert.Equal("source", parameters[2].Name);
        Assert.Equal("token", parameters[3].Name);
        Assert.Equal(typeof(SKBitmap), parameters[0].ParameterType);
        Assert.Equal(typeof(GradingQuestion), parameters[1].ParameterType);
        Assert.Equal(typeof(GradingAnswerSource), parameters[2].ParameterType);
        Assert.Equal(typeof(CancellationToken), parameters[3].ParameterType);
        Assert.Equal(typeof(Task<GradingResult>), method.ReturnType);
    }

    [Fact]
    public async Task NoopEngine_ReturnsUnreadableWithDisabledReason()
    {
        using var crop = new SKBitmap(8, 8);
        IGradingEngine engine = new NoopGradingEngine();

        var result = await engine.GradeAsync(
            crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(GradingVerdict.Unreadable, result.Verdict);
        Assert.Contains("未启用", result.Reason);
        Assert.True(result.NeedsManualReview);
    }

    [Fact]
    public async Task NoopEngine_CanceledToken_ThrowsOperationCanceledException()
    {
        using var crop = new SKBitmap(8, 8);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        IGradingEngine engine = new NoopGradingEngine();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => engine.GradeAsync(crop, Question, GradingAnswerSource.AiSolved, cts.Token));
    }

    [Fact]
    public void Options_ToString_MasksApiKey()
    {
        const string rawKey = "sk-abcdefghijklmnopqrstuvwxyz0123456789";
        var options = new GradingEngineOptions(
            "https://example.invalid/v1", "vision-test", rawKey, 1600, 30, 0.2d);

        var text = options.ToString();

        Assert.DoesNotContain(rawKey, text);
        Assert.Contains("sk-***", text);
    }

    [Fact]
    public void Options_ToStringMasking_DoesNotAffectRecordEquality()
    {
        var a = new GradingEngineOptions(
            "https://example.invalid/v1", "vision-test", "sk-secret-a", 1600, 30, 0.2d);
        var b = new GradingEngineOptions(
            "https://example.invalid/v1", "vision-test", "sk-secret-a", 1600, 30, 0.2d);
        var c = a with { ApiKey = "sk-secret-b" };

        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.NotEqual(a, c);
        Assert.Equal("sk-secret-a", a.ApiKey);
    }

    [Fact]
    public void GradingOptions_PdfDpi_MatchesFillInRecognitionDpi()
    {
        Assert.Equal(200, GradingOptions.PdfDpi);
        Assert.Equal(FillInOptions.PdfRecognitionDpi, GradingOptions.PdfDpi);
    }
}
