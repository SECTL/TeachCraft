using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Homework.Core.Grading;
using PaperCraft.App;
using PaperCraft.Core;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace TeachCraft.Tests;

/// <summary>
/// 「成卷 · PaperCraft」全流程验收：
/// 1) 学科网下载 Word 试卷解析（去水印、题型识别、随题【答案】【解析】与文末参考答案关联）；
/// 2) 专业排版 PDF 渲染（A4 单栏 / B4 双栏 / A3 三栏、装订密封线、总分表）；
/// 3) 精排 Word (.docx) 导出（真实分栏 & 题答分离）与 2 合 1 / 配套答题卡；
/// 4) 一键同步至「辑册 · 布置作业」并保留精确答题卡题框坐标；
/// 5) 下载监听文件过滤与 ViewModel 交互（不真实联网打开外部浏览器）。
/// </summary>
public sealed class PaperCraftTests : IDisposable
{
    private readonly string _root;

    public PaperCraftTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tc-papercraft-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string CreateSampleZxxkDocx(string fileName)
    {
        var path = Path.Combine(_root, fileName);
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.Document = new Document(new Body(
            MakeP("学科网（北京）股份有限公司 精品试卷"),
            MakeP("2026 学年八年级上学期数学期中试卷"),
            MakeP("八年级数学备课组"),
            MakeP("一、选择题（每小题 3 分）"),
            MakeP("1. 下列等式成立的是（ ）A. x+x=x² B. 2x+3x=5x C. x·x=2x D. x²-x=x"),
            MakeP("【答案】B 【解析】合并同类项得 2x+3x=5x。"),
            MakeP("2. 方程 x²=9 的解是（ ）A. 3 B. -3 C. ±3 D. 9"),
            MakeP("二、填空题（每小题 4 分）"),
            MakeP("3. 计算：3 × 4 = ________。"),
            MakeP("三、解答题（10 分）"),
            MakeP("4. 求长 5 cm、宽 3 cm 矩形的面积。（10分）"),
            MakeP("第 1 页 共 2 页 · 组卷网 zujuan.xkw.com"),
            MakeP("参考答案"),
            MakeP("2. 【答案】C 【解析】开平方正负两个根。"),
            MakeP("3. 12"),
            MakeP("4. 【答案】15 平方厘米 【解析】面积等于长乘宽。")
        ));
        main.Document.Save();
        return path;

        static Paragraph MakeP(string text) => new(new Run(new Text(text)));
    }

    [Fact]
    public void Parser_ExtractsQuestionsCleansBoilerplate_AndMatchesTrailingAnswers()
    {
        var docxPath = CreateSampleZxxkDocx("zxxk-sample.docx");
        var parsed = ZxxkPaperParser.ParseFile(docxPath, cleanBoilerplate: true);

        Assert.Equal("2026 学年八年级上学期数学期中试卷", parsed.MainTitle);
        Assert.Equal(4, parsed.Questions.Count);

        // 水印/版权/网址行均被清洗，不混入任何题干
        Assert.DoesNotContain(parsed.Questions, q => q.Stem.Contains("学科网", StringComparison.Ordinal));
        Assert.DoesNotContain(parsed.Questions, q => q.Stem.Contains("zujuan.xkw.com", StringComparison.Ordinal));

        Assert.Equal(ParsedQuestionKind.SingleChoice, parsed.Questions[0].Kind);
        Assert.Equal("B", parsed.Questions[0].Answer);
        Assert.Contains("合并同类项", parsed.Questions[0].Explanation);

        Assert.Equal("C", parsed.Questions[1].Answer);
        Assert.Equal(ParsedQuestionKind.FillBlank, parsed.Questions[2].Kind);
        Assert.Equal("12", parsed.Questions[2].Answer);
        Assert.Equal(ParsedQuestionKind.ShortAnswer, parsed.Questions[3].Kind);
        Assert.Equal(10d, parsed.Questions[3].Score);
    }

    [Theory]
    [InlineData(ExamPaperSize.B4TwoColumn)]
    [InlineData(ExamPaperSize.A3ThreeColumn)]
    [InlineData(ExamPaperSize.A4Single)]
    public void RendererAndDocx_GenerateValidPdfAndMultiColumnDocx(ExamPaperSize size)
    {
        var paper = ZxxkPaperParser.CreateDemoPaper();
        var settings = new ExamTypesetSettings(
            PaperSize: size,
            Header: new ExamHeaderConfig(ShowBindingLine: true, ShowScoreTable: true),
            AnswerMode: AnswerOutputMode.SeparateStudentAndTeacher,
            GenerateAnswerCard: true,
            PostLayout: size == ExamPaperSize.A4Single ? PrintPostLayout.TwoUp : PrintPostLayout.None);

        var outDir = Path.Combine(_root, $"out-{size}");
        var result = PaperCraftExportService.ExportAll(paper, settings, outDir, "八年级测验");

        Assert.True(File.Exists(result.StudentPdfPath));
        Assert.True(File.Exists(result.StudentDocxPath));
        Assert.True(File.Exists(result.TeacherAnswerPdfPath));
        Assert.True(File.Exists(result.TeacherAnswerDocxPath));
        Assert.True(File.Exists(result.AnswerCardPdfPath));
        Assert.NotEmpty(result.AnswerCardQuestionBoxes);

        using var studentPdf = PdfReader.Open(result.StudentPdfPath!, PdfDocumentOpenMode.Import);
        Assert.True(studentPdf.PageCount >= 1);

        // 验证 Student Word 中的栏数与无随题答案泄漏
        using var wordDoc = WordprocessingDocument.Open(result.StudentDocxPath!, false);
        var cols = wordDoc.MainDocumentPart!.Document!.Body!.Descendants<Columns>().Last();
        var expectedCols = ExamTypesetSettings.DescribePage(size).Columns;
        Assert.Equal((short)expectedCols, cols.ColumnCount!.Value);
        var studentBodyText = wordDoc.MainDocumentPart.Document.Body.InnerText;
        Assert.DoesNotContain("【解析】", studentBodyText, StringComparison.Ordinal);

        if (size == ExamPaperSize.A4Single)
            Assert.True(File.Exists(result.PostLayoutPdfPath));
    }

    [Fact]
    public void SyncToHomework_CreatesValidAnswerCardTemplateWithAlignedBoxes()
    {
        var paper = ZxxkPaperParser.CreateDemoPaper();
        var settings = new ExamTypesetSettings();
        var tplDir = Path.Combine(_root, "templates");
        var store = new FileGradingTemplateStore(tplDir);

        var saved = PaperCraftExportService.SyncToHomeworkAssignment(paper, settings, store, useAnswerCardMode: true);
        Assert.Equal(GradingWorkMode.AnswerCard, saved.WorkMode);
        Assert.Equal(paper.Questions.Count, saved.Questions.Count);
        Assert.All(saved.Questions, q => Assert.True(q.Rect.IsUsable));

        var reloaded = store.Load(saved.Id)!;
        Assert.Equal(GradingWorkMode.AnswerCard, reloaded.WorkMode);
        Assert.Equal("B", reloaded.Questions.First(q => q.Id == "1").Answer);
        Assert.Contains("一次函数", reloaded.Questions.First(q => q.Id == "1").Label);
    }

    [Fact]
    public void WatcherFilter_RejectsTempFiles_AndViewModelFlowWorksOffline()
    {
        Assert.False(PaperDownloadInboxWatcher.IsSupportedDownloadFile(@"C:\Downloads\~$exam.docx"));
        Assert.False(PaperDownloadInboxWatcher.IsSupportedDownloadFile(@"C:\Downloads\paper.crdownload"));
        Assert.False(PaperDownloadInboxWatcher.IsSupportedDownloadFile(@"C:\Downloads\notes.txt"));
        Assert.True(PaperDownloadInboxWatcher.IsSupportedDownloadFile(@"C:\Downloads\zujuan-math.docx"));
        Assert.True(PaperDownloadInboxWatcher.IsSupportedDownloadFile(@"C:\Downloads\zujuan-math.pdf"));

        string? launchedUrl = null;
        var tplDir = Path.Combine(_root, "vm-tpl");
        using var vm = new PaperCraftViewModel(
            new FileGradingTemplateStore(tplDir),
            url => { launchedUrl = url; return true; });

        vm.OpenZxxkInBrowser(zujuan: true);
        Assert.Equal(PaperCraftViewModel.ZxxkZujuanUrl, launchedUrl);
        Assert.Equal(string.Empty, vm.Subtitle);
        Assert.Equal(string.Empty, vm.MetaLine);

        var zxxkPath = CreateSampleZxxkDocx("vm-import.docx");
        vm.ImportPaperFile(zxxkPath);
        Assert.Equal("2026 学年八年级上学期数学期中试卷", vm.MainTitle);
        Assert.Equal(string.Empty, vm.Subtitle);
        Assert.Equal(string.Empty, vm.MetaLine);

        vm.LoadDemoPaper();
        Assert.True(vm.HasQuestions);
        Assert.True(vm.HasPreview);
        Assert.Equal(string.Empty, vm.Subtitle);
        Assert.Equal(string.Empty, vm.MetaLine);

        vm.PreviewKind = PaperPreviewKind.AnswerCard;
        Assert.True(vm.IsAnswerCardPreview);
        Assert.True(vm.HasPreview);

        var synced = vm.SyncToHomework();
        Assert.Equal(GradingWorkMode.AnswerCard, synced.WorkMode);
    }

    [Fact]
    public void CompactImageLayout_FiltersBlankImagesCapsHeight_AndPlacesMultipleImagesSideBySide()
    {
        var blankPng = CreatePng(24, 24, blank: true);
        var largeDiagramPng = CreatePng(1200, 900, blank: false);
        var tallDiagramPng = CreatePng(600, 900, blank: false);
        var optionPng = CreatePng(400, 300, blank: false);

        var docxPath = Path.Combine(_root, "images-layout.docx");
        using (var doc = WordprocessingDocument.Create(docxPath, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body());
            var body = main.Document.Body!;

            body.Append(MakeTextP("2026年物理电路专题测试"));
            body.Append(MakeTextP("一、单选题（每小题 3 分）"));

            body.Append(MakeTextP("1. 如图所示电路图，已知电源电压 6V。（ ）"));
            // 纯白空白占位图应被过滤；高分辨率大图（Word 原始 300x225pt）在 Compact 模式下应显著缩小
            body.Append(MakeImageP(main, blankPng, 300_000L, 300_000L, 1u));
            body.Append(MakeImageP(main, largeDiagramPng, 3_810_000L, 2_857_500L, 2u));

            body.Append(MakeTextP("2. 竖向电路示意图如下所示："));
            body.Append(MakeImageP(main, tallDiagramPng, 2_400_000L, 3_600_000L, 3u));

            body.Append(MakeTextP("3. 下列四个电路设计合理的是（ ）"));
            body.Append(MakeTextP("A. 甲   B. 乙   C. 丙   D. 丁"));
            // 同一题 4 张选项电路图：在 B4 双栏下应横向并排至更少段落，而非 4 个独立长图段落
            body.Append(MakeImageP(main, optionPng, 1_800_000L, 1_350_000L, 4u));
            body.Append(MakeImageP(main, optionPng, 1_800_000L, 1_350_000L, 5u));
            body.Append(MakeImageP(main, optionPng, 1_800_000L, 1_350_000L, 6u));
            body.Append(MakeImageP(main, optionPng, 1_800_000L, 1_350_000L, 7u));

            main.Document.Save();
        }

        var parsed = ZxxkPaperParser.ParseFile(docxPath, cleanBoilerplate: true);
        Assert.Equal(3, parsed.Questions.Count);
        Assert.Single(parsed.Questions[0].EffectiveImages); // 纯白占位图已过滤
        Assert.InRange(parsed.Questions[0].EffectiveImages[0].PreferredWidthPt!.Value, 295d, 305d);
        Assert.Single(parsed.Questions[1].EffectiveImages);
        Assert.Equal(4, parsed.Questions[2].EffectiveImages.Count);

        var compactOut = Path.Combine(_root, "out-compact");
        var compactSettings = new ExamTypesetSettings(
            PaperSize: ExamPaperSize.B4TwoColumn,
            AnswerMode: AnswerOutputMode.StudentOnly,
            GenerateAnswerCard: false,
            ImageSizePreset: ExamImageSizePreset.Compact);
        var compactResult = PaperCraftExportService.ExportAll(parsed, compactSettings, compactOut, "物理紧凑");

        var largeOut = Path.Combine(_root, "out-large");
        var largeSettings = compactSettings with { ImageSizePreset = ExamImageSizePreset.Large };
        var largeResult = PaperCraftExportService.ExportAll(parsed, largeSettings, largeOut, "物理大图");

        using var compactDoc = WordprocessingDocument.Open(compactResult.StudentDocxPath!, false);
        var compactBody = compactDoc.MainDocumentPart!.Document!.Body!;
        var compactExtents = compactBody.Descendants<DW.Extent>().ToList();
        Assert.Equal(6, compactExtents.Count);

        // 单图与竖图均受紧凑限高/限宽约束（<= 85 pt * 12700 EMU）
        Assert.All(compactExtents, ext =>
        {
            Assert.True(ext.Cy!.Value <= 86L * 12_700L);
            Assert.True(ext.Cx!.Value <= 150L * 12_700L);
        });

        // 包含 6 张图的 Word 只应占用 3 个图片段落（第1题1行 + 第2题1行 + 第3题4张并排1行），不再堆叠 6 行
        var imageParagraphCount = compactBody.Elements<Paragraph>()
            .Count(p => p.Descendants<Drawing>().Any());
        Assert.Equal(3, imageParagraphCount);

        using var largeDoc = WordprocessingDocument.Open(largeResult.StudentDocxPath!, false);
        var largeExtents = largeDoc.MainDocumentPart!.Document!.Body!.Descendants<DW.Extent>().ToList();
        Assert.True(compactExtents[0].Cx!.Value < largeExtents[0].Cx!.Value);
        Assert.True(compactExtents[1].Cy!.Value < largeExtents[1].Cy!.Value);

        using var compactPdf = PdfReader.Open(compactResult.StudentPdfPath!, PdfDocumentOpenMode.Import);
        Assert.True(compactPdf.PageCount >= 1);
    }

    [Fact]
    public void Parser_ExtractsOfficeMath_SupportsDanxuanSections_AndPreventsTrailingTableDuplication()
    {
        var docxPath = Path.Combine(_root, "physics-omml.docx");
        using (var doc = WordprocessingDocument.Create(docxPath, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body());
            var body = main.Document.Body!;

            body.Append(MakeTextP("2026年12月8日初中物理作业"));
            body.Append(MakeTextP("一、单选题"));

            // 模拟 <m:oMath> 下标 R1、R2 与分式 U²/R1
            var ommlP = new Paragraph(
                new Run(new Text("1. 若故障是由 ")),
                OpenXmlElementFromXml(@"<m:oMath xmlns:m=""http://schemas.openxmlformats.org/officeDocument/2006/math""><m:sSub><m:e><m:r><m:t>R</m:t></m:r></m:e><m:sub><m:r><m:t>1</m:t></m:r></m:sub></m:sSub><m:r><m:t> 和 </m:t></m:r><m:sSub><m:e><m:r><m:t>R</m:t></m:r></m:e><m:sub><m:r><m:t>2</m:t></m:r></m:sub></m:sSub></m:oMath>"),
                new Run(new Text(" 引起的，公式为 ")),
                OpenXmlElementFromXml(@"<m:oMath xmlns:m=""http://schemas.openxmlformats.org/officeDocument/2006/math""><m:f><m:num><m:sSup><m:e><m:r><m:t>U</m:t></m:r></m:e><m:sup><m:r><m:t>2</m:t></m:r></m:sup></m:sSup></m:num><m:den><m:sSub><m:e><m:r><m:t>R</m:t></m:r></m:e><m:sub><m:r><m:t>1</m:t></m:r></m:sub></m:sSub></m:den></m:f></m:oMath>"),
                new Run(new Text(" ，正确的是（ ）")));
            body.Append(ommlP);
            body.Append(MakeTextP("A. 短路    B. 断路    C. 正常工作    D. 未知"));

            body.Append(MakeTextP("二、多选题"));
            body.Append(MakeTextP("2. 下列做法符合安全用电的是（ ）A. 开关接火线    B. 金属外壳接地    C. 湿手拔插头    D. 过载使用"));

            body.Append(MakeTextP("三、填空题"));
            body.Append(MakeTextP("3. (1) 电冰箱工作电压 220V；"));
            body.Append(MakeTextP("(2) 三脚插头 A 脚接____；"));
            body.Append(MakeTextP("A. 零线    B. 火线    C. 接地线"));
            body.Append(MakeTextP("(3) 冰箱门关闭时开关处于____状态。"));

            // 学科网格式文末参考答案及答案汇总表
            body.Append(MakeTextP("《2026年12月8日初中物理作业》参考答案"));
            body.Append(new Table(
                new TableRow(
                    new TableCell(MakeTextP("题号")),
                    new TableCell(MakeTextP("1")),
                    new TableCell(MakeTextP("2"))),
                new TableRow(
                    new TableCell(MakeTextP("答案")),
                    new TableCell(MakeTextP("C")),
                    new TableCell(MakeTextP("AB")))));
            body.Append(MakeTextP("1. C"));
            body.Append(MakeTextP("【详解】根据串联分压及 R1、R2 检测表可得 C。"));
            body.Append(MakeTextP("2. AB"));
            body.Append(MakeTextP("【详解】金属外壳必须接地。"));

            main.Document.Save();
        }

        var parsed = ZxxkPaperParser.ParseFile(docxPath, cleanBoilerplate: true);

        // 参考答案段落不得重复变成第 4~5 题
        Assert.Equal(3, parsed.Questions.Count);

        var q1 = parsed.Questions[0];
        Assert.Contains("R1", q1.Stem);
        Assert.Contains("R2", q1.Stem);
        Assert.Contains("U²/R1", q1.Stem);
        Assert.Equal(3d, q1.Score);
        Assert.Equal(ParsedQuestionKind.SingleChoice, q1.Kind);
        Assert.Equal("C", q1.Answer);
        Assert.Contains("串联分压", q1.Explanation);

        var q2 = parsed.Questions[1];
        Assert.Equal(4d, q2.Score);
        Assert.Equal(ParsedQuestionKind.MultipleChoice, q2.Kind);
        Assert.Equal("AB", q2.Answer);

        // 非选择题中小问嵌入选项保持在原顺序，不跳到第 (3) 问后面
        var q3 = parsed.Questions[2];
        Assert.Null(q3.OptionsText);
        Assert.Equal(ParsedQuestionKind.FillBlank, q3.Kind);
        var idxOpt = q3.Stem.IndexOf("A. 零线", StringComparison.Ordinal);
        var idxSub3 = q3.Stem.IndexOf("(3)", StringComparison.Ordinal);
        Assert.True(idxOpt > 0 && idxSub3 > idxOpt);
    }

    [Fact]
    public void EditorialLayout_RendersTablesCaptionsAlignedOptions_AndPreservesFlowOrder()
    {
        var fig1 = CreatePng(640, 420, blank: false);
        var fig2 = CreatePng(640, 420, blank: false);
        var docxPath = Path.Combine(_root, "editorial-physics.docx");

        using (var doc = WordprocessingDocument.Create(docxPath, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body());
            var body = main.Document.Body!;

            body.Append(MakeTextP("深河中学 2026—2027 学年度第一学期"));
            body.Append(MakeTextP("九年级第二次段考物理试卷"));
            body.Append(MakeTextP("一、单项选择题（本大题共 2 小题，每小题 3 分，共 6 分）在每小题列出的四个选项中，只有一个是正确的。"));
            body.Append(MakeTextP("1. 以下描述中属于扩散现象的是（ ）"));
            body.Append(MakeTextP("A. 水鸟齐飞    B. 花香四溢    C. 落叶纷飞    D. 白雪飞舞"));
            body.Append(MakeTextP("2. 如图所示测量电路，电压表接法正确的是（ ）"));
            body.Append(MakeImageP(main, fig1, 1_800_000L, 1_200_000L, 10u));
            body.Append(MakeTextP("第 2 题图"));
            body.Append(MakeTextP("A. 电流表串接    B. 电压表并接"));
            body.Append(MakeTextP("C. 量程过大      D. 正负接反"));

            body.Append(MakeTextP("二、实验题（共 6 分）"));
            body.Append(MakeTextP("3. (1) 某同学连接测量电路如下图所示："));
            body.Append(MakeImageP(main, fig2, 1_800_000L, 1_200_000L, 11u));
            body.Append(MakeTextP("3.(1)图"));
            body.Append(new Table(
                new TableRow(new TableCell(MakeTextP("实验序号")), new TableCell(MakeTextP("U/V")), new TableCell(MakeTextP("I/A"))),
                new TableRow(new TableCell(MakeTextP("1")), new TableCell(MakeTextP("1.0")), new TableCell(MakeTextP("0.10"))),
                new TableRow(new TableCell(MakeTextP("2")), new TableCell(MakeTextP("2.0")), new TableCell(MakeTextP("0.20")))));
            body.Append(MakeTextP("(2) 根据上表数据可得该定值电阻的阻值为 ________ Ω。"));

            main.Document.Save();
        }

        var parsed = ZxxkPaperParser.ParseFile(docxPath, cleanBoilerplate: true);
        Assert.Equal("深河中学 2026—2027 学年度第一学期", parsed.MainTitle);
        Assert.Equal(string.Empty, parsed.Subtitle);
        Assert.Equal(3, parsed.Questions.Count);

        // 第 2 题图注附着在 ExamImageBlock 上，而不污染选项/题干
        var q2Blocks = parsed.Questions[1].ContentBlocks!;
        var q2Img = Assert.IsType<ExamImageBlock>(q2Blocks.Last());
        Assert.Equal("第 2 题图", q2Img.Caption);

        // 第 3 题严格按 (1)文本 -> 插图(含3.(1)图注) -> 表格 -> (2)文本 穿插流排
        var q3Blocks = parsed.Questions[2].ContentBlocks!;
        Assert.Equal(4, q3Blocks.Count);
        Assert.IsType<ExamTextBlock>(q3Blocks[0]);
        var q3Img = Assert.IsType<ExamImageBlock>(q3Blocks[1]);
        Assert.Equal("3.(1)图", q3Img.Caption);
        var q3Tbl = Assert.IsType<ExamTableBlock>(q3Blocks[2]);
        Assert.Equal(3, q3Tbl.Rows.Count);
        Assert.Contains("(2)", Assert.IsType<ExamTextBlock>(q3Blocks[3]).Text);

        var outDir = Path.Combine(_root, "out-editorial");
        var settings = new ExamTypesetSettings(
            PaperSize: ExamPaperSize.B4TwoColumn,
            Header: new ExamHeaderConfig(ShowScoreTable: true),
            AnswerMode: AnswerOutputMode.StudentOnly,
            GenerateAnswerCard: false);
        var result = PaperCraftExportService.ExportAll(parsed, settings, outDir, "物理精排");

        using var wordDoc = WordprocessingDocument.Open(result.StudentDocxPath!, false);
        var bodyXml = wordDoc.MainDocumentPart!.Document!.Body!;
        // 统一“每小题 3 分”大题下不再重复出现 “(3分)”；选择项使用 TabStop 分栏对齐；实验数据渲染为真实 Word 表格
        Assert.DoesNotContain("(3分)", bodyXml.InnerText, StringComparison.Ordinal);
        Assert.True(bodyXml.Descendants<TabStop>().Any());
        Assert.True(bodyXml.Elements<Table>().Count() >= 2); // 开启 ShowScoreTable 时的卷首总分表 + 第3题实验数据表

        using var pdf = PdfReader.Open(result.StudentPdfPath!, PdfDocumentOpenMode.Import);
        Assert.True(pdf.PageCount >= 1);
    }

    [Fact]
    public void EveryPage_RendersBindingStripAndCandidateInfo_AndSupportsHeaderAlignmentAndHiddenParts()
    {
        // 默认不显示冗余的卷首“题号/得分”评分表；每页均带装订密封线与考生信息
        var defaultHeader = new ExamTypesetSettings().EffectiveHeader;
        Assert.False(defaultHeader.ShowScoreTable);
        Assert.True(defaultHeader.ShowBindingLine);
        Assert.True(defaultHeader.ShowCandidateFields);
        Assert.Equal(ExamHeaderAlignment.Center, defaultHeader.HeaderAlignment);

        // 构造足量试题确保渲染 2 页以上
        var questions = Enumerable.Range(1, 36)
            .Select(i => new ParsedExamQuestion(
                i.ToString(),
                "一、解答综合题（每小题 5 分）",
                $"第 {i} 题：这是一道用于验证多页试卷每张纸均印有装订密封线与考生信息填写栏的测试试题内容，包含详细步骤说明与作答要求，确保跨越第一页与第二页的版面分栏切换。",
                null,
                null,
                null,
                5d,
                ParsedQuestionKind.ShortAnswer))
            .ToArray();
        var longPaper = new ParsedExamPaper(null, "多页密封线验收卷", "九年级物理", questions, []);

        var everyPageSettings = new ExamTypesetSettings(
            PaperSize: ExamPaperSize.B4TwoColumn,
            Header: new ExamHeaderConfig(
                MainTitle: "2026 学年期末物理试卷",
                Subtitle: "初三年级组",
                MetaLine: "考试时间：80 分钟  满分：100 分",
                NoticeLine: "注意事项：诚信考试。",
                ShowBindingLine: true,
                ShowScoreTable: false,
                BindingFieldsText: "姓名：____  考号：____",
                HeaderAlignment: ExamHeaderAlignment.Left,
                ShowMainTitle: true,
                ShowSubtitle: false,
                ShowMetaLine: false,
                ShowNoticeLine: false,
                ShowCandidateFields: true),
            AnswerMode: AnswerOutputMode.StudentOnly,
            GenerateAnswerCard: false);

        var pdfPages = ExamPaperPdfRenderer.RenderPages(longPaper, everyPageSettings, teacherAnswerEdition: false);
        try
        {
            Assert.True(pdfPages.Count >= 2);
            // 检查第 1 页与第 2 页左侧装订密封线区域（x 在 10..96 px）均含有墨迹像素
            foreach (var pageBmp in pdfPages)
            {
                var darkPixels = 0;
                for (var y = 120; y < pageBmp.Height - 120; y += 3)
                {
                    for (var x = 10; x < 96; x += 2)
                    {
                        var px = pageBmp.GetPixel(x, y);
                        if (px.Red < 200 || px.Green < 200 || px.Blue < 200)
                            darkPixels++;
                    }
                }
                Assert.True(darkPixels > 120, $"页面左侧装订密封线区域墨迹过少：{darkPixels}");
            }
        }
        finally
        {
            foreach (var p in pdfPages) p.Dispose();
        }

        // 检查 Word .docx：左对齐卷头、隐藏副标题/元信息/注意事项/评分栏、且两节均挂载 HeaderReference（首页及后续页皆印密封线与考生信息）
        var outDir = Path.Combine(_root, "out-everypage-docx");
        var res = PaperCraftExportService.ExportAll(longPaper, everyPageSettings, outDir, "每页密封线");
        using var wordDoc = WordprocessingDocument.Open(res.StudentDocxPath!, false);
        var mainPart = wordDoc.MainDocumentPart!;
        var bodyXml = mainPart.Document!.Body!;

        Assert.DoesNotContain("初三年级组", bodyXml.InnerText, StringComparison.Ordinal);
        Assert.DoesNotContain("考试时间：80 分钟", bodyXml.InnerText, StringComparison.Ordinal);
        Assert.DoesNotContain("诚信考试", bodyXml.InnerText, StringComparison.Ordinal);
        Assert.DoesNotContain("题号", bodyXml.InnerText, StringComparison.Ordinal);
        Assert.Empty(bodyXml.Elements<Table>());

        var firstTitlePara = bodyXml.Elements<Paragraph>().First();
        Assert.Equal(JustificationValues.Left, firstTitlePara.ParagraphProperties!.Justification!.Val!.Value);

        var headerRefs = bodyXml.Descendants<HeaderReference>().ToList();
        Assert.Equal(2, headerRefs.Count); // Section 1 与 Section 2 均挂接密封线页眉
        var hdrText = mainPart.HeaderParts.First().Header?.InnerText ?? string.Empty;
        Assert.Contains("姓名：____  考号：____", hdrText);
        Assert.Contains("装订密封线", hdrText);
    }

    [Fact]
    public void AnswerCardStyles_RenderByPaperOrderAndByQuestionType_WithValidBoxes()
    {
        var mixedPaper = new ParsedExamPaper(
            null,
            "混合题序与题型验收卷",
            string.Empty,
            [
                new("1", "一、单选题", "单选第1题", "A. 1  B. 2  C. 3  D. 4", "A", null, 3d, ParsedQuestionKind.SingleChoice),
                new("2", "一、单选题", "单选第2题", "A. 1  B. 2  C. 3  D. 4", "B", null, 3d, ParsedQuestionKind.SingleChoice),
                new("3", "二、填空题", "填空第3题：________。", null, "10", null, 3d, ParsedQuestionKind.FillBlank),
                new("4", "三、解答题", "解答第4题：请写出计算步骤。", null, "略", null, 6d, ParsedQuestionKind.ShortAnswer),
                new("5", "四、补充选择题", "第5题仍是选择题", "A. 对  B. 错", "A", null, 3d, ParsedQuestionKind.SingleChoice),
                new("6", "五、补充填空题", "第6题填空：________。", null, "5", null, 3d, ParsedQuestionKind.FillBlank),
            ],
            []);

        var header = new ExamHeaderConfig();

        // 1) 按题序：严格遵循 1/2 -> 3 -> 4 -> 5 -> 6 从上到下顺序，不跳序重排
        var (orderPages, orderBoxes) = ExamAnswerCardGenerator.RenderAnswerCard(mixedPaper, header, ExamAnswerCardStyle.ByPaperOrder);
        try
        {
            Assert.NotEmpty(orderPages);
            Assert.Equal(6, orderBoxes.Count);
            var y = orderBoxes.ToDictionary(b => b.Id, b => b.Rect.Y);
            Assert.True(y["2"] < y["3"]);
            Assert.True(y["3"] < y["4"]);
            Assert.True(y["4"] < y["5"]);
            Assert.True(y["5"] < y["6"]);
        }
        finally
        {
            foreach (var p in orderPages) p.Dispose();
        }

        // 2) 按题型归类：所有选择题(1,2,5)集中顶部 -> 填空题(3,6)集中中部 -> 解答题(4)置于下方
        var (typePages, typeBoxes) = ExamAnswerCardGenerator.RenderAnswerCard(mixedPaper, header, ExamAnswerCardStyle.ByQuestionType);
        try
        {
            Assert.NotEmpty(typePages);
            Assert.Equal(6, typeBoxes.Count);
            var y = typeBoxes.ToDictionary(b => b.Id, b => b.Rect.Y);
            Assert.True(y["5"] < y["3"]); // 第5题选择题被归并进顶部选择区，位于第3题填空上方
            Assert.True(y["6"] < y["4"]); // 第6题填空题归并进填空区，位于第4题解答上方
        }
        finally
        {
            foreach (var p in typePages) p.Dispose();
        }

        // 3) ViewModel 与导出集成校验
        using var vm = new PaperCraftViewModel(new FileGradingTemplateStore(Path.Combine(_root, "card-tpl")));
        vm.ApplyParsedPaper(mixedPaper);
        vm.PreviewKind = PaperPreviewKind.AnswerCard;
        vm.AnswerCardStyle = ExamAnswerCardStyle.ByQuestionType;
        Assert.True(vm.HasPreview);

        var outDir = Path.Combine(_root, "out-card-style");
        var res = vm.ExportAll(outDir);
        Assert.True(File.Exists(res.AnswerCardPdfPath));
    }

    [Fact]
    public void AnswerCard_DrawsDiagramsForDrawingAndWiringQuestions_AndSkipsPureCalculationDiagrams()
    {
        static int CountInteriorInkPixels(SKBitmap page, Homework.Core.Recognition.NormalizedRect normRect, float topSkipPx = 48f, float bottomSkipPx = 46f)
        {
            var left = (int)(normRect.X * page.Width) + 24;
            var right = (int)((normRect.X + normRect.Width) * page.Width) - 24;
            var top = (int)(normRect.Y * page.Height + topSkipPx);
            var bottom = (int)((normRect.Y + normRect.Height) * page.Height - bottomSkipPx);
            var count = 0;
            for (var py = Math.Max(0, top); py < Math.Min(page.Height, bottom); py++)
            {
                for (var px = Math.Max(0, left); px < Math.Min(page.Width, right); px++)
                {
                    var c = page.GetPixel(px, py);
                    if (c.Red < 80 && c.Green < 80 && c.Blue < 80)
                        count++;
                }
            }
            return count;
        }

        var d1 = CreatePng(240, 160, false);
        var d2 = CreatePng(240, 160, false);
        var d3 = CreatePng(260, 170, false);
        var dCalc = CreatePng(240, 160, false);

        var paper = new ParsedExamPaper(
            null,
            "物理画图与电路连接测试卷",
            "",
            [
                new ParsedExamQuestion(
                    "1", "一、作图题（共 4 分）",
                    "如图，请分别画出物体所受重力和通电螺线管的 N 极。",
                    null, "略", "重垂线方向竖直向下。", 4d, ParsedQuestionKind.ShortAnswer,
                    [d1, d2],
                    [new ParsedExamImage(d1, 140, 96), new ParsedExamImage(d2, 140, 96)]),
                new ParsedExamQuestion(
                    "2", "二、实验探究题（共 5 分）",
                    "(1) 请用笔画线代替导线，将图甲中的实物电路连接完整。\n(2) 闭合开关前滑动变阻器滑片应移到 ____ 端。",
                    null, "右", "保护电路。", 5d, ParsedQuestionKind.FillBlank,
                    [d3],
                    [new ParsedExamImage(d3, 160, 108)]),
                new ParsedExamQuestion(
                    "3", "三、计算题（共 6 分）",
                    "如图所示，R1=10Ω，闭合开关后电流表示数为 0.3A，求电源电压。",
                    null, "3V", "U=IR。", 6d, ParsedQuestionKind.ShortAnswer,
                    [dCalc],
                    [new ParsedExamImage(dCalc, 150, 100)]),
            ],
            []);

        Assert.True(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(paper.Questions[0]));
        Assert.True(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(paper.Questions[1]));
        Assert.False(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(paper.Questions[2]));

        var header = new ExamHeaderConfig { MainTitle = paper.MainTitle };
        foreach (var style in new[] { ExamAnswerCardStyle.ByPaperOrder, ExamAnswerCardStyle.ByQuestionType })
        {
            var (pages, boxes) = ExamAnswerCardGenerator.RenderAnswerCard(paper, header, style);
            try
            {
                Assert.Single(pages);
                Assert.Equal(3, boxes.Count);
                var boxMap = boxes.ToDictionary(b => b.Id);

                // 作图题与画线实验题的作答框内均真实绘出了附图，而纯计算题框保持空白
                Assert.True(CountInteriorInkPixels(pages[0], boxMap["1"].Rect) > 500);
                Assert.True(CountInteriorInkPixels(pages[0], boxMap["2"].Rect) > 300);
                Assert.Equal(0, CountInteriorInkPixels(pages[0], boxMap["3"].Rect));

                Assert.All(boxes, b =>
                {
                    Assert.InRange(b.Rect.Y, 0d, 1d);
                    Assert.InRange(b.Rect.Y + b.Rect.Height, 0d, 1d);
                });
            }
            finally
            {
                foreach (var p in pages) p.Dispose();
            }
        }
    }

    private static Paragraph MakeTextP(string text) => new(new Run(new Text(text)));

    private static OpenXmlElement OpenXmlElementFromXml(string xml) => new DocumentFormat.OpenXml.Math.OfficeMath(xml);

    private static byte[] CreatePng(int width, int height, bool blank)
    {
        using var bmp = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        if (!blank)
        {
            using var paint = new SKPaint { Color = SKColors.Black, StrokeWidth = Math.Max(2f, width / 120f), Style = SKPaintStyle.Stroke, IsAntialias = true };
            canvas.DrawRect(width * 0.12f, height * 0.12f, width * 0.76f, height * 0.76f, paint);
            canvas.DrawCircle(width * 0.5f, height * 0.5f, Math.Min(width, height) * 0.22f, paint);
            canvas.DrawLine(0, height * 0.5f, width * 0.28f, height * 0.5f, paint);
            canvas.DrawLine(width * 0.72f, height * 0.5f, width, height * 0.5f, paint);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private static Paragraph MakeImageP(MainDocumentPart main, byte[] pngBytes, long cx, long cy, uint id)
    {
        var part = main.AddImagePart(ImagePartType.Png);
        using (var ms = new MemoryStream(pngBytes))
            part.FeedData(ms);
        var relId = main.GetIdOfPart(part);

        return new Paragraph(
            new Run(
                new Drawing(
                    new DW.Inline(
                        new DW.Extent { Cx = cx, Cy = cy },
                        new DW.DocProperties { Id = id, Name = $"Pic{id}" },
                        new A.Graphic(
                            new A.GraphicData(
                                new PIC.Picture(
                                    new PIC.NonVisualPictureProperties(
                                        new PIC.NonVisualDrawingProperties { Id = 0U, Name = $"img{id}.png" },
                                        new PIC.NonVisualPictureDrawingProperties()),
                                    new PIC.BlipFill(
                                        new A.Blip { Embed = relId },
                                        new A.Stretch(new A.FillRectangle())),
                                    new PIC.ShapeProperties(
                                        new A.Transform2D(
                                            new A.Offset { X = 0L, Y = 0L },
                                            new A.Extents { Cx = cx, Cy = cy }),
                                        new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                            { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })))));
    }
}
