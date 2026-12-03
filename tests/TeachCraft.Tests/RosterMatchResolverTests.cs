using Homework.Core.Grading;
using Homework.Core.Models;

namespace TeachCraft.Tests;

/// <summary>
/// AI 名单匹配解析的纯函数规则：姓名精确 &gt; 学号精确（双侧去前导零）&gt; 模糊（≥2 个不同字符且唯一），
/// 歧义 / 未命中 / 超应交页数一律不选中。全部使用合成姓名，不联网。
/// </summary>
public sealed class RosterMatchResolverTests
{
    private static readonly Guid ClassId = Guid.NewGuid();

    private static HomeworkStudent Student(string number, string name) =>
        new(Guid.NewGuid(), ClassId, number, name);

    private static RosterMatchReading Reading(string? name = null, string? number = null) =>
        new(name, number, 0.9, false, null, "vision-test", DateTimeOffset.UtcNow);

    private static RosterMatchDecision Resolve(
        RosterMatchReading reading,
        HomeworkStudent[] roster,
        IReadOnlyDictionary<Guid, int>? pages = null,
        int expectedPagesPerStudent = 1) =>
        RosterMatchResolver.Resolve(
            reading,
            roster,
            studentId => pages is not null && pages.TryGetValue(studentId, out var count) ? count : 0,
            expectedPagesPerStudent);

    // ----------------------------- 精确匹配 -----------------------------

    [Fact]
    public void ExactName_MatchesWithoutConfirmation()
    {
        var student = Student("07", "苏晚晴");
        var roster = new[] { student, Student("08", "陈屿") };

        var decision = Resolve(Reading(name: "苏晚晴"), roster);

        Assert.Equal(RosterMatchStatus.Matched, decision.Status);
        Assert.Equal(student.Id, decision.StudentId);
        Assert.False(decision.NeedsConfirmation);
    }

    [Fact]
    public void NameWithWhitespaceAndPunctuation_StillExactAfterNormalize()
    {
        var student = Student("07", "苏晚晴");

        var decision = Resolve(Reading(name: " 苏 晚晴。"), [student]);

        Assert.Equal(RosterMatchStatus.Matched, decision.Status);
        Assert.Equal(student.Id, decision.StudentId);
    }

    [Theory]
    [InlineData("007", "07")]
    [InlineData("7", "007")]
    [InlineData("07", "7")]
    public void NumberExactAfterLeadingZeroTrim_Matches(string readNumber, string rosterNumber)
    {
        var student = Student(rosterNumber, "苏晚晴");

        var decision = Resolve(Reading(number: readNumber), [student]);

        Assert.Equal(RosterMatchStatus.Matched, decision.Status);
        Assert.Equal(student.Id, decision.StudentId);
        Assert.False(decision.NeedsConfirmation);
    }

    [Fact]
    public void NameUnknown_NumberExact_MatchesByNumber()
    {
        var student = Student("07", "苏晚晴");

        var decision = Resolve(Reading(name: "王小明", number: "007"), [student]);

        Assert.Equal(RosterMatchStatus.Matched, decision.Status);
        Assert.Equal(student.Id, decision.StudentId);
    }

    [Fact]
    public void DuplicateExactNames_AmbiguousWithoutSelection()
    {
        var first = Student("07", "苏晚晴");
        var second = Student("08", "苏晚晴");

        var decision = Resolve(Reading(name: "苏晚晴"), [first, second]);

        Assert.Equal(RosterMatchStatus.Ambiguous, decision.Status);
        Assert.Null(decision.StudentId);
        Assert.False(decision.NeedsConfirmation);
        Assert.Contains("苏晚晴", decision.Reason, StringComparison.Ordinal);
    }

    // ----------------------------- 模糊匹配 -----------------------------

    [Fact]
    public void FuzzySingleCandidate_SuggestsAndNeedsConfirmation()
    {
        var student = Student("07", "苏晚晴");

        var decision = Resolve(Reading(name: "苏?晴"), [student]);

        Assert.Equal(RosterMatchStatus.Suggested, decision.Status);
        Assert.Equal(student.Id, decision.StudentId);
        Assert.True(decision.NeedsConfirmation);
        Assert.NotNull(decision.Reason);
        Assert.Contains("苏?晴", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("苏晚晴", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void FuzzySharedByTwoStudents_AmbiguousWithoutSelection()
    {
        var first = Student("07", "王芳");
        var second = Student("08", "王芳丽");

        var decision = Resolve(Reading(name: "王芳华"), [first, second]);

        Assert.Equal(RosterMatchStatus.Ambiguous, decision.Status);
        Assert.Null(decision.StudentId);
        Assert.False(decision.NeedsConfirmation);
        Assert.NotNull(decision.Reason);
        Assert.Contains("王芳", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("王芳丽", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void NoSharedCharacters_UnmatchedWithReason()
    {
        var roster = new[] { Student("07", "苏晚晴"), Student("08", "陈屿") };

        var decision = Resolve(Reading(name: "李泽言"), roster);

        Assert.Equal(RosterMatchStatus.Unmatched, decision.Status);
        Assert.Null(decision.StudentId);
        Assert.NotNull(decision.Reason);
        Assert.Contains("李泽言", decision.Reason, StringComparison.Ordinal);
    }

    // ----------------------------- 空读数不抛 -----------------------------

    [Fact]
    public void EmptyReading_UnmatchedWithoutThrow()
    {
        var roster = new[] { Student("07", "苏晚晴") };

        var decision = Resolve(Reading(), roster);

        Assert.Equal(RosterMatchStatus.Unmatched, decision.Status);
        Assert.Null(decision.StudentId);
        Assert.NotNull(decision.Reason);
    }

    [Fact]
    public void AllUnknownChars_UnmatchedWithoutThrow()
    {
        var roster = new[] { Student("07", "苏晚晴") };

        var decision = Resolve(Reading(name: "??"), roster);

        Assert.Equal(RosterMatchStatus.Unmatched, decision.Status);
        Assert.Null(decision.StudentId);
    }

    // ----------------------------- 超应交页数 -----------------------------

    [Fact]
    public void ExactCandidateAtCapacity_OverCapacityWithoutSelection()
    {
        var student = Student("07", "苏晚晴");

        var decision = Resolve(
            Reading(name: "苏晚晴"), [student],
            pages: new Dictionary<Guid, int> { [student.Id] = 1 },
            expectedPagesPerStudent: 1);

        Assert.Equal(RosterMatchStatus.OverCapacity, decision.Status);
        Assert.Null(decision.StudentId);
        Assert.False(decision.NeedsConfirmation);
        Assert.NotNull(decision.Reason);
        Assert.Contains("苏晚晴", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void FuzzyCandidateAtCapacity_OverCapacityWithoutSelection()
    {
        var student = Student("07", "苏晚晴");

        var decision = Resolve(
            Reading(name: "苏?晴"), [student],
            pages: new Dictionary<Guid, int> { [student.Id] = 2 },
            expectedPagesPerStudent: 2);

        Assert.Equal(RosterMatchStatus.OverCapacity, decision.Status);
        Assert.Null(decision.StudentId);
        Assert.False(decision.NeedsConfirmation);
    }
}
