using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.App;
using Homework.App.Agent;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 操作顺序守卫 Wave 2B（Todo 7）：
/// 验证 Agent 工具（set_expected_pages / assign_page_student / rematch_pages / regrade_targets / override_grades）
/// 与外部同步写回（HomeworkExternalSyncApplicator）的撤销栈一致性、Rematch 清旧识别、
/// 飞行中人工改判保护与非编辑态失败拒绝。
/// 全部使用合成姓名与临时目录。
/// </summary>
public sealed class HomeworkAgentUndoTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "agent-undo-tests", Guid.NewGuid().ToString("N"));

    public HomeworkAgentUndoTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论
        }
    }

    private sealed class InMemorySettingsStore(HomeworkGradingSettings initial) : IHomeworkGradingSettingsStore
    {
        private HomeworkGradingSettings _current = initial;

        string IHomeworkGradingSettingsStore.Path => ":memory:";
        public HomeworkGradingSettings Load() => _current;
        public void Save(HomeworkGradingSettings settings) => _current = settings.Normalized();
        public bool TrySave(HomeworkGradingSettings settings)
        {
            _current = settings.Normalized();
            return true;
        }
        public string? LastError => null;
    }

    private sealed class DelegateGradingEngine(
        Func<SKBitmap, GradingQuestion, GradingAnswerSource, GradingResult> handler) : IGradingEngine
    {
        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(handler(crop, question, source));
        }
    }

    private sealed class DelegateRosterReader(
        Func<SKBitmap, RosterMatchReading> handler) : IRosterMatchReader
    {
        public Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(handler(crop));
        }
    }

    private string CreatePagePng(string fileName, int width = 800, int height = 1100)
    {
        var path = Path.Combine(_root, fileName);
        using var bmp = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(SKColors.White);
        using var fs = File.Create(path);
        Assert.True(bmp.Encode(fs, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private static PageRecognition Recognition(string digits) =>
        new(RecognitionMethod.FillIn, digits, 0.95d, null, DateTimeOffset.UtcNow);

    private (
        BatchWorkspaceViewModel Workspace,
        HomeworkBatch Batch,
        HomeworkPage Page1,
        HomeworkStudent Stu1,
        HomeworkStudent Stu2,
        GradingTemplate Template,
        FileGradingTemplateStore TemplateStore) CreateFixture()
    {
        var batch = HomeworkBatch.Create("数学练习");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");
        batch.LoadRoster([cls], [s1, s2]);
        batch.SetMatchRegion(new NormalizedRect(0.05d, 0.05d, 0.35d, 0.10d));

        var p1Path = CreatePagePng($"p1-{Guid.NewGuid():N}.png");
        Assert.True(batch.TryAddPage(p1Path, HomeworkPageKind.Image, 1, "h1", 800, 1100, out var p1, out _));
        batch.Match(p1!.Id, s1.Id);

        var q1Rect = new NormalizedRect(0.10d, 0.15d, 0.80d, 0.20d);
        var q2Rect = new NormalizedRect(0.10d, 0.45d, 0.80d, 0.20d);
        var template = new GradingTemplate(
            Guid.NewGuid(), "数学练习模板", 800, 1100,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points,
            [
                new GradingQuestion("1", "第 1 题", q1Rect, "A", 4d),
                new GradingQuestion("2", "第 2 题", q2Rect, "B", 6d),
            ]);

        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = new(GradingVerdict.Incorrect, "C", "A", "A", 0.90d, "第1题答错", "init", DateTimeOffset.UtcNow, q1Rect, 0d),
            ["2"] = new(GradingVerdict.Incorrect, "D", "B", "B", 0.90d, "第2题答错", "init", DateTimeOffset.UtcNow, q2Rect, 0d),
        });

        var templateStore = new FileGradingTemplateStore(Path.Combine(_root, "templates-" + Guid.NewGuid().ToString("N")));
        templateStore.Save(template);

        var workspace = new BatchWorkspaceViewModel(batch);
        var settings = new HomeworkGradingSettings(
            Enabled: true,
            AiMatchingEnabled: true,
            BaseUrl: "https://api.example.test/v1",
            Model: "vision-test",
            ApiKey: "sk-test-key",
            MaxParallelism: 2,
            DoublePass: false);
        workspace.ConfigureGrading(settings, templateStore.List());
        workspace.SelectedGradingTemplate = workspace.GradingTemplates[0];

        return (workspace, batch, p1, s1, s2, template, templateStore);
    }

    private static MasterAgentToolExecutor CreateExecutor(
        BatchWorkspaceViewModel workspace,
        IGradingTemplateStore templateStore,
        IGradingEngine? gradingEngine = null,
        IRosterMatchReader? rosterReader = null)
    {
        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(
            Enabled: true,
            AiMatchingEnabled: true,
            BaseUrl: "https://api.example.test/v1",
            Model: "vision-test",
            ApiKey: "sk-test-key",
            MaxParallelism: 2,
            DoublePass: false));
        return new MasterAgentToolExecutor(
            workspace,
            settingsStore,
            templateStore,
            _ => gradingEngine ?? new NoopGradingEngine(),
            _ => rosterReader ?? new NoopGradingEngine(),
            () => { });
    }

    [Fact]
    public async Task SetExpectedPages_RecordsOnUndoStack_AndUndoRestoresOriginalValue()
    {
        var (workspace, batch, _, _, _, _, templateStore) = CreateFixture();
        var executor = CreateExecutor(workspace, templateStore);
        Assert.Equal(1, batch.ExpectedPagesPerStudent);
        Assert.False(workspace.CanUndo);

        var outcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("t1", "set_expected_pages", """{"expectedPages":3}"""),
            CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.True(outcome.Badge.IsUndoable);
        Assert.Equal(3, batch.ExpectedPagesPerStudent);
        Assert.Equal(3m, workspace.ExpectedPagesPerStudent);
        Assert.True(workspace.CanUndo);
        Assert.Equal("设置应交页数", workspace.UndoLabel);

        workspace.Undo();

        Assert.Equal(1, batch.ExpectedPagesPerStudent);
        Assert.Equal(1m, workspace.ExpectedPagesPerStudent);
        Assert.False(workspace.CanUndo);
    }

    [Fact]
    public async Task SetExpectedPages_SameValue_ReportsNotUndoable_AndDoesNotPushUndo()
    {
        var (workspace, batch, _, _, _, _, templateStore) = CreateFixture();
        var executor = CreateExecutor(workspace, templateStore);
        Assert.Equal(1, batch.ExpectedPagesPerStudent);

        var outcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("t1", "set_expected_pages", """{"expectedPages":1}"""),
            CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.False(outcome.Badge.IsUndoable);
        Assert.False(workspace.CanUndo);
        Assert.Equal(1, batch.ExpectedPagesPerStudent);
    }

    [Fact]
    public async Task SetExpectedPages_OnCommittedBatch_FailsWithoutMutating()
    {
        var (workspace, batch, _, _, _, _, templateStore) = CreateFixture();
        batch.Commit();
        var executor = CreateExecutor(workspace, templateStore);

        var outcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("t1", "set_expected_pages", """{"expectedPages":4}"""),
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.False(outcome.Badge.IsUndoable);
        Assert.Equal(1, batch.ExpectedPagesPerStudent);
        Assert.False(workspace.CanUndo);
    }

    [Fact]
    public async Task AssignPageStudent_RematchToDifferentStudent_ClearsStaleRecognition_AndNoOpNotUndoable()
    {
        var (workspace, batch, p1, s1, s2, _, templateStore) = CreateFixture();
        var staleRec = Recognition("001");
        batch.SetRecognition(p1.Id, staleRec);
        var originalGrading = p1.Grading;
        var executor = CreateExecutor(workspace, templateStore);

        // 1. 指派给同一学生且无其他变更：不得压入撤销栈且 isUndoable=false
        var sameArgs = JsonSerializer.Serialize(new
        {
            assignments = new[] { new { pageId = p1.Id, studentId = s1.Id } },
        });
        var sameOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("a0", "assign_page_student", sameArgs),
            CancellationToken.None);

        Assert.True(sameOutcome.Success);
        Assert.False(sameOutcome.Badge.IsUndoable);
        Assert.False(workspace.CanUndo);
        Assert.Equal(s1.Id, p1.StudentId);
        Assert.Equal(staleRec, p1.Recognition);

        // 2. 改派给另一名学生：走 Rematch 清掉旧识别，保留批改，入撤销栈且可撤销恢复
        var rematchArgs = JsonSerializer.Serialize(new
        {
            assignments = new[] { new { pageId = p1.Id, studentId = s2.Id } },
        });
        var rematchOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("a1", "assign_page_student", rematchArgs),
            CancellationToken.None);

        Assert.True(rematchOutcome.Success);
        Assert.True(rematchOutcome.Badge.IsUndoable);
        Assert.True(workspace.CanUndo);
        Assert.Equal(s2.Id, p1.StudentId);
        Assert.Null(p1.Recognition);
        Assert.Same(originalGrading, p1.Grading);

        workspace.Undo();
        Assert.Equal(s1.Id, p1.StudentId);
        Assert.Equal(staleRec, p1.Recognition);

        // 3. unmatch 撤回匹配时同步清除旧识别
        var unmatchArgs = JsonSerializer.Serialize(new
        {
            assignments = new[] { new { pageId = p1.Id, unmatch = true } },
        });
        var unmatchOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("a2", "assign_page_student", unmatchArgs),
            CancellationToken.None);

        Assert.True(unmatchOutcome.Success);
        Assert.True(unmatchOutcome.Badge.IsUndoable);
        Assert.Null(p1.StudentId);
        Assert.Null(p1.Recognition);

        // 4. 对已未匹配且无旧识别/建议的页再次 unmatch：无变化，isUndoable=false
        var noopUnmatch = await executor.ExecuteAsync(
            new MasterAgentToolCall("a3", "assign_page_student", unmatchArgs),
            CancellationToken.None);
        Assert.True(noopUnmatch.Success);
        Assert.False(noopUnmatch.Badge.IsUndoable);
    }

    [Fact]
    public async Task RegradeTargets_RespectsInFlightManualOverride_AndFailsIfBatchCommittedMidFlight()
    {
        // Part A：异步重批飞行期间老师手改第 1 题，写回不得覆盖手工改判；第 2 题正常更新
        var (workspace, _, p1, _, _, _, templateStore) = CreateFixture();
        var manualTriggered = false;
        var engineA = new DelegateGradingEngine((_, q, _) =>
        {
            if (q.Id == "1" && !manualTriggered)
            {
                manualTriggered = true;
                workspace.OverrideVerdict(p1.Id, "1", GradingVerdict.Partial);
            }
            return new GradingResult(
                GradingVerdict.Correct,
                StudentAnswer: "A",
                CorrectAnswer: q.Answer,
                ModelSolvedAnswer: q.Answer,
                Confidence: 0.98d,
                Reason: "模型重批全对",
                Model: "vision-test",
                GradedAt: DateTimeOffset.UtcNow,
                Rect: q.Rect,
                Score: q.Score);
        });
        var executorA = CreateExecutor(workspace, templateStore, gradingEngine: engineA);

        var outcomeA = await executorA.ExecuteAsync(
            new MasterAgentToolCall("rg1", "regrade_targets", """{"verdictFilter":"all","overrideManual":false}"""),
            CancellationToken.None);

        Assert.True(outcomeA.Success);
        Assert.True(outcomeA.Badge.IsUndoable);
        Assert.True(p1.Grading!["1"].IsManual);
        Assert.Equal(GradingVerdict.Partial, p1.Grading["1"].Verdict);
        Assert.Equal(GradingVerdict.Correct, p1.Grading["2"].Verdict);
        Assert.False(p1.Grading["2"].IsManual);

        // Part A2：仅重批第 1 题，但飞行中被老师全部手改 → 写回 0 变化，不压假撤销步且 isUndoable=false
        var (workspaceA2, _, p1A2, _, _, _, templateStoreA2) = CreateFixture();
        var engineA2 = new DelegateGradingEngine((_, q, _) =>
        {
            workspaceA2.OverrideVerdict(p1A2.Id, "1", GradingVerdict.Partial);
            return new GradingResult(
                GradingVerdict.Correct, "A", q.Answer, q.Answer, 0.98d, null,
                "vision-test", DateTimeOffset.UtcNow, q.Rect, q.Score);
        });
        var executorA2 = CreateExecutor(workspaceA2, templateStoreA2, gradingEngine: engineA2);
        var outcomeA2 = await executorA2.ExecuteAsync(
            new MasterAgentToolCall("rg2", "regrade_targets", """{"questionIds":["1"],"overrideManual":false}"""),
            CancellationToken.None);

        Assert.True(outcomeA2.Success);
        Assert.False(outcomeA2.Badge.IsUndoable);
        Assert.True(p1A2.Grading!["1"].IsManual);
        Assert.Equal(GradingVerdict.Partial, p1A2.Grading["1"].Verdict);
        Assert.Equal("改判第 1 题", workspaceA2.UndoLabel);

        // Part B：异步重批飞行期间批次被提交 → 写回必须返回失败且不改写成绩
        var (workspaceB, batchB, p1B, _, _, _, templateStoreB) = CreateFixture();
        var engineB = new DelegateGradingEngine((_, q, _) =>
        {
            if (batchB.State == HomeworkBatchState.Editing)
                batchB.Commit();
            return new GradingResult(
                GradingVerdict.Correct, "A", q.Answer, q.Answer, 0.99d, null,
                "vision-test", DateTimeOffset.UtcNow, q.Rect, q.Score);
        });
        var executorB = CreateExecutor(workspaceB, templateStoreB, gradingEngine: engineB);

        var outcomeB = await executorB.ExecuteAsync(
            new MasterAgentToolCall("rg3", "regrade_targets", """{"questionIds":["2"]}"""),
            CancellationToken.None);

        Assert.False(outcomeB.Success);
        Assert.False(outcomeB.Badge.IsUndoable);
        Assert.Equal(GradingVerdict.Incorrect, p1B.Grading!["2"].Verdict);
    }

    [Fact]
    public async Task RematchPages_OverwriteClearsStaleRecognition_PreservesNewSuggestion_AndFailsIfCommittedMidFlight()
    {
        // Part A：overwriteExisting 跨学生改匹配应清旧识别，同时保留新写入的待确认建议
        var (workspace, batch, p1, _, s2, _, templateStore) = CreateFixture();
        var cls = batch.Classes[0];
        var s3 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "003", "林青雪");
        batch.LoadRoster([cls], [batch.Students[0], s2, s3]);
        batch.SetRecognition(p1.Id, Recognition("001"));
        batch.Match(p1.Id, batch.Students[0].Id);

        var suggestedReader = new DelegateRosterReader(_ => new RosterMatchReading(
            "林青宇", null, 0.72d, Ambiguous: true, "接近林青雪", "vision-test", DateTimeOffset.UtcNow));
        var executorA = CreateExecutor(workspace, templateStore, rosterReader: suggestedReader);

        var argsA = JsonSerializer.Serialize(new
        {
            pageIds = new[] { p1.Id },
            overwriteExisting = true,
        });
        var outcomeA = await executorA.ExecuteAsync(
            new MasterAgentToolCall("rm1", "rematch_pages", argsA),
            CancellationToken.None);

        Assert.True(outcomeA.Success);
        Assert.True(outcomeA.Badge.IsUndoable);
        Assert.Equal(s3.Id, p1.StudentId);
        Assert.Null(p1.Recognition);
        Assert.NotNull(p1.MatchSuggestion);
        Assert.True(p1.MatchSuggestion!.NeedsConfirmation);

        // Part B：飞行期间批次提交 → 必须返回失败，不假成功
        var (workspaceB, batchB, p1B, s1B, _, _, templateStoreB) = CreateFixture();
        var commitReader = new DelegateRosterReader(_ =>
        {
            if (batchB.State == HomeworkBatchState.Editing)
                batchB.Commit();
            return new RosterMatchReading("陈屿", "002", 0.99d, false, null, "vision-test", DateTimeOffset.UtcNow);
        });
        var executorB = CreateExecutor(workspaceB, templateStoreB, rosterReader: commitReader);

        var argsB = JsonSerializer.Serialize(new
        {
            pageIds = new[] { p1B.Id },
            overwriteExisting = true,
        });
        var outcomeB = await executorB.ExecuteAsync(
            new MasterAgentToolCall("rm2", "rematch_pages", argsB),
            CancellationToken.None);

        Assert.False(outcomeB.Success);
        Assert.False(outcomeB.Badge.IsUndoable);
        Assert.Equal(s1B.Id, p1B.StudentId);
    }

    [Fact]
    public async Task OverrideGrades_NoOpSameValue_ReportsNotUndoable_AndDoesNotPushUndo()
    {
        var (workspace, _, p1, _, _, _, templateStore) = CreateFixture();
        var executor = CreateExecutor(workspace, templateStore);

        var args = JsonSerializer.Serialize(new
        {
            overrides = new[]
            {
                new { pageId = p1.Id, questionId = "2", verdict = "Correct", score = 6.0 },
            },
        });

        var first = await executor.ExecuteAsync(
            new MasterAgentToolCall("ov1", "override_grades", args),
            CancellationToken.None);
        Assert.True(first.Success);
        Assert.True(first.Badge.IsUndoable);
        Assert.True(workspace.CanUndo);

        // 撤销清理后，对同一页再次施加完全相同的人工改判应识别为无变化
        var second = await executor.ExecuteAsync(
            new MasterAgentToolCall("ov2", "override_grades", args),
            CancellationToken.None);
        Assert.True(second.Success);
        Assert.False(second.Badge.IsUndoable);

        // 验证撤销栈只压入 1 步（撤销一次即回到初始 Incorrect）
        workspace.Undo();
        Assert.Equal(GradingVerdict.Incorrect, p1.Grading!["2"].Verdict);
        Assert.False(workspace.CanUndo);
    }

    [Fact]
    public void ExternalSync_ApplyAiMatches_OverwriteClearsStaleRecognition_AndApplyAiGradingsSkipsNoOp()
    {
        var (_, batch, p1, s1, s2, template, _) = CreateFixture();
        batch.SetRecognition(p1.Id, Recognition("001"));
        var originalGrading = p1.Grading;

        // 1. ApplyAiMatches(overwriteExisting: true) 跨学生改派应清旧 Recognition，同时保留新 MatchSuggestion
        var matchArgs = new JsonObject
        {
            ["matches"] = new JsonArray
            {
                new JsonObject
                {
                    ["pageId"] = p1.Id.ToString(),
                    ["studentId"] = s2.Id.ToString(),
                    ["status"] = "Suggested",
                    ["needsConfirmation"] = true,
                    ["overwriteExisting"] = true,
                    ["reason"] = "AI 建议改归陈屿，请确认",
                },
            },
        };
        var matchResult = HomeworkExternalSyncApplicator.ApplyAiMatches(batch, matchArgs);

        Assert.Equal(1, matchResult.AppliedCount);
        Assert.Equal(1, matchResult.SuggestedCount);
        Assert.Equal(s2.Id, p1.StudentId);
        Assert.Null(p1.Recognition);
        Assert.NotNull(p1.MatchSuggestion);
        Assert.True(p1.MatchSuggestion!.NeedsConfirmation);
        Assert.Contains("陈屿", p1.MatchSuggestion.Reason);
        Assert.Same(originalGrading, p1.Grading);

        // 2. ApplyAiMatches Unmatched + overwriteExisting: true 也同步清理旧识别
        batch.SetRecognition(p1.Id, Recognition("002"));
        var unmatchArgs = new JsonObject
        {
            ["matches"] = new JsonArray
            {
                new JsonObject
                {
                    ["pageId"] = p1.Id.ToString(),
                    ["status"] = "Unmatched",
                    ["overwriteExisting"] = true,
                    ["reason"] = "姓名被遮挡",
                },
            },
        };
        HomeworkExternalSyncApplicator.ApplyAiMatches(batch, unmatchArgs);
        Assert.Null(p1.StudentId);
        Assert.Null(p1.Recognition);

        // 3. ApplyAiGradings：全部题目因 IsManual 被跳过时，不得调用 SetGrading、不得计入 GradedPagesCount、不得压入假撤销步
        batch.Match(p1.Id, s1.Id);
        var manualGrading = new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = new(GradingVerdict.Incorrect, "C", "A", "A", 1.0d, "老师确认", "Teacher",
                DateTimeOffset.UtcNow, template.Questions[0].Rect, 0d, IsManual: true),
        };
        batch.SetGrading(p1.Id, manualGrading);
        var ws2 = new BatchWorkspaceViewModel(batch);
        Assert.False(ws2.CanUndo);

        HomeworkExternalGradingApplyResult? gradeResult = null;
        var gradeArgs = new JsonObject
        {
            ["gradings"] = new JsonArray
            {
                new JsonObject
                {
                    ["pageId"] = p1.Id.ToString(),
                    ["results"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["questionId"] = "1",
                            ["verdict"] = "Correct",
                            ["readAnswer"] = "A",
                        },
                    },
                },
            },
        };
        ws2.ApplyExternalMutation("WorkBuddy 实时批改", b =>
        {
            gradeResult = HomeworkExternalSyncApplicator.ApplyAiGradings(b, gradeArgs, template);
        });

        Assert.NotNull(gradeResult);
        Assert.Equal(0, gradeResult!.GradedPagesCount);
        Assert.Equal(0, gradeResult.GradedQuestionCount);
        Assert.Same(manualGrading, p1.Grading);
        Assert.False(ws2.CanUndo);
    }
}
