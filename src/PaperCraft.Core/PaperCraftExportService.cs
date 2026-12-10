using Homework.Core.Grading;
using Homework.Core.Recognition;
using TeachCraft.Core.Tools;

namespace PaperCraft.Core;

/// <summary>
/// 一键导出全部排版产物（PDF / Word / 教师答案解析卷 / 配套答题卡 / 2合1或小册子）
/// 并无缝生成「辑册 · 布置作业」配置，使组卷与批改形成完整闭环。
/// </summary>
public static class PaperCraftExportService
{
    public static PaperCraftExportResult ExportAll(
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        string outputDirectory,
        string? filePrefix = null)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new PaperCraftException("请先选择导出输出文件夹。");

        var outDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outDir);

        var rawTitle = string.IsNullOrWhiteSpace(filePrefix)
            ? (string.IsNullOrWhiteSpace(settings.EffectiveHeader.MainTitle) ? paper.MainTitle : settings.EffectiveHeader.MainTitle)
            : filePrefix!;
        var safeBase = SanitizeFileName(rawTitle);

        string? studentPdf = null;
        string? studentDocx = null;
        string? teacherPdf = null;
        string? teacherDocx = null;
        string? answerCardPdf = null;
        string? postLayoutPdf = null;
        IReadOnlyList<GradingQuestion> answerCardBoxes = [];

        if (settings.ExportPdf)
        {
            studentPdf = GuardNotSource(Path.Combine(outDir, $"{safeBase}-考卷.pdf"), paper.SourcePath);
            ExamPaperPdfRenderer.SavePdf(studentPdf, paper, settings, teacherAnswerEdition: false);

            if (settings.AnswerMode == AnswerOutputMode.SeparateStudentAndTeacher)
            {
                teacherPdf = GuardNotSource(Path.Combine(outDir, $"{safeBase}-教师答案解析.pdf"), paper.SourcePath);
                ExamPaperPdfRenderer.SavePdf(teacherPdf, paper, settings, teacherAnswerEdition: true);
            }
        }

        if (settings.ExportDocx)
        {
            studentDocx = GuardNotSource(Path.Combine(outDir, $"{safeBase}-考卷.docx"), paper.SourcePath);
            ExamPaperDocxExporter.SaveDocx(studentDocx, paper, settings, teacherAnswerEdition: false);

            if (settings.AnswerMode == AnswerOutputMode.SeparateStudentAndTeacher)
            {
                teacherDocx = GuardNotSource(Path.Combine(outDir, $"{safeBase}-教师答案解析.docx"), paper.SourcePath);
                ExamPaperDocxExporter.SaveDocx(teacherDocx, paper, settings, teacherAnswerEdition: true);
            }
        }

        if (settings.GenerateAnswerCard)
        {
            answerCardPdf = GuardNotSource(Path.Combine(outDir, $"{safeBase}-答题卡.pdf"), paper.SourcePath);
            answerCardBoxes = ExamAnswerCardGenerator.SaveAnswerCardPdf(
                answerCardPdf, paper, settings.EffectiveHeader, settings.AnswerCardStyle,
                settings.PdfDpi, settings.PreventOrphanLastPage, settings.EffectiveZhixueCard);
        }

        if (settings.PostLayout != PrintPostLayout.None && studentPdf is not null)
        {
            var suffix = settings.PostLayout == PrintPostLayout.Booklet ? "小册子" : "2合1";
            postLayoutPdf = GuardNotSource(Path.Combine(outDir, $"{safeBase}-考卷-{suffix}.pdf"), paper.SourcePath);
            var mode = settings.PostLayout == PrintPostLayout.Booklet
                ? ExamPaperLayoutMode.Booklet
                : ExamPaperLayoutMode.TwoUp;
            ExamPaperLayoutToolbox.Layout(
                studentPdf, postLayoutPdf, mode, settings.PostLayoutDpi,
                blankAtFrontInside: settings.BlankPlacement == PostLayoutBlankPlacement.FrontInside);
        }

        return new PaperCraftExportResult(
            studentPdf, studentDocx, teacherPdf, teacherDocx, answerCardPdf, postLayoutPdf, answerCardBoxes);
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

        var template = new GradingTemplate(
            Guid.NewGuid(),
            title.Trim(),
            cardPageW,
            cardPageH,
            source,
            GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Points,
            boxes,
            workMode,
            PaperContext: summary,
            ReferencePaperName: paper.SourcePath is null ? $"{title}.docx" : Path.GetFileName(paper.SourcePath))
            .Normalize(requireAnswers: hasAnyAnswer);

        templateStore.Save(template);
        if (!string.IsNullOrEmpty(templateStore.LastError))
            throw new PaperCraftException(templateStore.LastError);

        return template;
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
            list.Add(new GradingQuestion(
                q.Id,
                label,
                rect,
                string.IsNullOrWhiteSpace(q.Answer) ? null : q.Answer.Trim(),
                q.Score > 0 ? q.Score : 3d,
                string.IsNullOrWhiteSpace(q.Explanation) ? null : q.Explanation.Trim()));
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
