using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using Homework.Core.Reporting;
using SkiaSharp;

namespace TeachCraft.Tests;

public sealed class HomeworkReportBuilderTests : IDisposable
{
    private readonly string _root;
    private readonly string _dummyImage;

    public HomeworkReportBuilderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft", "Homework", "report-builder", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dummyImage = Path.Combine(_root, "sample.png");
        using var bmp = new SKBitmap(200, 280);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(_dummyImage, data.ToArray());
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private string MakeUniquePage(string name)
    {
        var p = Path.Combine(_root, name);
        File.Copy(_dummyImage, p, overwrite: true);
        return p;
    }

    private static GradingResult MakeResult(GradingVerdict verdict, double score, double maxScore, string? correctAns = null, string? reason = null) =>
        new(verdict, "学生作答", correctAns, null, 0.95, reason, "ai", DateTimeOffset.UtcNow,
            new NormalizedRect(0.1, 0.1, 0.3, 0.1), score, MaxScore: maxScore);

    [Fact]
    public void PaperHandout_ComputesRatesTiersAdviceAndMajorityWrongAccurately()
    {
        var batch = HomeworkBatch.Create("数学作业11月27日");
        var cls = new HomeworkClass(Guid.NewGuid(), "九年级10班");
        var names = new[] { "苏晚晴", "陈屿", "许砚", "林知夏", "周明远", "宋清欢", "陆川", "沈星", "江辞", "白露" };
        var students = names.Select((n, i) => new HomeworkStudent(Guid.NewGuid(), cls.Id, $"{i + 1:00}", n)).ToList();
        batch.LoadRoster([cls], students);

        // 4 道题：1=全部对(100%), 2=5/8对(62.5%, 错3人未过半), 3=4/8对(50%, 错4人恰好半数不算多数), 4=3/8对(37.5%, 错5人过半=多数答错!)
        var q1 = new GradingQuestion("1", "计算 2+3", new NormalizedRect(0.1, 0.1, 0.8, 0.1), "5", 5);
        var q2 = new GradingQuestion("2", "解方程 x+1=4", new NormalizedRect(0.1, 0.2, 0.8, 0.1), "x=3", 5);
        var q3 = new GradingQuestion("3", "求三角形面积", new NormalizedRect(0.1, 0.3, 0.8, 0.1), "12", 10);
        var q4 = new GradingQuestion("4", "函数综合应用", new NormalizedRect(0.1, 0.4, 0.8, 0.2), "y=2x-1", 10);
        var template = GradingTemplate.CreateDefault(Guid.NewGuid(), "数学周测", 1000, 1400, [q1, q2, q3, q4]);

        // 前 8 人提交，后 2 人未提交
        for (var i = 0; i < 8; i++)
        {
            var path = MakeUniquePage($"p_{i}.png");
            Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, $"h{i}", 1000, 1400, out var page, out _));
            batch.Match(page!.Id, students[i].Id);
            batch.SetGrading(page.Id, new Dictionary<string, GradingResult>
            {
                ["1"] = MakeResult(GradingVerdict.Correct, 5, 5, "5"),
                ["2"] = MakeResult(i < 5 ? GradingVerdict.Correct : GradingVerdict.Incorrect, i < 5 ? 5 : 0, 5, "x=3"),
                ["3"] = MakeResult(i < 4 ? GradingVerdict.Correct : GradingVerdict.Incorrect, i < 4 ? 10 : 0, 10, "12"),
                ["4"] = MakeResult(i < 3 ? GradingVerdict.Correct : GradingVerdict.Incorrect, i < 3 ? 10 : 0, 10, "y=2x-1"),
            });
        }

        // 默认选项：合格率单档 60%~80%，要讲题目 = MajorityWrong (>50%)
        var report = HomeworkReportBuilder.Build(batch, template, HomeworkReportOptions.Default);
        var paper = report.PaperHandout;

        Assert.Equal(HomeworkReportHandoutKind.Paper, report.DefaultHandoutKind);
        Assert.Equal(10, paper.TotalStudents);
        Assert.Equal(8, paper.SubmittedCount);
        Assert.Equal(2, paper.UnsubmittedNames.Count);
        Assert.Equal(0.8d, paper.SubmissionRate, 4);

        // 学生个人正确率：i=0,1,2 -> 4/4=100%(优); i=3 -> 3/4=75%(合); i=4 -> 2/4=50%(待); i=5,6,7 -> 1/4=25%(待)
        Assert.Equal(3, paper.StudentTiers[0].Count); // 优秀 >=90%
        Assert.Equal(0, paper.StudentTiers[1].Count); // 良好 80-90%
        Assert.Equal(1, paper.StudentTiers[2].Count); // 合格 60-80%
        Assert.Equal(4, paper.StudentTiers[3].Count); // 待合格 <60%

        // 合格率默认是单档 1/8 = 12.5%；累计及格率 = (3+0+1)/8 = 50%
        Assert.Equal(0.125d, paper.PassRate, 4);
        Assert.Equal("合格率", paper.PassRateLabel);

        var cumReport = HomeworkReportBuilder.Build(batch, template,
            HomeworkReportOptions.Default with { PassRateMode = ReportPassRateMode.Cumulative60Plus });
        Assert.Equal(0.5d, cumReport.PaperHandout.PassRate, 4);
        Assert.Equal("及格率", cumReport.PaperHandout.PassRateLabel);

        // 题目讲评分组：重点讲评[40%,60%)=3(50%), 选择性讲解[0%,40%)=4(37.5%), 思维点拨[60%,85%)=2(62.5%), 自主纠错[85%,100%]=1(100%)
        Assert.Equal(["3"], paper.AdviceGroups[0].QuestionIds);
        Assert.Equal(["4"], paper.AdviceGroups[1].QuestionIds);
        Assert.Equal(["2"], paper.AdviceGroups[2].QuestionIds);
        Assert.Equal(["1"], paper.AdviceGroups[3].QuestionIds);

        // 多数答错边界：q3 为 4/8 = 50%（严格不算多数），q4 为 5/8 = 62.5%（算多数！）
        Assert.False(paper.AllQuestions.Single(q => q.QuestionId == "3").IsMajorityWrong);
        Assert.True(paper.AllQuestions.Single(q => q.QuestionId == "4").IsMajorityWrong);
        Assert.Single(paper.SelectedLectureQuestions);
        Assert.Equal("4", paper.SelectedLectureQuestions[0].QuestionId);
        Assert.Equal(5, paper.SelectedLectureQuestions[0].WrongStudents.Count);
        Assert.Equal(3, paper.SelectedLectureQuestions[0].CorrectStudents.Count);

        // 自定义题号覆盖
        var customReport = HomeworkReportBuilder.Build(batch, template,
            HomeworkReportOptions.Default with { CustomQuestionIds = new HashSet<string> { "1", "3" } });
        Assert.Equal(["1", "3"], customReport.PaperHandout.SelectedLectureQuestions.Select(q => q.QuestionId));
    }

    [Fact]
    public void EssayHandout_AggregatesTiersGenreDimensionsHighlightsAndScores()
    {
        var batch = HomeworkBatch.Create("语文作文11月23日");
        var cls = new HomeworkClass(Guid.NewGuid(), "九年级19班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "20241901", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "20241902", "陈屿");
        var s3 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "20241903", "许砚");
        var s4 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "20241904", "林知夏");
        batch.LoadRoster([cls], [s1, s2, s3, s4]);

        var template = new GradingTemplate(
            Guid.NewGuid(), "初三语文作文", 1000, 1400,
            GradingAnswerSource.AiSolved, GradingAnswerSheetForm.SameLayoutAsPaper, GradingScoreMode.Points,
            [new GradingQuestion("1", "半命题作文", new NormalizedRect(0.05, 0.05, 0.9, 0.9), null, 50, IsEssay: true)],
            WorkMode: GradingWorkMode.Essay,
            EssayConfig: new EssayGradingConfig(EssaySubject.Chinese, "记叙文", EssayGradingStrictness.Strict, 50));

        EssayEvaluationReport MakeEssay(double score, string genre, double dimStruct, double dimLang, string goodSent, string comment) =>
            new(EssaySubject.Chinese, score, 50, DetectedGenre: genre,
                Dimensions:
                [
                    new EssayDimensionRating("篇章结构", dimStruct, 15, 4),
                    new EssayDimensionRating("语言表达", dimLang, 25, 4),
                ],
                GoodSentences: [new EssayMarginNote(goodSent, comment)]);

        var essays = new[]
        {
            (s1, MakeEssay(46, "记叙文", 14.5, 24, "门缝漏进一缕暖黄的灯光。", "比喻贴切，意境温暖。")),
            (s2, MakeEssay(39, "记叙文", 12.0, 20, "纸飞机带着秋日的风掠过树梢。", "画面感鲜明。")),
            (s3, MakeEssay(32, "议论文", 11.0, 16, "坚持是一盏不灭的灯。", "立意清晰。")),
        };

        for (var i = 0; i < essays.Length; i++)
        {
            var path = MakeUniquePage($"e_{i}.png");
            Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, $"eh{i}", 1000, 1400, out var page, out _));
            batch.Match(page!.Id, essays[i].Item1.Id);
            batch.SetGrading(page.Id, new Dictionary<string, GradingResult>
            {
                ["1"] = new(GradingVerdict.Partial, null, null, null, 0.9, "ok", "ai", DateTimeOffset.UtcNow,
                    new NormalizedRect(0.05, 0.05, 0.9, 0.9), essays[i].Item2.EarnedScore,
                    MaxScore: 50, IsEssay: true, EssayReport: essays[i].Item2),
            });
        }

        // 同时插一张 EssayEvaluation 生成页，确保被报告统计跳过
        var evalPath = MakeUniquePage("eval_generated.png");
        batch.ReplaceStudentEssayEvaluationPages(s1.Id,
            [new EssayInsertedPageSpec(evalPath, 1000, 1400, "evalhash", new EssayEvaluationPageMeta("1", 1, 1, EssayPrintMode.BlankPaper, false, "A4"))]);

        var report = HomeworkReportBuilder.Build(batch, template, HomeworkReportOptions.Default);
        Assert.Equal(HomeworkReportHandoutKind.Essay, report.DefaultHandoutKind);
        Assert.NotNull(report.EssayHandout);

        var eh = report.EssayHandout!;
        Assert.Equal(4, eh.TotalStudents);
        Assert.Equal(3, eh.SubmittedCount);
        Assert.Equal(50d, eh.MaxScore);
        Assert.Equal(46d, eh.HighestScore);
        Assert.Equal(32d, eh.LowestScore);
        Assert.Equal("记叙文", eh.DominantGenre);
        Assert.Contains("记叙文2人", eh.GenreDistributionText);
        Assert.Contains("议论文1人", eh.GenreDistributionText);
        // 0 人档位不展示：46(92%->A), 39(78%->B), 32(64%->C), 无 D 档
        Assert.Equal(["A", "B", "C"], eh.StudentTiers.Select(t => t.Name));
        Assert.Equal(3, eh.Highlights.Count);
        Assert.Equal("...1901", eh.StudentScores[0].ShortStudentNumber);
        // 仅统计主文体（记叙文 2 人）的评分维度
        Assert.Equal(2, eh.DimensionStats.Count);
        Assert.Equal(["苏晚晴"], eh.DimensionStats[0].TopAPlusStudents);
    }

    [Fact]
    public void BuildForAssignment_DeduplicatesStudentAcrossBatchesKeepingLatestAndSupportsClassFilter()
    {
        var cls1 = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var cls2 = new HomeworkClass(Guid.NewGuid(), "八年级2班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls1.Id, "01", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls2.Id, "01", "陈屿");
        var template = GradingTemplate.CreateDefault(Guid.NewGuid(), "周测", 1000, 1400,
            [new GradingQuestion("1", "第1题", new NormalizedRect(0.1, 0.1, 0.5, 0.1), "A", 5)]);

        var oldBatch = HomeworkBatch.Create("批次1");
        oldBatch.LoadRoster([cls1, cls2], [s1, s2]);
        Assert.True(oldBatch.TryAddPage(MakeUniquePage("old1.png"), HomeworkPageKind.Image, 1, "oh1", 1000, 1400, out var op1, out _));
        oldBatch.Match(op1!.Id, s1.Id);
        oldBatch.SetGrading(op1.Id, new Dictionary<string, GradingResult> { ["1"] = MakeResult(GradingVerdict.Incorrect, 0, 5, "A") });
        oldBatch.Commit();
        oldBatch.Snapshot(DateTimeOffset.UtcNow.AddHours(-2));

        var newBatch = HomeworkBatch.Create("批次2");
        newBatch.LoadRoster([cls1, cls2], [s1, s2]);
        Assert.True(newBatch.TryAddPage(MakeUniquePage("new1.png"), HomeworkPageKind.Image, 1, "nh1", 1000, 1400, out var np1, out _));
        newBatch.Match(np1!.Id, s1.Id);
        newBatch.SetGrading(np1.Id, new Dictionary<string, GradingResult> { ["1"] = MakeResult(GradingVerdict.Correct, 5, 5, "A") });
        newBatch.Commit();
        newBatch.Snapshot(DateTimeOffset.UtcNow);

        var combined = HomeworkReportBuilder.BuildForAssignment(template, [oldBatch, newBatch]);
        Assert.Equal(2, combined.PaperHandout.TotalStudents);
        Assert.Equal(1, combined.PaperHandout.SubmittedCount);
        Assert.Equal(1d, combined.PaperHandout.AverageRate, 4); // 取最新批次 Correct!

        var filtered = HomeworkReportBuilder.BuildForAssignment(template, [oldBatch, newBatch],
            HomeworkReportOptions.Default with { ClassNameFilter = "八年级1班" });
        Assert.Equal(1, filtered.PaperHandout.TotalStudents);
        Assert.Equal(1, filtered.PaperHandout.SubmittedCount);
        Assert.Equal("八年级1班", filtered.ClassLabel);
    }

    [Fact]
    public void DuplicateNamesInSameClass_AreDisambiguatedWithNumberSuffix()
    {
        var batch = HomeworkBatch.Create("重名测试");
        var cls = new HomeworkClass(Guid.NewGuid(), "七年级3班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "2024001", "陈屿");
        var b = new HomeworkStudent(Guid.NewGuid(), cls.Id, "2024015", "陈屿");
        batch.LoadRoster([cls], [a, b]);

        var report = HomeworkReportBuilder.Build(batch, null);
        Assert.Contains("陈屿(001)", report.PaperHandout.UnsubmittedNames);
        Assert.Contains("陈屿(015)", report.PaperHandout.UnsubmittedNames);
    }
}
