using GradeStrip.Core.Model;
using GradeStrip.Core.Roster;
using TeachCraft.Roster;

namespace TeachCraft.Tests;

/// <summary>
/// 分晓用同一份名单校验成绩导入对象：考号优先、唯一姓名辅助；
/// 同名且无法确认的行必须标成「疑似同一人，需要核对」，绝不静默合并。
/// </summary>
public sealed class GradeStripRosterLibraryTests
{
    private static ExamData Exam(params StudentRecord[] students) => new()
    {
        ClassName = "八年级1班",
        ExamName = "期中考试",
        Students = students,
    };

    private static StudentRecord Student(string name, string examNo = "") => new()
    {
        Name = name,
        ExamNo = examNo,
        ClassName = "八年级1班",
    };

    private static RosterSnapshot Snapshot(params RosterEntry[] entries) => new(
        "r00000000000000000000000000000001",
        1,
        "八年级1班",
        "八年级1班",
        DateTimeOffset.UtcNow,
        entries);

    [Fact]
    public void ToEntries_KeepsOrderAndLeadingZeros_AndSkipsNamelessRows()
    {
        var exam = Exam(
            Student("陈屿", "0007"),
            Student("苏晚晴", "0012"),
            Student("   "),
            Student("陆明川", "0100"));

        var entries = GradeStripRosterBridge.ToEntries(exam);

        Assert.Equal(new[] { "陈屿", "苏晚晴", "陆明川" }, entries.Select(entry => entry.Name).ToArray());
        Assert.Equal(new[] { "0007", "0012", "0100" }, entries.Select(entry => entry.Number).ToArray());
    }

    [Fact]
    public void Compare_MatchesByExamNumber_EvenWhenTheNameDiffers()
    {
        var exam = Exam(Student("陈屿改", "0007"));
        var roster = Snapshot(new RosterEntry("陈屿", "0007"));

        var diff = GradeStripRosterBridge.Compare(exam, roster);

        Assert.Single(diff.Matched);
        Assert.Empty(diff.Suspected);
        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);
        Assert.Contains(diff.Matched[0].FieldChanges, text => text.Contains("姓名"));
    }

    [Fact]
    public void Compare_SameNameWithoutNumber_IsSuspectedNotMerged()
    {
        // 两个同名、都没有考号：不能确认是同一个人，必须留给老师核对。
        var exam = Exam(Student("陈屿"));
        var roster = Snapshot(new RosterEntry("陈屿"));

        var diff = GradeStripRosterBridge.Compare(exam, roster);

        Assert.Empty(diff.Matched);
        Assert.Single(diff.Suspected);
        Assert.Contains("疑似", GradeStripRosterBridge.Describe(diff));
    }

    [Fact]
    public void Compare_DuplicatedNamesWithoutNumbers_BecomeAddedAndRemoved()
    {
        var exam = Exam(Student("陈屿"), Student("陈屿"));
        var roster = Snapshot(new RosterEntry("陈屿"), new RosterEntry("陈屿"));

        var diff = GradeStripRosterBridge.Compare(exam, roster);

        Assert.Empty(diff.Matched);
        Assert.Empty(diff.Suspected);
        Assert.Equal(2, diff.Added.Count);
        Assert.Equal(2, diff.Removed.Count);
    }

    [Fact]
    public void Compare_IgnoresTotalScore_SoEveryExamDoesNotLookChanged()
    {
        // 名单库那份名单是分晓存进去的，带着上一次的总分；核对不比总分。
        var exam = Exam(Student("陈屿", "0007"));
        var roster = Snapshot(new RosterEntry("陈屿", "0007", Score: 512));

        var diff = GradeStripRosterBridge.Compare(exam, roster);

        Assert.False(diff.HasChanges);
        Assert.Contains("完全一致", GradeStripRosterBridge.Describe(diff));
    }

    [Fact]
    public void AmbiguousNames_PointAtEveryRowThatNeedsManualConfirmation()
    {
        // 姓名相同、都没有考号：不能确认是同一个人，必须逐条点名交给老师核对，不合并。
        var exam = Exam(Student("陈屿"), Student("苏晚晴"));
        var roster = Snapshot(new RosterEntry("陈屿"), new RosterEntry("苏晚晴"));

        var names = GradeStripRosterBridge.AmbiguousNames(exam, roster);
        var text = GradeStripRosterBridge.Describe(GradeStripRosterBridge.Compare(exam, roster));

        Assert.Equal(new[] { "陈屿", "苏晚晴" }, names);
        Assert.Contains("逐条核对", text);
        Assert.Contains("陈屿", text);
        Assert.Contains("苏晚晴", text);
    }

    [Fact]
    public void SuggestNames_FallBackToClassThenExam()
    {
        var exam = Exam(Student("陈屿", "0007"));

        Assert.Equal("八年级1班", GradeStripRosterBridge.SuggestRosterName(exam));
        Assert.Equal("八年级1班", GradeStripRosterBridge.SuggestClassName(exam));
    }
}
