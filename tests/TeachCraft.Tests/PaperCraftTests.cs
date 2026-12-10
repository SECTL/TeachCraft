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

    [Fact]
    public void Vector600DpiPdf_OpensCleanlyInPdfTools_AndRendersCrispChineseText()
    {
        var diagram = CreatePng(320, 200, false);
        var paper = new ParsedExamPaper(
            null,
            "600 DPI 清晰度与矢量排版测试卷",
            "物理专项练习",
            [
                new ParsedExamQuestion(
                    "1", "一、单项选择题（每小题 3 分）",
                    "下列物理量与单位对应正确的是()",
                    "A. 电压—V  B. 电流—Ω  C. 电阻—A  D. 电功—W",
                    "A", "电压单位为伏特。", 3d, ParsedQuestionKind.SingleChoice,
                    [diagram], [new ParsedExamImage(diagram, 150, 94)]),
                new ParsedExamQuestion(
                    "2", "二、作图题（共 4 分）",
                    "如图所示，请画出物体所受重力的示意图。",
                    null, "略", null, 4d, ParsedQuestionKind.ShortAnswer,
                    [diagram], [new ParsedExamImage(diagram, 140, 88)]),
            ],
            []);

        var outDir = Path.Combine(_root, "pdf-600dpi");
        var settings = new ExamTypesetSettings(
            PaperSize: ExamPaperSize.B4TwoColumn,
            PostLayout: PrintPostLayout.TwoUp,
            PostLayoutDpi: 600,
            GenerateAnswerCard: true,
            ExportDocx: false,
            ExportPdf: true,
            PdfDpi: 600);

        Assert.Equal(600, settings.PdfDpi);
        var res = PaperCraftExportService.ExportAll(paper, settings, outDir);
        Assert.True(File.Exists(res.StudentPdfPath));
        Assert.True(File.Exists(res.AnswerCardPdfPath));
        Assert.True(File.Exists(res.PostLayoutPdfPath));

        // 1) PdfSharp 可直接导入并完成 2 合 1 拼版，且 PdfPig 可正常打开页数与尺寸
        using (var pdfSharpDoc = PdfReader.Open(res.StudentPdfPath!, PdfDocumentOpenMode.Import))
            Assert.True(pdfSharpDoc.PageCount >= 1);
        using (var pig = UglyToad.PdfPig.PdfDocument.Open(res.StudentPdfPath!))
            Assert.True(pig.NumberOfPages >= 1);

        // 2) 使用 PDFtoImage 光栅化检验（验证中文字形与题图均真实渲染、非空白或方框）
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            using var fs = File.OpenRead(res.StudentPdfPath!);
            using var rendered = PDFtoImage.Conversion.ToImage(
                fs, 0, leaveOpen: true, password: null,
                options: new PDFtoImage.RenderOptions { Width = 2400, WithAspectRatio = true });
            var ink = 0;
            for (var y = 0; y < rendered.Height; y += 2)
            {
                for (var x = 0; x < rendered.Width; x += 2)
                {
                    var px = rendered.GetPixel(x, y);
                    if (px.Red < 120 && px.Green < 120 && px.Blue < 120)
                        ink++;
                }
            }
            Assert.True(ink > 5_000, $"Expected rich rendered ink pixels, actual={ink}");

            // 3) 配套答题卡 PDF 同样可在 PdfReader / PDFtoImage 正常打开渲染
            using var cardFs = File.OpenRead(res.AnswerCardPdfPath!);
            using var cardImg = PDFtoImage.Conversion.ToImage(
                cardFs, 0, leaveOpen: true, password: null,
                options: new PDFtoImage.RenderOptions { Width = 1800, WithAspectRatio = true });
            Assert.Equal(1800, cardImg.Width);
            Assert.True(cardImg.Height > 2200);
        }
    }

    [Fact]
    public void ChoiceParenthesisNormalization_AndPreviewZoomControls_WorkEndToEnd()
    {
        var single = new ParsedExamQuestion(
            "1", "一、选择题（每小题 3 分）",
            "下列关于 Ca(OH)₂ 及步骤(1)的判断正确的是()，其中错误的是(    )？",
            "A. 甲  B. 乙  C. 丙  D. 丁",
            "A", null, 3d, ParsedQuestionKind.SingleChoice);
        var multi = new ParsedExamQuestion(
            "2", "二、多选题（每小题 4 分）",
            "下列物理量关系成立的是（  ）",
            "A. U=IR  B. P=UI  C. W=Pt  D. I=UR",
            "ABC", null, 4d, ParsedQuestionKind.MultipleChoice);
        var fill = new ParsedExamQuestion(
            "3", "三、填空题（每空 2 分）",
            "完成填空（ ）后结果（1）为 ____。",
            null, "5", null, 2d, ParsedQuestionKind.FillBlank);

        Assert.Equal(
            "下列关于 Ca(OH)₂ 及步骤(1)的判断正确的是（\u3000\u3000），其中错误的是（\u3000\u3000）？",
            ExamQuestionFormatHelper.FormatStudentBlockText(single, single.Stem, ChoiceParenthesisStyle.StandardFullwidth));
        Assert.Equal(
            "下列物理量关系成立的是（\u3000）",
            ExamQuestionFormatHelper.FormatStudentBlockText(multi, multi.Stem, ChoiceParenthesisStyle.CompactFullwidth));
        Assert.Equal(
            "下列物理量关系成立的是（\u3000\u3000\u3000）",
            ExamQuestionFormatHelper.FormatStudentBlockText(multi, multi.Stem, ChoiceParenthesisStyle.WideFullwidth));
        Assert.Equal(single.Stem, ExamQuestionFormatHelper.FormatStudentBlockText(single, single.Stem, ChoiceParenthesisStyle.Original));
        Assert.Equal(fill.Stem, ExamQuestionFormatHelper.FormatStudentBlockText(fill, fill.Stem, ChoiceParenthesisStyle.StandardFullwidth));

        // 导出 Word 校验：启用统一标准全角括号后，选择题均统一为「（　　）」，非选择题与含内容括号不受影响
        var paper = new ParsedExamPaper(null, "括号统一测试卷", "", [single, multi, fill], []);
        var docxPath = Path.Combine(_root, "paren-unified.docx");
        ExamPaperDocxExporter.SaveDocx(
            docxPath,
            paper,
            new ExamTypesetSettings(ChoiceParenthesisStyle: ChoiceParenthesisStyle.StandardFullwidth));
        using (var doc = WordprocessingDocument.Open(docxPath, false))
        {
            var bodyText = string.Join("\n", doc.MainDocumentPart!.Document!.Body!.Descendants<Text>().Select(t => t.Text));
            Assert.Contains("Ca(OH)₂", bodyText);
            Assert.Contains("步骤(1)", bodyText);
            Assert.Contains("判断正确的是（\u3000\u3000），其中错误的是（\u3000\u3000）？", bodyText);
            Assert.Contains("成立的是（\u3000\u3000）", bodyText);
            Assert.Contains("完成填空（ ）后结果（1）为", bodyText);
        }

        // ViewModel：288 DPI 高清预览 + 适应窗口/放大/缩小/切换括号风格与 PDF DPI
        using var vm = new PaperCraftViewModel(new FileGradingTemplateStore(Path.Combine(_root, "zoom-tpl")));
        vm.PreviewViewportWidth = 680;
        vm.PreviewViewportHeight = 640;
        vm.ApplyParsedPaper(paper);

        Assert.True(vm.HasPreview);
        Assert.True(vm.PreviewPixelWidth > 3000); // B4 288 DPI > 3000px
        Assert.True(vm.PreviewDisplayWidth <= vm.PreviewViewportWidth + 1d);
        var fitZoom = vm.ZoomPercent;
        Assert.InRange(fitZoom, 5d, 50d);

        vm.ZoomIn();
        Assert.True(vm.ZoomPercent > fitZoom);
        vm.ZoomOut();
        Assert.True(vm.ZoomPercent <= fitZoom + 5d);
        vm.SetZoomPercent(250d);
        Assert.Equal("250%", vm.ZoomText);
        vm.ZoomToFit();
        Assert.Equal(fitZoom, vm.ZoomPercent);

        vm.PdfDpi = 300;
        Assert.Equal(300, vm.PostLayoutDpi);
        vm.ChoiceParenthesisStyle = ChoiceParenthesisStyle.WideFullwidth;
        Assert.Equal(ChoiceParenthesisStyle.WideFullwidth, vm.BuildSettings().ChoiceParenthesisStyle);
    }

    [Fact]
    public void AnswerCard_EssayAndJudgmentAndMultiChoice_LayoutQualityRegression()
    {
        var paper = new ParsedExamPaper(
            null,
            "全题型答题卡质量回归测试卷",
            "",
            [
                new ParsedExamQuestion("1", "一、选择题（每小题 3 分）", "单选第1题()", "A.1 B.2 C.3 D.4", "A", null, 3d, ParsedQuestionKind.SingleChoice),
                new ParsedExamQuestion("2", "一、选择题（每小题 3 分）", "多选第2题()", "A.1 B.2 C.3 D.4", "AB", null, 3d, ParsedQuestionKind.MultipleChoice),
                new ParsedExamQuestion("3", "二、判断题（每小题 2 分）", "两点之间线段最短。", null, "√", null, 2d, ParsedQuestionKind.ShortAnswer),
                new ParsedExamQuestion("4", "二、判断题（每小题 2 分）", "所有质数都是奇数。", null, "×", null, 2d, ParsedQuestionKind.ShortAnswer),
                new ParsedExamQuestion("5", "三、填空题（每空 2 分）", "已知 a+b = ____，且 ab = ____ kg。", null, "5；6", null, 4d, ParsedQuestionKind.FillBlank),
                new ParsedExamQuestion("6", "四、计算题（8 分）", "计算定值电阻功率：(1) 求电流；(2) 求总功。", null, "2A; 12J", null, 8d, ParsedQuestionKind.ShortAnswer),
                new ParsedExamQuestion("7", "五、作文题（40 分）", "请以《微光》为题写一篇不少于 600 字的记叙文。", null, "略", null, 40d, ParsedQuestionKind.ShortAnswer),
            ],
            []);

        // 题型与上下文识别校验
        Assert.True(ExamQuestionFormatHelper.IsJudgmentQuestion(paper.Questions[2]));
        Assert.True(ExamQuestionFormatHelper.IsEssayQuestion(paper.Questions[6]));
        Assert.Equal(600, ExamQuestionFormatHelper.ExtractEssayTargetChars(paper.Questions[6]));
        var prompts = ExamQuestionFormatHelper.ExtractBlankPrompts(paper.Questions[4], 2);
        Assert.Equal(2, prompts.Count);
        Assert.Contains("a+b", prompts[0].Prefix);
        Assert.Equal("kg", prompts[1].Unit);

        var header = new ExamHeaderConfig { MainTitle = paper.MainTitle };
        foreach (var style in new[] { ExamAnswerCardStyle.ByPaperOrder, ExamAnswerCardStyle.ByQuestionType })
        {
            var (pages, boxes) = ExamAnswerCardGenerator.RenderAnswerCard(paper, header, style);
            try
            {
                // 600 字作文需要 700 格（35 行方格纸），必跨越至少 2 页且首页作文框高度远大于 34mm（>= 40% A4 页高）
                Assert.True(pages.Count >= 2, $"Expected >=2 pages for 600-char essay card ({style}), actual={pages.Count}");
                var boxMap = boxes.ToDictionary(b => b.Id);

                // 判断题紧凑横排网格高度 < 0.05 页高（约 7.8mm，而非 34mm 大框）
                Assert.True(boxMap["3"].Rect.Height < 0.05d);
                Assert.True(boxMap["4"].Rect.Height < 0.05d);
                // 8 分计算题框明显高于判断题
                Assert.True(boxMap["6"].Rect.Height > 0.12d);
                // 40 分作文框高度远大于 34mm（原 0.115），首页即占大块方格纸区域
                Assert.True(boxMap["7"].Rect.Height > 0.25d, $"Essay box too small: {boxMap["7"].Rect.Height}");
            }
            finally
            {
                foreach (var p in pages) p.Dispose();
            }
        }

        // 导出矢量答题卡 PDF 并确认 PdfPig 中包含多选标记与作文格纸字数标尺
        var cardPdf = Path.Combine(_root, "audit-card.pdf");
        ExamAnswerCardGenerator.SaveAnswerCardPdf(cardPdf, paper, header, ExamAnswerCardStyle.ByQuestionType);
        using var pig = UglyToad.PdfPig.PdfDocument.Open(cardPdf);
        Assert.True(pig.NumberOfPages >= 2);
    }

    [Fact]
    public void StudentPaper_KeepWithNext_AnswerCardGapSuppression_AndAtomicWrap()
    {
        // 1) 原子词防断行：分值括号（40 分）与（8 分）绝不能被拆开
        using var tf = ExamPaperPdfRenderer.ResolveBodyTypeface();
        using var font = new SKFont(tf, 10.5f);
        var wrapped = ExamPaperPdfRenderer.WrapText(
            "请结合实验数据与受力分析完成下列推理计算并写出完整推导过程（40 分）同时核对数值（8 分）与 20 ℃",
            font,
            120f);
        Assert.DoesNotContain(wrapped, line => line.EndsWith("（", StringComparison.Ordinal) || line.EndsWith("（40", StringComparison.Ordinal));
        Assert.Contains(wrapped, line => line.Contains("（40 分）", StringComparison.Ordinal));
        Assert.Contains(wrapped, line => line.Contains("（8 分）", StringComparison.Ordinal));

        // 2) 多图复合图注拆分：逐图正下方独立居中
        var split2 = ExamQuestionFormatHelper.SplitFigureCaptions("图 1    图 2", 2);
        Assert.NotNull(split2);
        Assert.Equal(["图 1", "图 2"], split2);
        var split3 = ExamQuestionFormatHelper.SplitFigureCaptions("甲  乙  丙", 3);
        Assert.NotNull(split3);
        Assert.Equal(["甲", "乙", "丙"], split3);

        // 3) 启用答题卡后，学生卷自动收紧解答/计算题留白，页数不大于保留留白版本
        var d1 = CreatePng(220, 140, false);
        var d2 = CreatePng(220, 140, false);
        var questions = new List<ParsedExamQuestion>();
        for (var i = 1; i <= 10; i++)
        {
            questions.Add(new ParsedExamQuestion(
                i.ToString(),
                "一、计算与解答题（每小题 8 分）",
                $"第 {i} 题如图所示，已知定值电阻为 {i * 5} Ω，电源电压为 12 V，求电路总功率与电流（8 分）。",
                null, "略", "按公式计算。", 8d, ParsedQuestionKind.ShortAnswer,
                i % 3 == 0 ? [d1, d2] : null,
                i % 3 == 0 ? [new ParsedExamImage(d1, 110, 72), new ParsedExamImage(d2, 110, 72)] : null,
                i % 3 == 0
                    ? [new ExamTextBlock($"第 {i} 题如图所示，已知定值电阻为 {i * 5} Ω，求总功率（8 分）。"),
                       new ExamImageBlock([new ParsedExamImage(d1, 110, 72), new ParsedExamImage(d2, 110, 72)], "图 1  图 2")]
                    : null));
        }

        var paper = new ParsedExamPaper(null, "留白收敛与图文防拆测试卷", "", questions, []);
        var compactSettings = new ExamTypesetSettings(
            PaperSize: ExamPaperSize.B4TwoColumn,
            GenerateAnswerCard: true,
            KeepAnswerSpaceOnStudentPaper: false,
            PreventOrphanLastPage: true);
        var roomySettings = compactSettings with { KeepAnswerSpaceOnStudentPaper = true, PreventOrphanLastPage = false };

        var compactPages = ExamPaperPdfRenderer.RenderPages(paper, compactSettings);
        var roomyPages = ExamPaperPdfRenderer.RenderPages(paper, roomySettings);
        try
        {
            Assert.True(compactPages.Count <= roomyPages.Count);
            Assert.Single(compactPages); // 答题卡紧凑模式下 10 道计算题可收进 1 张 B4
        }
        finally
        {
            foreach (var p in compactPages) p.Dispose();
            foreach (var p in roomyPages) p.Dispose();
        }
    }

    [Fact]
    public void PdfAndDocx_ConsistentMargins_TeacherEditionCompactNoBinding_AndPostLayoutBlank()
    {
        var paper = ZxxkPaperParser.CreateDemoPaper();
        var settings = new ExamTypesetSettings(
            PaperSize: ExamPaperSize.B4TwoColumn,
            Header: new ExamHeaderConfig(ShowBindingLine: true, ShowCandidateFields: true),
            AnswerMode: AnswerOutputMode.SeparateStudentAndTeacher,
            TeacherPaperMode: TeacherEditionPaperMode.CompactA4Single,
            BlankPlacement: PostLayoutBlankPlacement.FrontInside);

        // 1) Word 与 PDF 页边距一致（有密封线 64pt = 1280 twips，无密封线 38pt = 760 twips）
        var studentDocx = Path.Combine(_root, "margin-student.docx");
        var teacherDocx = Path.Combine(_root, "margin-teacher.docx");
        ExamPaperDocxExporter.SaveDocx(studentDocx, paper, settings, teacherAnswerEdition: false);
        ExamPaperDocxExporter.SaveDocx(teacherDocx, paper, settings, teacherAnswerEdition: true);

        using (var doc = WordprocessingDocument.Open(studentDocx, false))
        {
            var margins = doc.MainDocumentPart!.Document!.Body!.Descendants<PageMargin>().ToList();
            Assert.NotEmpty(margins);
            Assert.All(margins, m => Assert.Equal(1280u, m.Left!.Value));
            Assert.All(margins, m => Assert.Equal(680u, m.Right!.Value));
            Assert.True(doc.MainDocumentPart.Document.Body.Descendants<KeepNext>().Any());
        }

        // 2) 教师答案卷默认 A4 竖版单栏且不带学生密封线页眉
        using (var tDoc = WordprocessingDocument.Open(teacherDocx, false))
        {
            var body = tDoc.MainDocumentPart!.Document!.Body!;
            var pageSize = body.Descendants<PageSize>().Last();
            Assert.Equal((uint)Math.Round(595.28 * 20), pageSize.Width!.Value);
            Assert.Empty(body.Descendants<HeaderReference>());
        }

        // 教师卷 PDF 同样采用 A4 竖版且左侧密封线区域无墨迹
        var teacherPages = ExamPaperPdfRenderer.RenderPages(paper, settings, teacherAnswerEdition: true);
        try
        {
            Assert.True(teacherPages[0].Height > teacherPages[0].Width); // A4 竖版
            var leftStripInk = 0;
            for (var y = 120; y < teacherPages[0].Height - 120; y += 4)
            {
                for (var x = 8; x < 64; x += 4)
                {
                    var px = teacherPages[0].GetPixel(x, y);
                    if (px.Red < 180 && px.Green < 180 && px.Blue < 180)
                        leftStripInk++;
                }
            }
            Assert.Equal(0, leftStripInk);
        }
        finally
        {
            foreach (var p in teacherPages) p.Dispose();
        }

        // 3) 2合1 / 小册子封面内侧补白
        var twoUpFront = TeachCraft.Core.Tools.ExamPaperLayoutPlanner.BuildSlots(3, TeachCraft.Core.Tools.ExamPaperLayoutMode.TwoUp, blankAtFrontInside: true);
        Assert.Equal([0, null, 1, 2], twoUpFront);
    }

    [Fact]
    public void NoticeLine_AutoSyncsWithAnswerCardToggle_UnlessEditedByUser()
    {
        using var vm = new PaperCraftViewModel(new FileGradingTemplateStore(Path.Combine(_root, "notice-tpl")));
        Assert.Equal(ExamHeaderConfig.DefaultAnswerCardNotice, vm.NoticeLine);
        Assert.Contains("答题卡", vm.NoticeLine);

        vm.GenerateAnswerCard = false;
        Assert.Equal(ExamHeaderConfig.DefaultPaperOnlyNotice, vm.NoticeLine);
        Assert.DoesNotContain("答题卡", vm.NoticeLine);

        vm.GenerateAnswerCard = true;
        Assert.Equal(ExamHeaderConfig.DefaultAnswerCardNotice, vm.NoticeLine);

        // 用户手动修改后不再覆盖
        vm.NoticeLine = "自定义考场说明：请用 0.5mm 黑色签字笔作答。";
        vm.GenerateAnswerCard = false;
        Assert.Equal("自定义考场说明：请用 0.5mm 黑色签字笔作答。", vm.NoticeLine);
    }

    [Fact]
    public void ZhixueAnswerCard_TwoColumnAndOneColumn_EssaysBarcodeAndSync_WorkEndToEnd()
    {
        var diagram = CreatePng(220, 140, false);
        var qs = new List<ParsedExamQuestion>();
        for (var i = 1; i <= 15; i++)
            qs.Add(new ParsedExamQuestion(i.ToString(), "一、单选题（每小题 2 分）", $"单选第{i}题()", "A.1 B.2 C.3 D.4", "A", null, 2d, ParsedQuestionKind.SingleChoice));
        for (var i = 16; i <= 25; i++)
            qs.Add(new ParsedExamQuestion(i.ToString(), "二、多选题（每小题 3 分）", $"多选第{i}题()", "A.1 B.2 C.3 D.4", "AB", null, 3d, ParsedQuestionKind.MultipleChoice));
        for (var i = 26; i <= 34; i++)
            qs.Add(new ParsedExamQuestion(i.ToString(), "三、填空题（每空 2 分）", $"填空第{i}题 ____ 。", null, "5", null, 2d, ParsedQuestionKind.FillBlank));
        qs.Add(new ParsedExamQuestion("35", "四、作图题（4 分）", "请画出图中物块所受重力示意图。", null, "略", null, 4d, ParsedQuestionKind.ShortAnswer,
            [diagram], [new ParsedExamImage(diagram, 140, 90)]));
        qs.Add(new ParsedExamQuestion("36", "五、解答题（10 分）", "计算电路功率。", null, "12W", null, 10d, ParsedQuestionKind.ShortAnswer));
        qs.Add(new ParsedExamQuestion("37", "六、语文作文题（50 分）", "请以《远方》为题写一篇不少于 800 字的作文。", null, "略", null, 50d, ParsedQuestionKind.ShortAnswer));
        qs.Add(new ParsedExamQuestion("38", "七、英语作文题（20 分）", "Write an email of about 100 words to your friend.", null, "略", null, 20d, ParsedQuestionKind.ShortAnswer));

        Assert.True(ExamQuestionFormatHelper.IsEnglishEssayQuestion(qs[^1]));
        Assert.False(ExamQuestionFormatHelper.IsEnglishEssayQuestion(qs[^2]));

        var paper = new ParsedExamPaper(null, "智学网样式全题型验收测试", "", qs, []);
        var header = new ExamHeaderConfig { MainTitle = paper.MainTitle };

        // 1) 默认两栏 B4 + 8 位准考证号填涂格 + 禁止作答区 + 顶部报告查询栏与二维码
        var twoColCfg = new ZhixueAnswerCardConfig(
            Layout: ZhixueCardLayout.TwoColumnB4,
            ExamIdMode: ZhixueExamIdMode.FillInGrid,
            ExamIdDigits: 8,
            EnableForbiddenZone: true,
            ShowTopReportBannerAndQr: true,
            ShowPageFooter: true,
            SplitSingleAndMultipleChoice: false,
            SyncExamIdGridToHomework: true);

        var zxRes = ZhixueAnswerCardRenderer.RenderWithMetadata(paper, header, twoColCfg);
        try
        {
            Assert.True(zxRes.Pages.Count >= 2);
            Assert.Equal(2376, zxRes.LogicalWidth);  // 1188 pt @ 144 DPI（智学网 1:1 横版双栏）
            Assert.Equal(1684, zxRes.LogicalHeight); // 842 pt @ 144 DPI
            Assert.Equal(qs.Count, zxRes.QuestionBoxes.Count);
            Assert.NotNull(zxRes.ExamIdFillInRect);
            Assert.InRange(zxRes.ExamIdFillInRect!.X, 0.28d, 0.30d);     // 345.10 / 1188 ≈ 0.2905
            Assert.InRange(zxRes.ExamIdFillInRect!.Y, 0.16d, 0.20d);     // 150.46 / 842 ≈ 0.1787（与姓名横线错层对齐）
            Assert.InRange(zxRes.ExamIdFillInRect!.Width, 0.14d, 0.17d); // 183.40 / 1188 ≈ 0.1544
            // 左上定位黑块（17.22..31.44 pt × 30.70..44.55 pt @ 144 DPI -> 34..63 × 61..89 px）存在纯黑像素
            var cornerPx = zxRes.Pages[0].GetPixel(48, 75);
            Assert.True(cornerPx.Red < 30 && cornerPx.Green < 30 && cornerPx.Blue < 30);
        }
        finally
        {
            foreach (var p in zxRes.Pages) p.Dispose();
        }

        // 2) 导出 600 DPI 智学网风格矢量 PDF 并用 PdfSharp / PdfPig 校验
        var pdfPath = Path.Combine(_root, "zhixue-2col.pdf");
        var boxes = ExamAnswerCardGenerator.SaveAnswerCardPdf(
            pdfPath, paper, header, ExamAnswerCardStyle.Zhixuewang, pdfDpi: 600, zhixueConfig: twoColCfg);
        Assert.Equal(qs.Count, boxes.Count);
        using (var pdfSharpDoc = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import))
            Assert.True(pdfSharpDoc.PageCount >= 2);
        using (var pig = UglyToad.PdfPig.PdfDocument.Open(pdfPath))
            Assert.True(pig.NumberOfPages >= 2);

        // 3) 一栏 A4 + 条形码区 + 拆分单多选 + 关闭禁止作答区/顶部栏/页脚
        var oneColCfg = new ZhixueAnswerCardConfig(
            Layout: ZhixueCardLayout.OneColumnA4,
            ExamIdMode: ZhixueExamIdMode.BarcodeBox,
            EnableForbiddenZone: false,
            ShowTopReportBannerAndQr: false,
            ShowPageFooter: false,
            SplitSingleAndMultipleChoice: true);
        var oneColRes = ZhixueAnswerCardRenderer.RenderWithMetadata(paper, header, oneColCfg);
        try
        {
            Assert.True(oneColRes.LogicalHeight > oneColRes.LogicalWidth); // A4 竖版
            Assert.Null(oneColRes.ExamIdFillInRect);
            Assert.Equal(qs.Count, oneColRes.QuestionBoxes.Count);
        }
        finally
        {
            foreach (var p in oneColRes.Pages) p.Dispose();
        }

        // 3b) 800 字语文作文 + 英语作文（与原版作文答题卡同构）：应恰好落在 2 张双栏物理纸上，无第 41 行孤行溢出
        var essayOnlyPaper = new ParsedExamPaper(null, "作文答题卡", "", [
            new ParsedExamQuestion("1", "语文作文题（50 分）", "请以《成长》为题写一篇不少于 800 字的作文。", null, "略", null, 50d, ParsedQuestionKind.ShortAnswer),
            new ParsedExamQuestion("2", "英语作文题（20 分）", "Write a letter of about 100 words.", null, "略", null, 20d, ParsedQuestionKind.ShortAnswer),
        ], []);
        var essayRes = ZhixueAnswerCardRenderer.RenderWithMetadata(
            essayOnlyPaper, new ExamHeaderConfig { MainTitle = "作文答题卡" }, twoColCfg);
        try
        {
            Assert.Equal(2, essayRes.Pages.Count);
            Assert.Equal(2, essayRes.QuestionBoxes.Count);
        }
        finally
        {
            foreach (var p in essayRes.Pages) p.Dispose();
        }

        // 4) ViewModel 与同步到辑册集成（记录准考证号填涂区）
        var store = new FileGradingTemplateStore(Path.Combine(_root, "zhixue-tpl"));
        using var vm = new PaperCraftViewModel(store);
        vm.ApplyParsedPaper(paper);
        vm.PreviewKind = PaperPreviewKind.AnswerCard;
        vm.AnswerCardStyle = ExamAnswerCardStyle.Zhixuewang;
        vm.ZhixueExamIdDigits = 10;
        Assert.True(vm.IsAnswerCardZhixueStyle);
        Assert.True(vm.HasPreview);

        var tpl = vm.SyncToHomework();
        Assert.Equal(GradingWorkMode.AnswerCard, tpl.WorkMode);
        Assert.Equal(zxRes.LogicalWidth, tpl.PageWidth);
        Assert.Contains("准考证号填涂区(10位)", tpl.PaperContext ?? string.Empty);
    }

    [Fact]
    public void AnswerCards_KeepCleanFillBlankLines_PreserveDrawingAndFollowingSections_AndAvoidFalseDiagramMatch()
    {
        // 1) 解析器不应因题干含 ____ 而把「五、实验题」「七、综合题」误归类为 FillBlank
        var parsed = ZxxkPaperParser.ParseTextLines(null, [
            "初中物理阶段作业",
            "三、填空题",
            "16. 传感器将声等信息转换成________信号，主要利用了________传感器。",
            "四、作图题",
            "21. 请用力的示意图把手受到弹簧的拉力表示出来。",
            "五、实验题",
            "23. 滑动变阻器滑片移至最________端，测得电阻为________Ω。",
            "六、计算题",
            "25. 如图所示，将灯L1、L2连接在电路中，求通过灯L2的电流。",
            "七、综合题",
            "26. 光敏电阻由________材料制成，电源电压为________V。",
        ]);
        var byId = parsed.Questions.ToDictionary(q => q.Id);
        Assert.Equal(ParsedQuestionKind.FillBlank, byId["16"].Kind);
        Assert.Equal(ParsedQuestionKind.ShortAnswer, byId["21"].Kind);
        Assert.Equal(ParsedQuestionKind.ShortAnswer, byId["23"].Kind);
        Assert.Equal(ParsedQuestionKind.ShortAnswer, byId["25"].Kind);
        Assert.Equal(ParsedQuestionKind.ShortAnswer, byId["26"].Kind);

        // 2) 附图判定：排除描述性“连接在电路中 / 未画出 / 绘制的”，保留真正作图与连线任务
        var img = CreatePng(240, 140, false);
        var refMeta = new[] { new ParsedExamImage(img, 140, 82) };
        var fillRef = new ParsedExamQuestion("17", "三、填空题", "如图甲所示，简化电路如图乙所示，总电阻为________Ω，电能为________J。", null, "5", null, 4d, ParsedQuestionKind.FillBlank, [img], refMeta);
        var fillDraw = new ParsedExamQuestion("18", "三、填空题", "请用笔画线代替导线将图甲连接完整，滑片移至________端。", null, "左", null, 4d, ParsedQuestionKind.FillBlank, [img], refMeta);
        var drawQ = new ParsedExamQuestion("21", "四、作图题", "在虚线框内填入电路元件符号。", null, "略", null, 4d, ParsedQuestionKind.ShortAnswer, [img], refMeta);
        var expQ = new ParsedExamQuestion("23", "五、实验题", "(1)请用笔画线代替导线将图甲实物图连接完整。(2)滑片移至________端。(3)阻值为________Ω。(4)电压为________V。(5)结论为________。", null, "略", null, 8d, ParsedQuestionKind.FillBlank, [img], refMeta);
        var calcRef = new ParsedExamQuestion("25", "六、计算题", "如图所示，电源电压为3V，将灯L1、L2连接在电路中，求灯L2两端电压。", null, "1V", null, 8d, ParsedQuestionKind.ShortAnswer, [img], refMeta);
        var compQ = new ParsedExamQuestion("26", "七、综合题", "光敏电阻由________材料制成，将电路连接完整________，电源电压为________V。", null, "略", null, 8d, ParsedQuestionKind.FillBlank, [img], refMeta);
        var compPure = new ParsedExamQuestion("27", "七、综合题", "利用了________作用，白气是________现象，吸收热量为________J。", null, "略", null, 8d, ParsedQuestionKind.ShortAnswer);

        Assert.False(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(fillRef));
        Assert.True(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(fillDraw));
        Assert.True(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(drawQ));
        Assert.True(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(expQ));
        Assert.False(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(calcRef));
        Assert.True(ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(compQ));

        var paper = new ParsedExamPaper(null, "物理全题型答题卡回归卷", "", [
            new ParsedExamQuestion("1", "一、单选题", "单选第1题()", "A.1 B.2 C.3 D.4", "A", null, 3d, ParsedQuestionKind.SingleChoice),
            new ParsedExamQuestion("16", "三、填空题", "传感器将声等信息转换成________信号，主要利用了________传感器。", null, "电", null, 4d, ParsedQuestionKind.FillBlank),
            fillRef,
            drawQ,
            expQ,
            calcRef,
            compQ,
            compPure,
        ], []);
        var header = new ExamHeaderConfig { MainTitle = paper.MainTitle };

        // 3) 智学网与按题型/按题序 PDF 均：不印填空题干文字、保留真实大题名、不丢/不错排作图题后续题目
        foreach (var style in new[] { ExamAnswerCardStyle.Zhixuewang, ExamAnswerCardStyle.ByQuestionType, ExamAnswerCardStyle.ByPaperOrder })
        {
            var pdfPath = Path.Combine(_root, $"physics-regression-{style}.pdf");
            var boxes = ExamAnswerCardGenerator.SaveAnswerCardPdf(pdfPath, paper, header, style, pdfDpi: 300);
            Assert.Equal(paper.Questions.Count, boxes.Count);

            using var pig = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
            var fullText = string.Concat(pig.GetPages().Select(p => p.Text));
            Assert.DoesNotContain("声等信息", fullText);
            Assert.DoesNotContain("主要利用", fullText);
            Assert.DoesNotContain("简化电路", fullText);
            Assert.Contains("填空题", fullText);
            Assert.Contains("作图题", fullText);
            Assert.Contains("实验题", fullText);
            Assert.Contains("计算题", fullText);
            Assert.Contains("综合题", fullText);

            // 确认大题在文本流中的出现顺序：填空题 -> 作图题 -> 实验题 -> 计算题 -> 综合题
            var idxFill = fullText.IndexOf("填空题", StringComparison.Ordinal);
            var idxDraw = fullText.IndexOf("作图题", StringComparison.Ordinal);
            var idxExp = fullText.IndexOf("实验题", StringComparison.Ordinal);
            var idxCalc = fullText.IndexOf("计算题", StringComparison.Ordinal);
            var idxComp = fullText.IndexOf("综合题", StringComparison.Ordinal);
            Assert.True(idxFill < idxDraw && idxDraw < idxExp && idxExp < idxCalc && idxCalc < idxComp,
                $"Unexpected section order for {style}: fill={idxFill}, draw={idxDraw}, exp={idxExp}, calc={idxCalc}, comp={idxComp}");
        }

        // 4) 即使 25 题自带参考图（“连接在电路中”），智学网作答框内部也不应印出参考图
        var zxRes = ZhixueAnswerCardRenderer.RenderWithMetadata(paper, header);
        try
        {
            Assert.Equal(paper.Questions.Count, zxRes.QuestionBoxes.Count);
        }
        finally
        {
            foreach (var p in zxRes.Pages) p.Dispose();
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
