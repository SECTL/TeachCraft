using Homework.App;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 方案 A（本机空白页检测与一键清理）+ 方案 B（正反同份顺延匹配）：
/// 覆盖纯白色/扫描噪点/黑边阴影/微弱透字/少量作答判定、锚点顺延防溢出边界、
/// 一步撤销（Ctrl+Z 语义）及与 AI 匹配的联动自动顺延。
/// </summary>
public sealed class HomeworkBlankCleanupAndPairingTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "blank-and-pair", Guid.NewGuid().ToString("N"));

    public HomeworkBlankCleanupAndPairingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private sealed class FakeRosterMatchReader : IRosterMatchReader
    {
        private readonly Func<int, RosterMatchReading> _behavior;
        private int _calls;

        public FakeRosterMatchReader(Func<int, RosterMatchReading> behavior) => _behavior = behavior;

        public Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(_behavior(++_calls));
        }
    }

    private string SavePng(string name, int width, int height, Action<SKCanvas, SKBitmap> draw)
    {
        var path = Path.Combine(_root, name + ".png");
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap)) draw(canvas, bitmap);
        using var stream = File.Create(path);
        Assert.True(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private string NewBlankBackPng(string name, bool withEdgeShadowsAndFaintNoise = false) =>
        SavePng(name, 360, 480, (canvas, bmp) =>
        {
            canvas.Clear(SKColor.Parse("#F5F3EE"));
            if (!withEdgeShadowsAndFaintNoise) return;

            // 外缘 3% 扫描仪阴影条
            using var edgePaint = new SKPaint { Color = SKColor.Parse("#2B2A28") };
            canvas.DrawRect(0, 0, bmp.Width, 12, edgePaint);
            canvas.DrawRect(0, bmp.Height - 10, bmp.Width, 10, edgePaint);
            canvas.DrawRect(0, 0, 10, bmp.Height, edgePaint);

            // 微弱透字噪声（亮度差 ~18 < InkDrop 42）
            using var faintPaint = new SKPaint { Color = SKColor.Parse("#E3E0D9") };
            canvas.DrawRect(70, 110, 180, 12, faintPaint);
            canvas.DrawRect(70, 160, 140, 10, faintPaint);
        });

    private string NewWrittenFrontPng(string name, string shortText = "解：B") =>
        SavePng(name, 360, 480, (canvas, _) =>
        {
            canvas.Clear(SKColors.White);
            using var ink = new SKPaint { Color = SKColor.Parse("#141413"), IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 22);
            canvas.DrawText(shortText, 64, 140, SKTextAlign.Left, font, ink);
        });

    private static HomeworkPage AddPage(HomeworkBatch batch, string path)
    {
        Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, "h" + Guid.NewGuid().ToString("N"),
            360, 480, out var page, out var error), error);
        return page!;
    }

    private (HomeworkBatch Batch, HomeworkStudent S1, HomeworkStudent S2) NewRosterBatch()
    {
        var batch = HomeworkBatch.Create("单双面测试批次");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [s1, s2]);
        return (batch, s1, s2);
    }

    // ----------------------------- 方案 A：BlankPageDetector -----------------------------

    [Fact]
    public void BlankPageDetector_PureBlankAndScannerNoiseBackside_AreDetectedAsBlank()
    {
        var purePath = NewBlankBackPng("pure-blank");
        var noisyPath = NewBlankBackPng("noisy-blank", withEdgeShadowsAndFaintNoise: true);

        using var pureDecoded = PageImageDecoder.DecodePreview(purePath, BlankPageDetector.AnalysisMaxEdge);
        using var noisyDecoded = PageImageDecoder.DecodePreview(noisyPath, BlankPageDetector.AnalysisMaxEdge);

        var pureMetrics = BlankPageDetector.AnalyzeBitmap(pureDecoded.Bitmap);
        var noisyMetrics = BlankPageDetector.AnalyzeBitmap(noisyDecoded.Bitmap);

        Assert.True(pureMetrics.IsBlank);
        Assert.True(noisyMetrics.IsBlank);
        Assert.True(noisyMetrics.PaperLuma >= 200);
    }

    [Fact]
    public void BlankPageDetector_WrittenAnswerAndDarkPhoto_AreNotMisclassifiedAsBlank()
    {
        var writtenPath = NewWrittenFrontPng("written", "B");
        var darkPath = SavePng("dark-frame", 360, 480, (canvas, _) => canvas.Clear(SKColor.Parse("#1F1E1B")));

        using var writtenDecoded = PageImageDecoder.DecodePreview(writtenPath, BlankPageDetector.AnalysisMaxEdge);
        using var darkDecoded = PageImageDecoder.DecodePreview(darkPath, BlankPageDetector.AnalysisMaxEdge);

        var writtenMetrics = BlankPageDetector.AnalyzeBitmap(writtenDecoded.Bitmap);
        var darkMetrics = BlankPageDetector.AnalyzeBitmap(darkDecoded.Bitmap);

        Assert.False(writtenMetrics.IsBlank);
        Assert.False(darkMetrics.IsBlank);
    }

    [Fact]
    public void BlankPageDetector_FindUnmatchedBlankPages_SkipsMatchedAndGradedPages()
    {
        var (batch, s1, _) = NewRosterBatch();
        var matchedBlank = AddPage(batch, NewBlankBackPng("matched-blank"));
        var unmatchedBlank = AddPage(batch, NewBlankBackPng("unmatched-blank", withEdgeShadowsAndFaintNoise: true));
        var unmatchedWritten = AddPage(batch, NewWrittenFrontPng("unmatched-written", "姓名：陈屿"));

        batch.Match(matchedBlank.Id, s1.Id);

        var found = BlankPageDetector.FindUnmatchedBlankPages(batch.Pages);

        var only = Assert.Single(found);
        Assert.Equal(unmatchedBlank.Id, only.PageId);
        Assert.DoesNotContain(found, c => c.PageId == matchedBlank.Id || c.PageId == unmatchedWritten.Id);
    }

    // ----------------------------- 方案 B：SequentialContinuationPlanner -----------------------------

    [Fact]
    public void SequentialContinuationPlanner_PairsUnmatchedBackPagesWithAnchorAndPreventsOverflow()
    {
        var (batch, s1, s2) = NewRosterBatch();
        batch.SetExpectedPages(2);

        var orphanLeading = AddPage(batch, NewWrittenFrontPng("orphan"));
        var p1Front = AddPage(batch, NewWrittenFrontPng("p1f"));
        var p1Back = AddPage(batch, NewWrittenFrontPng("p1b"));
        var p1ExtraOverflow = AddPage(batch, NewWrittenFrontPng("p1x"));
        var p2Front = AddPage(batch, NewWrittenFrontPng("p2f"));
        var p2Back = AddPage(batch, NewWrittenFrontPng("p2b"));

        batch.Match(p1Front.Id, s1.Id);
        batch.Match(p2Front.Id, s2.Id);

        var plan = SequentialContinuationPlanner.Plan(batch);

        Assert.Equal(2, plan.Assignments.Count);
        Assert.Equal((p1Back.Id, s1.Id, 2),
            (plan.Assignments[0].PageId, plan.Assignments[0].StudentId, plan.Assignments[0].TargetPageNumber));
        Assert.Equal((p2Back.Id, s2.Id, 2),
            (plan.Assignments[1].PageId, plan.Assignments[1].StudentId, plan.Assignments[1].TargetPageNumber));
        Assert.Equal(1, plan.SkippedWithoutAnchor);
        Assert.Equal(1, plan.SkippedStudentFull);
        Assert.DoesNotContain(plan.Assignments, a => a.PageId == orphanLeading.Id || a.PageId == p1ExtraOverflow.Id);
    }

    // ----------------------------- VM 端到端与一步撤销 -----------------------------

    [Fact]
    public async Task BatchWorkspace_RemoveBlankPages_DeletesAllInOneUndoStep()
    {
        var (batch, s1, s2) = NewRosterBatch();
        var f1 = AddPage(batch, NewWrittenFrontPng("f1", "苏晚晴"));
        var b1 = AddPage(batch, NewBlankBackPng("b1", withEdgeShadowsAndFaintNoise: true));
        var f2 = AddPage(batch, NewWrittenFrontPng("f2", "陈屿"));
        var b2 = AddPage(batch, NewBlankBackPng("b2"));
        batch.Match(f1.Id, s1.Id);
        batch.Match(f2.Id, s2.Id);

        var vm = new BatchWorkspaceViewModel(batch);
        var candidates = await vm.DetectBlankUnmatchedPagesAsync(null, CancellationToken.None);

        Assert.Equal([b1.Id, b2.Id], candidates.Select(c => c.PageId).ToArray());

        var removed = vm.RemovePages(candidates.Select(c => c.PageId).ToList());
        Assert.Equal(2, removed);
        Assert.Equal(2, batch.Pages.Count);
        Assert.Equal(0, batch.UnmatchedCount);
        Assert.True(vm.CanUndo);
        Assert.Equal("清理空白页", vm.UndoLabel);

        // 一步撤销：恢复全部 4 页且保持原顺序与匹配状态
        vm.Undo();
        Assert.Equal(4, batch.Pages.Count);
        Assert.Equal(2, batch.UnmatchedCount);
        Assert.Equal(s1.Id, batch.Pages[0].StudentId);
        Assert.Null(batch.Pages[1].StudentId);
    }

    [Fact]
    public async Task BatchWorkspace_ApplySequentialAndAutoPairAfterAiMatch_WorkAndUndoCleanly()
    {
        var (batch, s1, s2) = NewRosterBatch();
        var f1 = AddPage(batch, NewWrittenFrontPng("f1", "苏晚晴"));
        var b1 = AddPage(batch, NewWrittenFrontPng("b1", "背面第 3 题"));
        var f2 = AddPage(batch, NewWrittenFrontPng("f2", "陈屿"));
        var b2 = AddPage(batch, NewWrittenFrontPng("b2", "背面第 3 题"));

        batch.SetMatchRegion(new NormalizedRect(0.05, 0.05, 0.4, 0.15));
        var vm = new BatchWorkspaceViewModel(batch)
        {
            ExpectedPagesPerStudent = 2,
            AutoPairContinuationAfterAiMatch = true,
        };

        // AI 只在正面（第 1、3 次调用）读出姓名，背面（第 2、4 次）读不到姓名
        var reader = new FakeRosterMatchReader(call => call switch
        {
            1 => new RosterMatchReading("苏晚晴", "01", 0.96, false, null, "fake", DateTimeOffset.UtcNow),
            3 => new RosterMatchReading("陈屿", "02", 0.95, false, null, "fake", DateTimeOffset.UtcNow),
            _ => new RosterMatchReading(null, null, 0.2, true, "未写姓名", "fake", DateTimeOffset.UtcNow),
        });

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default with { AiMatchingEnabled = true },
            null, CancellationToken.None);

        Assert.Equal(0, batch.UnmatchedCount);
        Assert.Equal(s1.Id, f1.StudentId);
        Assert.Equal(s1.Id, b1.StudentId);
        Assert.Equal(s2.Id, f2.StudentId);
        Assert.Equal(s2.Id, b2.StudentId);
        Assert.Equal("AI 匹配", vm.UndoLabel);

        // 一步撤销整个 AI 匹配 + 顺延匹配，再测试手动 ApplySequentialContinuation（从 1 页扩容到 2 页）
        vm.Undo();
        Assert.Equal(4, batch.UnmatchedCount);

        batch.SetExpectedPages(1);
        batch.Match(f1.Id, s1.Id);
        batch.Match(f2.Id, s2.Id);
        var vmStandalone = new BatchWorkspaceViewModel(batch);
        var pairedCount = vmStandalone.ApplySequentialContinuation(expandExpectedToTwoIfNeeded: true);

        Assert.Equal(2, pairedCount);
        Assert.Equal(2, vmStandalone.ExpectedPagesPerStudent);
        Assert.Equal(s1.Id, b1.StudentId);
        Assert.Equal(s2.Id, b2.StudentId);
        Assert.Equal("顺延匹配", vmStandalone.UndoLabel);
    }
}
