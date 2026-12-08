using SkiaSharp;

namespace PaperCraft.Core;

internal sealed record ExamImagePlacement(
    byte[] Bytes,
    int PixelWidth,
    int PixelHeight,
    double WidthPt,
    double HeightPt);

internal sealed record ExamImageRow(
    IReadOnlyList<ExamImagePlacement> Items,
    double GapPt,
    double RowHeightPt);

/// <summary>
/// 试卷附图尺寸策略与紧凑排版引擎（PDF 渲染与 Word .docx 导出共用）：
/// 1) 过滤 Word 中的空白占位图与极小装饰图标；
/// 2) 根据预设档位（默认 Compact 紧凑省纸）限制单图高度与占栏宽度，避免高分图撑满半页；
/// 3) 对多图题目（如四选项电路图、左右对照实验图）自动横向并排或网格排布，大幅节省版面空间。
/// </summary>
internal static class ExamImageLayoutHelper
{
    public const double EmusPerPoint = 12_700d;

    public static bool IsDegenerateOrBlankImage(
        byte[] bytes,
        double? preferredWidthPt = null,
        double? preferredHeightPt = null)
    {
        if (bytes is null || bytes.Length == 0) return true;
        if (preferredWidthPt is > 0 and < 8d) return true;
        if (preferredHeightPt is > 0 and < 8d) return true;

        try
        {
            using var bmp = SKBitmap.Decode(bytes);
            if (bmp is null || bmp.Width < 10 || bmp.Height < 10) return true;

            // 采样检测整图是否为空白纯色占位图（例如学科网导出的 1px 边框/全白填充占位图片）
            var stepX = Math.Max(1, bmp.Width / 24);
            var stepY = Math.Max(1, bmp.Height / 24);
            byte minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0, minA = 255, maxA = 0;

            for (var y = 0; y < bmp.Height; y += stepY)
            {
                for (var x = 0; x < bmp.Width; x += stepX)
                {
                    var c = bmp.GetPixel(x, y);
                    if (c.Red < minR) minR = c.Red;
                    if (c.Red > maxR) maxR = c.Red;
                    if (c.Green < minG) minG = c.Green;
                    if (c.Green > maxG) maxG = c.Green;
                    if (c.Blue < minB) minB = c.Blue;
                    if (c.Blue > maxB) maxB = c.Blue;
                    if (c.Alpha < minA) minA = c.Alpha;
                    if (c.Alpha > maxA) maxA = c.Alpha;
                }
            }

            var flatColor = (maxR - minR) <= 4 && (maxG - minG) <= 4 && (maxB - minB) <= 4;
            if (flatColor && (minA >= 250 || maxA <= 5))
                return true;

            return false;
        }
        catch (ArgumentException) { return true; }
        catch (IOException) { return true; }
    }

    public static IReadOnlyList<ExamImageRow> ArrangeIntoRows(
        IReadOnlyList<ParsedExamImage> images,
        double columnWidthPt,
        ExamImageSizePreset preset)
    {
        if (images is null || images.Count == 0) return [];
        var safeColW = Math.Max(90d, columnWidthPt);
        var profile = GetProfile(preset);

        var decoded = new List<DecodedImage>(images.Count);
        foreach (var img in images)
        {
            if (img.Bytes is null || img.Bytes.Length == 0) continue;
            try
            {
                using var bmp = SKBitmap.Decode(img.Bytes);
                if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0) continue;
                decoded.Add(new DecodedImage(img.Bytes, bmp.Width, bmp.Height, img.PreferredWidthPt, img.PreferredHeightPt));
            }
            catch (ArgumentException) { }
            catch (IOException) { }
        }

        if (decoded.Count == 0) return [];

        var rows = new List<ExamImageRow>();
        var batch = new List<DecodedImage>();

        void FlushBatch()
        {
            if (batch.Count == 0) return;
            if (batch.Count == 1)
            {
                var item = batch[0];
                var maxW = Math.Min(safeColW * profile.SingleWidthRatio, profile.SingleMaxWidthCapPt);
                var (w, h) = FitToBox(item, maxW, profile.SingleMaxHeightCapPt, profile);
                rows.Add(new ExamImageRow(
                    [new ExamImagePlacement(item.Bytes, item.PixelW, item.PixelH, w, h)],
                    profile.GridGapPt,
                    h));
                batch.Clear();
                return;
            }

            var colsPerRow = DecideGridColumns(batch.Count, safeColW, profile.GridGapPt);
            var tileW = Math.Min(
                (safeColW - profile.GridGapPt * (colsPerRow - 1)) / colsPerRow,
                profile.SingleMaxWidthCapPt);
            var tileH = profile.GridMaxHeightCapPt;

            for (var i = 0; i < batch.Count; i += colsPerRow)
            {
                var sliceCount = Math.Min(colsPerRow, batch.Count - i);
                var rowItems = new List<ExamImagePlacement>(sliceCount);
                var rowMaxH = 0d;
                for (var j = 0; j < sliceCount; j++)
                {
                    var item = batch[i + j];
                    var (w, h) = FitToBox(item, tileW, tileH, profile);
                    rowItems.Add(new ExamImagePlacement(item.Bytes, item.PixelW, item.PixelH, w, h));
                    if (h > rowMaxH) rowMaxH = h;
                }
                rows.Add(new ExamImageRow(rowItems, profile.GridGapPt, rowMaxH));
            }
            batch.Clear();
        }

        foreach (var item in decoded)
        {
            var aspect = item.PixelW / (double)item.PixelH;
            if (aspect >= profile.WideAspectThreshold)
            {
                FlushBatch();
                var maxW = Math.Min(safeColW * profile.WideWidthRatio, profile.WideMaxWidthCapPt);
                var (w, h) = FitToBox(item, maxW, profile.WideMaxHeightCapPt, profile);
                rows.Add(new ExamImageRow(
                    [new ExamImagePlacement(item.Bytes, item.PixelW, item.PixelH, w, h)],
                    profile.GridGapPt,
                    h));
            }
            else
            {
                batch.Add(item);
            }
        }
        FlushBatch();

        return rows;
    }

    private static int DecideGridColumns(int count, double colW, double gapPt)
    {
        if (count >= 4 && (colW - 3d * gapPt) / 4d >= 72d)
            return 4;
        if (count >= 3 && (colW - 2d * gapPt) / 3d >= 78d)
            return 3;
        return 2;
    }

    private static (double WidthPt, double HeightPt) FitToBox(
        DecodedImage item,
        double maxBoxW,
        double maxBoxH,
        SizeProfile profile)
    {
        var aspect = item.PixelW / (double)item.PixelH;
        double natW;
        if (item.PreferredW is > 4d && item.PreferredH is > 4d)
        {
            // 对原本很大的插图柔和压缩；本就小巧的图标不盲目缩得过小
            var rawW = item.PreferredW.Value;
            natW = rawW <= 75d ? rawW : 75d + (rawW - 75d) * profile.WordExcessScale;
        }
        else
        {
            natW = item.PixelW * 72d / profile.DefaultPixelDpi;
        }

        natW = Math.Max(16d, natW);
        var natH = natW / aspect;

        var shrink = Math.Min(maxBoxW / natW, maxBoxH / natH);
        if (shrink < 1.0d)
        {
            natW *= shrink;
            natH *= shrink;
        }

        if (natW < 16d)
        {
            natW = Math.Min(16d, maxBoxW);
            natH = natW / aspect;
        }

        return (natW, natH);
    }

    private static SizeProfile GetProfile(ExamImageSizePreset preset) => preset switch
    {
        ExamImageSizePreset.Balanced => new SizeProfile(
            WordExcessScale: 0.78d,
            DefaultPixelDpi: 165d,
            SingleWidthRatio: 0.62d,
            SingleMaxWidthCapPt: 190d,
            SingleMaxHeightCapPt: 112d,
            WideAspectThreshold: 2.05d,
            WideWidthRatio: 0.92d,
            WideMaxWidthCapPt: 335d,
            WideMaxHeightCapPt: 114d,
            GridMaxHeightCapPt: 95d,
            GridGapPt: 10d),
        ExamImageSizePreset.Large => new SizeProfile(
            WordExcessScale: 0.95d,
            DefaultPixelDpi: 130d,
            SingleWidthRatio: 0.82d,
            SingleMaxWidthCapPt: 260d,
            SingleMaxHeightCapPt: 145d,
            WideAspectThreshold: 2.05d,
            WideWidthRatio: 0.96d,
            WideMaxWidthCapPt: 400d,
            WideMaxHeightCapPt: 150d,
            GridMaxHeightCapPt: 122d,
            GridGapPt: 12d),
        _ => new SizeProfile(
            WordExcessScale: 0.55d,
            DefaultPixelDpi: 215d,
            SingleWidthRatio: 0.48d,
            SingleMaxWidthCapPt: 148d,
            SingleMaxHeightCapPt: 84d,
            WideAspectThreshold: 2.05d,
            WideWidthRatio: 0.88d,
            WideMaxWidthCapPt: 285d,
            WideMaxHeightCapPt: 86d,
            GridMaxHeightCapPt: 72d,
            GridGapPt: 8d),
    };

    private sealed record DecodedImage(byte[] Bytes, int PixelW, int PixelH, double? PreferredW, double? PreferredH);

    private sealed record SizeProfile(
        double WordExcessScale,
        double DefaultPixelDpi,
        double SingleWidthRatio,
        double SingleMaxWidthCapPt,
        double SingleMaxHeightCapPt,
        double WideAspectThreshold,
        double WideWidthRatio,
        double WideMaxWidthCapPt,
        double WideMaxHeightCapPt,
        double GridMaxHeightCapPt,
        double GridGapPt);
}
