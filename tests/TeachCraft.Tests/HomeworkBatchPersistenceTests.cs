using System.Text.Json;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Persistence;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// 辑册本机归档：快照必须把页序、匹配、识别、批改、区域与名单完整带过去；
/// 存储只跳过损坏 / 版本不符的单个文件，不能连累其它归档。
/// 全部使用合成姓名与临时文件。
/// </summary>
public sealed class HomeworkBatchPersistenceTests : IDisposable
{
    private static readonly DateTimeOffset RecognizedAt =
        DateTimeOffset.Parse("2026-12-01T09:30:00+08:00");

    private static readonly NormalizedRect FillInRect = new(0.12d, 0.08d, 0.76d, 0.18d);
    private static readonly NormalizedRect MatchRect = new(0.2d, 0.04d, 0.6d, 0.1d);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "homework-batch-persistence", Guid.NewGuid().ToString("N"));

    public HomeworkBatchPersistenceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响断言结果。
        }
    }

    [Fact]
    public void Snapshot_RoundTripsEveryField()
    {
        var classId = Guid.NewGuid();
        var firstStudentId = Guid.NewGuid();
        var secondStudentId = Guid.NewGuid();
        var batch = HomeworkBatch.Create("批次 1");
        batch.LoadRoster(
            [new HomeworkClass(classId, "八年1班")],
            [
                new HomeworkStudent(firstStudentId, classId, "01", "沈青禾"),
                new HomeworkStudent(secondStudentId, classId, "02", "陆明川"),
            ]);

        var firstSource = CreateSource("page-1.png");
        Assert.True(
            batch.TryAddPage(firstSource, HomeworkPageKind.Image, 1, "hash-1", 1200, 1600,
                out var firstPage, out var firstError),
            firstError);
        var secondSource = CreateSource("page-2.pdf");
        Assert.True(
            batch.TryAddPage(secondSource, HomeworkPageKind.PdfPage, 2, "hash-2", 800, 1000,
                out var secondPage, out var secondError),
            secondError);

        batch.Match(firstPage!.Id, firstStudentId);
        batch.Match(secondPage!.Id, secondStudentId);
        batch.MovePage(secondPage.Id, -1);
        firstPage.FillInRegionOverride = new NormalizedRect(0.05d, 0.1d, 0.9d, 0.12d);
        batch.SetRecognition(
            firstPage.Id,
            new PageRecognition(RecognitionMethod.FillIn, "01", 0.92, null, RecognizedAt));
        batch.SetGrading(
            firstPage.Id,
            new Dictionary<string, GradingResult>
            {
                ["1"] = new(
                    GradingVerdict.Correct, "A", "A", null, 0.95, "答案一致", "fake",
                    RecognizedAt, new NormalizedRect(0.1d, 0.2d, 0.3d, 0.4d), 5d),
                ["2"] = new(
                    GradingVerdict.Partial, "B", "C", "B", 0.7, "步骤不完整", "fake",
                    RecognizedAt, new NormalizedRect(0.5d, 0.2d, 0.3d, 0.4d), 2d,
                    NeedsManualReview: true, ReviewReason: "步骤不完整"),
            });
        batch.SetMatchSuggestion(firstPage.Id, new PageMatchSuggestion(true, "字迹不清晰，但姓名对得上"));
        batch.SetFillInRegion(FillInRect);
        batch.SetMatchRegion(MatchRect);
        batch.SetFillInColumns(4);
        batch.SetExpectedPages(2);

        var updatedAt = DateTimeOffset.Parse("2026-12-04T10:00:00+08:00");
        var snapshot = batch.Snapshot(updatedAt);
        var restored = HomeworkBatch.Restore(snapshot);

        Assert.Equal(batch.Id, restored.Id);
        Assert.Equal("批次 1", restored.Name);
        Assert.Equal(HomeworkBatchState.Editing, restored.State);
        Assert.Equal(2, restored.ExpectedPagesPerStudent);
        Assert.Equal(FillInRect, restored.FillInRegion);
        Assert.Equal(MatchRect, restored.MatchRegion);
        Assert.Equal(4, restored.FillInColumns);
        Assert.Equal(updatedAt, restored.UpdatedAt);
        Assert.Equal(batch.Pages.Count, restored.Pages.Count);
        Assert.Equal([secondPage.Id, firstPage.Id], restored.Pages.Select(p => p.Id).ToArray());
        Assert.Equal(classId, Assert.Single(restored.Classes).Id);
        Assert.Equal(["沈青禾", "陆明川"], restored.Students.Select(s => s.Name).ToArray());

        var restoredFirst = restored.Pages.Single(p => p.Id == firstPage.Id);
        Assert.Equal(firstStudentId, restoredFirst.StudentId);
        Assert.Equal(firstSource, restoredFirst.SourcePath);
        Assert.Equal(HomeworkPageKind.Image, restoredFirst.Kind);
        Assert.Equal(1, restoredFirst.SourcePageNumber);
        Assert.Equal(1200, restoredFirst.PixelWidth);
        Assert.Equal(1600, restoredFirst.PixelHeight);
        Assert.Equal(firstPage.UnknownLabel, restoredFirst.UnknownLabel);
        Assert.Equal("hash-1", restoredFirst.ContentHash);
        Assert.Equal(new NormalizedRect(0.05d, 0.1d, 0.9d, 0.12d), restoredFirst.FillInRegionOverride);
        Assert.Equal("01", restoredFirst.Recognition!.Digits);
        Assert.Equal(0.92d, restoredFirst.Recognition.Confidence);
        Assert.Equal(RecognitionMethod.FillIn, restoredFirst.Recognition.Method);
        Assert.True(restoredFirst.MatchSuggestion!.NeedsConfirmation);
        Assert.Equal("字迹不清晰，但姓名对得上", restoredFirst.MatchSuggestion.Reason);
        Assert.Equal(2, restoredFirst.Grading!.Count);
        Assert.Equal(GradingVerdict.Correct, restoredFirst.Grading["1"].Verdict);
        Assert.Equal(new NormalizedRect(0.1d, 0.2d, 0.3d, 0.4d), restoredFirst.Grading["1"].Rect);
        Assert.Equal(5d, restoredFirst.Grading["1"].Score);
        Assert.True(restoredFirst.Grading["2"].NeedsManualReview);

        var restoredSecond = restored.Pages.Single(p => p.Id == secondPage.Id);
        Assert.Equal(secondStudentId, restoredSecond.StudentId);
        Assert.Equal(HomeworkPageKind.PdfPage, restoredSecond.Kind);
        Assert.Equal(2, restoredSecond.SourcePageNumber);
        Assert.Empty(restoredSecond.Grading ?? new Dictionary<string, GradingResult>());
    }

    [Fact]
    public void Restore_PreservesCommittedState()
    {
        var (batch, _, student, page, _) = CreateMatchedBatch();
        batch.Commit();

        var restored = HomeworkBatch.Restore(batch.Snapshot(RecognizedAt));

        Assert.Equal(HomeworkBatchState.Committed, restored.State);
        Assert.Equal(student.Id, Assert.Single(restored.Pages).StudentId);
        Assert.Throws<HomeworkException>(() => restored.SetExpectedPages(3));
    }

    [Fact]
    public void Restore_RejectsUnsupportedVersion()
    {
        var (batch, _, _, _, _) = CreateMatchedBatch();
        var snapshot = batch.Snapshot(RecognizedAt) with { FormatVersion = 99 };

        var exception = Assert.Throws<HomeworkException>(() => HomeworkBatch.Restore(snapshot));
        Assert.Contains("版本", exception.Message);
    }

    [Fact]
    public void Restore_KeepsPageWhenSourceIsGone()
    {
        var (batch, _, _, page, source) = CreateMatchedBatch();
        var snapshot = batch.Snapshot(RecognizedAt);
        File.Delete(source);

        var restored = HomeworkBatch.Restore(snapshot);

        Assert.Single(restored.Pages);
        Assert.Equal(page.Id, restored.Pages[0].Id);
        Assert.Equal(source, restored.Pages[0].SourcePath);
        Assert.Contains(restored.Warnings, warning => warning.Contains("源文件"));
    }

    [Fact]
    public void Store_SavesListsLoadsAndDeletes()
    {
        var store = new FileHomeworkBatchStore(_root);
        var (batch, _, _, _, _) = CreateMatchedBatch();
        var updatedAt = DateTimeOffset.Parse("2026-12-04T10:00:00+08:00");
        var snapshot = batch.Snapshot(updatedAt);

        Assert.True(store.Save(snapshot));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));

        var listed = Assert.Single(store.List());
        Assert.Equal(batch.Id, listed.Id);
        Assert.Equal(updatedAt, listed.UpdatedAt);
        Assert.NotNull(store.Load(batch.Id));
        Assert.Null(store.Load(Guid.NewGuid()));

        Assert.True(store.Delete(batch.Id));
        Assert.Empty(store.List());
        Assert.True(store.Delete(batch.Id));
    }

    [Fact]
    public void Store_ListsNewestFirst()
    {
        var store = new FileHomeworkBatchStore(_root);
        var (older, _, _, _, _) = CreateMatchedBatch();
        var (newer, _, _, _, _) = CreateMatchedBatch();
        var olderAt = DateTimeOffset.Parse("2026-12-01T08:00:00+08:00");
        var newerAt = DateTimeOffset.Parse("2026-12-02T08:00:00+08:00");
        Assert.True(store.Save(older.Snapshot(olderAt)));
        Assert.True(store.Save(newer.Snapshot(newerAt)));

        var listed = store.List();

        Assert.Equal([newer.Id, older.Id], listed.Select(s => s.Id).ToArray());
    }

    [Fact]
    public void Store_SkipsCorruptAndUnsupportedFiles()
    {
        var store = new FileHomeworkBatchStore(_root);
        var (batch, _, _, _, _) = CreateMatchedBatch();
        var valid = batch.Snapshot(RecognizedAt);
        Assert.True(store.Save(valid));

        File.WriteAllText(Path.Combine(_root, Guid.NewGuid().ToString("D") + ".json"), "{ not json");
        var future = valid with { Id = Guid.NewGuid(), FormatVersion = 99 };
        File.WriteAllText(
            Path.Combine(_root, future.Id.ToString("D") + ".json"),
            JsonSerializer.Serialize(future));

        var listed = Assert.Single(store.List());
        Assert.Equal(valid.Id, listed.Id);
        Assert.NotNull(store.LastError);
        Assert.Null(store.Load(future.Id));
    }

    [Fact]
    public void NoopStore_DoesNotPersist()
    {
        var store = new NoopHomeworkBatchStore();
        var (batch, _, _, _, _) = CreateMatchedBatch();

        Assert.Empty(store.List());
        Assert.True(store.Save(batch.Snapshot(RecognizedAt)));
        Assert.Null(store.Load(batch.Id));
        Assert.True(store.Delete(batch.Id));
        Assert.Null(store.LastError);
    }

    private (HomeworkBatch Batch, HomeworkClass Class, HomeworkStudent Student, HomeworkPage Page, string Source)
        CreateMatchedBatch()
    {
        var classId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var batch = HomeworkBatch.Create("批次 1");
        batch.LoadRoster(
            [new HomeworkClass(classId, "八年1班")],
            [new HomeworkStudent(studentId, classId, "01", "沈青禾")]);

        var source = CreateSource(Guid.NewGuid().ToString("N") + ".png");
        Assert.True(
            batch.TryAddPage(source, HomeworkPageKind.Image, 1, "hash-1", 1200, 1600,
                out var page, out var error),
            error);
        batch.Match(page!.Id, studentId);
        return (batch, batch.Classes[0], batch.Students[0], page, source);
    }

    private string CreateSource(string fileName)
    {
        var path = Path.Combine(_root, fileName);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }
}
