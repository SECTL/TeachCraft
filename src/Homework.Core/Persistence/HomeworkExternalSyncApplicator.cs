using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace Homework.Core.Persistence;

public sealed record HomeworkExternalSkippedEntry(string? TargetId, string Reason);

public sealed record HomeworkExternalMatchApplyResult(
    int AppliedCount,
    int MatchedCount,
    int SuggestedCount,
    int UnmatchedNoteCount,
    int AutoPairedCount,
    Guid? HighlightPageId,
    Guid? FirstSuggestedPageId,
    IReadOnlyList<ExternalActivityEntry> LogEntries,
    IReadOnlyList<HomeworkExternalSkippedEntry> Skipped);

public sealed record HomeworkExternalGradingApplyResult(
    int GradedPagesCount,
    int GradedQuestionCount,
    int ManualReviewQuestionsCount,
    Guid? FirstPageId,
    IReadOnlyList<ExternalActivityEntry> LogEntries,
    IReadOnlyList<HomeworkExternalSkippedEntry> Skipped);

/// <summary>
/// 外部（WorkBuddy / MCP / Live IPC）匹配与批改写回的单一领域引擎：
/// 无论通过运行中窗口的内存工作区（进撤销栈）还是通过离线快照（fallback），
/// 均复用本类的容量检查、待确认建议、背面顺延与模板坐标继承逻辑。
/// </summary>
public static class HomeworkExternalSyncApplicator
{
    public static bool TryParseNormalizedRect(JsonObject obj, [NotNullWhen(true)] out NormalizedRect? rect)
    {
        rect = null;
        var x = ReadDouble(obj, "x");
        var y = ReadDouble(obj, "y");
        var w = ReadDouble(obj, "width");
        var h = ReadDouble(obj, "height");
        if (!x.HasValue || !y.HasValue || !w.HasValue || !h.HasValue) return false;
        var candidate = new NormalizedRect(x.Value, y.Value, w.Value, h.Value).Clamp();
        if (!candidate.IsUsable) return false;
        rect = candidate;
        return true;
    }

    public static HomeworkExternalMatchApplyResult ApplyAiMatches(
        HomeworkBatch batch,
        JsonObject args,
        bool defaultAutoPairContinuation = false)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(args);

        if (args["matchRegion"] is JsonObject regionObj && TryParseNormalizedRect(regionObj, out var parsedRegion))
            batch.SetMatchRegion(parsedRegion);

        var matchesArr = args["matches"] as JsonArray ?? new JsonArray();
        var autoPairContinuation = ReadBool(args, "autoPairContinuation") ?? defaultAutoPairContinuation;

        var pageById = batch.Pages.ToDictionary(p => p.Id);
        var studentById = batch.Students.ToDictionary(s => s.Id);

        var applied = 0;
        var matchedCount = 0;
        var suggestedCount = 0;
        var unmatchedNoteCount = 0;
        var autoPairedCount = 0;
        var skipped = new List<HomeworkExternalSkippedEntry>();
        var logEntries = new List<ExternalActivityEntry>();
        var nowLabel = DateTimeOffset.Now.ToString("HH:mm:ss");
        Guid? firstHighlightPageId = null;
        Guid? firstSuggestedPageId = null;

        foreach (var entryNode in matchesArr)
        {
            if (entryNode is not JsonObject entry)
            {
                skipped.Add(new(null, "存在非 JSON 对象条目。"));
                continue;
            }

            var pageIdText = ReadString(entry, "pageId");
            if (!Guid.TryParse(pageIdText, out var pageId) || !pageById.TryGetValue(pageId, out var page))
            {
                skipped.Add(new(pageIdText, "找不到对应的作业页（pageId 无效）。"));
                continue;
            }

            var overwrite = ReadBool(entry, "overwriteExisting") ?? false;
            var statusRaw = (ReadString(entry, "status") ?? string.Empty).Trim();
            var reason = ReadString(entry, "reason")?.Trim();
            var studentIdText = ReadString(entry, "studentId");
            Guid? studentId = null;
            if (!string.IsNullOrWhiteSpace(studentIdText))
            {
                if (!Guid.TryParse(studentIdText, out var parsedSid) || !studentById.ContainsKey(parsedSid))
                {
                    skipped.Add(new(pageId.ToString(), $"找不到对应学生（studentId 无效：{studentIdText}）。"));
                    continue;
                }
                studentId = parsedSid;
            }

            if (string.IsNullOrEmpty(statusRaw))
            {
                var needsConf = ReadBool(entry, "needsConfirmation") ?? false;
                statusRaw = studentId is null ? "Unmatched" : (needsConf ? "Suggested" : "Matched");
            }

            if (page.StudentId is not null && !overwrite && page.StudentId != studentId)
            {
                skipped.Add(new(pageId.ToString(), "该页已匹配其他学生，未启用 overwriteExisting。"));
                continue;
            }

            if (string.Equals(statusRaw, "Unmatched", StringComparison.OrdinalIgnoreCase) || studentId is null)
            {
                if (overwrite)
                {
                    if (page.StudentId is not null)
                        batch.Unmatch(pageId);
                    if (page.Recognition is not null)
                        batch.SetRecognition(pageId, null);
                }
                var unmatchedReason = string.IsNullOrWhiteSpace(reason) ? "WorkBuddy 未能识别出明确归属。" : reason;
                batch.SetMatchSuggestion(pageId, new PageMatchSuggestion(false, unmatchedReason));
                unmatchedNoteCount++;
                applied++;
                firstHighlightPageId ??= pageId;
                if (logEntries.Count < 8)
                    logEntries.Add(new ExternalActivityEntry(nowLabel, "未匹配", $"第{page.Index + 1}页", unmatchedReason, "warning", pageId));
                continue;
            }

            var sid = studentId.Value;
            var studentName = studentById[sid].Name;
            var currentForStudent = batch.PagesOf(sid).Count(p => p.Id != pageId);
            if (currentForStudent >= batch.ExpectedPagesPerStudent)
            {
                batch.SetMatchSuggestion(pageId, new PageMatchSuggestion(
                    false, "AI 读到的学生已达应交页数上限，请人工匹配。"));
                unmatchedNoteCount++;
                applied++;
                firstHighlightPageId ??= pageId;
                if (logEntries.Count < 8)
                    logEntries.Add(new ExternalActivityEntry(nowLabel, "超限", $"第{page.Index + 1}页 · {studentName}", "已达应交页数上限，请人工确认", "warning", pageId));
                continue;
            }

            batch.Rematch(pageId, sid);

            var isSuggested = string.Equals(statusRaw, "Suggested", StringComparison.OrdinalIgnoreCase)
                || (ReadBool(entry, "needsConfirmation") ?? false);

            if (isSuggested)
            {
                var sugReason = string.IsNullOrWhiteSpace(reason) ? "WorkBuddy 建议匹配，请老师复核姓名。" : reason;
                batch.SetMatchSuggestion(pageId, new PageMatchSuggestion(true, sugReason));
                suggestedCount++;
                firstSuggestedPageId ??= pageId;
                if (logEntries.Count < 8)
                    logEntries.Add(new ExternalActivityEntry(nowLabel, "AI建议", $"第{page.Index + 1}页 → {studentName}", sugReason, "warning", pageId));
            }
            else
            {
                batch.SetMatchSuggestion(pageId, null);
                matchedCount++;
                if (logEntries.Count < 8)
                    logEntries.Add(new ExternalActivityEntry(nowLabel, "匹配", $"第{page.Index + 1}页 → {studentName}", string.IsNullOrWhiteSpace(reason) ? "直接匹配" : reason, "success", pageId));
            }

            applied++;
            firstHighlightPageId ??= pageId;
        }

        if (autoPairContinuation && batch.ExpectedPagesPerStudent >= 2)
        {
            var plan = SequentialContinuationPlanner.Plan(batch, batch.ExpectedPagesPerStudent);
            foreach (var item in plan.Assignments)
            {
                batch.Rematch(item.PageId, item.StudentId);
                autoPairedCount++;
            }
        }

        var highlight = firstSuggestedPageId ?? firstHighlightPageId;
        return new HomeworkExternalMatchApplyResult(
            applied, matchedCount, suggestedCount, unmatchedNoteCount, autoPairedCount,
            highlight, firstSuggestedPageId, logEntries, skipped);
    }

    public static HomeworkExternalGradingApplyResult ApplyAiGradings(
        HomeworkBatch batch,
        JsonObject args,
        GradingTemplate? template)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(args);

        var gradingsArr = args["gradings"] as JsonArray ?? new JsonArray();
        var questionById = template?.Questions.ToDictionary(q => q.Id, StringComparer.Ordinal)
            ?? new Dictionary<string, GradingQuestion>(StringComparer.Ordinal);
        var defaultShowScore = template?.ScoreMode == GradingScoreMode.Points;
        var modelName = ReadString(args, "modelName")?.Trim();
        if (string.IsNullOrWhiteSpace(modelName)) modelName = "WorkBuddy";
        var preserveManualGrades = ReadBool(args, "preserveManualGrades") ?? true;

        var pageById = batch.Pages.ToDictionary(p => p.Id);
        var gradedPagesCount = 0;
        var gradedQuestionCount = 0;
        var manualReviewQuestionsCount = 0;
        var skipped = new List<HomeworkExternalSkippedEntry>();
        var logEntries = new List<ExternalActivityEntry>();
        var nowLabel = DateTimeOffset.Now.ToString("HH:mm:ss");
        Guid? firstPageId = null;

        foreach (var pageEntryNode in gradingsArr)
        {
            if (pageEntryNode is not JsonObject pageEntry)
            {
                skipped.Add(new(null, "存在非 JSON 对象条目。"));
                continue;
            }

            var pageIdText = ReadString(pageEntry, "pageId");
            if (!Guid.TryParse(pageIdText, out var pageId) || !pageById.TryGetValue(pageId, out var page))
            {
                skipped.Add(new(pageIdText, "找不到对应的作业页（pageId 无效）。"));
                continue;
            }

            if (!pageEntry.TryGetPropertyValue("results", out var resNode) || resNode is not JsonArray resArr || resArr.Count == 0)
            {
                skipped.Add(new(pageId.ToString(), "results 不能为空。"));
                continue;
            }

            var origGrading = page.Grading;
            var nextDict = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
            if (origGrading is not null)
            {
                foreach (var (existingKey, existingResult) in origGrading)
                    nextDict[existingKey] = existingResult;
            }

            var pageChanged = false;
            var pageAddedQuestions = 0;
            var pageAddedReviewQuestions = 0;

            foreach (var rNode in resArr)
            {
                if (rNode is not JsonObject rObj) continue;
                var qid = ReadString(rObj, "questionId")?.Trim();
                if (string.IsNullOrWhiteSpace(qid)) continue;

                if (preserveManualGrades && nextDict.TryGetValue(qid, out var existing) && existing.IsManual)
                    continue;

                var verdictText = ReadString(rObj, "verdict") ?? "Unreadable";
                if (!Enum.TryParse<GradingVerdict>(verdictText.Trim(), ignoreCase: true, out var verdict))
                    verdict = GradingVerdict.Unreadable;

                questionById.TryGetValue(qid, out var templateQ);
                var rect = new NormalizedRect(0.05d, 0.05d, 0.9d, 0.2d);
                if (rObj["region"] is JsonObject customReg && TryParseNormalizedRect(customReg, out var parsedRect))
                    rect = parsedRect;
                else if (templateQ is not null && templateQ.Rect.IsUsable)
                    rect = templateQ.Rect;
                else if (nextDict.TryGetValue(qid, out var oldQ) && oldQ.Rect.IsUsable)
                    rect = oldQ.Rect;

                var defaultMax = templateQ?.Score ?? (verdict == GradingVerdict.Correct ? 5d : 0d);
                var score = ReadDouble(rObj, "score")
                    ?? (verdict == GradingVerdict.Correct
                        ? defaultMax
                        : verdict is GradingVerdict.Incorrect or GradingVerdict.Blank ? 0d : defaultMax * 0.5d);
                var showScore = ReadBool(rObj, "showScore") ?? defaultShowScore;
                var needsManualReview = ReadBool(rObj, "needsManualReview")
                    ?? (verdict is GradingVerdict.Partial or GradingVerdict.Unreadable);
                var confidence = ReadDouble(rObj, "confidence");
                if (confidence.HasValue) confidence = Math.Clamp(confidence.Value, 0d, 1d);

                var answerRect = ResolveAnswerRect(rObj, rect, verdict, nextDict.GetValueOrDefault(qid)?.AnswerRect);
                var subMarks = ResolveSubMarks(rObj, rect, verdict, nextDict.GetValueOrDefault(qid)?.SubMarks);

                var result = new GradingResult(
                    Verdict: verdict,
                    StudentAnswer: ReadString(rObj, "readAnswer") ?? ReadString(rObj, "studentAnswer"),
                    CorrectAnswer: ReadString(rObj, "expectedAnswer") ?? ReadString(rObj, "correctAnswer") ?? templateQ?.Answer,
                    ModelSolvedAnswer: ReadString(rObj, "modelSolvedAnswer"),
                    Confidence: confidence,
                    Reason: ReadString(rObj, "errorReason") ?? ReadString(rObj, "summary") ?? ReadString(rObj, "reason"),
                    Model: modelName,
                    GradedAt: DateTimeOffset.UtcNow,
                    Rect: rect,
                    Score: Math.Max(0d, score),
                    Unstable: false,
                    NeedsManualReview: needsManualReview,
                    ReviewReason: ReadString(rObj, "reviewReason")
                        ?? (needsManualReview ? (verdict == GradingVerdict.Unreadable ? "无法可靠识读，请老师复核" : "存在疑点，请老师复核") : null),
                    TeacherNote: null,
                    ShowScore: showScore,
                    IsManual: false,
                    AnswerRect: answerRect,
                    SubMarks: subMarks,
                    MaxScore: ReadDouble(rObj, "maxScore") ?? ReadDouble(rObj, "max_score") ?? templateQ?.Score,
                    StepBreakdown: ReadString(rObj, "stepBreakdown") ?? ReadString(rObj, "step_breakdown"),
                    IsObjective: ReadBool(rObj, "isObjective") ?? ReadBool(rObj, "is_objective"));

                if (nextDict.TryGetValue(qid, out var prevResult) && GradingResultValuesEqual(prevResult, result))
                    continue;

                nextDict[qid] = result;
                pageChanged = true;
                pageAddedQuestions++;
                if (needsManualReview) pageAddedReviewQuestions++;
            }

            if (pageChanged && nextDict.Count > 0 && !GradingsEqual(origGrading, nextDict))
            {
                batch.SetGrading(pageId, nextDict);
                gradedPagesCount++;
                gradedQuestionCount += pageAddedQuestions;
                manualReviewQuestionsCount += pageAddedReviewQuestions;
                firstPageId ??= pageId;
                if (logEntries.Count < 8)
                {
                    var pageReview = nextDict.Values.Count(v => v.NeedsManualReview);
                    var tone = pageReview > 0 ? "warning" : "success";
                    var student = page.StudentId is { } sid
                        ? batch.Students.FirstOrDefault(s => s.Id == sid)?.Name
                        : null;
                    var targetLabel = string.IsNullOrEmpty(student)
                        ? $"第{page.Index + 1}页"
                        : $"第{page.Index + 1}页 · {student}";
                    var outcome = pageReview > 0
                        ? $"写入 {nextDict.Count} 题 · 待复核 {pageReview} 题"
                        : $"写入 {nextDict.Count} 题";
                    logEntries.Add(new ExternalActivityEntry(nowLabel, "批改", targetLabel, outcome, tone, pageId));
                }
            }
        }

        return new HomeworkExternalGradingApplyResult(
            gradedPagesCount, gradedQuestionCount, manualReviewQuestionsCount,
            firstPageId, logEntries, skipped);
    }

    private static NormalizedRect? ResolveAnswerRect(
        JsonObject rObj,
        NormalizedRect questionRect,
        GradingVerdict verdict,
        NormalizedRect? existingAnswerRect)
    {
        if (verdict == GradingVerdict.Blank)
            return null;

        foreach (var key in new[] { "answerRect", "answerRegion", "answer_rect" })
        {
            if (rObj[key] is JsonObject pageAnsObj && TryParseNormalizedRect(pageAnsObj, out var pageAns))
                return pageAns;
        }

        if (rObj["cropAnswerRect"] is JsonObject cropAnsObj
            && TryParseNormalizedRect(cropAnsObj, out var cropAns))
        {
            return GradingRegionCropper.MapCropRectToPage(questionRect, RosterMatchOptions.MarginRatio, cropAns);
        }

        return existingAnswerRect;
    }

    private static IReadOnlyList<GradingSubMark>? ResolveSubMarks(
        JsonObject rObj,
        NormalizedRect questionRect,
        GradingVerdict verdict,
        IReadOnlyList<GradingSubMark>? existingSubMarks)
    {
        if (verdict == GradingVerdict.Blank)
            return null;

        if (!rObj.TryGetPropertyValue("subMarks", out var node) || node is not JsonArray arr)
            return existingSubMarks;

        var list = new List<GradingSubMark>();
        foreach (var entry in arr)
        {
            if (entry is not JsonObject subObj) continue;
            var vRaw = ReadString(subObj, "verdict");
            if (string.IsNullOrWhiteSpace(vRaw) || !Enum.TryParse<GradingVerdict>(vRaw.Trim(), ignoreCase: true, out var subVerdict))
                continue;
            var subAnswerRect = ResolveAnswerRect(subObj, questionRect, subVerdict, null);
            var label = ReadString(subObj, "label") ?? ReadString(subObj, "id");
            list.Add(new GradingSubMark(
                string.IsNullOrWhiteSpace(label) ? null : label.Trim(),
                subVerdict,
                subAnswerRect));
        }

        return list.Count > 0 ? list : null;
    }

    private static bool GradingsEqual(
        IReadOnlyDictionary<string, GradingResult>? left,
        IReadOnlyDictionary<string, GradingResult>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || !GradingResultValuesEqual(value, other))
                return false;
        }
        return true;
    }

    private static bool GradingResultValuesEqual(GradingResult left, GradingResult right)
    {
        if (ReferenceEquals(left, right)) return true;
        return left.Verdict == right.Verdict
            && string.Equals(left.StudentAnswer, right.StudentAnswer, StringComparison.Ordinal)
            && string.Equals(left.CorrectAnswer, right.CorrectAnswer, StringComparison.Ordinal)
            && string.Equals(left.ModelSolvedAnswer, right.ModelSolvedAnswer, StringComparison.Ordinal)
            && Nullable.Equals(left.Confidence, right.Confidence)
            && string.Equals(left.Reason, right.Reason, StringComparison.Ordinal)
            && string.Equals(left.Model, right.Model, StringComparison.Ordinal)
            && left.Rect == right.Rect
            && left.Score.Equals(right.Score)
            && left.Unstable == right.Unstable
            && left.NeedsManualReview == right.NeedsManualReview
            && string.Equals(left.ReviewReason, right.ReviewReason, StringComparison.Ordinal)
            && string.Equals(left.TeacherNote, right.TeacherNote, StringComparison.Ordinal)
            && left.ShowScore == right.ShowScore
            && left.IsManual == right.IsManual
            && left.AnswerRect == right.AnswerRect
            && Nullable.Equals(left.MaxScore, right.MaxScore)
            && string.Equals(left.StepBreakdown, right.StepBreakdown, StringComparison.Ordinal)
            && Nullable.Equals(left.IsObjective, right.IsObjective)
            && SubMarksEqual(left.SubMarks, right.SubMarks);
    }

    private static bool SubMarksEqual(
        IReadOnlyList<GradingSubMark>? left,
        IReadOnlyList<GradingSubMark>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i]) return false;
        }
        return true;
    }

    private static string? ReadString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? ReadBool(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static double? ReadDouble(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        return null;
    }
}
