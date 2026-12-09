using SkiaSharp;

namespace TeachCraft.Core.Tools;

public static class CertificateRenderer
{
    public const int PreviewWidth = 1200;

    /// <summary>预览 PNG 的 zlib 级别：无损，只换编码耗时与字节数；预览图不落盘，优先响应速度。</summary>
    private const int PreviewPngLevel = 3;

    // 拖动手柄时预览会连续重绘：底图按「路径 + 修改时间 + 长度 + 预览宽度」缓存一次，
    // 并预先缩到预览尺寸。不这么做每帧都要解码整张底图再做一次立方重采样
    // （实测单帧约 47ms；预缩放后 1:1 绘制加编码约 17ms）。
    private static readonly object PreviewTemplateGate = new();
    private static SKBitmap? _previewTemplate;
    private static string? _previewTemplateKey;

    private static SKBitmap PreviewTemplate(string path, int previewWidth)
    {
        var targetWidth = Math.Max(1, previewWidth);
        string key;
        try
        {
            var info = new FileInfo(path);
            key = $"{info.FullName}|{info.LastWriteTimeUtc.Ticks}|{info.Length}|{targetWidth}";
        }
        catch (Exception)
        {
            key = $"{path}|{targetWidth}";
        }

        if (_previewTemplate is not null && string.Equals(_previewTemplateKey, key, StringComparison.Ordinal))
            return _previewTemplate;

        using var full = ImageToolbox.Load(path);
        var targetHeight = Math.Max(1, (int)Math.Round(full.Height * (double)targetWidth / full.Width));
        var scaled = new SKBitmap(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(scaled))
        using (var image = SKImage.FromBitmap(full))
        {
            canvas.DrawImage(image,
                new SKRect(0, 0, full.Width, full.Height),
                new SKRect(0, 0, targetWidth, targetHeight),
                new SKSamplingOptions(SKCubicResampler.Mitchell));
        }

        _previewTemplate?.Dispose();
        _previewTemplate = scaled;
        _previewTemplateKey = key;
        return scaled;
    }

    public static CertificatePreviewPage RenderPreview(
        string templatePath, CertificateRecord record, CertificateTextPlacement placement, int previewWidth = PreviewWidth)
    {
        placement = placement.Clamp();
        // 整个预览在锁内完成：缓存底图被换掉时不会有另一帧还在画旧位图。
        lock (PreviewTemplateGate)
        {
            var template = PreviewTemplate(templatePath, previewWidth);
            var metrics = CertificatePageGeometry.Measure(new SKSize(template.Width, template.Height));
            var scale = Math.Max(1, previewWidth) / metrics.PageWidth;
            var width = Math.Max(1, (int)Math.Round(metrics.PageWidth * scale));
            var height = Math.Max(1, (int)Math.Round(metrics.PageHeight * scale));
            using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(bitmap))
            using (var image = SKImage.FromBitmap(template))
            {
                canvas.Clear(SKColors.White);
                canvas.Scale(scale);
                // 底图已预缩到预览尺寸，这里是 1:1 贴图；立方采样在 1:1 时仍走重采样慢路径
                // （实测 21ms 对 2ms），预览改用线性采样，肉眼看不出差别。
                DrawCertificate(canvas, image, metrics, record, placement,
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            }

            using var pixmap = bitmap.PeekPixels();
            using var encoded = pixmap.Encode(
                new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, PreviewPngLevel));
            if (encoded is null) throw new ToolboxException("奖状预览生成失败，请重试。");
            return new CertificatePreviewPage(encoded.ToArray(), width, height,
                $"A4 {(metrics.IsLandscape ? "横向" : "纵向")} · 底图等比铺放 · 预览 {width}×{height}");
        }
    }

    public static string RenderPdf(CertificateRenderRequest request, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (request.Records.Count == 0) throw new ToolboxException("名单中没有可生成的奖状记录。");
        if (!File.Exists(request.TemplatePath)) throw new ToolboxException("找不到奖状底图，请重新选择。");
        if (!File.Exists(request.RosterPath)) throw new ToolboxException("找不到获奖名单工作簿，请重新选择。");
        if (SourcesOverlap(request.OutputPath, request.TemplatePath, request.RosterPath))
            throw new ToolboxException("输出文件不能覆盖奖状底图或名单工作簿，请换一个文件名。");

        cancellationToken.ThrowIfCancellationRequested();
        var placement = request.Placement.Clamp();
        using var template = ImageToolbox.Load(request.TemplatePath);
        var metrics = CertificatePageGeometry.Measure(new SKSize(template.Width, template.Height));
        using var templateImage = SKImage.FromBitmap(template);
        var directory = Path.GetDirectoryName(Path.GetFullPath(request.OutputPath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory ?? Path.GetTempPath(), $".{Guid.NewGuid():N}.certificate.tmp.pdf");
        var ownsTemporary = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
            {
                ownsTemporary = true;
                using var document = SKDocument.CreatePdf(stream);
                for (var index = 0; index < request.Records.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var canvas = document.BeginPage(metrics.PageWidth, metrics.PageHeight);
                    canvas.Clear(SKColors.White);
                    DrawCertificate(canvas, templateImage, metrics, request.Records[index], placement);
                    document.EndPage();
                    progress?.Report((index + 1) * 100 / request.Records.Count);
                }
                document.Close();
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, request.OutputPath, overwrite: false);
            ownsTemporary = false;
            return $"已生成 {request.Records.Count} 张奖状 · {Path.GetFileName(request.OutputPath)}";
        }
        finally
        {
            if (ownsTemporary) File.Delete(temporary);
        }
    }

    internal static void DrawCertificate(SKCanvas canvas, SKImage template, CertificatePageMetrics metrics,
        CertificateRecord record, CertificateTextPlacement placement)
        => DrawCertificate(canvas, template, metrics, record, placement,
            new SKSamplingOptions(SKCubicResampler.Mitchell));

    internal static void DrawCertificate(SKCanvas canvas, SKImage template, CertificatePageMetrics metrics,
        CertificateRecord record, CertificateTextPlacement placement, SKSamplingOptions sampling)
    {
        var source = new SKRect(0, 0, template.Width, template.Height);
        canvas.DrawImage(template, source, metrics.TemplateRect, sampling);
        DrawField(canvas, metrics.TemplateRect, record.Name, placement.NameX, placement.NameY,
            placement.NameFontScale, SKFontStyle.Bold);
        DrawField(canvas, metrics.TemplateRect, record.Award, placement.AwardX, placement.AwardY,
            placement.AwardFontScale, SKFontStyle.Normal);
    }

    private static void DrawField(SKCanvas canvas, SKRect templateRect, string text, double x, double y,
        double scale, SKFontStyle style)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var typeface = ImageToolbox.ResolveCjkTypeface(style);
        using var font = new SKFont(typeface);
        font.Size = CertificatePageGeometry.FitFontSize(templateRect, scale, text, font);
        font.Edging = SKFontEdging.Antialias;
        var anchor = CertificatePageGeometry.Anchor(templateRect, x, y);
        var metrics = font.Metrics;
        var baseline = anchor.Y - (metrics.Ascent + metrics.Descent) / 2f;
        using var paint = new SKPaint { Color = new SKColor(20, 20, 19), IsAntialias = true };
        canvas.DrawText(text, anchor.X, baseline, SKTextAlign.Center, font, paint);
    }

    private static bool SourcesOverlap(string output, string templatePath, string rosterPath) =>
        string.Equals(Path.GetFullPath(output), Path.GetFullPath(templatePath), StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.GetFullPath(output), Path.GetFullPath(rosterPath), StringComparison.OrdinalIgnoreCase);
}
