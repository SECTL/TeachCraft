using Homework.Core.Grading;
using Homework.Core.Models;

namespace Homework.Core.Reporting;

/// <summary>
/// 作业 / 批次报告纯函数聚合引擎：
/// - 统一跳过 <see cref="HomeworkPageKind.EssayEvaluation"/> 生成页；
/// - 单题实得分与满分统一复用 <see cref="GradingMarkRenderer.ResolveScores"/>；
/// - 同一次报告数据同时驱动讲义预览、小分表预览、PDF 导出、Excel 导出与系统打印。
/// </summary>
public static class HomeworkReportBuilder
{
    public static HomeworkReportData Build(
        HomeworkBatch batch,
        GradingTemplate? template,
        HomeworkReportOptions? options = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var title = template is not null && !string.IsNullOrWhiteSpace(template.Name)
            ? template.Name.Trim()
            : batch.Name;
        return BuildInternal(title, [batch], template, options ?? HomeworkReportOptions.Default, now ?? DateTimeOffset.Now);
    }

    public static HomeworkReportData BuildForAssignment(
        GradingTemplate template,
        IReadOnlyList<HomeworkBatch> batches,
        HomeworkReportOptions? options = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(batches);

        var opts = options ?? HomeworkReportOptions.Default;
        var filtered = opts.IncludedBatchIds is { Count: > 0 } includeIds
            ? batches.Where(b => includeIds.Contains(b.Id)).ToList()
            : batches.ToList();

        if (filtered.Count == 0 && batches.Count > 0)
            filtered = batches.ToList();

        var title = string.IsNullOrWhiteSpace(template.Name) ? "作业报告" : template.Name.Trim();
        return BuildInternal(title, filtered, template, opts, now ?? DateTimeOffset.Now);
    }

    private sealed record StudentIdentity(
        Guid Id,
        string ClassName,
        string RawName,
        string DisplayName,
        string Number);

    private sealed record MergedStudentSubmission(
        StudentIdentity Student,
        IReadOnlyDictionary<string, GradingResult> Results,
        DateTimeOffset BatchUpdatedAt);

    private static HomeworkReportData BuildInternal(
        string title,
        IReadOnlyList<HomeworkBatch> batches,
        GradingTemplate? template,
        HomeworkReportOptions options,
        DateTimeOffset timestamp)
    {
        var allClassNames = batches
            .SelectMany(b => b.Classes.Select(c => c.Name?.Trim() ?? string.Empty))
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var classFilter = string.IsNullOrWhiteSpace(options.ClassNameFilter)
            ? null
            : options.ClassNameFilter.Trim();

        var classLabel = classFilter
            ?? (allClassNames.Count == 1 ? allClassNames[0]
                : allClassNames.Count > 1 ? $"全部班级（{allClassNames.Count} 班）"
                : "未分班");

        var (roster, submissionsByKey) = AggregateStudentsAndSubmissions(batches, classFilter);
        var orderedRoster = roster
            .OrderBy(s => s.ClassName, StringComparer.Ordinal)
            .ThenBy(s => s.DisplayName, StringComparer.CurrentCulture)
            .ThenBy(s => s.Number, StringComparer.Ordinal)
            .ToList();

        var questionOrder = ResolveQuestionOrder(template, submissionsByKey.Values);
        var templateQuestionsById = template?.Questions
            .ToDictionary(q => q.Id, StringComparer.Ordinal)
            ?? new Dictionary<string, GradingQuestion>(StringComparer.Ordinal);

        var hasEssayData = submissionsByKey.Values.Any(sub =>
            sub.Results.Values.Any(r => r.EssayReport is not null));
        var hasPaperData = questionOrder.Any(qId =>
        {
            if (templateQuestionsById.TryGetValue(qId, out var q) && q.IsEssay == true)
                return false;
            return submissionsByKey.Values.Any(sub =>
                sub.Results.TryGetValue(qId, out var r) && r.EssayReport is null);
        }) || !hasEssayData;

        var defaultKind = options.HandoutKindOverride
            ?? (template?.WorkMode == GradingWorkMode.Essay && hasEssayData
                ? HomeworkReportHandoutKind.Essay
                : hasEssayData && !hasPaperData
                    ? HomeworkReportHandoutKind.Essay
                    : HomeworkReportHandoutKind.Paper);

        var canCrop = template is { WorkMode: GradingWorkMode.Paper }
                      && (template.ReferencePaperPages is { Count: > 0 } || template.BlankCardPages is { Count: > 0 });

        var paperHandout = BuildPaperHandout(
            orderedRoster, submissionsByKey, questionOrder, templateQuestionsById, template, options, canCrop);
        var essayHandout = hasEssayData
            ? BuildEssayHandout(orderedRoster, submissionsByKey, template, options)
            : null;
        var scoreSheet = BuildScoreSheet(
            title, classLabel, orderedRoster, submissionsByKey, questionOrder, templateQuestionsById, options);

        var dateSubtitle = timestamp.ToLocalTime().ToString("yyyy-MM-dd");
        var batchNames = batches.Select(b => b.Name).ToList();

        return new HomeworkReportData(
            Title: title,
            DateSubtitle: dateSubtitle,
            ClassLabel: classLabel,
            SourceBatchNames: batchNames,
            AvailableClasses: allClassNames,
            DefaultHandoutKind: defaultKind,
            HasPaperData: hasPaperData,
            HasEssayData: hasEssayData,
            CanIncludeQuestionCrop: canCrop,
            PaperHandout: paperHandout,
            EssayHandout: essayHandout,
            ScoreSheet: scoreSheet);
    }

    private static (List<StudentIdentity> Roster, Dictionary<string, MergedStudentSubmission> Submissions)
        AggregateStudentsAndSubmissions(IReadOnlyList<HomeworkBatch> batches, string? classFilter)
    {
        // 多批次汇总时按「班级|学号（有则用学号）或班级|姓名」去重，保留最新批次的批改结果。
        var rosterByKey = new Dictionary<string, (StudentIdentity Identity, DateTimeOffset SeenAt)>(StringComparer.Ordinal);
        var submissionsByKey = new Dictionary<string, MergedStudentSubmission>(StringComparer.Ordinal);
        var nameDupCheck = new List<(string Key, string ClassName, string RawName, string Number)>();

        // 从旧到新遍历，最新批次自然覆盖同一学生的旧记录。
        var orderedBatches = batches.OrderBy(b => b.UpdatedAt).ToList();

        foreach (var batch in orderedBatches)
        {
            var classNames = batch.Classes.ToDictionary(c => c.Id, c => c.Name?.Trim() ?? string.Empty);

            var studentPages = batch.Pages
                .Where(p => p.StudentId.HasValue && p.Kind != HomeworkPageKind.EssayEvaluation)
                .GroupBy(p => p.StudentId!.Value)
                .ToDictionary(g => g.Key, g => g.OrderBy(p => p.Index).ToList());

            foreach (var student in batch.Students)
            {
                var className = classNames.TryGetValue(student.ClassId, out var cn) ? cn : string.Empty;
                if (classFilter is not null && !string.Equals(className, classFilter, StringComparison.Ordinal))
                    continue;

                var rawName = student.Name?.Trim() ?? string.Empty;
                var number = student.Number?.Trim() ?? string.Empty;
                var key = BuildStudentMergeKey(className, rawName, number, student.Id);

                if (!rosterByKey.TryGetValue(key, out var existing) || batch.UpdatedAt >= existing.SeenAt)
                {
                    rosterByKey[key] = (new StudentIdentity(student.Id, className, rawName, rawName, number), batch.UpdatedAt);
                }

                if (!studentPages.TryGetValue(student.Id, out var pages) || pages.Count == 0)
                    continue;

                // 跨正反面多页合并该生作答结果。
                var mergedResults = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
                foreach (var page in pages)
                {
                    if (page.Grading is not { Count: > 0 }) continue;
                    foreach (var (qId, res) in page.Grading)
                        mergedResults[qId] = res;
                }

                var identity = rosterByKey[key].Identity;
                if (!submissionsByKey.TryGetValue(key, out var prevSub) || batch.UpdatedAt >= prevSub.BatchUpdatedAt)
                {
                    submissionsByKey[key] = new MergedStudentSubmission(identity, mergedResults, batch.UpdatedAt);
                }
            }
        }

        // 同班重名消歧：附注学号后三位，避免名单中出现两个相同名字难以区分。
        foreach (var (key, entry) in rosterByKey)
            nameDupCheck.Add((key, entry.Identity.ClassName, entry.Identity.RawName, entry.Identity.Number));

        var duplicateKeys = nameDupCheck
            .GroupBy(x => (x.ClassName, x.RawName))
            .Where(g => g.Count() > 1)
            .SelectMany(g => g)
            .ToDictionary(x => x.Key, x => FormatDisambigSuffix(x.Number), StringComparer.Ordinal);

        var finalRoster = new List<StudentIdentity>(rosterByKey.Count);
        foreach (var (key, entry) in rosterByKey)
        {
            var identity = entry.Identity;
            if (duplicateKeys.TryGetValue(key, out var suffix) && suffix.Length > 0)
            {
                identity = identity with { DisplayName = $"{identity.RawName}({suffix})" };
                if (submissionsByKey.TryGetValue(key, out var sub))
                    submissionsByKey[key] = sub with { Student = identity };
            }
            finalRoster.Add(identity);
        }

        return (finalRoster, submissionsByKey);
    }

    private static string BuildStudentMergeKey(string className, string rawName, string number, Guid fallbackId)
    {
        if (!string.IsNullOrEmpty(number))
            return $"N|{className}|{number}";
        if (!string.IsNullOrEmpty(rawName))
            return $"M|{className}|{rawName}";
        return $"I|{fallbackId:N}";
    }

    private static string FormatDisambigSuffix(string number)
    {
        if (string.IsNullOrWhiteSpace(number)) return string.Empty;
        var trimmed = number.Trim();
        return trimmed.Length > 3 ? trimmed[^3..] : trimmed;
    }

    private static List<string> ResolveQuestionOrder(
        GradingTemplate? template,
        IEnumerable<MergedStudentSubmission> submissions)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var order = new List<string>();

        if (template is not null)
        {
            foreach (var q in template.Questions)
            {
                if (seen.Add(q.Id))
                    order.Add(q.Id);
            }
        }

        var extras = new List<string>();
        foreach (var sub in submissions)
        {
            foreach (var qId in sub.Results.Keys)
            {
                if (seen.Add(qId))
                    extras.Add(qId);
            }
        }

        extras.Sort(GradingStatistics.QuestionIdComparer);
        order.AddRange(extras);
        return order;
    }

    private static PaperHandoutData BuildPaperHandout(
        IReadOnlyList<StudentIdentity> roster,
        IReadOnlyDictionary<string, MergedStudentSubmission> submissionsByKey,
        IReadOnlyList<string> questionOrder,
        IReadOnlyDictionary<string, GradingQuestion> templateQuestionsById,
        GradingTemplate? template,
        HomeworkReportOptions options,
        bool canCrop)
    {
        var totalStudents = roster.Count;
        var submittedList = submissionsByKey.Values.ToList();
        var submittedCount = submittedList.Count;
        var submissionRate = totalStudents > 0 ? submittedCount / (double)totalStudents : 0d;

        var submittedIds = submittedList.Select(s => s.Student.Id).ToHashSet();
        var unsubmittedNames = roster
            .Where(s => !submittedIds.Contains(s.Id))
            .Select(s => s.DisplayName)
            .ToList();

        var useScoreRate = options.UseScoreRateForPaper;

        // 统计每位已提交学生的个人正确率 / 得分率
        var excellent = new List<string>();
        var good = new List<string>();
        var pass = new List<string>();
        var fail = new List<string>();
        var studentRates = new List<double>(submittedCount);

        foreach (var sub in submittedList.OrderBy(s => s.Student.DisplayName, StringComparer.CurrentCulture))
        {
            var (rate, hasData) = ComputePersonalRate(sub.Results, questionOrder, useScoreRate);
            if (!hasData) continue;
            studentRates.Add(rate);
            if (rate >= 0.90d) excellent.Add(sub.Student.DisplayName);
            else if (rate >= 0.80d) good.Add(sub.Student.DisplayName);
            else if (rate >= 0.60d) pass.Add(sub.Student.DisplayName);
            else fail.Add(sub.Student.DisplayName);
        }

        var ratedCount = studentRates.Count;
        var avgRate = ratedCount > 0 ? studentRates.Average() : 0d;
        var excRate = ratedCount > 0 ? excellent.Count / (double)ratedCount : 0d;
        var goodRate = ratedCount > 0 ? good.Count / (double)ratedCount : 0d;
        var passRate = options.PassRateMode == ReportPassRateMode.Cumulative60Plus
            ? (ratedCount > 0 ? (excellent.Count + good.Count + pass.Count) / (double)ratedCount : 0d)
            : (ratedCount > 0 ? pass.Count / (double)ratedCount : 0d);
        var passRateLabel = options.PassRateMode == ReportPassRateMode.Cumulative60Plus ? "及格率" : "合格率";

        var tiers = new List<ReportTierGroup>
        {
            new("优秀", "【90%~100%】", excellent.Count, excRate, excellent, "teal"),
            new("良好", "【80%~90%）", good.Count, goodRate, good, "indigo"),
            new("合格", "【60%~80%）", pass.Count, ratedCount > 0 ? pass.Count / (double)ratedCount : 0d, pass, "purple"),
            new("待合格", "【0%~60%）", fail.Count, ratedCount > 0 ? fail.Count / (double)ratedCount : 0d, fail, "amber"),
        };

        // 逐题详情统计
        var allQuestions = new List<ReportQuestionDetail>(questionOrder.Count);
        var adviceKey = new List<string>();       // 重点讲评 [40%, 60%)
        var adviceSelective = new List<string>(); // 选择性讲解 [0%, 40%)
        var adviceHint = new List<string>();      // 思维点拨 [60%, 85%)
        var adviceSelf = new List<string>();      // 自主纠错 [85%, 100%]

        var adviceKeyLabels = new List<string>();
        var adviceSelectiveLabels = new List<string>();
        var adviceHintLabels = new List<string>();
        var adviceSelfLabels = new List<string>();

        foreach (var qId in questionOrder)
        {
            templateQuestionsById.TryGetValue(qId, out var tq);
            var displayLabel = BuildQuestionDisplayLabel(qId, tq);
            var promptText = !string.IsNullOrWhiteSpace(tq?.Label)
                ? tq.Label.Trim()
                : $"第 {qId} 题";

            var correct = 0;
            var partial = 0;
            var incorrect = 0;
            var blank = 0;
            var unreadable = 0;
            var sumEarned = 0d;
            var sumMax = 0d;
            var wrongList = new List<ReportStudentMark>();
            var correctList = new List<ReportStudentMark>();
            var fallbackCorrectAnswers = new Dictionary<string, int>(StringComparer.Ordinal);
            var fallbackSolvedAnswers = new Dictionary<string, int>(StringComparer.Ordinal);
            var isEssay = tq?.IsEssay == true;

            foreach (var sub in submittedList.OrderBy(s => s.Student.DisplayName, StringComparer.CurrentCulture))
            {
                if (!sub.Results.TryGetValue(qId, out var res)) continue;
                if (res.IsEssay || res.EssayReport is not null) isEssay = true;

                var (earned, max) = GradingMarkRenderer.ResolveScores(res);
                sumEarned += earned;
                sumMax += max;

                if (!string.IsNullOrWhiteSpace(res.CorrectAnswer))
                {
                    var key = res.CorrectAnswer.Trim();
                    fallbackCorrectAnswers[key] = fallbackCorrectAnswers.GetValueOrDefault(key) + 1;
                }
                if (!string.IsNullOrWhiteSpace(res.ModelSolvedAnswer))
                {
                    var key = res.ModelSolvedAnswer.Trim();
                    fallbackSolvedAnswers[key] = fallbackSolvedAnswers.GetValueOrDefault(key) + 1;
                }

                switch (res.Verdict)
                {
                    case GradingVerdict.Correct:
                        correct++;
                        correctList.Add(new ReportStudentMark(sub.Student.Id, sub.Student.DisplayName));
                        break;
                    case GradingVerdict.Partial:
                        partial++;
                        wrongList.Add(new ReportStudentMark(sub.Student.Id, sub.Student.DisplayName, "半对"));
                        break;
                    case GradingVerdict.Incorrect:
                        incorrect++;
                        wrongList.Add(new ReportStudentMark(sub.Student.Id, sub.Student.DisplayName));
                        break;
                    case GradingVerdict.Blank:
                        blank++;
                        wrongList.Add(new ReportStudentMark(sub.Student.Id, sub.Student.DisplayName, "未答"));
                        break;
                    default:
                        unreadable++;
                        break;
                }
            }

            var graded = correct + partial + incorrect + blank;
            var correctRate = graded > 0 ? correct / (double)graded : 0d;
            var avgScoreRate = sumMax > 0d ? sumEarned / sumMax : correctRate;
            var effectiveRate = useScoreRate ? avgScoreRate : correctRate;
            var wrongTotal = incorrect + partial + blank;
            var isMajorityWrong = graded > 0 && wrongTotal * 2 > graded;

            string adviceName;
            if (graded == 0)
            {
                adviceName = "未批改";
            }
            else if (effectiveRate < 0.40d)
            {
                adviceName = "选择性讲解";
                adviceSelective.Add(qId);
                adviceSelectiveLabels.Add(ShortQuestionTag(qId));
            }
            else if (effectiveRate < 0.60d)
            {
                adviceName = "重点讲评";
                adviceKey.Add(qId);
                adviceKeyLabels.Add(ShortQuestionTag(qId));
            }
            else if (effectiveRate < 0.85d)
            {
                adviceName = "思维点拨";
                adviceHint.Add(qId);
                adviceHintLabels.Add(ShortQuestionTag(qId));
            }
            else
            {
                adviceName = "自主纠错";
                adviceSelf.Add(qId);
                adviceSelfLabels.Add(ShortQuestionTag(qId));
            }

            var refAnswer = !string.IsNullOrWhiteSpace(tq?.Answer)
                ? tq.Answer.Trim()
                : fallbackCorrectAnswers.Count > 0
                    ? fallbackCorrectAnswers.OrderByDescending(kv => kv.Value).First().Key
                    : fallbackSolvedAnswers.Count > 0
                        ? fallbackSolvedAnswers.OrderByDescending(kv => kv.Value).First().Key
                        : "（未提供参考答案）";

            var maxScore = tq?.Score is > 0d
                ? tq.Score
                : graded > 0 && sumMax > 0d ? Math.Round(sumMax / graded, 2) : 0d;

            ReportQuestionCropSpec? cropSpec = null;
            if (canCrop && tq is not null && tq.Rect.IsUsable)
            {
                var refPage = tq.PageNumber ?? tq.ReferencePageNumber ?? 1;
                cropSpec = new ReportQuestionCropSpec(Math.Max(1, refPage), tq.Rect);
            }

            allQuestions.Add(new ReportQuestionDetail(
                QuestionId: qId,
                DisplayLabel: displayLabel,
                PromptText: promptText,
                ReferenceAnswer: refAnswer,
                Rubric: string.IsNullOrWhiteSpace(tq?.Rubric) ? null : tq.Rubric.Trim(),
                MaxScore: maxScore,
                GradedCount: graded,
                CorrectCount: correct,
                PartialCount: partial,
                IncorrectCount: incorrect,
                BlankCount: blank,
                UnreadableCount: unreadable,
                CorrectRate: correctRate,
                AverageScoreRate: avgScoreRate,
                AverageScore: graded > 0 ? Math.Round(sumEarned / graded, 2) : 0d,
                IsMajorityWrong: isMajorityWrong,
                AdviceGroupName: adviceName,
                WrongStudents: wrongList,
                CorrectStudents: correctList,
                IsEssayQuestion: isEssay,
                CropSpec: cropSpec));
        }

        // 对齐图 3 顺序：重点讲评、选择性讲解、思维点拨、自主纠错
        var adviceGroups = new List<ReportAdviceGroup>
        {
            new("重点讲评", "【40%~60%）", adviceKey, adviceKeyLabels),
            new("选择性讲解", "【0%~40%）", adviceSelective, adviceSelectiveLabels),
            new("思维点拨", "【60%~85%）", adviceHint, adviceHintLabels),
            new("自主纠错", "【85%~100%] ", adviceSelf, adviceSelfLabels),
        };
        adviceGroups[3] = adviceGroups[3] with { RangeLabel = "【85%~100%】" };

        var selectedLecture = SelectLectureQuestions(allQuestions, options);

        return new PaperHandoutData(
            TotalStudents: totalStudents,
            SubmittedCount: submittedCount,
            SubmissionRate: submissionRate,
            UnsubmittedNames: unsubmittedNames,
            AverageRate: avgRate,
            ExcellentRate: excRate,
            GoodRate: goodRate,
            PassRate: passRate,
            PassRateLabel: passRateLabel,
            UsesScoreRate: useScoreRate,
            StudentTiers: tiers,
            AdviceGroups: adviceGroups,
            AllQuestions: allQuestions,
            SelectedLectureQuestions: selectedLecture);
    }

    /// <summary>按预设或手动勾选集合筛出「要讲的题目」。</summary>
    public static IReadOnlyList<ReportQuestionDetail> SelectLectureQuestions(
        IReadOnlyList<ReportQuestionDetail> allQuestions,
        HomeworkReportOptions options)
    {
        if (options.CustomQuestionIds is { } custom)
        {
            return allQuestions.Where(q => custom.Contains(q.QuestionId)).ToList();
        }

        return options.QuestionFilterPreset switch
        {
            ReportQuestionFilterPreset.MajorityWrong => allQuestions.Where(q => q.IsMajorityWrong).ToList(),
            ReportQuestionFilterPreset.Below60 => allQuestions.Where(q => q.GradedCount > 0 && EffectiveRate(q, options.UseScoreRateForPaper) < 0.60d).ToList(),
            ReportQuestionFilterPreset.Below85 => allQuestions.Where(q => q.GradedCount > 0 && EffectiveRate(q, options.UseScoreRateForPaper) < 0.85d).ToList(),
            _ => allQuestions.Where(q => q.GradedCount > 0).ToList(),
        };
    }

    private static double EffectiveRate(ReportQuestionDetail q, bool useScoreRate) =>
        useScoreRate ? q.AverageScoreRate : q.CorrectRate;

    private static EssayHandoutData BuildEssayHandout(
        IReadOnlyList<StudentIdentity> roster,
        IReadOnlyDictionary<string, MergedStudentSubmission> submissionsByKey,
        GradingTemplate? template,
        HomeworkReportOptions options)
    {
        var essayRecords = new List<(StudentIdentity Student, EssayEvaluationReport Report)>();
        foreach (var sub in submissionsByKey.Values)
        {
            // 若同生有多篇作文报告，取分值最高（通常是大作文）的一篇作为本份作文讲义主报告。
            var best = sub.Results.Values
                .Select(r => r.EssayReport)
                .Where(r => r is not null)
                .OrderByDescending(r => r!.MaxScore)
                .ThenByDescending(r => r!.EarnedScore)
                .FirstOrDefault();
            if (best is not null)
                essayRecords.Add((sub.Student, best));
        }

        var totalStudents = roster.Count;
        var submittedCount = essayRecords.Count;
        var submissionRate = totalStudents > 0 ? submittedCount / (double)totalStudents : 0d;

        var submittedIds = essayRecords.Select(r => r.Student.Id).ToHashSet();
        var unsubmittedNames = roster
            .Where(s => !submittedIds.Contains(s.Id))
            .Select(s => s.DisplayName)
            .ToList();

        var maxScore = essayRecords.Count > 0
            ? essayRecords.Max(r => r.Report.MaxScore > 0d ? r.Report.MaxScore : 50d)
            : (template?.EssayConfig?.TotalScore is > 0d ? template.EssayConfig.TotalScore : 50d);

        var scores = essayRecords.Select(r => r.Report.EarnedScore).ToList();
        var avgScore = scores.Count > 0 ? scores.Average() : 0d;
        var highScore = scores.Count > 0 ? scores.Max() : 0d;
        var lowScore = scores.Count > 0 ? scores.Min() : 0d;

        // 学生分层（过滤 0 人档，对齐图 1「人数为0的档位不展示」）
        var tierDefs = options.EssayTierPreset == EssayTierPreset.DetailedAPlusToD
            ? new (string Name, double MinRatio, string ColorKey)[]
            {
                ("A+", 0.90d, "green"),
                ("A", 0.85d, "teal"),
                ("B+", 0.78d, "indigo"),
                ("B", 0.70d, "blue"),
                ("C", 0.60d, "purple"),
                ("D", 0.00d, "amber"),
            }
            : new (string Name, double MinRatio, string ColorKey)[]
            {
                ("A", 0.84d, "teal"),
                ("B", 0.74d, "indigo"),
                ("C", 0.60d, "purple"),
                ("D", 0.00d, "amber"),
            };

        var tierBuckets = tierDefs.Select(_ => new List<(string Name, double Score)>()).ToArray();
        foreach (var rec in essayRecords)
        {
            var ratio = maxScore > 0d ? rec.Report.EarnedScore / maxScore : 0d;
            var idx = tierDefs.Length - 1;
            for (var i = 0; i < tierDefs.Length; i++)
            {
                if (ratio >= tierDefs[i].MinRatio)
                {
                    idx = i;
                    break;
                }
            }
            tierBuckets[idx].Add((rec.Student.DisplayName, rec.Report.EarnedScore));
        }

        var studentTiers = new List<ReportTierGroup>();
        for (var i = 0; i < tierDefs.Length; i++)
        {
            if (tierBuckets[i].Count == 0) continue;
            var names = tierBuckets[i].OrderBy(x => x.Name, StringComparer.CurrentCulture).Select(x => x.Name).ToList();
            var minS = tierBuckets[i].Min(x => x.Score);
            var maxS = tierBuckets[i].Max(x => x.Score);
            var rangeLabel = Math.Abs(maxS - minS) < 0.01d
                ? $"{minS:0.##}分"
                : $"{minS:0.##}分-{maxS:0.##}分";
            studentTiers.Add(new ReportTierGroup(
                tierDefs[i].Name,
                rangeLabel,
                names.Count,
                submittedCount > 0 ? names.Count / (double)submittedCount : 0d,
                names,
                tierDefs[i].ColorKey));
        }

        // 文体分布（取占比最高文体的评分维度统计，对齐图 1）
        var genreGroups = essayRecords
            .GroupBy(r => NormalizeGenre(r.Report))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        var dominantGenre = genreGroups.FirstOrDefault()?.Key ?? "作文";
        var genreDistText = genreGroups.Count > 0
            ? string.Join("，", genreGroups.Select(g => $"{g.Key}{g.Count()}人"))
            : "暂无作文记录";
        var dominantRecords = genreGroups.FirstOrDefault()?.ToList() ?? [];

        var dimensionStats = BuildEssayDimensionStats(dominantRecords);

        // 精彩描写：优先高分学生，先每人轮取 1 条避免同一人刷屏，再按需补足上限。
        var highlights = CollectEssayHighlights(essayRecords, Math.Clamp(options.EssayHighlightMaxCount, 0, 40));

        // 底部学生成绩表
        var scoreEntries = essayRecords
            .OrderByDescending(r => r.Report.EarnedScore)
            .ThenBy(r => r.Student.Number, StringComparer.Ordinal)
            .ThenBy(r => r.Student.DisplayName, StringComparer.CurrentCulture)
            .Select(r => new EssayStudentScoreEntry(
                r.Student.Id,
                r.Student.DisplayName,
                r.Student.Number,
                ShortenStudentNumber(r.Student.Number, options.EssayShortenStudentNumber),
                r.Report.EarnedScore,
                r.Report.MaxScore > 0d ? r.Report.MaxScore : maxScore,
                ResolveEssayDisplayTier(r.Report.EarnedScore, r.Report.MaxScore > 0d ? r.Report.MaxScore : maxScore, tierDefs)))
            .ToList();

        return new EssayHandoutData(
            MaxScore: maxScore,
            AverageScore: Math.Round(avgScore, 1),
            HighestScore: highScore,
            LowestScore: lowScore,
            TotalStudents: totalStudents,
            SubmittedCount: submittedCount,
            SubmissionRate: submissionRate,
            UnsubmittedNames: unsubmittedNames,
            StudentTiers: studentTiers,
            DominantGenre: dominantGenre,
            GenreDistributionText: genreDistText,
            DimensionStats: dimensionStats,
            Highlights: highlights,
            StudentScores: scoreEntries);
    }

    private static string NormalizeGenre(EssayEvaluationReport report)
    {
        if (!string.IsNullOrWhiteSpace(report.DetectedGenre))
            return report.DetectedGenre.Trim();
        return report.Subject == EssaySubject.English ? "英语作文" : "记叙文";
    }

    private static IReadOnlyList<EssayDimensionStat> BuildEssayDimensionStats(
        IReadOnlyList<(StudentIdentity Student, EssayEvaluationReport Report)> records)
    {
        if (records.Count == 0) return [];

        // 对齐图 1：A+ ≥ 94%，A ≥ 85%，B ≥ 75%，C ≥ 60%，D < 60%
        var dimTiers = new (string Label, double LowRatio, double HighRatio, string ColorKey)[]
        {
            ("A+", 0.94d, 1.00d, "green"),
            ("A", 0.85d, 0.94d, "teal"),
            ("B", 0.75d, 0.85d, "indigo"),
            ("C", 0.60d, 0.75d, "purple"),
            ("D", 0.00d, 0.60d, "amber"),
        };

        var dimOrder = new List<string>();
        var dimSamples = new Dictionary<string, List<(string StudentName, double Score, double MaxScore)>>(StringComparer.Ordinal);

        foreach (var rec in records)
        {
            if (rec.Report.Dimensions is not { Count: > 0 } dims) continue;
            foreach (var dim in dims)
            {
                var name = dim.Name?.Trim() ?? string.Empty;
                if (name.Length == 0 || dim.MaxScore <= 0d) continue;
                if (!dimSamples.TryGetValue(name, out var list))
                {
                    dimOrder.Add(name);
                    list = [];
                    dimSamples[name] = list;
                }
                list.Add((rec.Student.DisplayName, Math.Clamp(dim.Score, 0d, dim.MaxScore), dim.MaxScore));
            }
        }

        var result = new List<EssayDimensionStat>(dimOrder.Count);
        foreach (var dimName in dimOrder)
        {
            var items = dimSamples[dimName];
            var dimMax = items.Max(x => x.MaxScore);
            var avg = items.Average(x => x.Score);

            var buckets = dimTiers.Select(_ => new List<string>()).ToArray();
            foreach (var item in items.OrderBy(x => x.StudentName, StringComparer.CurrentCulture))
            {
                var ratio = item.MaxScore > 0d ? item.Score / item.MaxScore : 0d;
                var idx = dimTiers.Length - 1;
                for (var i = 0; i < dimTiers.Length; i++)
                {
                    if (ratio >= dimTiers[i].LowRatio)
                    {
                        idx = i;
                        break;
                    }
                }
                buckets[idx].Add(item.StudentName);
            }

            var segments = new List<EssayDimensionSegment>();
            for (var i = 0; i < dimTiers.Length; i++)
            {
                if (buckets[i].Count == 0) continue;
                var lowVal = Math.Round(dimMax * dimTiers[i].LowRatio, 1);
                var highVal = Math.Round(dimMax * dimTiers[i].HighRatio, 1);
                var rangeText = $"{lowVal:0.#}分~{highVal:0.#}分";
                segments.Add(new EssayDimensionSegment(
                    dimTiers[i].Label,
                    rangeText,
                    buckets[i].Count,
                    buckets[i].Count / (double)items.Count,
                    dimTiers[i].ColorKey));
            }

            result.Add(new EssayDimensionStat(
                dimName,
                dimMax,
                Math.Round(avg, 1),
                segments,
                buckets[0],
                buckets[^1]));
        }

        return result;
    }

    private static IReadOnlyList<EssayHighlightEntry> CollectEssayHighlights(
        IReadOnlyList<(StudentIdentity Student, EssayEvaluationReport Report)> records,
        int maxCount)
    {
        if (maxCount <= 0 || records.Count == 0) return [];

        var sorted = records
            .OrderByDescending(r => r.Report.EarnedScore)
            .ThenBy(r => r.Student.DisplayName, StringComparer.CurrentCulture)
            .ToList();

        var picked = new List<EssayHighlightEntry>(Math.Min(maxCount, sorted.Count * 2));
        var perStudent = new List<(string Name, double Score, List<EssayMarginNote> Notes)>();

        foreach (var rec in sorted)
        {
            var valid = rec.Report.GoodSentences?
                .Where(n => !string.IsNullOrWhiteSpace(n.OriginalSentence) && !string.IsNullOrWhiteSpace(n.Comment))
                .ToList();
            if (valid is { Count: > 0 })
                perStudent.Add((rec.Student.DisplayName, rec.Report.EarnedScore, valid));
        }

        // 轮询取样：保证每名学生先贡献 1 条最佳句子，再依次取第 2、第 3 条。
        var round = 0;
        while (picked.Count < maxCount)
        {
            var addedThisRound = false;
            foreach (var entry in perStudent)
            {
                if (round >= entry.Notes.Count) continue;
                var note = entry.Notes[round];
                picked.Add(new EssayHighlightEntry(
                    entry.Name,
                    note.OriginalSentence.Trim(),
                    note.Comment.Trim(),
                    entry.Score));
                addedThisRound = true;
                if (picked.Count >= maxCount) break;
            }
            if (!addedThisRound) break;
            round++;
        }

        return picked;
    }

    private static string ResolveEssayDisplayTier(
        double score, double maxScore, (string Name, double MinRatio, string ColorKey)[] defs)
    {
        var ratio = maxScore > 0d ? score / maxScore : 0d;
        foreach (var def in defs)
        {
            if (ratio >= def.MinRatio)
                return def.Name;
        }
        return defs[^1].Name;
    }

    private static string ShortenStudentNumber(string number, bool shorten)
    {
        var trimmed = (number ?? string.Empty).Trim();
        if (!shorten || trimmed.Length <= 6) return trimmed;
        return "..." + trimmed[^4..];
    }

    private static ScoreSheetData BuildScoreSheet(
        string title,
        string classLabel,
        IReadOnlyList<StudentIdentity> roster,
        IReadOnlyDictionary<string, MergedStudentSubmission> submissionsByKey,
        IReadOnlyList<string> questionOrder,
        IReadOnlyDictionary<string, GradingQuestion> templateQuestionsById,
        HomeworkReportOptions options)
    {
        var useScoreRate = options.UseScoreRateForPaper;

        // 按 mergeKey 对齐提交记录与全班花名册（未提交学生排在末尾）
        var submissionsById = submissionsByKey.Values
            .GroupBy(s => s.Student.Id)
            .ToDictionary(g => g.Key, g => g.First());

        var rows = new List<ScoreSheetStudentRow>(roster.Count);
        var qStats = questionOrder.Select(qId => new
        {
            Id = qId,
            Label = ShortQuestionTag(qId),
            Template = templateQuestionsById.TryGetValue(qId, out var tq) ? tq : null,
        }).ToArray();

        var qGraded = new int[qStats.Length];
        var qCorrect = new int[qStats.Length];
        var qWrong = new int[qStats.Length];
        var qSumEarned = new double[qStats.Length];
        var qSumMax = new double[qStats.Length];

        foreach (var student in roster)
        {
            if (!submissionsById.TryGetValue(student.Id, out var sub))
            {
                var emptyCells = qStats.Select(qs =>
                    new ScoreSheetCell(ScoreSheetCellKind.NotApplicable, 0d, qs.Template?.Score ?? 0d)).ToArray();
                rows.Add(new ScoreSheetStudentRow(
                    student.Id, student.DisplayName, student.Number, student.ClassName,
                    IsSubmitted: false, PersonalRate: -1d, TotalEarnedScore: 0d, TotalMaxScore: 0d, emptyCells));
                continue;
            }

            var cells = new List<ScoreSheetCell>(qStats.Length);
            var studentEarned = 0d;
            var studentMax = 0d;
            var studentGraded = 0;
            var studentCorrect = 0;

            for (var i = 0; i < qStats.Length; i++)
            {
                var qs = qStats[i];
                if (!sub.Results.TryGetValue(qs.Id, out var res))
                {
                    cells.Add(new ScoreSheetCell(ScoreSheetCellKind.NotApplicable, 0d, qs.Template?.Score ?? 0d));
                    continue;
                }

                var (earned, max) = GradingMarkRenderer.ResolveScores(res);
                var kind = res.Verdict switch
                {
                    GradingVerdict.Correct => ScoreSheetCellKind.Correct,
                    GradingVerdict.Incorrect => ScoreSheetCellKind.Incorrect,
                    GradingVerdict.Partial => ScoreSheetCellKind.Partial,
                    GradingVerdict.Blank => ScoreSheetCellKind.Blank,
                    _ => ScoreSheetCellKind.Unreadable,
                };
                cells.Add(new ScoreSheetCell(kind, earned, max));

                if (kind is ScoreSheetCellKind.Correct or ScoreSheetCellKind.Incorrect or ScoreSheetCellKind.Partial or ScoreSheetCellKind.Blank)
                {
                    studentGraded++;
                    qGraded[i]++;
                    if (kind == ScoreSheetCellKind.Correct)
                    {
                        studentCorrect++;
                        qCorrect[i]++;
                    }
                    else
                    {
                        qWrong[i]++;
                    }
                    studentEarned += earned;
                    studentMax += max;
                    qSumEarned[i] += earned;
                    qSumMax[i] += max;
                }
            }

            var personalRate = useScoreRate
                ? (studentMax > 0d ? studentEarned / studentMax : (studentGraded > 0 ? studentCorrect / (double)studentGraded : 0d))
                : (studentGraded > 0 ? studentCorrect / (double)studentGraded : 0d);

            rows.Add(new ScoreSheetStudentRow(
                student.Id, student.DisplayName, student.Number, student.ClassName,
                IsSubmitted: true, PersonalRate: personalRate,
                TotalEarnedScore: Math.Round(studentEarned, 2),
                TotalMaxScore: Math.Round(studentMax, 2),
                cells));
        }

        // 已提交学生按正确率/总分降序排列，未提交学生统一排在后面（对齐图 4）
        var orderedRows = rows
            .OrderByDescending(r => r.IsSubmitted)
            .ThenByDescending(r => r.PersonalRate)
            .ThenByDescending(r => r.TotalEarnedScore)
            .ThenBy(r => r.DisplayName, StringComparer.CurrentCulture)
            .ToList();

        var columns = new List<ScoreSheetQuestionColumn>(qStats.Length);
        var totalMaxScore = 0d;
        for (var i = 0; i < qStats.Length; i++)
        {
            var qs = qStats[i];
            var max = qs.Template?.Score is > 0d
                ? qs.Template.Score
                : qGraded[i] > 0 && qSumMax[i] > 0d ? Math.Round(qSumMax[i] / qGraded[i], 2) : 0d;
            totalMaxScore += max;
            var avgRate = qGraded[i] > 0
                ? (useScoreRate && qSumMax[i] > 0d ? qSumEarned[i] / qSumMax[i] : qCorrect[i] / (double)qGraded[i])
                : 0d;
            var avgScore = qGraded[i] > 0 ? Math.Round(qSumEarned[i] / qGraded[i], 2) : 0d;
            columns.Add(new ScoreSheetQuestionColumn(qs.Id, qs.Label, max, avgRate, avgScore, qWrong[i]));
        }

        var submittedRows = orderedRows.Where(r => r.IsSubmitted).ToList();
        var classAvgRate = submittedRows.Count > 0 ? submittedRows.Average(r => Math.Max(0d, r.PersonalRate)) : 0d;
        var classAvgScore = submittedRows.Count > 0 ? Math.Round(submittedRows.Average(r => r.TotalEarnedScore), 2) : 0d;

        return new ScoreSheetData(
            Title: title,
            ClassLabel: classLabel,
            ClassAverageRate: classAvgRate,
            ClassAverageScore: classAvgScore,
            TotalMaxScore: Math.Round(totalMaxScore, 2),
            UsesScoreRate: useScoreRate,
            Questions: columns,
            Rows: orderedRows);
    }

    private static (double Rate, bool HasData) ComputePersonalRate(
        IReadOnlyDictionary<string, GradingResult> results,
        IReadOnlyList<string> questionOrder,
        bool useScoreRate)
    {
        var graded = 0;
        var correct = 0;
        var earnedSum = 0d;
        var maxSum = 0d;

        foreach (var qId in questionOrder)
        {
            if (!results.TryGetValue(qId, out var res)) continue;
            if (res.Verdict == GradingVerdict.Unreadable) continue;

            graded++;
            var (earned, max) = GradingMarkRenderer.ResolveScores(res);
            earnedSum += earned;
            maxSum += max;
            if (res.Verdict == GradingVerdict.Correct) correct++;
        }

        if (graded == 0) return (0d, false);
        var rate = useScoreRate && maxSum > 0d ? earnedSum / maxSum : correct / (double)graded;
        return (Math.Clamp(rate, 0d, 1d), true);
    }

    private static string BuildQuestionDisplayLabel(string qId, GradingQuestion? tq)
    {
        if (tq is not null && tq.IsEssay == true)
            return $"第 {qId} 题（作文）";
        return $"第 {qId} 题";
    }

    private static string ShortQuestionTag(string qId) =>
        string.IsNullOrWhiteSpace(qId) ? "?" : qId.Trim();
}
