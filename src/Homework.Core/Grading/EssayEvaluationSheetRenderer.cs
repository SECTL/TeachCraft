using System.Globalization;
using System.Text;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>生成单生作文评价页所需的上下文信息。</summary>
public sealed record EssaySheetContext(
    string StudentName,
    string? StudentNumber,
    string? ClassName,
    string AssignmentTitle,
    string QuestionId,
    EssayEvaluationReport Report,
    string? TeacherNote = null,
    DateTimeOffset? GradedAt = null);

/// <summary>单生作文评价页的纯排版测算与渲染结果；调用方负责释放 <see cref="Pages"/>。</summary>
public sealed record EssaySheetRenderResult(
    IReadOnlyList<SKBitmap> Pages,
    PaperPhysicalSize TargetPaper,
    bool ExceedsSinglePage,
    bool IsBackPrintOverflow,
    double EffectiveBodyFontPt,
    IReadOnlyList<string> SuggestedTrimHints) : IDisposable
{
    public void Dispose()
    {
        foreach (var page in Pages)
            page.Dispose();
    }
}

/// <summary>单生作文评价页纯测量摘要（不分配大位图，用于弹窗里对全班学生做毫秒级超页扫描）。</summary>
public sealed record EssaySheetMeasureSummary(
    int PageCount,
    PaperPhysicalSize TargetPaper,
    bool ExceedsSinglePage,
    bool IsBackPrintOverflow,
    double EffectiveBodyFontPt,
    IReadOnlyList<string> SuggestedTrimHints);

/// <summary>
/// 作文评价页自适应排版与渲染引擎（参考图 5 原卷背面留痕 &amp; 图 6 空白纸打印评价）：
/// - 读取目标试卷实际物理毫米尺寸与像素分辨率，宽版（≥242mm，如 A3/8K/B4）双栏流式排版，窄版（A4/16K/B5）单栏流畅排版；
/// - 两级自适应拟合：轻微超页时在可读字号底线（8.2pt）内自动紧凑适配；
/// - 绝不截断丢字：若在可读底线下仍超出 1 页，完整拆为 1..N 页并精确报告超页状态与可执行精简建议。
/// </summary>
public static class EssayEvaluationSheetRenderer
{
    private const double MarginMm = 11.0d;
    private const double ColumnGutterMm = 6.5d;
    private const double TwoColumnMinWidthMm = 242.0d;
    private const double MinReadableBodyPt = 8.2d;
    private const double StandardBodyPt = 9.5d;
    private const double CompactBodyPt = 8.8d;

    // 纸墨语义色板（纯白印刷底 + 清晰高对比度文字与分类徽标）
    private static readonly SKColor InkColor = new(28, 28, 26);
    private static readonly SKColor InkSoftColor = new(74, 72, 66);
    private static readonly SKColor MutedColor = new(118, 114, 105);
    private static readonly SKColor HairlineColor = new(218, 214, 204);
    private static readonly SKColor CardBorderColor = new(226, 222, 212);
    private static readonly SKColor CardBgColor = new(251, 250, 246);
    private static readonly SKColor ScoreRedColor = new(196, 56, 46);
    private static readonly SKColor StarFilledColor = new(217, 119, 87);
    private static readonly SKColor StarEmptyColor = new(220, 216, 206);

    private static readonly SKColor SectionBarColor = new(56, 128, 86);
    private static readonly SKColor StrengthBg = new(236, 246, 238);
    private static readonly SKColor StrengthFg = new(44, 108, 66);
    private static readonly SKColor AdviceBg = new(253, 243, 232);
    private static readonly SKColor AdviceFg = new(176, 86, 36);
    private static readonly SKColor GoodSentBg = new(235, 245, 250);
    private static readonly SKColor GoodSentFg = new(34, 104, 148);
    private static readonly SKColor UpgradeBg = new(252, 242, 232);
    private static readonly SKColor UpgradeFg = new(184, 92, 34);
    private static readonly SKColor FixBg = new(253, 238, 236);
    private static readonly SKColor FixFg = new(186, 48, 42);
    private static readonly SKColor WordBg = new(251, 236, 240);
    private static readonly SKColor WordFg = new(166, 42, 72);

    /// <summary>纯测量：不渲染像素位图，毫秒级计算页数、有效字号与超页精简建议。</summary>
    public static EssaySheetMeasureSummary Measure(
        EssaySheetContext context,
        EssayEvaluationTraceSettings settings,
        PaperPhysicalSize targetPaper)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(targetPaper);

        using var typeface = GradingMarkRenderer.ResolveCjkTypeface() ?? SKTypeface.Default;
        var plan = ComputeBestLayout(context, settings, targetPaper, typeface);
        var hints = plan.PageCount > 1
            ? ComputeTrimHints(context, settings, targetPaper, typeface)
            : Array.Empty<string>();

        return new EssaySheetMeasureSummary(
            PageCount: plan.PageCount,
            TargetPaper: targetPaper,
            ExceedsSinglePage: plan.PageCount > 1,
            IsBackPrintOverflow: settings.PrintMode == EssayPrintMode.OriginalPaperBack && plan.PageCount > 1,
            EffectiveBodyFontPt: plan.BodyFontPt,
            SuggestedTrimHints: hints);
    }

    /// <summary>完整渲染：返回 1..N 张纯白高分辨率评价页位图与完整适配诊断。</summary>
    public static EssaySheetRenderResult Render(
        EssaySheetContext context,
        EssayEvaluationTraceSettings settings,
        PaperPhysicalSize targetPaper,
        int? maxEdgeOverride = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(targetPaper);

        var renderPaper = ApplyMaxEdgeOverride(targetPaper, maxEdgeOverride);
        using var typeface = GradingMarkRenderer.ResolveCjkTypeface() ?? SKTypeface.Default;
        var plan = ComputeBestLayout(context, settings, renderPaper, typeface);
        var hints = plan.PageCount > 1
            ? ComputeTrimHints(context, settings, renderPaper, typeface)
            : Array.Empty<string>();

        var bitmaps = new List<SKBitmap>(plan.PageCount);
        try
        {
            for (var p = 0; p < plan.PageCount; p++)
            {
                var bmp = new SKBitmap(
                    new SKImageInfo(renderPaper.RenderWidthPx, renderPaper.RenderHeightPx, SKColorType.Bgra8888, SKAlphaType.Premul));
                using var canvas = new SKCanvas(bmp);
                canvas.Clear(SKColors.White);

                DrawHeader(canvas, context, settings, plan, p, plan.PageCount, typeface);
                DrawPageBlocks(canvas, plan, p, typeface);
                DrawFooter(canvas, context, settings, plan, p, plan.PageCount, typeface);

                bitmaps.Add(bmp);
            }
        }
        catch
        {
            foreach (var b in bitmaps) b.Dispose();
            throw;
        }

        return new EssaySheetRenderResult(
            Pages: bitmaps,
            TargetPaper: targetPaper,
            ExceedsSinglePage: plan.PageCount > 1,
            IsBackPrintOverflow: settings.PrintMode == EssayPrintMode.OriginalPaperBack && plan.PageCount > 1,
            EffectiveBodyFontPt: plan.BodyFontPt,
            SuggestedTrimHints: hints);
    }

    /// <summary>
    /// 渲染低墨量「背面留白占位页」（原卷背面留痕模式下，针对空白未作答/暂未批改/评阅失败的学生）：
    /// 保持全班双面打印 1:1 页位严格对齐，避免后续所有学生正反面错位。
    /// 若 <paramref name="headerText"/> 为空则返回纯白页。
    /// </summary>
    public static SKBitmap RenderBlankPlaceholder(
        PaperPhysicalSize targetPaper,
        string? headerText,
        string? detailText = null,
        int? maxEdgeOverride = null)
    {
        ArgumentNullException.ThrowIfNull(targetPaper);
        var renderPaper = ApplyMaxEdgeOverride(targetPaper, maxEdgeOverride);
        var bmp = new SKBitmap(new SKImageInfo(
            Math.Max(1, renderPaper.RenderWidthPx),
            Math.Max(1, renderPaper.RenderHeightPx),
            SKColorType.Bgra8888,
            SKAlphaType.Premul));

        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);

        if (string.IsNullOrWhiteSpace(headerText) && string.IsNullOrWhiteSpace(detailText))
            return bmp;

        using var typeface = GradingMarkRenderer.ResolveCjkTypeface() ?? SKTypeface.Default;
        var pxPerMm = (float)(renderPaper.RenderWidthPx / Math.Max(1d, renderPaper.WidthMm));
        var marginPx = (float)(MarginMm * pxPerMm);
        var titlePx = Math.Clamp(10.5f * pxPerMm / (72f / 25.4f), 14f, 44f);
        var subPx = titlePx * 0.85f;
        var y = marginPx + titlePx;

        if (!string.IsNullOrWhiteSpace(headerText))
        {
            using var titlePaint = new SKPaint
            {
                Color = InkSoftColor,
                IsAntialias = true,
            };
            using var titleFont = new SKFont(typeface, titlePx);
            canvas.DrawText(headerText.Trim(), marginPx, y, titleFont, titlePaint);
            y += titlePx * 1.45f;
        }

        if (!string.IsNullOrWhiteSpace(detailText))
        {
            using var detailPaint = new SKPaint
            {
                Color = MutedColor,
                IsAntialias = true,
            };
            using var detailFont = new SKFont(typeface, subPx);
            canvas.DrawText(detailText.Trim(), marginPx, y, detailFont, detailPaint);
        }

        return bmp;
    }

    private static PaperPhysicalSize ApplyMaxEdgeOverride(PaperPhysicalSize paper, int? maxEdgeOverride)
    {
        if (maxEdgeOverride is not int cap || cap < 400) return paper;
        var longest = Math.Max(paper.RenderWidthPx, paper.RenderHeightPx);
        if (longest <= cap) return paper;
        var scale = cap / (double)longest;
        return paper with
        {
            RenderWidthPx = Math.Max(320, (int)Math.Round(paper.RenderWidthPx * scale)),
            RenderHeightPx = Math.Max(320, (int)Math.Round(paper.RenderHeightPx * scale)),
        };
    }

    private sealed record LayoutMetrics(
        float PageW,
        float PageH,
        float PxPerMm,
        float MarginPx,
        float GutterPx,
        int ColumnCount,
        float ColumnWidth,
        float FirstPageHeaderH,
        float ContPageHeaderH,
        float FooterH,
        float BodyFontPx,
        float SmallFontPx,
        float SubHeadingFontPx,
        float SectionFontPx,
        float LineHeight,
        float SmallLineHeight,
        float BlockGap);

    private sealed record PlacedBlock(
        int PageIndex,
        int ColumnIndex,
        float Y,
        float Height,
        FlowBlock Block);

    private sealed record ComputedLayout(
        LayoutMetrics Metrics,
        double BodyFontPt,
        IReadOnlyList<PlacedBlock> Placements,
        int PageCount);

    private abstract record FlowBlock(float Height);
    private sealed record SectionHeaderBlock(string Title, float Height) : FlowBlock(Height);
    private sealed record ScoreSummaryBlock(
        EssayEvaluationReport Report,
        EssayEvaluationTraceSettings Settings,
        float Height) : FlowBlock(Height);
    private sealed record SubSectionTitleBlock(string Title, SKColor DotColor, float Height) : FlowBlock(Height);
    private sealed record ParagraphBlock(IReadOnlyList<string> Lines, bool IsSmall, SKColor Color, float IndentPx, float Height) : FlowBlock(Height);
    private sealed record TaggedPointBlock(string Tag, SKColor Bg, SKColor Fg, IReadOnlyList<string> Lines, float TagWidthPx, float Height) : FlowBlock(Height);
    private sealed record MarginNoteBlock(
        string CategoryLabel,
        SKColor Bg,
        SKColor Fg,
        IReadOnlyList<string> OriginalLines,
        IReadOnlyList<string> RevisedLines,
        IReadOnlyList<string> CommentLines,
        float Height) : FlowBlock(Height);
    private sealed record WordCorrectionBlock(
        string Original,
        string Correction,
        IReadOnlyList<string> NoteLines,
        float Height) : FlowBlock(Height);
    private sealed record CalloutCardBlock(
        string Title,
        IReadOnlyList<string> Lines,
        bool DashedBorder,
        float Height) : FlowBlock(Height);

    private static ComputedLayout ComputeBestLayout(
        EssaySheetContext context,
        EssayEvaluationTraceSettings settings,
        PaperPhysicalSize paper,
        SKTypeface typeface)
    {
        var basePt = settings.Density == EssayLayoutDensity.Compact ? CompactBodyPt : StandardBodyPt;
        var initial = BuildLayoutAtPt(context, settings, paper, basePt, lineHeightMult: settings.Density == EssayLayoutDensity.Compact ? 1.32f : 1.38f, typeface);
        if (initial.PageCount <= 1)
            return initial;

        // 仅当希望单页适配（尤其原卷背面或紧凑模式）时尝试可读底线内的温和微调。
        double[] candidatePts = settings.Density == EssayLayoutDensity.Compact
            ? [8.5d, MinReadableBodyPt]
            : [9.0d, 8.6d, MinReadableBodyPt];

        foreach (var pt in candidatePts)
        {
            if (pt >= basePt) continue;
            var attempt = BuildLayoutAtPt(context, settings, paper, pt, lineHeightMult: 1.29f, typeface);
            if (attempt.PageCount <= 1)
                return attempt;
        }

        // 在可读底线内仍无法单页装下：绝不强缩到看不清，也绝不截断，保留最初舒适字号完整分页输出。
        return initial;
    }

    private static IReadOnlyList<string> ComputeTrimHints(
        EssaySheetContext context,
        EssayEvaluationTraceSettings settings,
        PaperPhysicalSize paper,
        SKTypeface typeface)
    {
        var hints = new List<string>();
        if (settings.ShowPolishedEssay && !string.IsNullOrWhiteSpace(context.Report.PolishedEssay))
        {
            var withoutPolish = ComputeBestLayout(context, settings with { ShowPolishedEssay = false }, paper, typeface);
            hints.Add(withoutPolish.PageCount <= 1
                ? "取消勾选「全文润色」即可完整缩回 1 页。"
                : "取消勾选「全文润色」可大幅减少篇幅。");
        }
        if (settings.Density != EssayLayoutDensity.Compact)
        {
            var compact = ComputeBestLayout(context, settings with { Density = EssayLayoutDensity.Compact }, paper, typeface);
            if (compact.PageCount <= 1)
                hints.Add("切换为「紧凑省页」排版即可缩回 1 页。");
        }
        if (settings.ShowUpgradeSuggestions && context.Report.UpgradeSuggestions is { Count: > 0 })
        {
            var noUpgrade = ComputeBestLayout(context, settings with { ShowUpgradeSuggestions = false }, paper, typeface);
            if (noUpgrade.PageCount <= 1)
                hints.Add("取消勾选「提升建议」可缩回 1 页。");
        }
        if (settings.PrintMode == EssayPrintMode.OriginalPaperBack)
            hints.Add("或切换为「空白纸打印评价」以多页完整输出，不损失任何评语。");

        return hints.Distinct(StringComparer.Ordinal).Take(3).ToArray();
    }

    private static ComputedLayout BuildLayoutAtPt(
        EssaySheetContext context,
        EssayEvaluationTraceSettings settings,
        PaperPhysicalSize paper,
        double bodyFontPt,
        float lineHeightMult,
        SKTypeface typeface)
    {
        var pageW = (float)paper.RenderWidthPx;
        var pageH = (float)paper.RenderHeightPx;
        var pxPerMm = (float)(paper.RenderWidthPx / paper.WidthMm);
        var pxPerPt = pxPerMm * (25.4f / 72f);

        var marginPx = (float)(MarginMm * pxPerMm);
        var gutterPx = (float)(ColumnGutterMm * pxPerMm);
        var colCount = paper.WidthMm >= TwoColumnMinWidthMm ? 2 : 1;
        var usableW = Math.Max(120f, pageW - marginPx * 2f);
        var colW = colCount == 2 ? (usableW - gutterPx) / 2f : usableW;

        var bodyFontPx = (float)(bodyFontPt * pxPerPt);
        var smallFontPx = bodyFontPx * 0.90f;
        var subHeadingPx = bodyFontPx * 1.06f;
        var sectionPx = bodyFontPx * 1.22f;
        var lineH = bodyFontPx * lineHeightMult;
        var smallLineH = smallFontPx * lineHeightMult;
        var blockGap = bodyFontPx * 0.52f;

        var firstHeaderH = Math.Max(bodyFontPx * 3.1f, 11.5f * pxPerMm);
        var contHeaderH = Math.Max(bodyFontPx * 2.1f, 7.5f * pxPerMm);
        var footerH = Math.Max(bodyFontPx * 1.7f, 5.5f * pxPerMm);

        var m = new LayoutMetrics(
            pageW, pageH, pxPerMm, marginPx, gutterPx, colCount, colW,
            firstHeaderH, contHeaderH, footerH,
            bodyFontPx, smallFontPx, subHeadingPx, sectionPx,
            lineH, smallLineH, blockGap);

        var blocks = BuildFlowBlocks(context, settings, m, typeface);
        var placements = PaginateBlocks(blocks, m, out var pageCount);
        return new ComputedLayout(m, bodyFontPt, placements, Math.Max(1, pageCount));
    }

    private static List<FlowBlock> BuildFlowBlocks(
        EssaySheetContext context,
        EssayEvaluationTraceSettings settings,
        LayoutMetrics m,
        SKTypeface typeface)
    {
        var blocks = new List<FlowBlock>();
        var report = context.Report;
        using var bodyFont = new SKFont(typeface, m.BodyFontPx);
        using var smallFont = new SKFont(typeface, m.SmallFontPx);
        using var boldSmallFont = new SKFont(typeface, m.SmallFontPx) { Embolden = true };

        var hasOverviewContent = settings.ShowDimensions
                                 || settings.ShowOverallComment && !string.IsNullOrWhiteSpace(report.OverallComment)
                                 || settings.ShowStrengths && report.Strengths is { Count: > 0 }
                                 || settings.ShowRevisionSuggestions && report.RevisionSuggestions is { Count: > 0 }
                                 || settings.ShowCustomRequirements && (!string.IsNullOrWhiteSpace(report.CustomRequirementFeedback) || !string.IsNullOrWhiteSpace(settings.CustomRequirementNote));

        blocks.Add(new SectionHeaderBlock("综合评价", m.SectionFontPx * 1.65f));
        blocks.Add(BuildScoreSummaryBlock(report, settings, m));

        if (settings.ShowOverallComment && !string.IsNullOrWhiteSpace(report.OverallComment))
        {
            blocks.Add(new SubSectionTitleBlock("总评", SectionBarColor, m.SubHeadingFontPx * 1.45f));
            foreach (var para in SplitParagraphs(report.OverallComment))
            {
                var lines = WrapText(para, bodyFont, m.ColumnWidth - m.BodyFontPx * 0.4f);
                blocks.Add(new ParagraphBlock(lines, IsSmall: false, InkColor, m.BodyFontPx * 0.4f, lines.Count * m.LineHeight + m.BlockGap * 0.4f));
            }
        }

        if (settings.ShowStrengths && report.Strengths is { Count: > 0 } strengths)
        {
            blocks.Add(new SubSectionTitleBlock("优点", StrengthFg, m.SubHeadingFontPx * 1.45f));
            foreach (var item in strengths)
            {
                var tag = string.IsNullOrWhiteSpace(item.Tag) ? "亮点" : item.Tag.Trim();
                var tagW = boldSmallFont.MeasureText(tag) + m.SmallFontPx * 1.1f;
                var textW = Math.Max(60f, m.ColumnWidth - m.BodyFontPx * 0.5f);
                var lines = WrapText($"【{tag}】{item.Detail.Trim()}", bodyFont, textW);
                var h = Math.Max(m.LineHeight * 1.15f, lines.Count * m.LineHeight + m.BlockGap * 0.5f);
                blocks.Add(new TaggedPointBlock(tag, StrengthBg, StrengthFg, lines, tagW, h));
            }
        }

        if (settings.ShowRevisionSuggestions && report.RevisionSuggestions is { Count: > 0 } suggestions)
        {
            blocks.Add(new SubSectionTitleBlock("修改建议", AdviceFg, m.SubHeadingFontPx * 1.45f));
            foreach (var item in suggestions)
            {
                var tag = string.IsNullOrWhiteSpace(item.Tag) ? "建议" : item.Tag.Trim();
                var tagW = boldSmallFont.MeasureText(tag) + m.SmallFontPx * 1.1f;
                var textW = Math.Max(60f, m.ColumnWidth - m.BodyFontPx * 0.5f);
                var lines = WrapText($"【{tag}】{item.Detail.Trim()}", bodyFont, textW);
                var h = Math.Max(m.LineHeight * 1.15f, lines.Count * m.LineHeight + m.BlockGap * 0.5f);
                blocks.Add(new TaggedPointBlock(tag, AdviceBg, AdviceFg, lines, tagW, h));
            }
        }

        if (settings.ShowCustomRequirements &&
            (!string.IsNullOrWhiteSpace(report.CustomRequirementFeedback) || !string.IsNullOrWhiteSpace(settings.CustomRequirementNote)))
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(settings.CustomRequirementNote))
                parts.Add($"要求：{settings.CustomRequirementNote.Trim()}");
            if (!string.IsNullOrWhiteSpace(report.CustomRequirementFeedback))
                parts.Add($"核对：{report.CustomRequirementFeedback.Trim()}");
            var cardTextW = Math.Max(60f, m.ColumnWidth - m.BodyFontPx * 1.8f);
            var lines = WrapText(string.Join("\n", parts), smallFont, cardTextW);
            var h = m.SubHeadingFontPx * 1.3f + lines.Count * m.SmallLineHeight + m.BodyFontPx * 1.1f;
            blocks.Add(new CalloutCardBlock("自定义要求核对", lines, DashedBorder: false, h));
        }

        var hasMarginals =
            (settings.ShowGoodSentences && report.GoodSentences is { Count: > 0 }) ||
            (settings.ShowUpgradeSuggestions && report.UpgradeSuggestions is { Count: > 0 }) ||
            (settings.ShowSentenceFixes && report.SentenceFixes is { Count: > 0 }) ||
            (settings.ShowWordCorrections && report.WordCorrections is { Count: > 0 });

        if (hasMarginals)
        {
            blocks.Add(new SectionHeaderBlock("旁批评点", m.SectionFontPx * 1.75f));

            if (settings.ShowGoodSentences && report.GoodSentences is { Count: > 0 } goodList)
            {
                foreach (var note in goodList)
                    blocks.Add(BuildMarginNoteBlock("佳句赏析", GoodSentBg, GoodSentFg, note, "精辟点评：", null, m, smallFont));
            }

            if (settings.ShowUpgradeSuggestions && report.UpgradeSuggestions is { Count: > 0 } upList)
            {
                foreach (var note in upList)
                    blocks.Add(BuildMarginNoteBlock("提升建议", UpgradeBg, UpgradeFg, note, "提升思路：", "参考升格：", m, smallFont));
            }

            if (settings.ShowSentenceFixes && report.SentenceFixes is { Count: > 0 } fixList)
            {
                foreach (var note in fixList)
                    blocks.Add(BuildMarginNoteBlock("病句修改", FixBg, FixFg, note, "精炼点评：", "修改方案：", m, smallFont));
            }

            if (settings.ShowWordCorrections && report.WordCorrections is { Count: > 0 } wordList)
            {
                blocks.Add(new SubSectionTitleBlock("字词纠错", WordFg, m.SubHeadingFontPx * 1.45f));
                var textW = Math.Max(60f, m.ColumnWidth - m.BodyFontPx * 1.2f);
                foreach (var wc in wordList)
                {
                    var noteLine = string.IsNullOrWhiteSpace(wc.Note)
                        ? $"{wc.Original} → {wc.Correction}"
                        : $"{wc.Original} → {wc.Correction}（{wc.Note}）";
                    var lines = WrapText(noteLine, smallFont, textW);
                    var h = lines.Count * m.SmallLineHeight + m.BlockGap * 0.55f;
                    blocks.Add(new WordCorrectionBlock(wc.Original, wc.Correction, lines, h));
                }
            }
        }

        if (settings.ShowPolishedEssay && !string.IsNullOrWhiteSpace(report.PolishedEssay))
        {
            blocks.Add(new SectionHeaderBlock("全文润色", m.SectionFontPx * 1.75f));
            if (!string.IsNullOrWhiteSpace(report.DetectedTitle))
            {
                var titleLines = WrapText(report.DetectedTitle.Trim(), bodyFont, m.ColumnWidth);
                blocks.Add(new ParagraphBlock(titleLines, IsSmall: false, InkColor, 0f, titleLines.Count * m.LineHeight + m.BlockGap * 0.3f));
            }

            foreach (var para in SplitParagraphs(report.PolishedEssay))
            {
                var indent = report.Subject == EssaySubject.Chinese ? m.BodyFontPx * 1.6f : 0f;
                var lines = WrapText(para, bodyFont, Math.Max(60f, m.ColumnWidth - indent * 0.35f));
                // 按段落拆为独立流块，保证长范文自然跨栏、跨页续排而不截断。
                blocks.Add(new ParagraphBlock(lines, IsSmall: false, InkColor, indent * 0.25f, lines.Count * m.LineHeight + m.BlockGap * 0.65f));
            }
        }

        if (settings.ShowTeacherNote && !string.IsNullOrWhiteSpace(context.TeacherNote))
        {
            var cardTextW = Math.Max(60f, m.ColumnWidth - m.BodyFontPx * 1.8f);
            var lines = WrapText(context.TeacherNote.Trim(), bodyFont, cardTextW);
            var h = m.SubHeadingFontPx * 1.35f + lines.Count * m.LineHeight + m.BodyFontPx * 1.2f;
            blocks.Add(new CalloutCardBlock("老师批注", lines, DashedBorder: true, h));
        }

        if (!hasOverviewContent && blocks.Count <= 2)
        {
            var note = WrapText("（已按所选项目精简输出，仅展示评分信息）", smallFont, m.ColumnWidth);
            blocks.Add(new ParagraphBlock(note, IsSmall: true, MutedColor, 0f, note.Count * m.SmallLineHeight));
        }

        return blocks;
    }

    private static ScoreSummaryBlock BuildScoreSummaryBlock(
        EssayEvaluationReport report,
        EssayEvaluationTraceSettings settings,
        LayoutMetrics m)
    {
        var hasDims = settings.ShowDimensions && report.Dimensions is { Count: > 0 };
        var dimRows = hasDims ? (m.ColumnWidth >= 230f * (m.PxPerMm / 4f) ? 1 : 2) : 0;
        var baseH = hasDims
            ? Math.Max(m.BodyFontPx * 4.5f, dimRows == 1 ? m.BodyFontPx * 4.8f : m.BodyFontPx * 6.4f)
            : m.BodyFontPx * 3.4f;
        return new ScoreSummaryBlock(report, settings, baseH);
    }

    private static MarginNoteBlock BuildMarginNoteBlock(
        string categoryLabel,
        SKColor bg,
        SKColor fg,
        EssayMarginNote note,
        string commentPrefix,
        string? revisedPrefix,
        LayoutMetrics m,
        SKFont smallFont)
    {
        var innerW = Math.Max(60f, m.ColumnWidth - m.BodyFontPx * 1.5f);
        var origLines = WrapText($"原句：{note.OriginalSentence}", smallFont, innerW);
        var revLines = !string.IsNullOrWhiteSpace(revisedPrefix) && !string.IsNullOrWhiteSpace(note.RevisedSentence)
            ? WrapText($"{revisedPrefix}{note.RevisedSentence}", smallFont, innerW)
            : Array.Empty<string>();
        var comLines = !string.IsNullOrWhiteSpace(note.Comment)
            ? WrapText($"{commentPrefix}{note.Comment}", smallFont, innerW)
            : Array.Empty<string>();

        var badgeH = m.SmallFontPx * 1.55f;
        var totalLines = origLines.Count + revLines.Count + comLines.Count;
        var h = badgeH + totalLines * m.SmallLineHeight + m.BodyFontPx * 0.95f;
        return new MarginNoteBlock(categoryLabel, bg, fg, origLines, revLines, comLines, h);
    }

    private static List<PlacedBlock> PaginateBlocks(
        IReadOnlyList<FlowBlock> blocks,
        LayoutMetrics m,
        out int pageCount)
    {
        var placements = new List<PlacedBlock>(blocks.Count);
        var page = 0;
        var col = 0;
        var y = ColumnTopY(m, page);
        var maxY = ColumnBottomY(m);

        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];

            // 防止孤立小节标题留在栏底：若后面紧跟内容块，至少留出下一块的一部分空间。
            var lookaheadMin = block is SectionHeaderBlock or SubSectionTitleBlock && i + 1 < blocks.Count
                ? Math.Min(blocks[i + 1].Height, m.LineHeight * 3.5f)
                : 0f;

            var colTop = ColumnTopY(m, page);
            if (y > colTop + 0.5f && y + block.Height + lookaheadMin > maxY)
            {
                AdvanceColumn(ref page, ref col, ref y, m);
            }

            placements.Add(new PlacedBlock(page, col, y, block.Height, block));
            y += block.Height + m.BlockGap;
        }

        pageCount = placements.Count == 0 ? 1 : placements.Max(p => p.PageIndex) + 1;
        return placements;
    }

    private static void AdvanceColumn(ref int page, ref int col, ref float y, LayoutMetrics m)
    {
        if (col + 1 < m.ColumnCount)
        {
            col++;
            y = ColumnTopY(m, page);
        }
        else
        {
            page++;
            col = 0;
            y = ColumnTopY(m, page);
        }
    }

    private static float ColumnTopY(LayoutMetrics m, int pageIndex) =>
        m.MarginPx + (pageIndex == 0 ? m.FirstPageHeaderH : m.ContPageHeaderH) + m.BodyFontPx * 0.6f;

    private static float ColumnBottomY(LayoutMetrics m) =>
        m.PageH - m.MarginPx - m.FooterH;

    private static float ColumnLeftX(LayoutMetrics m, int colIndex) =>
        m.MarginPx + colIndex * (m.ColumnWidth + m.GutterPx);

    private static void DrawHeader(
        SKCanvas canvas,
        EssaySheetContext context,
        EssayEvaluationTraceSettings settings,
        ComputedLayout layout,
        int pageIndex,
        int totalPages,
        SKTypeface typeface)
    {
        var m = layout.Metrics;
        var left = m.MarginPx;
        var right = m.PageW - m.MarginPx;
        var top = m.MarginPx;

        using var titleFont = new SKFont(typeface, m.BodyFontPx * 1.18f) { Embolden = true };
        using var metaFont = new SKFont(typeface, m.SmallFontPx);
        using var inkPaint = new SKPaint { Color = InkColor, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = MutedColor, IsAntialias = true };
        using var linePaint = new SKPaint { Color = HairlineColor, StrokeWidth = Math.Max(1f, m.PxPerMm * 0.25f), IsAntialias = true };

        if (pageIndex == 0)
        {
            var idParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(context.StudentName)) idParts.Add(context.StudentName.Trim());
            if (!string.IsNullOrWhiteSpace(context.StudentNumber)) idParts.Add(context.StudentNumber.Trim());
            if (!string.IsNullOrWhiteSpace(context.ClassName)) idParts.Add(context.ClassName.Trim());
            var whoLine = idParts.Count > 0 ? string.Join("   ", idParts) : "未匹配学生";

            var titleY = top + titleFont.Size * 1.02f;
            canvas.DrawText(whoLine, left, titleY, titleFont, inkPaint);

            var subParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(context.AssignmentTitle)) subParts.Add(context.AssignmentTitle.Trim());
            if (!string.IsNullOrWhiteSpace(context.QuestionId)) subParts.Add($"第 {context.QuestionId} 题 · 作文精批评价");
            if (settings.ShowWordCountAndGenre)
            {
                var unit = context.Report.Subject == EssaySubject.English ? "词" : "字";
                var genre = string.IsNullOrWhiteSpace(context.Report.DetectedGenre)
                    ? (context.Report.Subject == EssaySubject.English ? "英语作文" : "语文作文")
                    : context.Report.DetectedGenre.Trim();
                var wc = context.Report.DetectedWordCount is > 0 ? $"约 {context.Report.DetectedWordCount.Value} {unit}" : string.Empty;
                subParts.Add(string.IsNullOrEmpty(wc) ? genre : $"{genre} · {wc}");
            }
            var subY = titleY + metaFont.Size * 1.45f;
            canvas.DrawText(string.Join("   |   ", subParts), left, subY, metaFont, mutedPaint);

            if (settings.ShowPrintDate)
            {
                var dateText = (context.GradedAt ?? DateTimeOffset.Now).ToString("yyyy.MM.dd", CultureInfo.InvariantCulture);
                var dw = metaFont.MeasureText(dateText);
                canvas.DrawText(dateText, right - dw, titleY, metaFont, mutedPaint);
            }

            var lineY = top + m.FirstPageHeaderH - m.PxPerMm * 0.5f;
            canvas.DrawLine(left, lineY, right, lineY, linePaint);
        }
        else
        {
            var contText = $"{context.StudentName}  ·  作文评价（续 · 第 {pageIndex + 1}/{totalPages} 页）";
            var baseline = top + metaFont.Size * 1.25f;
            canvas.DrawText(contText, left, baseline, metaFont, mutedPaint);
            if (settings.ShowPrintDate)
            {
                var dateText = (context.GradedAt ?? DateTimeOffset.Now).ToString("yyyy.MM.dd", CultureInfo.InvariantCulture);
                var dw = metaFont.MeasureText(dateText);
                canvas.DrawText(dateText, right - dw, baseline, metaFont, mutedPaint);
            }
            var lineY = top + m.ContPageHeaderH - m.PxPerMm * 0.5f;
            canvas.DrawLine(left, lineY, right, lineY, linePaint);
        }

        // 双栏页画居中淡分隔线
        if (m.ColumnCount == 2)
        {
            var divX = m.MarginPx + m.ColumnWidth + m.GutterPx / 2f;
            canvas.DrawLine(divX, ColumnTopY(m, pageIndex), divX, ColumnBottomY(m), linePaint);
        }
    }

    private static void DrawFooter(
        SKCanvas canvas,
        EssaySheetContext context,
        EssayEvaluationTraceSettings settings,
        ComputedLayout layout,
        int pageIndex,
        int totalPages,
        SKTypeface typeface)
    {
        var m = layout.Metrics;
        using var font = new SKFont(typeface, m.SmallFontPx * 0.88f);
        using var paint = new SKPaint { Color = MutedColor, IsAntialias = true };

        var modeTag = settings.PrintMode == EssayPrintMode.OriginalPaperBack ? "原卷背面评价" : "空白纸作文评价";
        var leftText = $"知微 · 辑册作文精批（{modeTag}）";
        var rightText = $"第 {pageIndex + 1} / {totalPages} 页";
        var y = m.PageH - m.MarginPx - m.FooterH * 0.25f;

        canvas.DrawText(leftText, m.MarginPx, y, font, paint);
        var rw = font.MeasureText(rightText);
        canvas.DrawText(rightText, m.PageW - m.MarginPx - rw, y, font, paint);
    }

    private static void DrawPageBlocks(SKCanvas canvas, ComputedLayout layout, int pageIndex, SKTypeface typeface)
    {
        var m = layout.Metrics;
        using var bodyFont = new SKFont(typeface, m.BodyFontPx);
        using var smallFont = new SKFont(typeface, m.SmallFontPx);
        using var boldSmallFont = new SKFont(typeface, m.SmallFontPx) { Embolden = true };
        using var subFont = new SKFont(typeface, m.SubHeadingFontPx) { Embolden = true };
        using var sectionFont = new SKFont(typeface, m.SectionFontPx) { Embolden = true };

        foreach (var placed in layout.Placements)
        {
            if (placed.PageIndex != pageIndex) continue;
            var x = ColumnLeftX(m, placed.ColumnIndex);
            var y = placed.Y;

            switch (placed.Block)
            {
                case SectionHeaderBlock sec:
                    DrawSectionHeader(canvas, x, y, m.ColumnWidth, sec.Title, sectionFont, m);
                    break;
                case ScoreSummaryBlock score:
                    DrawScoreSummary(canvas, x, y, m.ColumnWidth, score, typeface, m);
                    break;
                case SubSectionTitleBlock sub:
                    DrawSubSectionTitle(canvas, x, y, sub.Title, sub.DotColor, subFont, m);
                    break;
                case ParagraphBlock para:
                    DrawLines(canvas, x + para.IndentPx, y, para.Lines, para.IsSmall ? smallFont : bodyFont,
                        para.IsSmall ? m.SmallLineHeight : m.LineHeight, para.Color);
                    break;
                case TaggedPointBlock pt:
                    DrawTaggedPoint(canvas, x, y, m.ColumnWidth, pt, bodyFont, boldSmallFont, m);
                    break;
                case MarginNoteBlock note:
                    DrawMarginNote(canvas, x, y, m.ColumnWidth, note, smallFont, boldSmallFont, m);
                    break;
                case WordCorrectionBlock wc:
                    DrawWordCorrection(canvas, x, y, m.ColumnWidth, wc, smallFont, m);
                    break;
                case CalloutCardBlock card:
                    DrawCalloutCard(canvas, x, y, m.ColumnWidth, card, bodyFont, subFont, m);
                    break;
            }
        }
    }

    private static void DrawSectionHeader(
        SKCanvas canvas, float x, float y, float width, string title, SKFont font, LayoutMetrics m)
    {
        var barW = Math.Max(3f, m.PxPerMm * 0.9f);
        var barH = font.Size * 0.95f;
        var barY = y + font.Size * 0.25f;
        using var barPaint = new SKPaint { Color = SectionBarColor, IsAntialias = true };
        using var textPaint = new SKPaint { Color = InkColor, IsAntialias = true };
        using var linePaint = new SKPaint { Color = HairlineColor, StrokeWidth = Math.Max(0.8f, m.PxPerMm * 0.2f), IsAntialias = true };

        canvas.DrawRoundRect(new SKRect(x, barY, x + barW, barY + barH), barW / 2f, barW / 2f, barPaint);
        canvas.DrawText(title, x + barW + m.PxPerMm * 1.6f, y + font.Size * 1.12f, font, textPaint);
        var lineY = y + font.Size * 1.48f;
        canvas.DrawLine(x, lineY, x + width, lineY, linePaint);
    }

    private static void DrawScoreSummary(
        SKCanvas canvas, float x, float y, float width, ScoreSummaryBlock block, SKTypeface typeface, LayoutMetrics m)
    {
        var report = block.Report;
        var settings = block.Settings;
        var cardRect = new SKRect(x, y, x + width, y + block.Height);

        using var bgPaint = new SKPaint { Color = CardBgColor, IsAntialias = true };
        using var borderPaint = new SKPaint { Color = CardBorderColor, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1f, m.PxPerMm * 0.22f), IsAntialias = true };
        canvas.DrawRoundRect(cardRect, m.PxPerMm * 1.4f, m.PxPerMm * 1.4f, bgPaint);
        canvas.DrawRoundRect(cardRect, m.PxPerMm * 1.4f, m.PxPerMm * 1.4f, borderPaint);

        var pad = m.BodyFontPx * 0.7f;
        var hasDims = settings.ShowDimensions && report.Dimensions is { Count: > 0 };
        var leftSlotW = hasDims ? Math.Min(width * 0.28f, m.BodyFontPx * 7.8f) : width - pad * 2f;

        var primaryText = settings.ScoreDisplayMode switch
        {
            EssayScoreDisplayMode.Grade => report.ResolveGradeLabel(),
            EssayScoreDisplayMode.Score => $"{report.EarnedScore:0.##}",
            _ => $"{report.EarnedScore:0.##}",
        };

        var handFontPx = Math.Clamp(m.BodyFontPx * 2.15f, 16f, leftSlotW * 0.65f);
        using var handFace = HandwrittenScoreRenderer.ResolveHandwrittenCjkTypeface() ?? typeface;
        var measured = HandwrittenScoreRenderer.Measure(primaryText, handFontPx, handFace);
        var scoreX = x + pad + Math.Max(0f, (leftSlotW - measured.Width) / 2f);
        var scoreBaseY = y + (block.Height - (settings.ScoreDisplayMode == EssayScoreDisplayMode.Grade ? 0f : m.SmallFontPx * 1.2f)) * 0.52f + measured.Height * 0.25f;
        HandwrittenScoreRenderer.Draw(canvas, primaryText, scoreX, scoreBaseY, handFontPx, ScoreRedColor, SKColors.Transparent, handFace);

        using var subMetaFont = new SKFont(typeface, m.SmallFontPx * 0.86f) { Embolden = true };
        using var mutedPaint = new SKPaint { Color = MutedColor, IsAntialias = true };
        using var accentPaint = new SKPaint { Color = ScoreRedColor, IsAntialias = true };

        if (settings.ScoreDisplayMode == EssayScoreDisplayMode.Score)
        {
            var maxLabel = $"满分 {report.MaxScore:0.##} 分";
            var mw = subMetaFont.MeasureText(maxLabel);
            canvas.DrawText(maxLabel, x + pad + Math.Max(0f, (leftSlotW - mw) / 2f), y + block.Height - pad * 0.65f, subMetaFont, mutedPaint);
        }
        else if (settings.ScoreDisplayMode == EssayScoreDisplayMode.ScoreAndGrade)
        {
            var subLabel = $"/{report.MaxScore:0.##}分 · {report.ResolveGradeLabel()}";
            var sw = subMetaFont.MeasureText(subLabel);
            canvas.DrawText(subLabel, x + pad + Math.Max(0f, (leftSlotW - sw) / 2f), y + block.Height - pad * 0.65f, subMetaFont, accentPaint);
        }

        if (!hasDims) return;

        var dims = report.Dimensions!;
        var rightX = x + pad + leftSlotW + m.PxPerMm * 2.0f;
        var rightW = Math.Max(60f, x + width - pad - rightX);

        using var divPaint = new SKPaint { Color = HairlineColor, StrokeWidth = Math.Max(0.8f, m.PxPerMm * 0.2f), IsAntialias = true };
        canvas.DrawLine(rightX - m.PxPerMm * 1.2f, y + pad * 0.8f, rightX - m.PxPerMm * 1.2f, y + block.Height - pad * 0.8f, divPaint);

        var cols = dims.Count <= 5 && rightW >= m.SmallFontPx * 22f ? dims.Count : Math.Min(3, dims.Count);
        var rows = (int)Math.Ceiling(dims.Count / (double)cols);
        var cellW = rightW / cols;
        var cellH = (block.Height - pad * 1.4f) / rows;

        using var dimTitleFont = new SKFont(typeface, m.SmallFontPx * 0.88f) { Embolden = true };
        using var dimScoreFont = new SKFont(typeface, m.SmallFontPx * 0.78f);
        using var inkPaint = new SKPaint { Color = InkSoftColor, IsAntialias = true };

        for (var i = 0; i < dims.Count; i++)
        {
            var d = dims[i];
            var r = i / cols;
            var c = i % cols;
            var cx = rightX + c * cellW;
            var cy = y + pad * 0.7f + r * cellH;
            var centerX = cx + cellW / 2f;

            var nameW = dimTitleFont.MeasureText(d.Name);
            canvas.DrawText(d.Name, centerX - nameW / 2f, cy + dimTitleFont.Size * 1.0f, dimTitleFont, inkPaint);

            var scoreStr = $"{d.Score:0.#}/{d.MaxScore:0.#}";
            var scW = dimScoreFont.MeasureText(scoreStr);
            canvas.DrawText(scoreStr, centerX - scW / 2f, cy + dimTitleFont.Size * 1.95f, dimScoreFont, mutedPaint);

            var starR = Math.Clamp(m.SmallFontPx * 0.34f, 2.8f, 6.5f);
            var starGap = starR * 2.35f;
            var totalStarW = 4 * starGap;
            var starStartX = centerX - totalStarW / 2f;
            var starY = cy + dimTitleFont.Size * 2.75f;
            for (var s = 0; s < 5; s++)
            {
                DrawStar(canvas, starStartX + s * starGap, starY, starR, s < d.Stars ? StarFilledColor : StarEmptyColor);
            }
        }
    }

    private static void DrawSubSectionTitle(
        SKCanvas canvas, float x, float y, string title, SKColor dotColor, SKFont font, LayoutMetrics m)
    {
        var r = Math.Max(2.2f, font.Size * 0.22f);
        using var dotPaint = new SKPaint { Color = dotColor, IsAntialias = true };
        using var textPaint = new SKPaint { Color = InkColor, IsAntialias = true };
        canvas.DrawCircle(x + r, y + font.Size * 0.68f, r, dotPaint);
        canvas.DrawText(title, x + r * 2.8f + m.PxPerMm * 0.6f, y + font.Size * 1.02f, font, textPaint);
    }

    private static void DrawTaggedPoint(
        SKCanvas canvas, float x, float y, float width, TaggedPointBlock block, SKFont bodyFont, SKFont tagFont, LayoutMetrics m)
    {
        var accentW = Math.Max(2f, m.PxPerMm * 0.6f);
        using var stripePaint = new SKPaint { Color = block.Fg.WithAlpha(165), IsAntialias = true };
        canvas.DrawRoundRect(new SKRect(x + m.PxPerMm * 0.5f, y + m.BodyFontPx * 0.18f, x + m.PxPerMm * 0.5f + accentW, y + block.Height - m.BlockGap * 0.35f), accentW / 2f, accentW / 2f, stripePaint);

        var textX = x + m.PxPerMm * 1.8f + accentW;
        DrawLines(canvas, textX, y, block.Lines, bodyFont, m.LineHeight, InkColor);
    }

    private static void DrawMarginNote(
        SKCanvas canvas, float x, float y, float width, MarginNoteBlock block, SKFont smallFont, SKFont boldSmallFont, LayoutMetrics m)
    {
        var cardRect = new SKRect(x, y, x + width, y + block.Height - m.BlockGap * 0.2f);
        using var bgPaint = new SKPaint { Color = CardBgColor, IsAntialias = true };
        using var borderPaint = new SKPaint { Color = CardBorderColor, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(0.8f, m.PxPerMm * 0.18f), IsAntialias = true };
        canvas.DrawRoundRect(cardRect, m.PxPerMm * 1.1f, m.PxPerMm * 1.1f, bgPaint);
        canvas.DrawRoundRect(cardRect, m.PxPerMm * 1.1f, m.PxPerMm * 1.1f, borderPaint);

        var padX = m.BodyFontPx * 0.65f;
        var curY = y + m.BodyFontPx * 0.38f;

        var badgeW = boldSmallFont.MeasureText(block.CategoryLabel) + m.SmallFontPx * 1.1f;
        var badgeH = m.SmallFontPx * 1.38f;
        var badgeRect = new SKRect(x + padX, curY, x + padX + badgeW, curY + badgeH);
        using var pillBg = new SKPaint { Color = block.Bg, IsAntialias = true };
        using var pillFg = new SKPaint { Color = block.Fg, IsAntialias = true };
        canvas.DrawRoundRect(badgeRect, m.PxPerMm * 0.8f, m.PxPerMm * 0.8f, pillBg);
        canvas.DrawText(block.CategoryLabel, badgeRect.Left + m.SmallFontPx * 0.55f, badgeRect.Top + m.SmallFontPx * 1.05f, boldSmallFont, pillFg);

        curY += badgeH + m.SmallFontPx * 0.32f;
        curY = DrawLines(canvas, x + padX, curY, block.OriginalLines, smallFont, m.SmallLineHeight, InkSoftColor);
        if (block.RevisedLines.Count > 0)
            curY = DrawLines(canvas, x + padX, curY, block.RevisedLines, smallFont, m.SmallLineHeight, block.Fg);
        if (block.CommentLines.Count > 0)
            DrawLines(canvas, x + padX, curY, block.CommentLines, smallFont, m.SmallLineHeight, InkColor);
    }

    private static void DrawWordCorrection(
        SKCanvas canvas, float x, float y, float width, WordCorrectionBlock block, SKFont smallFont, LayoutMetrics m)
    {
        var r = Math.Max(2f, m.SmallFontPx * 0.18f);
        using var dotPaint = new SKPaint { Color = WordFg, IsAntialias = true };
        canvas.DrawCircle(x + m.BodyFontPx * 0.45f, y + m.SmallFontPx * 0.65f, r, dotPaint);
        DrawLines(canvas, x + m.BodyFontPx * 1.0f, y, block.NoteLines, smallFont, m.SmallLineHeight, InkColor);
    }

    private static void DrawCalloutCard(
        SKCanvas canvas, float x, float y, float width, CalloutCardBlock block, SKFont bodyFont, SKFont subFont, LayoutMetrics m)
    {
        var rect = new SKRect(x, y, x + width, y + block.Height);
        using var bgPaint = new SKPaint { Color = CardBgColor, IsAntialias = true };
        using var borderPaint = new SKPaint
        {
            Color = block.DashedBorder ? StarFilledColor.WithAlpha(180) : CardBorderColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1f, m.PxPerMm * 0.22f),
            IsAntialias = true,
            PathEffect = block.DashedBorder ? SKPathEffect.CreateDash([m.PxPerMm * 1.5f, m.PxPerMm * 1.0f], 0f) : null,
        };
        canvas.DrawRoundRect(rect, m.PxPerMm * 1.2f, m.PxPerMm * 1.2f, bgPaint);
        canvas.DrawRoundRect(rect, m.PxPerMm * 1.2f, m.PxPerMm * 1.2f, borderPaint);

        var pad = m.BodyFontPx * 0.7f;
        using var titlePaint = new SKPaint { Color = InkColor, IsAntialias = true };
        canvas.DrawText(block.Title, x + pad, y + pad * 0.6f + subFont.Size, subFont, titlePaint);
        DrawLines(canvas, x + pad, y + pad * 0.8f + subFont.Size * 1.3f, block.Lines, bodyFont, m.LineHeight, InkSoftColor);
    }

    private static float DrawLines(
        SKCanvas canvas, float x, float y, IReadOnlyList<string> lines, SKFont font, float lineHeight, SKColor color)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        var curY = y;
        foreach (var line in lines)
        {
            canvas.DrawText(line, x, curY + font.Size * 0.96f, font, paint);
            curY += lineHeight;
        }
        return curY;
    }

    private static void DrawStar(SKCanvas canvas, float cx, float cy, float outerRadius, SKColor color)
    {
        var innerRadius = outerRadius * 0.44f;
        using var path = new SKPath();
        for (var i = 0; i < 10; i++)
        {
            var r = i % 2 == 0 ? outerRadius : innerRadius;
            var angle = -Math.PI / 2d + i * Math.PI / 5d;
            var px = cx + (float)(Math.Cos(angle) * r);
            var py = cy + (float)(Math.Sin(angle) * r);
            if (i == 0) path.MoveTo(px, py);
            else path.LineTo(px, py);
        }
        path.Close();
        using var paint = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawPath(path, paint);
    }

    private static IReadOnlyList<string> SplitParagraphs(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>中英混排自动折行：英文按词边界断行（超长单词自动按字符拆），中文任意字间可断，绝不溢出右边界。</summary>
    internal static IReadOnlyList<string> WrapText(string text, SKFont font, float maxWidth)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;
        maxWidth = Math.Max(font.Size * 2f, maxWidth);

        var rawLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        foreach (var rawLine in rawLines)
        {
            if (rawLine.Length == 0)
            {
                result.Add(string.Empty);
                continue;
            }

            var tokens = TokenizeForWrap(rawLine);
            var current = new StringBuilder();
            foreach (var token in tokens)
            {
                var candidate = current.Length == 0 ? token.TrimStart() : current + token;
                if (font.MeasureText(candidate) <= maxWidth)
                {
                    current.Clear();
                    current.Append(candidate);
                    continue;
                }

                if (current.Length > 0)
                {
                    result.Add(current.ToString().TrimEnd());
                    current.Clear();
                }

                var trimmedToken = token.TrimStart();
                if (trimmedToken.Length == 0) continue;

                if (font.MeasureText(trimmedToken) <= maxWidth)
                {
                    current.Append(trimmedToken);
                }
                else
                {
                    // 单个超长词按字符拆开，保证永不溢出栏宽。
                    foreach (var ch in trimmedToken)
                    {
                        var next = current.ToString() + ch;
                        if (current.Length > 0 && font.MeasureText(next) > maxWidth)
                        {
                            result.Add(current.ToString());
                            current.Clear();
                        }
                        current.Append(ch);
                    }
                }
            }

            if (current.Length > 0)
                result.Add(current.ToString().TrimEnd());
        }

        return result;
    }

    private static List<string> TokenizeForWrap(string line)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < line.Length)
        {
            var ch = line[i];
            if (IsAsciiWordChar(ch))
            {
                var start = i;
                while (i < line.Length && IsAsciiWordChar(line[i])) i++;
                // 粘连随后的英文标点，避免行首孤立逗号/句号。
                while (i < line.Length && line[i] is ',' or '.' or '!' or '?' or ';' or ':' or ')' or ']' or '"' or '\'') i++;
                tokens.Add(line[start..i]);
            }
            else if (char.IsWhiteSpace(ch))
            {
                var start = i;
                while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
                tokens.Add(line[start..i]);
            }
            else
            {
                // 单个 CJK 字符及其紧随的中文标点。
                var start = i;
                i++;
                while (i < line.Length && IsClosingCjkPunctuation(line[i])) i++;
                tokens.Add(line[start..i]);
            }
        }
        return tokens;
    }

    private static bool IsAsciiWordChar(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '\'' or '-' or '/';

    private static bool IsClosingCjkPunctuation(char c) =>
        c is '，' or '。' or '！' or '？' or '；' or '：' or '、' or '”' or '’' or '）' or '】' or '》' or ',' or '.' or '!' or '?';
}
