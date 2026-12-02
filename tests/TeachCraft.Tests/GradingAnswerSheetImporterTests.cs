using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 答案卷导入与按题号对齐。全部使用合成 SKBitmap 页面与脚本化假引擎，不联网、不读真实数据；
/// 临时文件在 Dispose 时清理。断言的重点是「缺题留空而不是错位」与两种形态的调用形状。
/// </summary>
public sealed class GradingAnswerSheetImporterTests : IDisposable
{
    private static readonly NormalizedRect Rect1 = new(0.05d, 0.05d, 0.9d, 0.2d);
    private static readonly NormalizedRect Rect2 = new(0.05d, 0.30d, 0.9d, 0.2d);
    private static readonly NormalizedRect Rect3 = new(0.05d, 0.55d, 0.9d, 0.2d);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Grading", "answer-sheet-tests", Guid.NewGuid().ToString("N"));

    public GradingAnswerSheetImporterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 临时目录删不掉不影响测试结论。
        }
    }

    // ------------------------------ 合成数据 ------------------------------

    /// <summary>三题模板；<paramref name="withExistingAnswers"/> 用来验证未读到的题不会被覆盖。</summary>
    private static GradingTemplate Template(
        GradingAnswerSource source = GradingAnswerSource.TeacherAnswerSheet,
        GradingAnswerSheetForm form = GradingAnswerSheetForm.SameLayoutAsPaper,
        bool withExistingAnswers = false) =>
        new(Guid.NewGuid(),
            "合成答案卷模板",
            1000,
            1200,
            source,
            form,
            GradingScoreMode.Correctness,
            [
                new GradingQuestion("1", "第 1 题 计算 25×4", Rect1, withExistingAnswers ? "旧答案一" : null, 5d),
                new GradingQuestion("2", "第 2 题 解方程", Rect2, withExistingAnswers ? "旧答案二" : null, 5d),
                new GradingQuestion("3", "第 3 题 求电压", Rect3, withExistingAnswers ? "旧答案三" : null, 5d),
            ]);

    /// <summary>写一张合成的「答案卷」页面：白底 + 每个题目区域一道黑条，不写任何真实内容。</summary>
    private string WritePage(string name, int width = 1000, int height = 1200)
    {
        var path = Path.Combine(_root, name);
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Fill })
        {
            canvas.Clear(SKColors.White);
            canvas.DrawRect(80, 100, 200, 80, paint);
            canvas.DrawRect(80, 400, 400, 80, paint);
            canvas.DrawRect(80, 700, 600, 80, paint);
        }

        using var stream = File.Create(path);
        bitmap.Encode(stream, SKEncodedImageFormat.Png, 100);
        return path;
    }

    private string WriteBytes(string name, long length)
    {
        var path = Path.Combine(_root, name);
        using var stream = File.Create(path);
        stream.SetLength(length);
        return path;
    }

    private static GradingResult Read(string? answer) =>
        new(GradingVerdict.Correct,
            answer,
            null,
            null,
            1d,
            null,
            "fake",
            DateTimeOffset.UtcNow,
            new NormalizedRect(0d, 0d, 0d, 0d),
            0d);

    // ------------------------------ 假引擎 ------------------------------

    private sealed record EngineCall(GradingQuestion Question, GradingAnswerSource Source);

    private sealed class ScriptedGradingEngine(Func<GradingQuestion, GradingResult> script) : IGradingEngine
    {
        public List<EngineCall> Calls { get; } = [];

        public List<(int Width, int Height)> CropSizes { get; } = [];

        /// <summary>裁片中央扫描线上的黑像素数，用来证明每题裁的是自己的区域。</summary>
        public List<int> DarkRunLengths { get; } = [];

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(new EngineCall(question, source));
            CropSizes.Add((crop.Width, crop.Height));
            DarkRunLengths.Add(CountDarkPixels(crop, crop.Height / 3));
            return Task.FromResult(script(question));
        }

        private static int CountDarkPixels(SKBitmap bitmap, int y)
        {
            var count = 0;
            for (var x = 0; x < bitmap.Width; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.Red < 64 && pixel.Green < 64 && pixel.Blue < 64) count++;
            }

            return count;
        }
    }

    /// <summary>按题号给答案；未知题号返回 null（模拟模型没读到）。</summary>
    private static ScriptedGradingEngine PerQuestionEngine(IReadOnlyDictionary<string, string> answers) =>
        new(question => Read(answers.TryGetValue(question.Id, out var answer) ? answer : null));

    // ------------------------------ 同版式 ------------------------------

    [Fact]
    public async Task SameLayout_ThreePrintedAnswers_AlignsExactlyByQuestionId()
    {
        var pagePath = WritePage("same-layout.png");
        var engine = PerQuestionEngine(new Dictionary<string, string>
        {
            ["1"] = "100",
            ["2"] = "x = 3",
            ["3"] = "5 V",
        });

        var answers = await GradingAnswerSheetImporter.ImportAsync(
            pagePath, Template(), engine, CancellationToken.None);

        Assert.Equal(3, answers.Count);
        Assert.Equal("100", answers["1"]);
        Assert.Equal("x = 3", answers["2"]);
        Assert.Equal("5 V", answers["3"]);

        // 同版式逐题裁切：每题一次调用，裁片尺寸对应模板区域（含 0.004 外扩）。
        Assert.Equal(3, engine.Calls.Count);
        Assert.All(engine.Calls, call => Assert.Equal(GradingAnswerSource.TeacherAnswerSheet, call.Source));
        Assert.Equal(3, engine.CropSizes.Count);
        Assert.InRange(engine.CropSizes[0].Width, 906, 910);
        Assert.InRange(engine.CropSizes[0].Height, 248, 252);
        Assert.InRange(engine.CropSizes[1].Width, 906, 910);
        Assert.InRange(engine.CropSizes[2].Height, 248, 252);

        // 三个区域的黑条长度不同：裁片中央扫描线上的黑像素数必须各自对上，证明没有拿 q1 的裁片冒充 q2/q3。
        Assert.InRange(engine.DarkRunLengths[0], 198, 202);
        Assert.InRange(engine.DarkRunLengths[1], 398, 402);
        Assert.InRange(engine.DarkRunLengths[2], 598, 602);

        // 提示词真的会随引擎调用发出去：BuildUser 是 HttpGradingEngine 组装的用户消息。
        var sentPrompt = GradingPrompt.BuildUser(engine.Calls[0].Question, engine.Calls[0].Source);
        Assert.Contains("打印的答案卷优先", sentPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TeacherOnPaper_ForcesSameLayout_EvenWhenFormSaysSeparate()
    {
        var pagePath = WritePage("on-paper.png");
        var engine = PerQuestionEngine(new Dictionary<string, string>
        {
            ["1"] = "100",
            ["2"] = "x = 3",
            ["3"] = "5 V",
        });
        var template = Template(
            GradingAnswerSource.TeacherOnPaper, GradingAnswerSheetForm.SeparateDocument);

        var answers = await GradingAnswerSheetImporter.ImportAsync(
            pagePath, template, engine, CancellationToken.None);

        Assert.Equal(3, answers.Count);
        Assert.Equal(3, engine.Calls.Count);
        Assert.All(engine.Calls, call => Assert.Equal(GradingAnswerSource.TeacherOnPaper, call.Source));
    }

    [Fact]
    public async Task SameLayout_MissingQuestion_StaysAbsent_AndDoesNotShiftLaterAnswers()
    {
        var pagePath = WritePage("same-layout-missing.png");
        var engine = PerQuestionEngine(new Dictionary<string, string>
        {
            ["1"] = "100",
            ["3"] = "5 V",
        });

        var answers = await GradingAnswerSheetImporter.ImportAsync(
            pagePath, Template(), engine, CancellationToken.None);

        Assert.Equal(2, answers.Count);
        Assert.False(answers.ContainsKey("2"));
        Assert.Equal("5 V", answers["3"]);
    }

    // ------------------------------ 独立文档 ------------------------------

    [Fact]
    public async Task SeparateDocument_NumberedOutput_AlignsExactlyByQuestionId()
    {
        var pagePath = WritePage("separate.png");
        var engine = new ScriptedGradingEngine(_ => Read("1. 100\n2. x = 3\n3. 5 V"));

        var answers = await GradingAnswerSheetImporter.ImportAsync(
            pagePath, Template(form: GradingAnswerSheetForm.SeparateDocument), engine, CancellationToken.None);

        Assert.Equal(3, answers.Count);
        Assert.Equal("100", answers["1"]);
        Assert.Equal("x = 3", answers["2"]);
        Assert.Equal("5 V", answers["3"]);

        // 独立文档整页只问一次，送进去的是整页而不是裁片。
        var call = Assert.Single(engine.Calls);
        Assert.Equal((1000, 1200), Assert.Single(engine.CropSizes));
        var sentPrompt = GradingPrompt.BuildUser(call.Question, call.Source);
        Assert.Contains("打印的答案卷优先", sentPrompt, StringComparison.Ordinal);
        Assert.Contains("按题号", sentPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SeparateDocument_MissingQuestion_StaysAbsent_AndDoesNotShiftLaterAnswers()
    {
        var pagePath = WritePage("separate-missing.png");
        var engine = new ScriptedGradingEngine(_ => Read("1. 100\n3. 5 V"));

        var answers = await GradingAnswerSheetImporter.ImportAsync(
            pagePath, Template(form: GradingAnswerSheetForm.SeparateDocument), engine, CancellationToken.None);

        Assert.Equal(2, answers.Count);
        Assert.False(answers.ContainsKey("2"));
        Assert.Equal("5 V", answers["3"]);
    }

    // ------------------------------ 一题都没读到 ------------------------------

    [Theory]
    [InlineData(GradingAnswerSheetForm.SameLayoutAsPaper)]
    [InlineData(GradingAnswerSheetForm.SeparateDocument)]
    public async Task NoAnswersRead_ThrowsReadableChineseException(GradingAnswerSheetForm form)
    {
        var pagePath = WritePage($"empty-{form}.png");
        var engine = new ScriptedGradingEngine(_ => Read(null));

        var exception = await Assert.ThrowsAsync<HomeworkException>(() =>
            GradingAnswerSheetImporter.ImportAsync(pagePath, Template(form: form), engine, CancellationToken.None));

        Assert.Contains("没有读到任何答案", exception.Message, StringComparison.Ordinal);
    }

    // ------------------------------ 提示词 ------------------------------

    [Fact]
    public void Prompt_PrefersPrintedAnswerSheets_InBothForms()
    {
        var question = new GradingQuestion("15.2", "第 15 题第 2 小问 求电流", Rect1, null, 5d);

        var perQuestion = GradingAnswerSheetPrompt.BuildQuestionPrompt(question);
        var wholePage = GradingAnswerSheetPrompt.BuildPagePrompt([question]);

        Assert.Contains("打印的答案卷优先", perQuestion, StringComparison.Ordinal);
        Assert.Contains("打印的答案卷优先", wholePage, StringComparison.Ordinal);
        Assert.Contains("15.2", perQuestion, StringComparison.Ordinal);
        Assert.Contains("15.2", wholePage, StringComparison.Ordinal);
        Assert.Contains("手写", perQuestion, StringComparison.Ordinal);
        Assert.Contains("印刷", perQuestion, StringComparison.Ordinal);
    }

    // ------------------------------ 编号解析 ------------------------------

    [Fact]
    public void ParseNumberedAnswers_AcceptsCommonFormats_AndIgnoresUnknownIds()
    {
        var questions = Template().Questions;

        var parsed = GradingAnswerSheetImporter.ParseNumberedAnswers(
            "1. 100\n第2题：x = 3\n3、5 V\n9. 不在模板里的题", questions);

        Assert.Equal(3, parsed.Count);
        Assert.Equal("100", parsed["1"]);
        Assert.Equal("x = 3", parsed["2"]);
        Assert.Equal("5 V", parsed["3"]);
        Assert.False(parsed.ContainsKey("9"));
    }

    [Fact]
    public void ParseNumberedAnswers_IndentedContinuationStaysWithItsQuestion()
    {
        var questions = Template().Questions;

        var parsed = GradingAnswerSheetImporter.ParseNumberedAnswers(
            "1. 100\n   计算过程：25×4\n2. x = 3", questions);

        Assert.Equal("100\n计算过程：25×4", parsed["1"]);
        Assert.Equal("x = 3", parsed["2"]);
    }

    // ------------------------------ 确认列表与写回 ------------------------------

    [Fact]
    public void ConfirmationRows_MarkMissingQuestionAsNotRead_WithoutBorrowingTheNextAnswer()
    {
        var template = Template();
        var answers = new Dictionary<string, string> { ["1"] = "100", ["3"] = "5 V" };

        var rows = GradingAnswerSheetImporter.BuildConfirmationRows(template, answers);

        Assert.Equal(3, rows.Count);
        Assert.Equal("1", rows[0].QuestionId);
        Assert.True(rows[0].IsRead);
        Assert.Equal("已读到", rows[0].StatusText);
        Assert.Equal("2", rows[1].QuestionId);
        Assert.False(rows[1].IsRead);
        Assert.Null(rows[1].Answer);
        Assert.Equal("未读到", rows[1].StatusText);
        Assert.Equal("3", rows[2].QuestionId);
        Assert.Equal("5 V", rows[2].Answer);
    }

    [Fact]
    public void ApplyAnswers_WritesOnlyReadAnswers_AndKeepsExistingAnswerForMissingQuestion()
    {
        var template = Template(withExistingAnswers: true);
        var answers = new Dictionary<string, string> { ["1"] = "100", ["3"] = "5 V" };

        var applied = GradingAnswerSheetImporter.ApplyAnswers(template, answers);

        Assert.Equal("100", applied.Questions[0].Answer);
        Assert.Equal("旧答案二", applied.Questions[1].Answer);
        Assert.Equal("5 V", applied.Questions[2].Answer);
    }

    // ------------------------------ 上传限制 ------------------------------

    [Fact]
    public void ImageOverFiveMegabytes_ThrowsReadableChineseError()
    {
        var path = WriteBytes("big.png", GradingAnswerSheetImporter.MaxImageBytes + 1);

        var exception = Assert.Throws<HomeworkException>(
            () => GradingAnswerSheetImporter.ValidateSourceFile(path));

        Assert.Contains("图片", exception.Message, StringComparison.Ordinal);
        Assert.Contains("5 MB", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PdfOverTenMegabytes_ThrowsReadableChineseError()
    {
        var path = WriteBytes("big.pdf", GradingAnswerSheetImporter.MaxPdfBytes + 1);

        var exception = Assert.Throws<HomeworkException>(
            () => GradingAnswerSheetImporter.ValidateSourceFile(path));

        Assert.Contains("PDF", exception.Message, StringComparison.Ordinal);
        Assert.Contains("10 MB", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportAsync_OversizeImage_ThrowsBeforeDecoding()
    {
        var path = WriteBytes("import-big.png", GradingAnswerSheetImporter.MaxImageBytes + 1);
        var engine = new ScriptedGradingEngine(_ => Read("100"));

        var exception = await Assert.ThrowsAsync<HomeworkException>(() =>
            GradingAnswerSheetImporter.ImportAsync(path, Template(), engine, CancellationToken.None));

        Assert.Contains("5 MB", exception.Message, StringComparison.Ordinal);
        Assert.Empty(engine.Calls);
    }

    [Fact]
    public void ThirteenImages_ThrowsReadableChineseError()
    {
        var paths = Enumerable.Range(0, 13)
            .Select(i => WriteBytes($"page-{i}.png", 16))
            .ToArray();

        var exception = Assert.Throws<HomeworkException>(
            () => GradingAnswerSheetImporter.ValidateSourceFiles(paths));

        Assert.Contains("最多 12 张", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TwelveImages_AreAllowed()
    {
        var paths = Enumerable.Range(0, 12)
            .Select(i => WriteBytes($"allowed-{i}.png", 16))
            .ToArray();

        GradingAnswerSheetImporter.ValidateSourceFiles(paths);
    }

    [Fact]
    public void UnsupportedFileType_ThrowsReadableChineseError()
    {
        var path = WriteBytes("answers.txt", 16);

        var exception = Assert.Throws<HomeworkException>(
            () => GradingAnswerSheetImporter.ValidateSourceFile(path));

        Assert.Contains("只支持", exception.Message, StringComparison.Ordinal);
        Assert.Contains("PDF", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingFile_ThrowsReadableChineseError()
    {
        var exception = Assert.Throws<HomeworkException>(
            () => GradingAnswerSheetImporter.ValidateSourceFile(Path.Combine(_root, "nope.png")));

        Assert.Contains("找不到答案卷", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TemplateWithoutQuestions_ThrowsReadableChineseError()
    {
        var pagePath = WritePage("no-questions.png");
        var template = new GradingTemplate(
            Guid.NewGuid(), "空模板", 1000, 1200,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness,
            []);
        var engine = new ScriptedGradingEngine(_ => Read("1. 100"));

        var exception = await Assert.ThrowsAsync<HomeworkException>(() =>
            GradingAnswerSheetImporter.ImportAsync(pagePath, template, engine, CancellationToken.None));

        Assert.Contains("还没有题目", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CanceledToken_ThrowsOperationCanceledException()
    {
        var pagePath = WritePage("canceled.png");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GradingAnswerSheetImporter.ImportAsync(
                pagePath, Template(), new ScriptedGradingEngine(_ => Read("100")), cts.Token));
    }
}
