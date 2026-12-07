using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 批改版导出（第 5 种模式）：每页一条 GradedPage 条目，已批改的页解码后逐题画标记，
/// 未批改的页原样输出；既有四种模式的输出与改动前基线一致（PNG 原字节，PDF / XLSX
/// 剔除 PdfSharp 每次写入的时间戳与文档 ID 后比对）。
/// </summary>
public sealed class HomeworkGradedExportTests
{
    private static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static string NormalizeRelative(string relative) =>
        Regex.Replace(relative.Replace('\\', '/'), @"\d{8}-\d{6}", "{stamp}");

    /// <summary>
    /// PDF / XLSX 的规范化哈希：PdfSharp 每次保存都会写入新的 CreationDate / ModDate、
    /// /ID 与 XMP 时间 / 文档 ID；ClosedXML 的 OPC core-properties 部件也带时间与随机 GUID。
    /// 剔除这些易变字段后才是可跨运行比对的「输出内容」哈希。xlsx 里的绝对输出路径
    /// 统一替换为 {out}，并把路径分隔符归一为 /。
    /// </summary>
    private static string CanonicalHash(string path, string outputRoot)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".pdf")
        {
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(path));
            text = Regex.Replace(text, @"/(CreationDate|ModDate)\s*\([^)]*\)", "/$1 (VOLATILE)");
            text = Regex.Replace(text, @"/ID\s*\[[^\]]*\]", "/ID [VOLATILE]");
            text = Regex.Replace(text, "<xmp:CreateDate>[^<]*</xmp:CreateDate>",
                "<xmp:CreateDate>VOLATILE</xmp:CreateDate>");
            text = Regex.Replace(text, "<xmp:ModifyDate>[^<]*</xmp:ModifyDate>",
                "<xmp:ModifyDate>VOLATILE</xmp:ModifyDate>");
            text = Regex.Replace(text, "<xmp:MetadataDate>[^<]*</xmp:MetadataDate>",
                "<xmp:MetadataDate>VOLATILE</xmp:MetadataDate>");
            text = Regex.Replace(text, "<xmpMM:DocumentID>[^<]*</xmpMM:DocumentID>",
                "<xmpMM:DocumentID>VOLATILE</xmpMM:DocumentID>");
            text = Regex.Replace(text, "<xmpMM:InstanceID>[^<]*</xmpMM:InstanceID>",
                "<xmpMM:InstanceID>VOLATILE</xmpMM:InstanceID>");
            return Convert.ToHexString(SHA256.HashData(Encoding.Latin1.GetBytes(text)));
        }

        if (ext == ".xlsx")
        {
            using var archive = ZipFile.OpenRead(path);
            var builder = new StringBuilder();
            foreach (var entry in archive.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
            {
                var isCoreProperties = entry.FullName == "docProps/core.xml" ||
                    (entry.FullName.StartsWith("package/services/metadata/core-properties/",
                         StringComparison.Ordinal) &&
                     entry.FullName.EndsWith(".psmdcp", StringComparison.OrdinalIgnoreCase));
                if (isCoreProperties)
                {
                    builder.Append(entry.FullName.StartsWith("package/services/", StringComparison.Ordinal)
                            ? "package/services/metadata/core-properties/{core}.psmdcp"
                            : "docProps/core.xml")
                        .Append('\n')
                        .Append("VOLATILE\n");
                    continue;
                }

                builder.Append(entry.FullName).Append('\n');
                using var stream = entry.Open();
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                var text = Encoding.Latin1.GetString(memory.ToArray());
                text = text.Replace(outputRoot, "{out}", StringComparison.OrdinalIgnoreCase).Replace('\\', '/');
                text = Regex.Replace(text, "[0-9a-fA-F]{32}\\.psmdcp", "{core}.psmdcp");
                text = Regex.Replace(text, "Id=\"R[0-9a-fA-F]+\"", "Id=\"R{id}\"");
                builder.Append(Convert.ToHexString(SHA256.HashData(Encoding.Latin1.GetBytes(text)))).Append('\n');
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
        }

        return Sha256(path);
    }

    private sealed class RealProbe : IFileProbe
    {
        public bool FileExists(string path) => File.Exists(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
    }

    private static string ClassName(HomeworkExportFixture f, HomeworkStudent student) =>
        student.ClassId == f.Class1.Id ? f.Class1.Name : f.Class2.Name;

    private static string StudentFile(
        HomeworkExportFixture f, HomeworkStudent student, int pageNumber, string extension) =>
        HomeworkFileNamer.StudentFileName(
            ClassName(f, student), student.Number, student.Name, pageNumber, extension);

    private static string Rel(params string[] parts) => string.Join('/', parts);

    /// <summary>
    /// 改动前 HEAD a96bd6b 在同一个 HomeworkExportFixture 上跑四种模式留下的基线。
    /// PNG 为原字节哈希；PDF / XLSX 为剔除易变元数据后的规范化哈希。
    /// </summary>
    private static IReadOnlyDictionary<string, string> BaselineHashes(
        HomeworkExportFixture f, HomeworkExportMode mode)
    {
        var c1 = f.Class1.Name;
        var c2 = f.Class2.Name;
        var s1 = f.S1;
        var s2 = f.S2;
        var s3 = f.S3;
        const string png1 = "64086AE85EEA9BE6E277EDD90B25370B525C9D583727F3318A5C45AE829E3942";
        const string png2 = "4FEBFD1BB81B363BA220F4308C1ED6512A1B14F18BFE60D1D08CD88FB4D8650E";
        const string extractedPdf = "38BBA7FFE2BA9896FD240D18D2A3188B2077515285562A55AB0862D1FBF747D6";
        const string copiedPdf = "41ADC38A0B575ACDD2782F4324144FFC676198683B20A9255211ABD7C3493EC5";

        return mode switch
        {
            HomeworkExportMode.RenameArchive => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Rel(c1, StudentFile(f, s1, 1, "png"))] = png1,
                [Rel(c1, StudentFile(f, s1, 2, "pdf"))] = extractedPdf,
                [Rel(c1, StudentFile(f, s2, 1, "png"))] = png2,
                [Rel(c2, StudentFile(f, s3, 1, "pdf"))] = extractedPdf,
            },
            HomeworkExportMode.MergePdf => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Rel(c1, HomeworkFileNamer.StudentPdfFileName(c1, s1.Number, s1.Name))] =
                    "416991EF6FA0A1ABA9549D675A187DA2BB4A4CB8CC2050169848C9489CCD76CC",
                [Rel(c1, HomeworkFileNamer.StudentPdfFileName(c1, s2.Number, s2.Name))] =
                    "62D30665BA8146713970430FD6AC355E794027D38F5ED529DAB827B1ED100489",
                [Rel(c2, HomeworkFileNamer.StudentPdfFileName(c2, s3.Number, s3.Name))] = extractedPdf,
            },
            HomeworkExportMode.ArchiveWithIndex => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [$"作业索引_{HomeworkFileNamer.Sanitize(f.Batch.Name)}_{{stamp}}.xlsx"] =
                    "F9C3DA7353A7D2A780F90DE5724530A60B7F14A2FF7D7CD79635CC9AB49FF31D",
                [Rel(c1, StudentFile(f, s1, 1, "png"))] = png1,
                [Rel(c1, StudentFile(f, s1, 2, "pdf"))] = extractedPdf,
                [Rel(c1, StudentFile(f, s2, 1, "png"))] = png2,
                [Rel(c2, StudentFile(f, s3, 1, "pdf"))] = extractedPdf,
            },
            HomeworkExportMode.CopyToFolders => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Rel(c1, HomeworkFileNamer.StudentStem(c1, s1.Number, s1.Name), "a.png")] = png1,
                [Rel(c1, HomeworkFileNamer.StudentStem(c1, s1.Number, s1.Name), "two.pdf")] = copiedPdf,
                [Rel(c1, HomeworkFileNamer.StudentStem(c1, s2.Number, s2.Name), "b.png")] = png2,
                [Rel(c2, HomeworkFileNamer.StudentStem(c2, s3.Number, s3.Name), "two.pdf")] = copiedPdf,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "没有该模式的基线"),
        };
    }

    private static (HomeworkBatch Batch, HomeworkStudent Student) BatchWithOneStudent()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var student = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        batch.LoadRoster([cls], [student]);
        return (batch, student);
    }

    private static HomeworkPage Add(
        HomeworkBatch batch, string path, HomeworkPageKind kind, int sourcePageNumber)
    {
        Assert.True(batch.TryAddPage(path, kind, sourcePageNumber, "g" + Guid.NewGuid().ToString("N"),
            120, 80, out var page, out var error), error);
        return page!;
    }

    private static GradingResult Result(NormalizedRect rect, bool showScore = true) =>
        new(GradingVerdict.Correct, "42", "42", "42", 0.99d, null, "ai", DateTimeOffset.UtcNow,
            rect, 5d, ShowScore: showScore);

    // ----------------------------- 第 5 种模式：两页一有一无 -----------------------------

    [Fact]
    public void NewEnumMembers_AreAppendedWithoutRenumbering()
    {
        Assert.Equal(0, (int)HomeworkExportMode.RenameArchive);
        Assert.Equal(1, (int)HomeworkExportMode.MergePdf);
        Assert.Equal(2, (int)HomeworkExportMode.ArchiveWithIndex);
        Assert.Equal(3, (int)HomeworkExportMode.CopyToFolders);
        Assert.Equal(4, (int)HomeworkExportMode.GradedArchive);

        Assert.Equal(0, (int)HomeworkExportEntryKind.ImageCopy);
        Assert.Equal(1, (int)HomeworkExportEntryKind.PdfPageExtract);
        Assert.Equal(2, (int)HomeworkExportEntryKind.MergedPdf);
        Assert.Equal(3, (int)HomeworkExportEntryKind.FolderCopy);
        Assert.Equal(4, (int)HomeworkExportEntryKind.GradedPage);
    }

    [Fact]
    public void GradedArchive_TwoPages_OneGradedOneNot_WritesTwoFilesAndWarnsOnce()
    {
        using var f = new HomeworkExportFixture();
        var (batch, student) = BatchWithOneStudent();
        var gradedPage = Add(batch, f.Png1, HomeworkPageKind.Image, 1);
        var ungradedPage = Add(batch, f.Png2, HomeworkPageKind.Image, 1);
        batch.Match(gradedPage.Id, student.Id);
        batch.Match(ungradedPage.Id, student.Id);
        batch.SetGrading(gradedPage.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(new NormalizedRect(0.1d, 0.2d, 0.3d, 0.3d)),
        });

        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.GradedArchive);
        var plan = HomeworkExportPlanner.Build(batch, options, new RealProbe());

        Assert.Empty(plan.Conflicts);
        Assert.Equal(2, plan.Entries.Count);
        Assert.All(plan.Entries, entry => Assert.Equal(HomeworkExportEntryKind.GradedPage, entry.Kind));
        Assert.All(plan.Entries, entry => Assert.EndsWith(".png", entry.TargetPath, StringComparison.Ordinal));
        Assert.Equal(Path.Combine(f.OutputDir, "八年级1班", "八年级1班_01_苏晚晴_第1页.png"),
            plan.Entries[0].TargetPath);
        Assert.Equal(Path.Combine(f.OutputDir, "八年级1班", "八年级1班_01_苏晚晴_第2页.png"),
            plan.Entries[1].TargetPath);
        Assert.Equal("有 1 页没有批改结果，将按原样导出。", Assert.Single(plan.Warnings));

        var result = HomeworkExporter.Execute(batch, options, plan);
        Assert.Equal(2, result.FilesWritten);

        var gradedTarget = plan.Entries[0].TargetPath;
        var ungradedTarget = plan.Entries[1].TargetPath;
        Assert.True(File.Exists(gradedTarget));
        Assert.True(File.Exists(ungradedTarget));

        // 未批改的图片页逐字节原样复制，不解码、不重编码。
        Assert.Equal(Sha256(f.Png2), Sha256(ungradedTarget));

        // 已批改的图片页：使用统一锚点在页内画出清晰对勾。
        using var bitmap = SKBitmap.Decode(gradedTarget);
        Assert.NotNull(bitmap);
        Assert.Equal(120, bitmap!.Width);
        Assert.Equal(80, bitmap.Height);
        var (cx, cy, r) = GradingMarkRenderer.ResolveAnchor(
            new NormalizedRect(0.1d, 0.2d, 0.3d, 0.3d).ToPixelRect(120, 80), null, 120, 80);
        Assert.True(HasColorNear(bitmap, cx, cy, r + 6, GradingMarkRenderer.CorrectColor));
    }

    private static bool HasColorNear(SKBitmap bitmap, int cx, int cy, int span, SKColor expected)
    {
        for (var x = Math.Max(0, cx - span); x <= Math.Min(bitmap.Width - 1, cx + span); x++)
        for (var y = Math.Max(0, cy - span); y <= Math.Min(bitmap.Height - 1, cy + span); y++)
            if (bitmap.GetPixel(x, y) == expected)
                return true;
        return false;
    }

    // ----------------------------- PDF 页两条分支 -----------------------------

    [Fact]
    public void GradedArchive_GradedPdfPage_RendersPngFromDecodedPage()
    {
        using var f = new HomeworkExportFixture();
        var (batch, student) = BatchWithOneStudent();
        var page = Add(batch, f.Pdf, HomeworkPageKind.PdfPage, 1);
        batch.Match(page.Id, student.Id);
        var rect = new NormalizedRect(0.1d, 0.1d, 0.2d, 0.2d);
        batch.SetGrading(page.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(rect, showScore: false),
        });

        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.GradedArchive);
        var plan = HomeworkExportPlanner.Build(batch, options, new RealProbe());
        Assert.Empty(plan.Conflicts);
        Assert.Empty(plan.Warnings);
        HomeworkExporter.Execute(batch, options, plan);

        var target = Path.Combine(f.OutputDir, "八年级1班", "八年级1班_01_苏晚晴_第1页.png");
        using var bitmap = SKBitmap.Decode(target);
        Assert.NotNull(bitmap);
        // A4 在 200 DPI 下约 1654×2339，长边未超过 4000。
        Assert.True(bitmap!.Width > 1000);
        Assert.True(bitmap.Height > bitmap.Width);

        var box = rect.ToPixelRect(bitmap.Width, bitmap.Height);
        var (cx, cy, r) = GradingMarkRenderer.ResolveAnchor(box, null, bitmap.Width, bitmap.Height);
        Assert.True(HasColorNear(bitmap, cx, cy, r + 6, GradingMarkRenderer.CorrectColor));
    }

    [Fact]
    public void GradedArchive_WithAnswerRect_DrawsPenStrokeOnAnswer()
    {
        using var f = new HomeworkExportFixture();
        var (batch, student) = BatchWithOneStudent();
        var png = Path.Combine(f.Root, "answer_rect.png");
        using (var src = new SKBitmap(800, 600))
        using (var canvas = new SKCanvas(src))
        using (var fs = File.Create(png))
        {
            canvas.Clear(SKColors.White);
            Assert.True(src.Encode(fs, SKEncodedImageFormat.Png, 100));
        }
        Assert.True(batch.TryAddPage(png, HomeworkPageKind.Image, 1, "g-ans", 800, 600,
            out var page, out var error), error);
        batch.Match(page!.Id, student.Id);
        var questionRect = new NormalizedRect(0.08, 0.1, 0.8, 0.3);
        var answerRect = new NormalizedRect(0.18, 0.25, 0.16, 0.08);
        batch.SetGrading(page.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(questionRect, showScore: false) with { AnswerRect = answerRect },
        });

        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.GradedArchive);
        var plan = HomeworkExportPlanner.Build(batch, options, new RealProbe());
        HomeworkExporter.Execute(batch, options, plan);

        using var bitmap = SKBitmap.Decode(Assert.Single(plan.Entries).TargetPath);
        Assert.NotNull(bitmap);
        var ansBox = answerRect.ToPixelRect(bitmap!.Width, bitmap.Height);
        var (cx, cy, r) = GradingMarkRenderer.ResolveAnchor(questionRect.ToPixelRect(800, 600), ansBox, 800, 600);
        Assert.InRange(cx, ansBox.Left, ansBox.Right + 4);
        Assert.True(HasColorNear(bitmap, cx, cy, r + 6, GradingMarkRenderer.CorrectColor));
    }

    [Fact]
    public void GradedArchive_UngradedPdfPage_ExtractsSinglePageLikeRenameArchive()
    {
        using var f = new HomeworkExportFixture();
        var (batch, student) = BatchWithOneStudent();
        var page = Add(batch, f.Pdf, HomeworkPageKind.PdfPage, 2);
        batch.Match(page.Id, student.Id);

        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.GradedArchive);
        var plan = HomeworkExportPlanner.Build(batch, options, new RealProbe());
        Assert.Empty(plan.Conflicts);
        Assert.Equal("有 1 页没有批改结果，将按原样导出。", Assert.Single(plan.Warnings));
        HomeworkExporter.Execute(batch, options, plan);

        var target = Path.Combine(f.OutputDir, "八年级1班", "八年级1班_01_苏晚晴_第1页.png");
        using var extracted = PdfReader.Open(target, PdfDocumentOpenMode.Import);
        Assert.Single(extracted.Pages);
        Assert.Equal(595d, extracted.Pages[0].Width.Point, 0);
        Assert.Equal(842d, extracted.Pages[0].Height.Point, 0);
    }

    // ----------------------------- 既有四种模式的基线 -----------------------------

    [Fact]
    public void ExistingFourModes_MatchCapturedBaseline()
    {
        using var f = new HomeworkExportFixture();
        var modes = new[]
        {
            HomeworkExportMode.RenameArchive,
            HomeworkExportMode.MergePdf,
            HomeworkExportMode.ArchiveWithIndex,
            HomeworkExportMode.CopyToFolders,
        };

        foreach (var mode in modes)
        {
            var outputDir = Path.Combine(f.Root, "baseline-" + mode);
            var options = new HomeworkExportOptions(outputDir, mode);
            var plan = HomeworkExportPlanner.Build(f.Batch, options, new RealProbe());
            Assert.Empty(plan.Conflicts);
            HomeworkExporter.Execute(f.Batch, options, plan);

            var actual = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var file in Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories))
            {
                var relative = NormalizeRelative(Path.GetRelativePath(outputDir, file));
                var ext = Path.GetExtension(file).ToLowerInvariant();
                actual[relative] = ext is ".pdf" or ".xlsx"
                    ? CanonicalHash(file, outputDir)
                    : Sha256(file);
            }

            var expected = BaselineHashes(f, mode);
            Assert.Equal(expected.Keys.OrderBy(k => k, StringComparer.Ordinal), actual.Keys);
            foreach (var (relative, hash) in expected)
                Assert.Equal(hash, actual[relative]);
        }
    }
}
