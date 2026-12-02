using Homework.Core.Grading;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// 批改结果模型：JSON 解析、复核标记与人工批改工厂。全部使用合成数据，不联网、不落盘。
/// </summary>
public sealed class HomeworkGradingResultTests
{
    private static readonly NormalizedRect Rect = new(0.1d, 0.2d, 0.3d, 0.4d);

    [Fact]
    public void VerdictEnum_HasExpectedValues()
    {
        Assert.Equal(
            new[] { "Correct", "Incorrect", "Partial", "Blank", "Unreadable" },
            Enum.GetNames<GradingVerdict>());
    }

    [Fact]
    public void UnreadableFactory_SetsVerdictReasonAndReview()
    {
        var result = GradingResult.Unreadable("字迹看不清");

        Assert.Equal(GradingVerdict.Unreadable, result.Verdict);
        Assert.Equal("字迹看不清", result.Reason);
        Assert.True(result.NeedsManualReview);
        Assert.False(result.IsManual);
        Assert.Null(result.StudentAnswer);
    }

    [Fact]
    public void FromJson_MapsSnakeCaseFields()
    {
        const string json = """
            {"verdict":"partial","student_answer":"x=3","correct_answer":"x=4","model_solved_answer":"x=4","confidence":0.91,"reason":"漏写单位","needs_manual_review":true,"review_reason":"请复核单位"}
            """;

        var result = GradingResult.FromJson(json);

        Assert.Equal(GradingVerdict.Partial, result.Verdict);
        Assert.Equal("x=3", result.StudentAnswer);
        Assert.Equal("x=4", result.CorrectAnswer);
        Assert.Equal("x=4", result.ModelSolvedAnswer);
        Assert.Equal(0.91d, result.Confidence!.Value);
        Assert.Equal("漏写单位", result.Reason);
        Assert.True(result.NeedsManualReview);
        Assert.Equal("请复核单位", result.ReviewReason);
        Assert.False(result.IsManual);
        Assert.True(result.ShowScore);
    }

    [Fact]
    public void FromJson_StripsFencesAndTrailingText()
    {
        const string json = "模型说：\n```json\n{\"verdict\":\"correct\",\"student_answer\":\"42\"}\n```\n以上。";

        var result = GradingResult.FromJson(json);

        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.Equal("42", result.StudentAnswer);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("```json\n{\"verdict\":\"banana\"}\n```")]
    [InlineData("{\"verdict\":99}")]
    [InlineData("{}")]
    [InlineData("")]
    public void FromJson_MalformedInput_ReturnsUnreadableWithChineseReason(string json)
    {
        var result = GradingResult.FromJson(json);

        Assert.Equal(GradingVerdict.Unreadable, result.Verdict);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Contains("复核", result.Reason);
        Assert.True(result.NeedsManualReview);
    }

    [Theory]
    [InlineData("{\"verdict\":\"correct\",\"confidence\":\"高\"}")]
    [InlineData("{\"verdict\":true}")]
    [InlineData("[]")]
    public void FromJson_UnexpectedTypes_DoNotThrow(string json)
    {
        var result = GradingResult.FromJson(json);

        Assert.Equal(GradingVerdict.Unreadable, result.Verdict);
        Assert.Contains("复核", result.Reason);
    }

    [Fact]
    public void FromJson_WithNullOptionalFields_PreservesVerdict()
    {
        const string json = """
            {"verdict":"correct","student_answer":"x","review_reason":null,"needs_manual_review":false,"confidence":0.9}
            """;

        var result = GradingResult.FromJson(json);

        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.Equal("x", result.StudentAnswer);
        Assert.Null(result.ReviewReason);
        Assert.False(result.NeedsManualReview);
        Assert.Equal(0.9d, result.Confidence!.Value);
    }

    [Theory]
    [InlineData("{\"verdict\":\"correct\",\"confidence\":null}")]
    [InlineData("{\"verdict\":\"correct\",\"needs_manual_review\":null}")]
    [InlineData("{\"verdict\":\"correct\",\"student_answer\":null,\"correct_answer\":null,\"model_solved_answer\":null,\"reason\":null,\"review_reason\":null}")]
    public void FromJson_NullOptionalFields_AreTreatedAsNotProvided(string json)
    {
        var result = GradingResult.FromJson(json);

        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.Null(result.StudentAnswer);
        Assert.Null(result.CorrectAnswer);
        Assert.Null(result.ModelSolvedAnswer);
        Assert.Null(result.Confidence);
        Assert.Null(result.ReviewReason);
        Assert.False(result.NeedsManualReview);
    }

    [Fact]
    public void FromJson_NullVerdict_StillFallsBackToUnreadable()
    {
        var result = GradingResult.FromJson("{\"verdict\":null}");

        Assert.Equal(GradingVerdict.Unreadable, result.Verdict);
        Assert.Contains("复核", result.Reason);
        Assert.True(result.NeedsManualReview);
    }

    [Fact]
    public void FromJson_LowConfidence_ForcesManualReview()
    {
        var result = GradingResult.FromJson("{\"verdict\":\"correct\",\"confidence\":0.5}");

        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.True(result.NeedsManualReview);
    }

    [Fact]
    public void FromJson_UnreadableVerdict_ForcesManualReview()
    {
        var result = GradingResult.FromJson("{\"verdict\":\"unreadable\",\"confidence\":0.99}");

        Assert.True(result.NeedsManualReview);
    }

    [Fact]
    public void FromJson_UnreadableHandwritingInReviewReason_ForcesManualReview()
    {
        var result = GradingResult.FromJson(
            "{\"verdict\":\"correct\",\"confidence\":0.95,\"review_reason\":\"字迹潦草，无法辨认\"}");

        Assert.True(result.NeedsManualReview);
        Assert.Equal("字迹潦草，无法辨认", result.ReviewReason);
    }

    [Fact]
    public void UnstableAndNeedsManualReview_AreIndependent()
    {
        var both = GradingResult.FromJson(
            "{\"verdict\":\"correct\",\"confidence\":0.9,\"needs_manual_review\":true}") with { Unstable = true };
        Assert.True(both.Unstable);
        Assert.True(both.NeedsManualReview);

        var unstableOnly = GradingResult.FromJson("{\"verdict\":\"correct\",\"confidence\":0.9}")
            with { Unstable = true };
        Assert.True(unstableOnly.Unstable);
        Assert.False(unstableOnly.NeedsManualReview);
    }

    [Fact]
    public void RectAndScore_AreStoredAndCanBeSuppliedByCaller()
    {
        var result = GradingResult.FromJson("{\"verdict\":\"correct\"}") with { Rect = Rect, Score = 2.5d };

        Assert.Equal(Rect, result.Rect);
        Assert.Equal(2.5d, result.Score);
        Assert.Equal(GradingVerdict.Correct, result.Verdict);
    }

    [Fact]
    public void TeacherNote_IsSeparateFromModelReason()
    {
        var result = GradingResult.FromJson("{\"verdict\":\"incorrect\",\"reason\":\"单位写错\"}")
            with { TeacherNote = "步骤正确，结果错" };

        Assert.Equal("单位写错", result.Reason);
        Assert.Equal("步骤正确，结果错", result.TeacherNote);
    }

    [Fact]
    public void ModelSolvedAnswer_IsKeptEvenWhenStandardAnswerPresent()
    {
        var result = GradingResult.FromJson(
            "{\"verdict\":\"incorrect\",\"correct_answer\":\"5\",\"model_solved_answer\":\"6\"}");

        Assert.Equal("5", result.CorrectAnswer);
        Assert.Equal("6", result.ModelSolvedAnswer);
    }

    [Fact]
    public void ManualFactory_SetsManualFieldsAndShowScore()
    {
        var before = DateTimeOffset.UtcNow;

        var result = GradingResult.Manual(GradingVerdict.Partial, 3.5d, Rect, "步骤对但结果错", showScore: false);

        var after = DateTimeOffset.UtcNow;
        Assert.Equal(GradingVerdict.Partial, result.Verdict);
        Assert.Null(result.StudentAnswer);
        Assert.Null(result.CorrectAnswer);
        Assert.Null(result.ModelSolvedAnswer);
        Assert.Null(result.Confidence);
        Assert.Null(result.Reason);
        Assert.Equal("manual", result.Model);
        Assert.Equal(Rect, result.Rect);
        Assert.Equal(3.5d, result.Score);
        Assert.Equal("步骤对但结果错", result.TeacherNote);
        Assert.True(result.IsManual);
        Assert.False(result.ShowScore);
        Assert.InRange(result.GradedAt, before, after);
    }

    [Fact]
    public void ShowScore_DefaultsTrue_AndCanBeTurnedOff()
    {
        var ai = GradingResult.FromJson("{\"verdict\":\"correct\"}");
        Assert.True(ai.ShowScore);
        Assert.False((ai with { ShowScore = false }).ShowScore);

        var manual = GradingResult.Manual(GradingVerdict.Correct, 1d, Rect, null, showScore: true);
        Assert.True(manual.ShowScore);
    }
}
