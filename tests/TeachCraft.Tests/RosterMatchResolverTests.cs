using Homework.Core.Grading;
using Homework.Core.Models;
using SkiaSharp;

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

    // ----------------------------- 班级优先 + 复读班级 + 全校回退 -----------------------------

    private sealed class TwoPassFakeReader(
        RosterMatchReading first,
        Func<string?, Task<RosterMatchReading>> onReread) : IRosterMatchReader
    {
        public int FirstCalls { get; private set; }
        public int RereadCalls { get; private set; }
        public string? LastPreviousClass { get; private set; }

        public Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token)
        {
            FirstCalls++;
            return Task.FromResult(first);
        }

        public Task<RosterMatchReading> ReadClassAsync(SKBitmap crop, string? previousClassName, CancellationToken token)
        {
            RereadCalls++;
            LastPreviousClass = previousClassName;
            return onReread(previousClassName);
        }
    }

    [Theory]
    [InlineData("九(1)班", "九年级1班")]
    [InlineData("初三一班", "九年级1班")]
    [InlineData("901", "九年级1班")]
    [InlineData("九（2）班", "九年级2班")]
    [InlineData("高一3班", "高一(3)班")]
    [InlineData("2024级(5)班", "2024级5班")]
    public void MatchClass_NormalizesCommonSchoolFormats(string raw, string expectedClassName)
    {
        var classes = new[]
        {
            new HomeworkClass(Guid.NewGuid(), "七年级1班"),
            new HomeworkClass(Guid.NewGuid(), "九年级1班"),
            new HomeworkClass(Guid.NewGuid(), "九年级2班"),
            new HomeworkClass(Guid.NewGuid(), "高一(3)班"),
            new HomeworkClass(Guid.NewGuid(), "2024级5班"),
        };

        var matched = RosterMatchResolver.MatchClass(raw, classes);

        Assert.NotNull(matched);
        Assert.Equal(expectedClassName, matched!.Name);
    }

    [Fact]
    public void MatchClass_AmbiguousClassNoAcrossGrades_ReturnsNull()
    {
        var classes = new[]
        {
            new HomeworkClass(Guid.NewGuid(), "七年级1班"),
            new HomeworkClass(Guid.NewGuid(), "八年级1班"),
            new HomeworkClass(Guid.NewGuid(), "九年级1班"),
        };

        Assert.Null(RosterMatchResolver.MatchClass("1班", classes));
    }

    [Fact]
    public async Task ClassPriority_SameNameInMultipleClasses_MatchesInsideClassWithoutReread()
    {
        var c1 = new HomeworkClass(Guid.NewGuid(), "九年级1班");
        var c2 = new HomeworkClass(Guid.NewGuid(), "九年级2班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), c1.Id, "01", "张伟");
        var s2 = new HomeworkStudent(Guid.NewGuid(), c2.Id, "01", "张伟");
        var reader = new TwoPassFakeReader(
            new RosterMatchReading("张伟", null, 0.9, false, null, "test", DateTimeOffset.UtcNow, "九(1)班"),
            _ => throw new InvalidOperationException("班内已命中，不应再复读班级"));

        using var crop = new SKBitmap(8, 8);
        var decision = await RosterMatchResolver.ResolveWithClassPriorityAsync(
            reader, crop, [c1, c2], [s1, s2], _ => 0, 1, CancellationToken.None);

        Assert.Equal(RosterMatchStatus.Matched, decision.Status);
        Assert.Equal(s1.Id, decision.StudentId);
        Assert.Null(decision.Reason);
        Assert.Equal(1, reader.FirstCalls);
        Assert.Equal(0, reader.RereadCalls);
    }

    [Fact]
    public async Task ClassPriority_NotInFirstClass_RereadsClass_AndMatchesCorrectedClass()
    {
        var c1 = new HomeworkClass(Guid.NewGuid(), "九年级1班");
        var c2 = new HomeworkClass(Guid.NewGuid(), "九年级2班");
        var c3 = new HomeworkClass(Guid.NewGuid(), "九年级3班");
        var s2 = new HomeworkStudent(Guid.NewGuid(), c2.Id, "07", "苏晚晴");
        var s3 = new HomeworkStudent(Guid.NewGuid(), c3.Id, "07", "苏晚晴");
        var reader = new TwoPassFakeReader(
            new RosterMatchReading("苏晚晴", null, 0.9, false, null, "test", DateTimeOffset.UtcNow, "九(1)班"),
            _ => Task.FromResult(new RosterMatchReading(null, null, 0.95, false, null, "test", DateTimeOffset.UtcNow, "九(2)班")));

        using var crop = new SKBitmap(8, 8);
        var decision = await RosterMatchResolver.ResolveWithClassPriorityAsync(
            reader, crop, [c1, c2, c3], [s2, s3], _ => 0, 1, CancellationToken.None);

        Assert.Equal(RosterMatchStatus.Matched, decision.Status);
        Assert.Equal(s2.Id, decision.StudentId);
        Assert.Equal("九(1)班", reader.LastPreviousClass);
        Assert.Equal(1, reader.RereadCalls);
        Assert.Contains("九年级1班", decision.Reason);
        Assert.Contains("九年级2班", decision.Reason);
    }

    [Fact]
    public async Task ClassPriority_NotInFirstClass_RereadStillMisses_FallsBackToWholeSchool()
    {
        var c1 = new HomeworkClass(Guid.NewGuid(), "九年级1班");
        var c2 = new HomeworkClass(Guid.NewGuid(), "九年级2班");
        var s2 = new HomeworkStudent(Guid.NewGuid(), c2.Id, "07", "苏晚晴");
        var reader = new TwoPassFakeReader(
            new RosterMatchReading("苏晚晴", null, 0.9, false, null, "test", DateTimeOffset.UtcNow, "九(1)班"),
            _ => Task.FromResult(new RosterMatchReading(null, null, 0.8, false, null, "test", DateTimeOffset.UtcNow, "九(1)班")));

        using var crop = new SKBitmap(8, 8);
        var decision = await RosterMatchResolver.ResolveWithClassPriorityAsync(
            reader, crop, [c1, c2], [s2], _ => 0, 1, CancellationToken.None);

        Assert.Equal(RosterMatchStatus.Matched, decision.Status);
        Assert.Equal(s2.Id, decision.StudentId);
        Assert.Equal(1, reader.RereadCalls);
        Assert.Contains("全校名单", decision.Reason);
        Assert.Contains("九年级2班", decision.Reason);
    }

    [Fact]
    public async Task ClassPriority_RereadTransientFailure_StillFallsBackToWholeSchool()
    {
        var c1 = new HomeworkClass(Guid.NewGuid(), "九年级1班");
        var c2 = new HomeworkClass(Guid.NewGuid(), "九年级2班");
        var s2 = new HomeworkStudent(Guid.NewGuid(), c2.Id, "07", "苏晚晴");
        var reader = new TwoPassFakeReader(
            new RosterMatchReading("苏晚晴", null, 0.9, false, null, "test", DateTimeOffset.UtcNow, "九(1)班"),
            _ => Task.FromException<RosterMatchReading>(new TimeoutException("timeout")));

        using var crop = new SKBitmap(8, 8);
        var decision = await RosterMatchResolver.ResolveWithClassPriorityAsync(
            reader, crop, [c1, c2], [s2], _ => 0, 1, CancellationToken.None);

        Assert.Equal(RosterMatchStatus.Matched, decision.Status);
        Assert.Equal(s2.Id, decision.StudentId);
        Assert.Equal(1, reader.RereadCalls);
    }

    [Fact]
    public async Task ClassPriority_SingleClass_NeverRereadsClass()
    {
        var c1 = new HomeworkClass(Guid.NewGuid(), "九年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), c1.Id, "07", "苏晚晴");
        var reader = new TwoPassFakeReader(
            new RosterMatchReading("李泽言", null, 0.9, false, null, "test", DateTimeOffset.UtcNow, "九(2)班"),
            _ => throw new InvalidOperationException("单班名单不应复读班级"));

        using var crop = new SKBitmap(8, 8);
        var decision = await RosterMatchResolver.ResolveWithClassPriorityAsync(
            reader, crop, [c1], [s1], _ => 0, 1, CancellationToken.None);

        Assert.Equal(RosterMatchStatus.Unmatched, decision.Status);
        Assert.Equal(0, reader.RereadCalls);
    }
}
