using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

public sealed class HomeworkGradingTemplateTests
{
    private static GradingQuestion Q(string id, string? answer = "A", double width = 0.2, double score = 5) =>
        new(id, "题" + id, new NormalizedRect(0.1, 0.1, width, 0.1), answer, score);

    private static GradingTemplate T(
        GradingAnswerSource source,
        GradingAnswerSheetForm form,
        GradingScoreMode mode,
        params GradingQuestion[] questions) =>
        new(Guid.NewGuid(), "示例模板", 2480, 3508, source, form, mode, questions);

    [Fact]
    public void JsonRoundTrip_PreservesAllFieldsIncludingSubQuestions()
    {
        var id = Guid.NewGuid();
        var template = new GradingTemplate(
            id, "数学作业", 2480, 3508,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Points,
            new[]
            {
                new GradingQuestion("15", "第15题", new NormalizedRect(0.1, 0.2, 0.3, 0.08), "A", 5),
                new GradingQuestion("15.2", "第15题第2小问", new NormalizedRect(0.5, 0.2, 0.25, 0.08), "B", 3),
            });

        var json = GradingTemplate.ToJson(template);
        var back = GradingTemplate.FromJson(json);

        Assert.Equal(id, back.Id);
        Assert.Equal("数学作业", back.Name);
        Assert.Equal(2480, back.PageWidth);
        Assert.Equal(3508, back.PageHeight);
        Assert.Equal(GradingAnswerSource.TeacherAnswerSheet, back.AnswerSource);
        Assert.Equal(GradingAnswerSheetForm.SeparateDocument, back.AnswerSheetForm);
        Assert.Equal(GradingScoreMode.Points, back.ScoreMode);
        Assert.Equal(2, back.Questions.Count);
        Assert.Equal("15", back.Questions[0].Id);
        Assert.Equal("15.2", back.Questions[1].Id);
        Assert.Equal(template.Questions[0], back.Questions[0]);
        Assert.Equal(template.Questions[1], back.Questions[1]);
    }

    [Fact]
    public void ResolveLayoutMode_TeacherOnPaper_ForcesSameLayout()
    {
        var template = T(GradingAnswerSource.TeacherOnPaper, GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Correctness, Q("1"));

        Assert.Equal(GradingAnswerSheetForm.SameLayoutAsPaper, template.ResolveLayoutMode());
    }

    [Fact]
    public void ResolveLayoutMode_TeacherAnswerSheet_UsesTemplateForm()
    {
        var template = T(GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Correctness, Q("1"));

        Assert.Equal(GradingAnswerSheetForm.SeparateDocument, template.ResolveLayoutMode());
    }

    [Fact]
    public void ResolveLayoutMode_AiSolved_DoesNotThrow()
    {
        var template = T(GradingAnswerSource.AiSolved, GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Correctness, Q("1", null));

        Assert.Null(Record.Exception(() => template.ResolveLayoutMode()));
    }

    [Fact]
    public void Defaults_AreTeacherAnswerSheetAndCorrectness()
    {
        Assert.Equal(GradingAnswerSource.TeacherAnswerSheet, GradingTemplate.DefaultAnswerSource);
        Assert.Equal(GradingScoreMode.Correctness, GradingTemplate.DefaultScoreMode);

        var template = GradingTemplate.CreateDefault(Guid.NewGuid(), "新模板", 2480, 3508, new[] { Q("1") });

        Assert.Equal(GradingAnswerSource.TeacherAnswerSheet, template.AnswerSource);
        Assert.Equal(GradingAnswerSheetForm.SameLayoutAsPaper, template.AnswerSheetForm);
        Assert.Equal(GradingScoreMode.Correctness, template.ScoreMode);
    }

    [Fact]
    public void Normalize_ValidSubQuestionIds_Pass()
    {
        var template = T(GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness, Q("15"), Q("15.2"), Q("16.3"));

        Assert.Null(Record.Exception(() => template.Normalize()));
    }

    [Fact]
    public void Normalize_DuplicateId_ThrowsWithId()
    {
        var template = T(GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness, Q("15"), Q("15", "B"));

        var ex = Assert.Throws<HomeworkException>(() => template.Normalize());

        Assert.Contains("15", ex.Message);
    }

    [Fact]
    public void Normalize_UnusableRect_ThrowsRegionTooSmall()
    {
        var template = T(GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness, Q("15", "A", 0.001));

        var ex = Assert.Throws<HomeworkException>(() => template.Normalize());

        Assert.Contains("区域太小", ex.Message);
    }

    [Fact]
    public void Normalize_TeacherAnswerSheetWithoutAnswers_Throws()
    {
        var template = T(GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness, Q("15", null), Q("16", null));

        var ex = Assert.Throws<HomeworkException>(() => template.Normalize());

        Assert.Equal("所选答案来源没有任何答案", ex.Message);
    }

    [Fact]
    public void Normalize_AiSolvedWithoutAnswers_IsAllowed()
    {
        var template = T(GradingAnswerSource.AiSolved, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness, Q("15", null), Q("16", null));

        Assert.Null(Record.Exception(() => template.Normalize()));
    }

    [Fact]
    public void Normalize_IdWithTwoDots_Throws()
    {
        var template = T(GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness, Q("15.2.3"));

        var ex = Assert.Throws<HomeworkException>(() => template.Normalize());

        Assert.Contains("题号只能由数字与单个点号组成", ex.Message);
    }

    [Fact]
    public void Normalize_IdWithLetter_Throws()
    {
        var template = T(GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness, Q("15a"));

        var ex = Assert.Throws<HomeworkException>(() => template.Normalize());

        Assert.Contains("题号只能由数字与单个点号组成", ex.Message);
    }
}
