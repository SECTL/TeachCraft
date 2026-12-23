using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;
using TeachCraft.Core.Tools;
using TeachCraft.IO;

namespace PaperCraft.Core;

/// <summary>
/// 一键导出全部排版产物（PDF / Word / 教师答案解析卷 / 配套答题卡 / 2合1或小册子）
/// 并无缝生成「辑册 · 布置作业」配置，使组卷与批改形成完整闭环。
/// </summary>
public static class PaperCraftExportService
{
    /// <summary>
    /// 把勾选的成品一次性导出到 <paramref name="outputDirectory"/>。
    /// <para>
    /// 输出走本机输出事务：全部成品先写进输出文件夹同级的暂存区，任何一件失败都整批回滚——
    /// 目标文件夹里不会留下「考卷出来了、答题卡没出来」的半套成品，文件夹里原有的其它文件也不会被动。
    /// <paramref name="transactionOptions"/> 仅供测试与故障演练注入文件系统 / 事务日志目录。
    /// </para>
    /// </summary>
    public static PaperCraftExportResult ExportAll(
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        string outputDirectory,
        string? filePrefix = null,
        OutputTransactionOptions? transactionOptions = null)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new PaperCraftException("请先选择导出输出文件夹。");

        var outDir = Path.GetFullPath(outputDirectory);

        var rawTitle = string.IsNullOrWhiteSpace(filePrefix)
            ? (string.IsNullOrWhiteSpace(settings.EffectiveHeader.MainTitle) ? paper.MainTitle : settings.EffectiveHeader.MainTitle)
            : filePrefix!;
        var safeBase = SanitizeFileName(rawTitle);

        var separateTeacher = settings.AnswerMode == AnswerOutputMode.SeparateStudentAndTeacher;

        var studentPdfName = settings.ExportPdf ? $"{safeBase}-考卷.pdf" : null;
        var teacherPdfName = settings.ExportPdf && separateTeacher ? $"{safeBase}-教师答案解析.pdf" : null;
        var studentDocxName = settings.ExportDocx ? $"{safeBase}-考卷.docx" : null;
        var teacherDocxName = settings.ExportDocx && separateTeacher ? $"{safeBase}-教师答案解析.docx" : null;
        var answerCardName = settings.GenerateAnswerCard ? $"{safeBase}-答题卡.pdf" : null;
        var postLayoutName = settings.PostLayout != PrintPostLayout.None && studentPdfName is not null
            ? $"{safeBase}-考卷-{(settings.PostLayout == PrintPostLayout.Booklet ? "小册子" : "2合1")}.pdf"
            : null;

        var planned = new[] { studentPdfName, teacherPdfName, studentDocxName, teacherDocxName, answerCardName, postLayoutName }
            .Where(name => name is not null)
            .Select(name => name!)
            .ToArray();

        if (planned.Length == 0)
        {
            // 一件成品都不勾：保持既有行为——建好文件夹、什么都不写。
            Directory.CreateDirectory(outDir);
            return new PaperCraftExportResult(null, null, null, null, null, null, []);
        }

        // 动笔之前先按最终路径过一遍来源保护：任何一件成品会覆盖导入的原始试卷，就在这里拒绝。
        var finalPaths = planned.ToDictionary(
            name => name,
            name => GuardNotSource(Path.Combine(outDir, name), paper.SourcePath));

        return AtomicExport.WriteDirectory(
            outDir,
            finalPaths.Values,
            AtomicExport.SourcesOf(paper),
            transaction =>
            {
                IReadOnlyList<GradingQuestion> answerCardBoxes = [];

                if (studentPdfName is not null)
                    ExamPaperPdfRenderer.WritePdf(
                        transaction.GetStagedPath(studentPdfName), paper, settings, teacherAnswerEdition: false);

                if (teacherPdfName is not null)
                    ExamPaperPdfRenderer.WritePdf(
                        transaction.GetStagedPath(teacherPdfName), paper, settings, teacherAnswerEdition: true);

                if (studentDocxName is not null)
                    ExamPaperDocxExporter.WriteDocx(
                        transaction.GetStagedPath(studentDocxName), paper, settings, teacherAnswerEdition: false);

                if (teacherDocxName is not null)
                    ExamPaperDocxExporter.WriteDocx(
                        transaction.GetStagedPath(teacherDocxName), paper, settings, teacherAnswerEdition: true);

                if (answerCardName is not null)
                    answerCardBoxes = ExamAnswerCardGenerator.WriteAnswerCardPdf(
                        transaction.GetStagedPath(answerCardName), paper, settings.EffectiveHeader, settings.AnswerCardStyle,
                        settings.PdfDpi, settings.PreventOrphanLastPage, settings.EffectiveZhixueCard);

                if (postLayoutName is not null)
                    WritePostLayout(transaction, studentPdfName!, postLayoutName, settings, transactionOptions);

                return new PaperCraftExportResult(
                    studentPdfName is null ? null : finalPaths[studentPdfName],
                    studentDocxName is null ? null : finalPaths[studentDocxName],
                    teacherPdfName is null ? null : finalPaths[teacherPdfName],
                    teacherDocxName is null ? null : finalPaths[teacherDocxName],
                    answerCardName is null ? null : finalPaths[answerCardName],
                    postLayoutName is null ? null : finalPaths[postLayoutName],
                    answerCardBoxes);
            },
            transactionOptions);
    }

    /// <summary>
    /// 印前拼版：读暂存区里的学生卷，产出同样进本次事务的暂存区。
    /// <para>
    /// 拼版工具自己也走输出事务，而事务层拒绝把目标落在别人的暂存区里（<c>.tc-txn-</c> 是保留前缀），
    /// 所以不能让它直接写进本次暂存区。先在系统临时目录里拼好，再整份搬进本次事务的暂存区：
    /// 两层暂存区互不嵌套，拼版工具的中间文件也不会跟着成品发布出去。
    /// </para>
    /// </summary>
    private static void WritePostLayout(
        OutputTransaction transaction,
        string studentPdfName,
        string postLayoutName,
        ExamTypesetSettings settings,
        OutputTransactionOptions? transactionOptions)
    {
        var mode = settings.PostLayout == PrintPostLayout.Booklet
            ? ExamPaperLayoutMode.Booklet
            : ExamPaperLayoutMode.TwoUp;

        var scratch = Path.Combine(Path.GetTempPath(), "TeachCraft", "PaperCraft", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var temporary = Path.Combine(scratch, postLayoutName);
            ExamPaperLayoutToolbox.Layout(
                transaction.GetStagedPath(studentPdfName),
                temporary,
                mode,
                settings.PostLayoutDpi,
                blankAtFrontInside: settings.BlankPlacement == PostLayoutBlankPlacement.FrontInside,
                transactionOptions: transactionOptions);

            using var source = File.OpenRead(temporary);
            transaction.WriteTemp(postLayoutName, source);
        }
        finally
        {
            try
            {
                if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
            }
            catch (IOException) { /* 临时目录删不掉不该盖掉真正的失败原因 */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 将当前试卷及标准答案/解析直接转为「辑册 · 布置作业」模板并写入共享模板目录；
    /// 若同时启用了配套答题卡，则直接预填答题卡模式下每道题的归一化作答框与完整原卷题干。
    /// </summary>
    public static GradingTemplate SyncToHomeworkAssignment(
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        IGradingTemplateStore templateStore,
        bool useAnswerCardMode = true)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(templateStore);

        if (paper.Questions.Count == 0)
            throw new PaperCraftException("当前还没有可用试题，无法同步到「辑册 · 布置作业」。");

        IReadOnlyList<GradingQuestion> boxes;
        GradingWorkMode workMode;
        var cardPageW = ExamAnswerCardGenerator.CardPixelWidth;
        var cardPageH = ExamAnswerCardGenerator.CardPixelHeight;
        var omrNote = string.Empty;
        if (useAnswerCardMode)
        {
            if (settings.AnswerCardStyle == ExamAnswerCardStyle.Zhixuewang)
            {
                var zx = ZhixueAnswerCardRenderer.RenderWithMetadata(paper, settings.EffectiveHeader, settings.EffectiveZhixueCard);
                foreach (var p in zx.Pages) p.Dispose();
                boxes = zx.QuestionBoxes;
                cardPageW = zx.LogicalWidth;
                cardPageH = zx.LogicalHeight;
                if (settings.EffectiveZhixueCard.SyncExamIdGridToHomework && zx.ExamIdFillInRect is { } rect)
                {
                    omrNote = $" 准考证号填涂区({settings.EffectiveZhixueCard.ExamIdDigits}位):[{rect.X:F4},{rect.Y:F4},{rect.Width:F4},{rect.Height:F4}]";
                }
            }
            else
            {
                var (cardPages, cardBoxes) = ExamAnswerCardGenerator.RenderAnswerCard(
                    paper, settings.EffectiveHeader, settings.AnswerCardStyle,
                    preventOrphanLastPage: settings.PreventOrphanLastPage);
                foreach (var p in cardPages) p.Dispose();
                boxes = cardBoxes;
            }
            workMode = GradingWorkMode.AnswerCard;
        }
        else
        {
            boxes = BuildUniformColumnBoxes(paper.Questions);
            workMode = GradingWorkMode.Paper;
        }

        if (boxes.Count == 0)
            boxes = BuildUniformColumnBoxes(paper.Questions);

        var hasAnyAnswer = boxes.Any(q => !string.IsNullOrWhiteSpace(q.Answer));
        var source = hasAnyAnswer ? GradingAnswerSource.TeacherAnswerSheet : GradingAnswerSource.AiSolved;
        var title = string.IsNullOrWhiteSpace(settings.EffectiveHeader.MainTitle)
            ? paper.MainTitle
            : settings.EffectiveHeader.MainTitle;
        var summary = $"来自成卷组排《{title}》，共 {boxes.Count} 题，满分 {boxes.Sum(b => b.Score):0.##} 分。{settings.EffectiveHeader.Subtitle}{omrNote}";

        var templateId = Guid.NewGuid();
        IReadOnlyList<string> savedRefPages = [];
        if (useAnswerCardMode)
            savedRefPages = TryRenderAndSaveReferencePages(paper, settings, templateStore, templateId);

        var template = new GradingTemplate(
            templateId,
            title.Trim(),
            cardPageW,
            cardPageH,
            source,
            GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Points,
            boxes,
            workMode,
            PaperContext: summary,
            ReferencePaperName: paper.SourcePath is null ? $"{title}.docx" : Path.GetFileName(paper.SourcePath),
            ReferencePaperPages: savedRefPages.Count > 0 ? savedRefPages : null)
            .Normalize(requireAnswers: hasAnyAnswer);

        templateStore.Save(template);
        if (!string.IsNullOrEmpty(templateStore.LastError))
            throw new PaperCraftException(templateStore.LastError);

        return template;
    }

    private static IReadOnlyList<string> TryRenderAndSaveReferencePages(
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        IGradingTemplateStore templateStore,
        Guid templateId)
    {
        try
        {
            var pages = ExamPaperPdfRenderer.RenderPages(paper, settings, teacherAnswerEdition: false, dpi: 150f);
            try
            {
                if (pages.Count == 0) return [];
                var maxCount = Math.Min(pages.Count, GradingReferencePaperImporter.MaxPagesPerImport);
                var jpegs = new List<byte[]>(maxCount);
                for (var i = 0; i < maxCount; i++)
                {
                    var bmp = pages[i];
                    var encoded = EncodeReferencePageJpeg(bmp);
                    if (encoded is { Length: > 0 })
                        jpegs.Add(encoded);
                }
                return jpegs.Count == 0 ? [] : templateStore.SaveReferencePages(templateId, jpegs);
            }
            finally
            {
                foreach (var p in pages) p.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            return [];
        }
    }

    private static byte[]? EncodeReferencePageJpeg(SKBitmap bitmap)
    {
        var maxEdge = Math.Max(bitmap.Width, bitmap.Height);
        if (maxEdge <= GradingReferencePaperImporter.PageMaxEdge)
        {
            using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
            return data?.ToArray();
        }

        var scale = GradingReferencePaperImporter.PageMaxEdge / (double)maxEdge;
        var w = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
        var h = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
        using var resized = bitmap.Resize(new SKImageInfo(w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        if (resized is null) return null;
        using var scaledData = resized.Encode(SKEncodedImageFormat.Jpeg, 90);
        return scaledData?.ToArray();
    }

    private static IReadOnlyList<GradingQuestion> BuildUniformColumnBoxes(IReadOnlyList<ParsedExamQuestion> questions)
    {
        var count = Math.Max(1, questions.Count);
        var stepH = Math.Min(0.16d, 0.82d / count);
        var list = new List<GradingQuestion>(questions.Count);
        for (var i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            var rect = new NormalizedRect(0.06d, 0.08d + i * stepH, 0.88d, Math.Max(0.06d, stepH * 0.85d)).Clamp();
            var label = string.IsNullOrWhiteSpace(q.OptionsText) ? q.Stem : $"{q.Stem}\n{q.OptionsText}";
            var isEnglishEssay = ExamQuestionFormatHelper.IsEnglishEssayQuestion(q);
            var isEssay = isEnglishEssay || ExamQuestionFormatHelper.IsEssayQuestion(q);
            var score = q.Score > 0 ? q.Score : (isEssay ? (isEnglishEssay ? 15d : 50d) : 3d);
            EssayGradingConfig? essayConfig = isEssay
                ? new EssayGradingConfig(
                    Subject: isEnglishEssay ? EssaySubject.English : EssaySubject.Chinese,
                    TotalScore: score,
                    Requirements: string.IsNullOrWhiteSpace(label) ? null : label.Trim())
                : null;
            list.Add(new GradingQuestion(
                q.Id,
                label,
                rect,
                string.IsNullOrWhiteSpace(q.Answer) ? null : q.Answer.Trim(),
                score,
                string.IsNullOrWhiteSpace(q.Explanation) ? null : q.Explanation.Trim(),
                IsEssay: isEssay ? true : null,
                EssayConfig: essayConfig));
        }
        return list;
    }

    private static string GuardNotSource(string candidate, string? sourcePath)
    {
        if (!string.IsNullOrWhiteSpace(sourcePath) &&
            string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase))
        {
            throw new PaperCraftException("导出路径不能覆盖导入的原始试卷文件，请选择其他输出文件夹。");
        }
        return candidate;
    }

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "知微成卷" : cleaned;
    }
}
