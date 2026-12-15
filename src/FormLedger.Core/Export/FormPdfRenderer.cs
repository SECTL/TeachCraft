using System.Globalization;
using FormLedger.Core.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SkiaSharp;
using TeachCraft.IO;

namespace FormLedger.Core.Export;

public enum FormPageOrientation
{
    Portrait,
    Landscape,
}

/// <summary>
/// 一组要画在同一页上的列：先画前 <see cref="RepeatCount"/> 列身份列（序号 / 学号 / 姓名 / 岗位），
/// 再画 <see cref="FirstColumn"/> 起的 <see cref="ColumnCount"/> 列。宽表按列拆页时，
/// 每一组都重复身份列，否则第二页的日期列对不上人。
/// </summary>
public sealed record FormPdfColumnGroup(int RepeatCount, int FirstColumn, int ColumnCount, double Scale)
{
    public int EndColumn => FirstColumn + ColumnCount;
}

/// <summary>一页：第几行起、画几行、用哪一组列。</summary>
public sealed record FormPdfPage(int Index, int FirstRow, int RowCount, FormPdfColumnGroup Group);

/// <summary>
/// 版面判定：这张表用纵向还是横向、缩放多少、要不要按列拆组、拆组时重复哪几列身份列。
/// <see cref="FormPdfRenderer.Plan"/> 与 Excel 打印设置共用。
/// </summary>
public sealed record FormLayoutDecision(
    FormPageOrientation Orientation,
    double Scale,
    bool Split,
    int RepeatColumns,
    double TotalWidthPt);

/// <summary>
/// 分页结果。规划是纯计算（不碰字体与文件），所以「表头每页重复」「行不丢不重」
/// 这些承诺可以被单元测试直接断言，而不是靠肉眼看图。
/// </summary>
public sealed record FormPdfPlan(
    FormPageOrientation Orientation,
    IReadOnlyList<FormPdfPage> Pages,
    int RowsPerPage,
    int TitleLines,
    double TitleBlockHeight)
{
    public int PageCount => Pages.Count;

    public int ColumnGroupCount => Pages.Select(page => page.Group).Distinct().Count();

    public double PageWidthPt => Orientation == FormPageOrientation.Portrait
        ? FormPdfRenderer.A4WidthPt
        : FormPdfRenderer.A4HeightPt;

    public double PageHeightPt => Orientation == FormPageOrientation.Portrait
        ? FormPdfRenderer.A4HeightPt
        : FormPdfRenderer.A4WidthPt;

    /// <summary>各组里最小的缩放；1 表示按原大打印。</summary>
    public double MinScale => Pages.Count == 0 ? 1 : Pages.Min(page => page.Group.Scale);

    public string Describe()
    {
        var orientation = Orientation == FormPageOrientation.Portrait ? "纵向" : "横向";
        var groups = ColumnGroupCount > 1 ? $" · 列分 {ColumnGroupCount} 组" : string.Empty;
        var scale = MinScale < 0.999 ? $" · 缩放 {MinScale.ToString("0%", CultureInfo.InvariantCulture)}" : string.Empty;        return $"{orientation} · 共 {PageCount} 页{groups}{scale}";
    }
}

/// <summary>
/// 打印用 PDF：SkiaSharp 按 A4 比例画每一页，再由 QuestPDF 把 PNG 铺进 A4
/// （与归位 / 时序 / 竞名一致的管线，不改成会内嵌整套中文字体的矢量 PDF）。
/// 界面预览画的是同一份分页结果的某一页，所以预览与打印不会各说各话。
/// </summary>
public static class FormPdfRenderer
{
    public const double A4WidthPt = 595.28;
    public const double A4HeightPt = 841.89;
    public const double MarginPt = 36;
    public const double BottomMarginPt = 40;
    public const double HeaderHeightPt = 30;
    /// <summary>Excel 列宽 1 个单位 ≈ 5.25 磅（11 号字下数字 0 的宽度）。</summary>
    public const double PointsPerWidthUnit = 5.25;
    public const double TitleFontPt = 16;
    public const double SubtitleFontPt = 9.5;
    public const double NoteFontPt = 9;
    public const double HeaderFontPt = 10.5;
    public const double CellFontPt = 10.5;
    public const double FooterFontPt = 9;
    public const double MinScale = 0.8;
    public const int MaxPages = 200;
    public const int RenderDpi = 200;

    private static readonly string[] CjkFamilies =
    [
        "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "Source Han Sans SC", "SimHei",
    ];

    private static readonly Lazy<SKTypeface> RegularTypeface = new(() => ResolveTypeface(bold: false));
    private static readonly Lazy<SKTypeface> BoldTypeface = new(() => ResolveTypeface(bold: true));

    private static readonly SKColor Ink = Hex("#141413");
    private static readonly SKColor Muted = Hex("#6F6A5E");
    private static readonly SKColor GridLine = Hex("#CFC8B6");
    private static readonly SKColor OuterLine = Hex("#85806F");
    private static readonly SKColor HeaderFill = Hex("#F1EEE5");

    // ----------------------------- 分页规划 -----------------------------

    public static FormPdfPlan Plan(FormSheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        if (sheet.ColumnCount == 0 || sheet.RowCount == 0)
            throw new FormLedgerException("这张表还没有内容，无法排版。请先导入名单或设置行数。");

        var columnCount = sheet.ColumnCount;
        var decision = DecideLayout(sheet);
        var orientation = decision.Orientation;
        var contentWidth = orientation == FormPageOrientation.Portrait
            ? A4WidthPt - 2 * MarginPt
            : A4HeightPt - 2 * MarginPt;

        var groups = decision.Split
            ? SplitColumnGroups(sheet, contentWidth, decision.RepeatColumns)
            : [new FormPdfColumnGroup(0, 0, columnCount, decision.Scale)];

        var titleLines = EstimateLines(sheet.Title, TitleFontPt, contentWidth, 2);
        var titleBlock = TitleBlockHeight(titleLines, !string.IsNullOrWhiteSpace(sheet.Note));

        var pageHeight = orientation == FormPageOrientation.Portrait ? A4HeightPt : A4WidthPt;
        var rowHeight = RowHeightPt(sheet);
        var available = pageHeight - MarginPt - BottomMarginPt - titleBlock - HeaderHeightPt;
        var rowsPerPage = Math.Max(1, (int)Math.Floor(available / rowHeight));

        var pages = new List<FormPdfPage>();
        foreach (var group in groups)
        {
            for (var firstRow = 0; firstRow < sheet.RowCount; firstRow += rowsPerPage)
            {
                pages.Add(new FormPdfPage(
                    pages.Count,
                    firstRow,
                    Math.Min(rowsPerPage, sheet.RowCount - firstRow),
                    group));
            }
        }

        if (pages.Count > MaxPages)
            throw new FormLedgerException(
                $"这张表排出来超过 {MaxPages} 页。请减少日期列数、空白行，或删掉几列后再导出。");

        return new FormPdfPlan(orientation, pages, rowsPerPage, titleLines, titleBlock);
    }

    /// <summary>
    /// 版面判定。PDF 排版与 Excel 打印设置共用这一份结果，
    /// 同一张表在两条导出路径上的方向、缩放与拆列口径才不会各说各的。
    /// </summary>
    public static FormLayoutDecision DecideLayout(FormSheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);

        var totalWidth = TotalWidth(sheet, 0, sheet.ColumnCount);
        var portraitWidth = A4WidthPt - 2 * MarginPt;
        var landscapeWidth = A4HeightPt - 2 * MarginPt;

        if (totalWidth <= portraitWidth)
            return new FormLayoutDecision(FormPageOrientation.Portrait, 1d, false, 0, totalWidth);

        if (totalWidth <= landscapeWidth)
            return new FormLayoutDecision(FormPageOrientation.Landscape, 1d, false, 0, totalWidth);

        // 只差一点点：缩到八成还放得下，就不拆页。
        if (totalWidth * MinScale <= landscapeWidth)
            return new FormLayoutDecision(FormPageOrientation.Landscape, MinScale, false, 0, totalWidth);

        // 差得多：按原大拆成几组列，每组重复身份列。格子要留给老师手写，不能为了省页缩得看不清。
        var identity = IdentityColumnCount(sheet);
        if (identity > 0 && TotalWidth(sheet, 0, identity) > landscapeWidth * 0.45)
        {
            // 身份列自己就占掉半页以上时，重复它们只会让每页都没地方放数据：干脆不重复。
            identity = 0;
        }

        return new FormLayoutDecision(FormPageOrientation.Landscape, 1d, true, identity, totalWidth);
    }

    /// <summary>
    /// 身份列：开头连续的「序号 / 行标签 / 名单字段」列，且后面还有别的列。
    /// 全是身份列（没有任何可拆的列）时返回 0——那种表拆不开。
    /// </summary>
    public static int IdentityColumnCount(FormSheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        var count = 0;
        while (count < sheet.ColumnCount && IsIdentity(sheet.Columns[count].Kind)) count++;
        return count >= sheet.ColumnCount ? 0 : count;
    }

    private static bool IsIdentity(FormColumnKind kind) =>
        kind is FormColumnKind.Index or FormColumnKind.RowLabel or FormColumnKind.RosterField;

    private static List<FormPdfColumnGroup> SplitColumnGroups(FormSheet sheet, double contentWidth, int identity)
    {
        var columnCount = sheet.ColumnCount;
        var identityWidth = identity > 0 ? TotalWidth(sheet, 0, identity) : 0;
        var budget = contentWidth - identityWidth;
        var groups = new List<FormPdfColumnGroup>();
        var start = identity;

        while (start < columnCount)
        {
            var used = 0d;
            var count = 0;
            while (start + count < columnCount)
            {
                var width = sheet.Columns[start + count].Width * PointsPerWidthUnit;
                // 严格按预算装：超出哪怕 0.01pt 都会让后面的 squeeze 介入，
                // 各组的字号就可能差一点点，重复的身份列在不同组里就不再逐像素相同。
                if (count > 0 && used + width > budget) break;
                used += width;
                count++;
            }

            // 单列就超宽（用户把列宽调得离谱）：这一组整体再压一下，保证不出页。
            var groupScale = used > budget ? budget / used : 1d;
            groups.Add(new FormPdfColumnGroup(identity, start, count, groupScale));
            start += count;
        }

        return groups;
    }

    private static double TotalWidth(FormSheet sheet, int first, int count)
    {
        var total = 0d;
        for (var i = first; i < first + count; i++) total += sheet.Columns[i].Width * PointsPerWidthUnit;
        return total;
    }

    public static double RowHeightPt(FormSheet sheet) =>
        Math.Max(14, sheet.RowHeight * 72d / 96d);

    private static double TitleBlockHeight(int titleLines, bool hasNote)
    {
        var height = titleLines * TitleFontPt * 1.3 + 6 + SubtitleFontPt * 1.3;
        if (hasNote) height += 4 + NoteFontPt * 1.3;
        return height + 12;
    }

    /// <summary>
    /// 不碰字体的行数估算：中日韩字符按 1 em、ASCII 数字字母按 0.56 em 计。
    /// 渲染时以它为上限并用省略号收尾，所以估算偏小只会截断、绝不会把表头顶出页。
    /// </summary>
    internal static int EstimateLines(string? text, double fontPt, double widthPt, int maxLines)
    {
        if (string.IsNullOrEmpty(text)) return 1;

        var limit = widthPt / fontPt;
        var lines = 1;
        var used = 0d;
        foreach (var ch in text)
        {
            var em = ch switch
            {
                ' ' => 0.3,
                < '⺀' => 0.62,
                _ => 1.08,
            };
            if (used + em > limit && used > 0)
            {
                lines++;
                if (lines >= maxLines) return maxLines;
                used = 0;
            }

            used += em;
        }

        return lines;
    }

    // ----------------------------- 渲染 -----------------------------

    /// <summary>
    /// 渲染一页为 PNG。renderScale 只影响像素密度（预览用 0.5），不改变任何版面尺寸。
    /// </summary>
    public static byte[] RenderPagePng(FormSheet sheet, FormPdfPlan plan, int pageIndex, double renderScale = 1.0)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        ArgumentNullException.ThrowIfNull(plan);
        if (pageIndex < 0 || pageIndex >= plan.PageCount)
            throw new FormLedgerException("页码超出范围，无法渲染。");
        if (renderScale is <= 0 or > 4)
            throw new FormLedgerException("预览缩放超出范围。");

        // 先取字体：找不到中文字体要在这里报一句人话，而不是画出一页方块再写盘。
        var regular = RegularTypeface.Value;
        var bold = BoldTypeface.Value;

        var k = RenderDpi / 72d * renderScale;
        var width = Math.Max(1, (int)Math.Round(plan.PageWidthPt * k));
        var height = Math.Max(1, (int)Math.Round(plan.PageHeightPt * k));

        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        canvas.Scale((float)k, (float)k);

        DrawPage(canvas, sheet, plan, plan.Pages[pageIndex], regular, bold);

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static void DrawPage(
        SKCanvas canvas,
        FormSheet sheet,
        FormPdfPlan plan,
        FormPdfPage page,
        SKTypeface regular,
        SKTypeface bold)
    {
        var pageWidth = plan.PageWidthPt;
        var pageHeight = plan.PageHeightPt;
        var contentWidth = pageWidth - 2 * MarginPt;

        using var ink = new SKPaint { Color = Ink, IsAntialias = true };
        using var muted = new SKPaint { Color = Muted, IsAntialias = true };
        using var grid = new SKPaint
        {
            Color = GridLine, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.6f,
        };
        using var outer = new SKPaint
        {
            Color = OuterLine, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f,
        };
        using var headerFill = new SKPaint { Color = HeaderFill, IsAntialias = true };

        // ---- 标题区 ----
        var cursor = MarginPt;
        using var titleFont = CreateFont(bold, TitleFontPt);
        var titleLines = WrapLines(sheet.Title, titleFont, (float)contentWidth, plan.TitleLines);
        foreach (var line in titleLines)
        {
            cursor += TitleFontPt * 1.3;
            canvas.DrawText(line, (float)(pageWidth / 2), (float)cursor, SKTextAlign.Center, titleFont, ink);
        }

        cursor += 6 + SubtitleFontPt * 1.3;
        using var subtitleFont = CreateFont(regular, SubtitleFontPt);
        var subtitle = FitLine(sheet.Subtitle, subtitleFont, (float)contentWidth);
        canvas.DrawText(subtitle, (float)(pageWidth / 2), (float)cursor, SKTextAlign.Center, subtitleFont, muted);

        if (!string.IsNullOrWhiteSpace(sheet.Note))
        {
            cursor += 4 + NoteFontPt * 1.3;
            using var noteFont = CreateFont(regular, NoteFontPt);
            var note = FitLine(sheet.Note, noteFont, (float)contentWidth);
            canvas.DrawText(note, (float)MarginPt, (float)cursor, SKTextAlign.Left, noteFont, muted);
        }

        // ---- 列宽 ----
        var tableTop = MarginPt + plan.TitleBlockHeight;
        var group = page.Group;
        var visible = new List<int>(group.RepeatCount + group.ColumnCount);
        for (var i = 0; i < group.RepeatCount; i++) visible.Add(i);
        for (var i = group.FirstColumn; i < group.EndColumn; i++) visible.Add(i);

        var widths = new double[visible.Count];
        var total = 0d;
        for (var i = 0; i < visible.Count; i++)
        {
            widths[i] = sheet.Columns[visible[i]].Width * PointsPerWidthUnit * group.Scale;
            total += widths[i];
        }

        // 规划已经保证放得下；这里再兜一次（单列超宽被压过之后仍可能略超），保证表格不出页。
        // 1e-6 的容差只为吃掉浮点累加的尾数：正常的组 squeeze 恒为 1。
        var squeeze = total > contentWidth + 1e-6 ? contentWidth / total : 1d;
        var xs = new double[visible.Count + 1];
        xs[0] = MarginPt;
        for (var i = 0; i < visible.Count; i++)
            xs[i + 1] = xs[i] + widths[i] * squeeze;

        var textScale = group.Scale * squeeze;

        // ---- 表头 ----
        canvas.DrawRect((float)xs[0], (float)tableTop, (float)(xs[^1] - xs[0]), (float)HeaderHeightPt, headerFill);
        using var headerFont = CreateFont(bold, HeaderFontPt * textScale);
        for (var i = 0; i < visible.Count; i++)
        {
            var column = sheet.Columns[visible[i]];
            var lines = WrapLines(column.Header, headerFont, (float)(widths[i] * squeeze - 4), 2);
            DrawLines(canvas, lines, headerFont, ink,
                xs[i], xs[i + 1], tableTop, HeaderHeightPt, centered: true);
        }

        // ---- 数据行 ----
        var rowHeight = RowHeightPt(sheet);
        using var cellFont = CreateFont(regular, CellFontPt * textScale);
        var maxCellLines = rowHeight / (CellFontPt * textScale * 1.25) >= 2 ? 2 : 1;
        var y = tableTop + HeaderHeightPt;
        for (var r = 0; r < page.RowCount; r++)
        {
            var row = sheet.Rows[page.FirstRow + r];
            for (var i = 0; i < visible.Count; i++)
            {
                var text = row.Cells[visible[i]];
                if (text.Length == 0) continue;

                var column = sheet.Columns[visible[i]];
                var centered = column.Kind is FormColumnKind.Index or FormColumnKind.RosterField
                    or FormColumnKind.Date or FormColumnKind.Period;
                var lines = WrapLines(text, cellFont, (float)(widths[i] * squeeze - 6), maxCellLines);
                DrawLines(canvas, lines, cellFont, ink, xs[i], xs[i + 1], y, rowHeight, centered);
            }

            y += rowHeight;
        }

        // ---- 网格线：外框最后画，压住内部分隔线的端头 ----
        var tableBottom = y;
        for (var i = 1; i < visible.Count; i++)
            canvas.DrawLine((float)xs[i], (float)tableTop, (float)xs[i], (float)tableBottom, grid);
        canvas.DrawLine((float)xs[0], (float)(tableTop + HeaderHeightPt), (float)xs[^1], (float)(tableTop + HeaderHeightPt), outer);
        for (var r = 1; r < page.RowCount; r++)
        {
            var lineY = tableTop + HeaderHeightPt + r * rowHeight;
            canvas.DrawLine((float)xs[0], (float)lineY, (float)xs[^1], (float)lineY, grid);
        }

        canvas.DrawRect(
            (float)xs[0], (float)tableTop, (float)(xs[^1] - xs[0]), (float)(tableBottom - tableTop), outer);

        // ---- 页脚 ----
        using var footerFont = CreateFont(regular, FooterFontPt);
        var footer = $"第 {page.Index + 1} 页 / 共 {plan.PageCount} 页";
        canvas.DrawText(footer, (float)(pageWidth / 2), (float)(pageHeight - BottomMarginPt + 22), SKTextAlign.Center, footerFont, muted);
    }

    private static void DrawLines(
        SKCanvas canvas,
        IReadOnlyList<string> lines,
        SKFont font,
        SKPaint paint,
        double left,
        double right,
        double top,
        double height,
        bool centered)
    {
        if (lines.Count == 0) return;

        var metrics = font.Metrics;
        var lineHeight = (metrics.Descent - metrics.Ascent) * 1.05f;
        var block = lineHeight * lines.Count;
        var start = (float)(top + (height - block) / 2) - metrics.Ascent;

        for (var i = 0; i < lines.Count; i++)
        {
            var baseline = start + i * lineHeight;
            if (centered)
                canvas.DrawText(lines[i], (float)((left + right) / 2), baseline, SKTextAlign.Center, font, paint);
            else
                canvas.DrawText(lines[i], (float)(left + 3), baseline, SKTextAlign.Left, font, paint);
        }
    }

    private static SKFont CreateFont(SKTypeface typeface, double sizePt) =>
        new(typeface)
        {
            Size = (float)sizePt,
            Edging = SKFontEdging.Antialias,
            Subpixel = true,
        };

    /// <summary>按宽度折行，最多 maxLines 行；放不下的部分在最后一行用省略号收尾。</summary>
    internal static IReadOnlyList<string> WrapLines(string? text, SKFont font, float maxWidth, int maxLines)
    {
        if (string.IsNullOrWhiteSpace(text) || maxLines < 1) return Array.Empty<string>();
        if (maxWidth <= 1) return [FitLine(text, font, maxWidth)];

        var lines = new List<string>(maxLines);
        var current = string.Empty;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

            if (ch is '\n' or '\r')
            {
                if (current.Length == 0) continue;

                lines.Add(current);
                current = string.Empty;
                if (lines.Count >= maxLines)
                {
                    var cut = HasContent(text, i + 1) ? lines[^1] + "…" : lines[^1];
                    lines[^1] = FitLine(cut, font, maxWidth);
                    return lines;
                }

                continue;
            }

            var candidate = current + ch;
            if (current.Length > 0 && font.MeasureText(candidate) > maxWidth)
            {
                lines.Add(current);
                current = ch.ToString();
                if (lines.Count >= maxLines)
                {
                    // 落在新行行首的这个字符如果本身有内容，就已经是「放不下」了。
                    var cut = HasContent(text, i + 1) || !char.IsWhiteSpace(ch) ? lines[^1] + "…" : lines[^1];
                    lines[^1] = FitLine(cut, font, maxWidth);
                    return lines;
                }
            }
            else
            {
                current = candidate;
            }
        }

        if (current.Length > 0) lines.Add(current);
        return lines;
    }

    private static bool HasContent(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
            if (!char.IsWhiteSpace(text[i])) return true;
        return false;
    }

    /// <summary>单行放不下就截断并补省略号，绝不画到格子外面去。</summary>
    internal static string FitLine(string? text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (maxWidth <= 1 || font.MeasureText(text) <= maxWidth) return text;

        var cut = text.Length;
        while (cut > 0 && font.MeasureText(text[..cut] + "…") > maxWidth) cut--;
        return cut <= 0 ? "…" : text[..cut] + "…";
    }

    // ----------------------------- 导出 -----------------------------

    /// <summary>
    /// 把表格导出为 A4 PDF，返回写入的完整路径。
    /// <para>
    /// 输出走本机输出事务：成品先写进目标同目录的暂存区，整份渲染完才原子替换目标，
    /// 中途失败不会留下半截 PDF，也不会破坏目标位置原有的文件。
    /// <paramref name="transactionOptions"/> 仅供测试与故障演练注入文件系统 / 事务日志目录。
    /// </para>
    /// </summary>
    public static string Export(
        FormSheet sheet,
        string path,
        IEnumerable<string>? protectedSources = null,
        OutputTransactionOptions? transactionOptions = null)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        if (string.IsNullOrWhiteSpace(path))
            throw new FormLedgerException("输出文件路径为空，无法导出。");

        FormPathGuard.EnsureNotOverwritingSources(path, protectedSources, "导入的名单文件");

        var fullPath = Path.GetFullPath(path);

        AtomicExport.Write(
            path,
            protectedSources,
            staged =>
            {
                WritePdf(sheet, staged);
                return 0;
            },
            transactionOptions);

        return fullPath;
    }

    /// <summary>把整张表渲染成 PDF 并写到 <paramref name="outputPath"/>；落盘（暂存 / 发布）由调用方负责。</summary>
    private static void WritePdf(FormSheet sheet, string outputPath)
    {
        var plan = Plan(sheet);

        // 逐页渲染互不共享画布，按页并行即可；上限 8 路，再高只会把内存顶上去。
        var images = new byte[plan.PageCount][];
        Parallel.For(0, plan.PageCount,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
            index => images[index] = RenderPagePng(sheet, plan, index));

        QuestPDF.Settings.License = LicenseType.Community;

        // 成品直接写进调用方给定的路径：导出入口已经把它包在输出事务里，中途失败不会留下半截 PDF。
        Document.Create(container =>
        {
            foreach (var image in images)
            {
                var png = image;
                container.Page(page =>
                {
                    page.Size(plan.Orientation == FormPageOrientation.Landscape
                        ? PageSizes.A4.Landscape()
                        : PageSizes.A4);
                    page.Margin(0);
                    page.PageColor(Colors.White);
                    page.Content().Image(png).FitArea();
                });
            }
        }).GeneratePdf(outputPath);
    }

    // ----------------------------- 字体 -----------------------------

    private static SKTypeface ResolveTypeface(bool bold)
    {
        var style = bold ? SKFontStyle.Bold : SKFontStyle.Normal;
        foreach (var family in CjkFamilies)
        {
            var face = SKTypeface.FromFamilyName(family, style);
            if (face is null) continue;
            if (face.ContainsGlyph('李')) return face;
            face.Dispose();
        }

        var matched = SKFontManager.Default.MatchCharacter(null, style, null, '李');
        if (matched is not null && matched.ContainsGlyph('李')) return matched;
        matched?.Dispose();

        throw new FormLedgerException(
            "找不到中文字体，无法生成表格。请安装 Microsoft YaHei / PingFang SC / Noto Sans CJK SC 等中文字体后重试。");
    }

    private static SKColor Hex(string value) => SKColor.Parse(value);
}
