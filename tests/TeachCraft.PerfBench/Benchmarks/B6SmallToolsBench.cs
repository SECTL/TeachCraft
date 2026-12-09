using ClosedXML.Excel;
using SkiaSharp;
using TeachCraft.Core.Tools;
using TeachCraft.PerfBench.Corpus;

namespace TeachCraft.PerfBench.Benchmarks;

public static class B6SmallToolsBench
{
    private sealed record CertSetup(
        string WorkDir,
        string TemplatePath,
        string RosterPath,
        IReadOnlyList<CertificateRecord> Records);

    public static void Register(BenchRunner runner)
    {
        // 1. PdfToWord (keepLayout=true, 16-page PDF -> .docx)
        runner.RunTimed(
            id: "B6_Tool05_PdfToWord_KeepLayout",
            group: "B6-SmallTools",
            name: "PdfToolbox.PdfToWord (keepLayout=true, 16-page PDF -> DOCX)",
            unit: "pages",
            itemsPerIteration: 16,
            defaultWarmup: 1,
            defaultIterations: 2,
            setupOnce: dir => (Dir: dir, Pdf: HomeworkCorpus.WriteSyntheticPdf(Path.Combine(dir, "in16.pdf"), 16)),
            prepareIter: (s, iter) => Path.Combine(s.Dir, $"out_{iter}.docx"),
            timedAction: (s, outPath) => PdfToolbox.PdfToWord(s.Pdf, outPath, keepLayout: true, dpi: 150),
            verifyAfterStop: (_, outPath) =>
            {
                var (imgs, _) = VerifyHelpers.VerifyDocxFile(outPath, "B6_PdfToWord");
                BenchAssert.Equal(16, imgs, "B6_PdfToWord: ImagePartCount");
                try { File.Delete(outPath); } catch { }
                return new BenchRunOutcome($"valid .docx with {imgs} ImageParts");
            });

        // 2. ExcelClassSplitter.Split (3,000-row x 20-class .xlsx)
        runner.RunTimed(
            id: "B6_Tool12_ExcelClassSplit",
            group: "B6-SmallTools",
            name: "ExcelClassSplitter.Split (3,000 rows x 20 classes)",
            unit: "rows",
            itemsPerIteration: 3000,
            defaultWarmup: 1,
            defaultIterations: 2,
            setupOnce: dir => (Dir: dir, Xlsx: GradeStripCorpus.WriteGradeSheet(dir, students: 3000, subjects: 10, classes: 20)),
            prepareIter: (s, iter) => Path.Combine(s.Dir, $"split_{iter}"),
            timedAction: (s, outDir) => ExcelClassSplitter.Split(s.Xlsx, outDir),
            verifyAfterStop: (_, outDir) =>
            {
                try
                {
                    var files = Directory.GetFiles(outDir, "*.xlsx");
                    BenchAssert.Equal(20, files.Length, "B6_ExcelClassSplit: class file count");
                    var totalDataRows = 0;
                    foreach (var file in files)
                    {
                        using var wb = new XLWorkbook(file);
                        var ws = wb.Worksheets.First();
                        totalDataRows += ws.RowsUsed().Count() - 1; // exclude header row
                    }
                    BenchAssert.Equal(3000, totalDataRows, "B6_ExcelClassSplit: total data rows");
                    return new BenchRunOutcome($"20 .xlsx files, {totalDataRows} total data rows");
                }
                finally
                {
                    try { if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true); } catch { }
                }
            });

        // 3. CertificateRenderer.RenderPdf (150 records)
        runner.RunTimed(
            id: "B6_Tool14_Certificate_RenderPdf",
            group: "B6-SmallTools",
            name: "CertificateRenderer.RenderPdf (150 records -> 150-page PDF)",
            unit: "certs",
            itemsPerIteration: 150,
            defaultWarmup: 1,
            defaultIterations: 2,
            setupOnce: dir =>
            {
                var tpl = ToolsCorpus.WriteCertificateTemplatePng(Path.Combine(dir, "tpl.png"));
                var (rosterPath, records) = ToolsCorpus.WriteCertificateRoster(Path.Combine(dir, "roster.xlsx"), 150);
                return new CertSetup(dir, tpl, rosterPath, records);
            },
            prepareIter: (s, iter) => Path.Combine(s.WorkDir, $"certs_{iter}.pdf"),
            timedAction: (s, outPdf) =>
            {
                CertificateRenderer.RenderPdf(new CertificateRenderRequest(
                    s.TemplatePath, s.RosterPath, s.Records, CertificateTextPlacement.Default, outPdf));
            },
            verifyAfterStop: (_, outPdf) =>
            {
                var pages = VerifyHelpers.VerifyPdfFile(outPdf, 150, "B6_Certificate_RenderPdf");
                try { File.Delete(outPdf); } catch { }
                return new BenchRunOutcome($"{pages}-page certificate PDF verified");
            });

        // 4. CertificateRenderer.RenderPreview (10x drag simulation)
        runner.RunTimed(
            id: "B6_Tool14_Certificate_Preview",
            group: "B6-SmallTools",
            name: "CertificateRenderer.RenderPreview (10 calls)",
            unit: "previews",
            itemsPerIteration: 10,
            defaultWarmup: 1,
            defaultIterations: 3,
            setupOnce: dir =>
            {
                var tpl = ToolsCorpus.WriteCertificateTemplatePng(Path.Combine(dir, "tpl.png"));
                return (TemplatePath: tpl, Record: new CertificateRecord("陈知微", "一等奖"));
            },
            prepareIter: (_, _) => new List<CertificatePreviewPage>(10),
            timedAction: (s, list) =>
            {
                for (var i = 0; i < 10; i++)
                {
                    var placement = CertificateTextPlacement.Default with { NameY = 0.45 + i * 0.01 };
                    list.Add(CertificateRenderer.RenderPreview(s.TemplatePath, s.Record, placement));
                }
            },
            verifyAfterStop: (_, list) =>
            {
                BenchAssert.Equal(10, list.Count, "B6_Certificate_Preview: count");
                var (w, h) = VerifyHelpers.VerifyPngBytes(list[0].Png, "B6_Certificate_Preview");
                return new BenchRunOutcome($"10 preview PNGs ({w}x{h})");
            });

        // 5. ExamPaperLayoutToolbox.Layout (8-page A4 TwoUp @ 300 DPI -> 4-page PDF)
        runner.RunTimed(
            id: "B6_Tool13_ExamPaperLayout",
            group: "B6-SmallTools",
            name: "ExamPaperLayoutToolbox.Layout (8-page A4 TwoUp @ 300 DPI)",
            unit: "pages",
            itemsPerIteration: 8,
            defaultWarmup: 1,
            defaultIterations: 2,
            setupOnce: dir => (Dir: dir, Pdf: HomeworkCorpus.WriteSyntheticPdf(Path.Combine(dir, "exam8.pdf"), 8)),
            prepareIter: (s, iter) => Path.Combine(s.Dir, $"exam_2up_{iter}.pdf"),
            timedAction: (s, outPdf) => ExamPaperLayoutToolbox.Layout(s.Pdf, outPdf, ExamPaperLayoutMode.TwoUp, dpi: 300),
            verifyAfterStop: (_, outPdf) =>
            {
                var pages = VerifyHelpers.VerifyPdfFile(outPdf, 4, "B6_ExamPaperLayout");
                try { File.Delete(outPdf); } catch { }
                return new BenchRunOutcome($"8 -> {pages}-page 2-up PDF verified");
            });

        // 6. ExamPaperLayoutPreviewRenderer.Render
        runner.RunTimed(
            id: "B6_Tool13_ExamPaperLayout_Preview",
            group: "B6-SmallTools",
            name: "ExamPaperLayoutPreviewRenderer.Render (8-page PDF)",
            unit: "previews",
            itemsPerIteration: 1,
            defaultWarmup: 1,
            defaultIterations: 4,
            setupOnce: dir => HomeworkCorpus.WriteSyntheticPdf(Path.Combine(dir, "exam8.pdf"), 8),
            prepareIter: (_, _) => 0,
            timedAction: (pdf, _) => LastExamPreview = ExamPaperLayoutPreviewRenderer.Render(pdf, ExamPaperLayoutMode.TwoUp, 300),
            verifyAfterStop: (_, _) =>
            {
                var prev = LastExamPreview!;
                LastExamPreview = null;
                var (w, h) = VerifyHelpers.VerifyPngBytes(prev.Png, "B6_ExamPaperLayout_Preview");
                return new BenchRunOutcome($"preview PNG {w}x{h}");
            });

        // 7. ImageToolbox.Watermark (2400x1800 PNG)
        runner.RunTimed(
            id: "B6_Tool04_ImageWatermark",
            group: "B6-SmallTools",
            name: "ImageToolbox.Watermark (2400x1800 PNG)",
            unit: "images",
            itemsPerIteration: 1,
            defaultWarmup: 1,
            defaultIterations: 4,
            setupOnce: dir => (Dir: dir, Img: ToolsCorpus.WriteLandscapePhotoPng(Path.Combine(dir, "photo.png"), 2400, 1800)),
            prepareIter: (s, iter) => Path.Combine(s.Dir, $"wm_{iter}.png"),
            timedAction: (s, outImg) => ImageToolbox.Watermark(s.Img, outImg, "仅供教学使用", WatermarkPosition.BottomRight, 0.8, 1.0),
            verifyAfterStop: (_, outImg) =>
            {
                var (w, h, _) = VerifyHelpers.VerifyPngFile(outImg, "B6_ImageWatermark");
                BenchAssert.Equal(2400, w, "B6_ImageWatermark: width");
                BenchAssert.Equal(1800, h, "B6_ImageWatermark: height");
                try { File.Delete(outImg); } catch { }
                return new BenchRunOutcome($"2400x1800 watermarked PNG verified");
            });

        // 8. ImageToolbox.RenderWatermarkPreview (10x preview updates)
        runner.RunTimed(
            id: "B6_Tool04_ImageWatermark_Preview",
            group: "B6-SmallTools",
            name: "ImageToolbox.RenderWatermarkPreview (10 calls)",
            unit: "previews",
            itemsPerIteration: 10,
            defaultWarmup: 1,
            defaultIterations: 3,
            setupOnce: dir => ToolsCorpus.WriteLandscapePhotoPng(Path.Combine(dir, "photo.png"), 2400, 1800),
            prepareIter: (_, _) => new List<byte[]?>(10),
            timedAction: (img, list) =>
            {
                string[] positions = ["右下角", "左下角", "右上角", "左上角", "居中"];
                for (var i = 0; i < 10; i++)
                    list.Add(ImageToolbox.RenderWatermarkPreview(img, "仅供教学使用", positions[i % positions.Length], 0.8, 1.0));
            },
            verifyAfterStop: (_, list) =>
            {
                BenchAssert.Equal(10, list.Count, "B6_ImageWatermark_Preview: count");
                var (w, h) = VerifyHelpers.VerifyPngBytes(list[0]!, "B6_ImageWatermark_Preview");
                return new BenchRunOutcome($"10 preview PNGs ({w}x{h})");
            });

        // 9. Remaining small tools opaque-box compatibility smoke suite
        runner.Run(
            id: "B6_RemainingTools_Smoke",
            group: "B6-SmallTools",
            name: "Remaining 9 small tools (Convert/Resize/Compress/ImagesToPdf/PdfToImages/Merge/Split/WordToPdf/RosterCompare)",
            unit: "tools",
            itemsPerIteration: 9,
            defaultWarmup: 0,
            defaultIterations: 1,
            setupOnce: dir => dir,
            executeAndVerify: (dir, _) =>
            {
                var photo = ToolsCorpus.WriteLandscapePhotoPng(Path.Combine(dir, "src.png"), 1200, 900);
                var jpgOut = Path.Combine(dir, "converted.jpg");
                ImageToolbox.Convert(photo, jpgOut, "jpg", 90);
                BenchAssert.True(new FileInfo(jpgOut).Length > 0, "Convert JPG");

                var resizedOut = Path.Combine(dir, "resized.png");
                ImageToolbox.Resize(photo, resizedOut, 600, null, null, keepAspect: true);
                var (rw, rh, _) = VerifyHelpers.VerifyPngFile(resizedOut, "Resize");
                BenchAssert.Equal(600, rw, "Resize width");
                BenchAssert.Equal(450, rh, "Resize height");

                var compressedOut = Path.Combine(dir, "compressed.jpg");
                ImageToolbox.Compress(photo, compressedOut, quality: 75, maxEdge: 800, out var beforeBytes);
                BenchAssert.True(beforeBytes > 0 && new FileInfo(compressedOut).Length > 0, "Compress");

                var imgPdfOut = Path.Combine(dir, "imgs.pdf");
                PdfToolbox.ImagesToPdf([photo, resizedOut], imgPdfOut);
                VerifyHelpers.VerifyPdfFile(imgPdfOut, 2, "ImagesToPdf");

                var pdfImgDir = Path.Combine(dir, "pdf2img");
                PdfToolbox.PdfToImages(imgPdfOut, pdfImgDir, dpi: 120);
                var pngs = Directory.GetFiles(pdfImgDir, "*.png");
                BenchAssert.Equal(2, pngs.Length, "PdfToImages count");
                foreach (var p in pngs) VerifyHelpers.VerifyPngFile(p, "PdfToImages");

                var mergedOut = Path.Combine(dir, "merged.pdf");
                PdfToolbox.Merge([imgPdfOut, imgPdfOut], mergedOut);
                VerifyHelpers.VerifyPdfFile(mergedOut, 4, "PdfMerge");

                var splitOut = Path.Combine(dir, "split.pdf");
                PdfToolbox.Split(mergedOut, splitOut, "2-3");
                VerifyHelpers.VerifyPdfFile(splitOut, 2, "PdfSplit");

                var docxIn = ToolsCorpus.WriteSimpleDocx(Path.Combine(dir, "notice.docx"));
                var wordPdfOut = Path.Combine(dir, "word.pdf");
                PdfToolbox.WordToPdf(docxIn, wordPdfOut);
                VerifyHelpers.VerifyPdfFile(wordPdfOut, 1, "WordToPdf");

                var (expPath, subPath) = ToolsCorpus.WriteRosterPair(dir);
                var reportOut = Path.Combine(dir, "roster_report.txt");
                RosterComparer.WriteReport([expPath, subPath], reportOut);
                var reportText = File.ReadAllText(reportOut);
                BenchAssert.True(reportText.Contains("应交人数：50") && reportText.Contains("未交姓名：3 项"),
                    "RosterComparer report content");

                return new BenchRunOutcome("all 9 remaining tools verified");
            });
    }

    private static ExamPaperLayoutPreview? LastExamPreview;
}
