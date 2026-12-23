using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// 手写红笔风格卷面分数渲染器：
/// 数字（0–9）、小数点、百分号、斜杠、加减号及字母等级（A–E）全部使用自信流畅的贝塞尔矢量笔锋绘制，
/// 不依赖本机是否安装手写字体，在 Windows / macOS / Linux 上保持一致的老师红笔手写质感；
/// 中文等级词（优秀 / 良好 / 中等 / 及格 / 待改进等）优先选用楷体系列并叠以轻微上扬倾斜与纸色光晕，
/// 下方配两笔起落有致的手写上扬双横线。
/// </summary>
public static class HandwrittenScoreRenderer
{
    public readonly record struct TextMetrics(
        float Width,
        float Height,
        float InkTopOffset,
        float InkBottomOffset,
        float UnderlineExtraHeight,
        float StrokeWidth,
        bool IsPureVector);

    /// <summary>判断文本是否可完全由内置手写矢量笔锋绘制。</summary>
    public static bool CanRenderPureVector(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
        {
            if (!IsVectorGlyphSupported(ch)) return false;
        }
        return true;
    }

    private static bool IsVectorGlyphSupported(char ch) => ch switch
    {
        >= '0' and <= '9' => true,
        '.' or '%' or '/' or '-' or '+' or ' ' => true,
        >= 'A' and <= 'E' => true,
        >= 'a' and <= 'e' => true,
        _ => false,
    };

    /// <summary>优先解析适合老师手写批阅的楷书/手写体中文字体，缺失时退回默认 CJK 字体。</summary>
    internal static SKTypeface? ResolveHandwrittenCjkTypeface()
    {
        var candidates = OperatingSystem.IsWindows()
            ? new[] { "STKaiti", "KaiTi", "FangSong", "STFangsong", "YouYuan", "Microsoft YaHei" }
            : OperatingSystem.IsMacOS()
                ? new[] { "Kaiti SC", "STKaiti", "Libian SC", "Songti SC", "PingFang SC" }
                : new[] { "AR PL UKai CN", "Noto Serif CJK SC", "Noto Sans CJK SC", "WenQuanYi Micro Hei" };

        foreach (var name in candidates)
        {
            var face = SKTypeface.FromFamilyName(name);
            if (face is not null && !string.IsNullOrEmpty(face.FamilyName) &&
                face.FamilyName.Contains(name, StringComparison.OrdinalIgnoreCase))
            {
                return face;
            }
            face?.Dispose();
        }

        return GradingMarkRenderer.ResolveCjkTypeface();
    }

    /// <summary>测量手写分数（含上扬双横线与轻微斜势余量）的排版尺寸。</summary>
    public static TextMetrics Measure(string text, float fontSize, SKTypeface? cjkFallback = null)
    {
        fontSize = Math.Max(14f, fontSize);
        var strokeW = Math.Max(2.2f, fontSize * 0.088f);
        var underlineExtra = Math.Max(8f, fontSize * 0.25f);

        if (string.IsNullOrEmpty(text))
            return new TextMetrics(0f, 0f, 0f, 0f, 0f, strokeW, IsPureVector: true);

        if (CanRenderPureVector(text))
        {
            var totalW = 0f;
            for (var i = 0; i < text.Length; i++)
            {
                var advance = GlyphAdvance(text[i]) * fontSize;
                totalW += advance;
                if (i < text.Length - 1)
                    totalW += GlyphSpacing(text[i], text[i + 1]) * fontSize;
            }
            // 为轻微手写斜势与起收笔出锋保留紧凑余量
            var slantPad = fontSize * 0.14f;
            var glyphH = fontSize * 0.96f;
            return new TextMetrics(
                totalW + slantPad,
                glyphH + underlineExtra,
                0f,
                glyphH,
                underlineExtra,
                strokeW,
                IsPureVector: true);
        }

        using var localFace = cjkFallback is null ? ResolveHandwrittenCjkTypeface() : null;
        var face = cjkFallback ?? localFace ?? SKTypeface.Default;
        using var font = new SKFont(face) { Size = fontSize * 0.94f, Embolden = true };
        var textW = font.MeasureText(text);
        var slantMargin = fontSize * 0.18f;
        var bodyH = fontSize * 0.94f;
        return new TextMetrics(
            textW + slantMargin,
            bodyH + underlineExtra,
            0f,
            bodyH,
            underlineExtra,
            strokeW,
            IsPureVector: false);
    }

    /// <summary>
    /// 在指定位置绘制手写风格卷面分数或等级（含纸色防遮挡光晕与上扬双横线）。
    /// <paramref name="x"/> 为文字左起点，<paramref name="baselineY"/> 为文字底部基线。
    /// </summary>
    public static void Draw(
        SKCanvas canvas,
        string text,
        float x,
        float baselineY,
        float fontSize,
        SKColor color,
        SKColor haloColor,
        SKTypeface? cjkFallback = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        if (string.IsNullOrEmpty(text)) return;

        fontSize = Math.Max(14f, fontSize);
        var metrics = Measure(text, fontSize, cjkFallback);
        var strokeW = metrics.StrokeWidth;
        var haloExtra = Math.Max(2.8f, strokeW * 0.95f);

        // 确定性种子：同一分数每次渲染完全一致，不会拖动时抖动，但相邻同数字（如 88 / 100）笔意略有不同。
        var seed = ComputeStableSeed(text);
        var mainWidth = metrics.Width;

        // 1. 主体文字：矢量手写数字 / 楷书等级
        if (metrics.IsPureVector)
        {
            DrawVectorText(canvas, text, x + fontSize * 0.05f, baselineY, fontSize, strokeW, haloExtra, color, haloColor, seed);
        }
        else
        {
            DrawCalligraphicText(canvas, text, x + fontSize * 0.06f, baselineY, fontSize, haloExtra, color, haloColor, cjkFallback);
        }

        // 2. 老师手写上扬双横线（上长下短、略带弧势与轻微倾斜）
        DrawHandwrittenDoubleUnderline(canvas, x, baselineY, mainWidth, fontSize, strokeW, haloExtra, color, haloColor, seed);
    }

    private static void DrawVectorText(
        SKCanvas canvas,
        string text,
        float startX,
        float baselineY,
        float fontSize,
        float strokeW,
        float haloExtra,
        SKColor color,
        SKColor haloColor,
        int seed)
    {
        using var haloPaint = new SKPaint
        {
            Color = haloColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokeW + haloExtra,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };
        using var inkPaint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokeW,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };
        using var nibPaint = new SKPaint
        {
            Color = new SKColor(
                (byte)Math.Max(0, color.Red - 18),
                (byte)Math.Max(0, color.Green - 12),
                (byte)Math.Max(0, color.Blue - 12),
                210),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1.2f, strokeW * 0.56f),
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };

        // 整体轻微向右倾、微向上扬（模拟批阅时执笔快写的自然节奏）
        var topY = baselineY - fontSize * 0.90f;
        var midY = baselineY - fontSize * 0.45f;
        canvas.Save();
        canvas.Translate(startX, midY);
        canvas.RotateDegrees(-3.2f);
        canvas.Skew(-0.11f, -0.02f);
        canvas.Translate(-startX, -midY);

        var cursorX = startX;
        var paths = new List<(SKPath Path, float WeightFactor)>(text.Length * 3);

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            var adv = GlyphAdvance(ch) * fontSize;
            var h = fontSize * 0.90f;

            if (ch != ' ')
            {
                // 极细微的逐字高低 / 倾角 / 缩放差异，让 88 / 99 / 100 呈现真实手写节奏
                var j1 = StableNoise(seed, i, 1); // -1..1
                var j2 = StableNoise(seed, i, 2);
                var j3 = StableNoise(seed, i, 3);

                var scaleY = 1f + j1 * 0.032f;
                var scaleX = 1f + j2 * 0.028f;
                var dy = j3 * fontSize * 0.028f;
                var rot = j2 * 2.3f;

                var gx = cursorX;
                var gy = topY + dy;
                var cx = gx + adv * 0.5f;
                var cy = gy + h * 0.5f;

                var m = SKMatrix.CreateScaleTranslation(scaleX, scaleY, cx * (1f - scaleX), cy * (1f - scaleY));
                m = m.PostConcat(SKMatrix.CreateRotationDegrees(rot, cx, cy));

                var rawStrokes = BuildGlyphStrokes(ch, gx, gy, adv, h);
                foreach (var (raw, weight) in rawStrokes)
                {
                    raw.Transform(m);
                    paths.Add((raw, weight));
                }
            }

            cursorX += adv;
            if (i < text.Length - 1)
                cursorX += GlyphSpacing(ch, text[i + 1]) * fontSize;
        }

        // 分层落笔：先纸色光晕 → 再主墨色 → 再稍细的深墨笔芯，呈现圆珠笔/红笔饱满的笔压感
        foreach (var (path, w) in paths)
        {
            haloPaint.StrokeWidth = strokeW * w + haloExtra;
            canvas.DrawPath(path, haloPaint);
        }
        foreach (var (path, w) in paths)
        {
            inkPaint.StrokeWidth = strokeW * w;
            canvas.DrawPath(path, inkPaint);
        }
        foreach (var (path, w) in paths)
        {
            nibPaint.StrokeWidth = Math.Max(1.0f, strokeW * w * 0.52f);
            canvas.DrawPath(path, nibPaint);
        }

        foreach (var (path, _) in paths)
            path.Dispose();

        canvas.Restore();
    }

    private static void DrawCalligraphicText(
        SKCanvas canvas,
        string text,
        float x,
        float baselineY,
        float fontSize,
        float haloExtra,
        SKColor color,
        SKColor haloColor,
        SKTypeface? cjkFallback)
    {
        using var localFace = cjkFallback is null ? ResolveHandwrittenCjkTypeface() : null;
        var face = cjkFallback ?? localFace ?? SKTypeface.Default;
        using var font = new SKFont(face) { Size = fontSize * 0.94f, Embolden = true };

        var midY = baselineY - fontSize * 0.42f;
        canvas.Save();
        canvas.Translate(x, midY);
        canvas.RotateDegrees(-3.6f);
        canvas.Skew(-0.12f, -0.025f);
        canvas.Translate(-x, -midY);

        using var haloPaint = new SKPaint
        {
            Color = haloColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(3.2f, haloExtra * 1.15f),
            StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true,
        };
        using var inkPaint = new SKPaint
        {
            Color = color,
            IsAntialias = true,
        };

        canvas.DrawText(text, x, baselineY, font, haloPaint);
        canvas.DrawText(text, x, baselineY, font, inkPaint);
        canvas.Restore();
    }

    private static void DrawHandwrittenDoubleUnderline(
        SKCanvas canvas,
        float x,
        float baselineY,
        float width,
        float fontSize,
        float strokeW,
        float haloExtra,
        SKColor color,
        SKColor haloColor,
        int seed)
    {
        var j = StableNoise(seed, 99, 1);
        var line1W = Math.Max(2.0f, strokeW * 0.80f);
        var line2W = Math.Max(1.6f, strokeW * 0.62f);

        var startX1 = x - fontSize * 0.06f;
        var endX1 = x + width + fontSize * 0.11f;
        var rise = Math.Min(fontSize * 0.24f, width * 0.048f);
        var y1L = baselineY + fontSize * 0.12f;
        var y1R = baselineY + fontSize * (0.09f + j * 0.012f) - rise;

        using var line1 = new SKPath();
        line1.MoveTo(startX1, y1L);
        line1.QuadTo(
            (startX1 + endX1) * 0.46f,
            (y1L + y1R) * 0.5f + fontSize * 0.024f,
            endX1,
            y1R);

        var startX2 = x + fontSize * 0.03f;
        var endX2 = x + width * 0.92f + fontSize * 0.05f;
        var y2L = y1L + fontSize * 0.105f;
        var y2R = y1R + fontSize * 0.095f;

        using var line2 = new SKPath();
        line2.MoveTo(startX2, y2L);
        line2.QuadTo(
            (startX2 + endX2) * 0.52f,
            (y2L + y2R) * 0.5f + fontSize * 0.018f,
            endX2,
            y2R);

        using var halo = new SKPaint
        {
            Color = haloColor,
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true,
        };
        using var ink = new SKPaint
        {
            Color = color.WithAlpha(242),
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true,
        };

        halo.StrokeWidth = line1W + haloExtra * 0.72f;
        canvas.DrawPath(line1, halo);
        halo.StrokeWidth = line2W + haloExtra * 0.65f;
        canvas.DrawPath(line2, halo);

        ink.StrokeWidth = line1W;
        canvas.DrawPath(line1, ink);
        ink.StrokeWidth = line2W;
        canvas.DrawPath(line2, ink);
    }

    private static float GlyphAdvance(char ch) => char.ToUpperInvariant(ch) switch
    {
        '1' => 0.34f,
        '.' => 0.22f,
        ' ' => 0.24f,
        '%' => 0.74f,
        '/' => 0.44f,
        '-' => 0.42f,
        '+' => 0.48f,
        '0' => 0.54f,
        '2' => 0.54f,
        '3' => 0.52f,
        '4' => 0.56f,
        '5' => 0.52f,
        '6' => 0.54f,
        '7' => 0.50f,
        '8' => 0.54f,
        '9' => 0.54f,
        'A' => 0.62f,
        'B' => 0.58f,
        'C' => 0.54f,
        'D' => 0.58f,
        'E' => 0.52f,
        _ => 0.55f,
    };

    private static float GlyphSpacing(char prev, char next)
    {
        if (prev == ' ' || next == ' ') return 0.02f;
        if (prev == '.' || next == '.') return 0.02f;
        if (prev == '1' || next == '1') return 0.055f;
        if (next == '%') return 0.07f;
        return 0.065f;
    }

    /// <summary>在给定字框 (x, y, w, h) 内构造自然的老师手写矢量笔画。</summary>
    private static List<(SKPath Path, float Weight)> BuildGlyphStrokes(char ch, float x, float y, float w, float h)
    {
        var list = new List<(SKPath, float)>(3);
        SKPath P()
        {
            var p = new SKPath();
            return p;
        }

        float X(float nx) => x + nx * w;
        float Y(float ny) => y + ny * h;

        switch (char.ToUpperInvariant(ch))
        {
            case '0':
            {
                var p = P();
                p.MoveTo(X(0.58f), Y(0.05f));
                p.CubicTo(X(0.18f), Y(0.04f), X(0.06f), Y(0.36f), X(0.12f), Y(0.66f));
                p.CubicTo(X(0.18f), Y(0.96f), X(0.54f), Y(1.00f), X(0.76f), Y(0.84f));
                p.CubicTo(X(0.96f), Y(0.66f), X(0.98f), Y(0.28f), X(0.74f), Y(0.10f));
                p.CubicTo(X(0.66f), Y(0.04f), X(0.54f), Y(0.04f), X(0.47f), Y(0.10f));
                list.Add((p, 1.0f));
                break;
            }
            case '1':
            {
                var p = P();
                p.MoveTo(X(0.22f), Y(0.24f));
                p.QuadTo(X(0.42f), Y(0.14f), X(0.58f), Y(0.04f));
                p.CubicTo(X(0.57f), Y(0.36f), X(0.55f), Y(0.68f), X(0.54f), Y(0.96f));
                list.Add((p, 1.08f));
                break;
            }
            case '2':
            {
                var p = P();
                p.MoveTo(X(0.14f), Y(0.26f));
                p.CubicTo(X(0.24f), Y(0.01f), X(0.84f), Y(-0.02f), X(0.86f), Y(0.24f));
                p.CubicTo(X(0.88f), Y(0.46f), X(0.40f), Y(0.72f), X(0.08f), Y(0.94f));
                p.CubicTo(X(0.38f), Y(0.89f), X(0.68f), Y(0.96f), X(0.94f), Y(0.88f));
                list.Add((p, 1.0f));
                break;
            }
            case '3':
            {
                var p = P();
                p.MoveTo(X(0.18f), Y(0.16f));
                p.CubicTo(X(0.42f), Y(0.00f), X(0.86f), Y(0.03f), X(0.84f), Y(0.25f));
                p.CubicTo(X(0.82f), Y(0.40f), X(0.56f), Y(0.46f), X(0.36f), Y(0.47f));
                p.CubicTo(X(0.70f), Y(0.46f), X(0.94f), Y(0.58f), X(0.88f), Y(0.78f));
                p.CubicTo(X(0.81f), Y(0.99f), X(0.34f), Y(1.00f), X(0.10f), Y(0.83f));
                list.Add((p, 1.0f));
                break;
            }
            case '4':
            {
                var p1 = P();
                p1.MoveTo(X(0.56f), Y(0.06f));
                p1.QuadTo(X(0.32f), Y(0.38f), X(0.08f), Y(0.63f));
                p1.QuadTo(X(0.50f), Y(0.60f), X(0.95f), Y(0.56f));
                list.Add((p1, 0.98f));

                var p2 = P();
                p2.MoveTo(X(0.69f), Y(0.10f));
                p2.CubicTo(X(0.68f), Y(0.40f), X(0.66f), Y(0.70f), X(0.65f), Y(0.96f));
                list.Add((p2, 1.06f));
                break;
            }
            case '5':
            {
                var p1 = P();
                p1.MoveTo(X(0.29f), Y(0.10f));
                p1.QuadTo(X(0.25f), Y(0.32f), X(0.22f), Y(0.50f));
                p1.CubicTo(X(0.58f), Y(0.36f), X(0.93f), Y(0.48f), X(0.88f), Y(0.73f));
                p1.CubicTo(X(0.83f), Y(0.96f), X(0.38f), Y(1.01f), X(0.10f), Y(0.85f));
                list.Add((p1, 1.0f));

                var p2 = P();
                p2.MoveTo(X(0.26f), Y(0.11f));
                p2.QuadTo(X(0.58f), Y(0.08f), X(0.88f), Y(0.04f));
                list.Add((p2, 0.94f));
                break;
            }
            case '6':
            {
                var p = P();
                p.MoveTo(X(0.74f), Y(0.05f));
                p.CubicTo(X(0.38f), Y(0.12f), X(0.08f), Y(0.46f), X(0.13f), Y(0.76f));
                p.CubicTo(X(0.18f), Y(1.00f), X(0.64f), Y(1.00f), X(0.84f), Y(0.79f));
                p.CubicTo(X(0.96f), Y(0.65f), X(0.88f), Y(0.47f), X(0.60f), Y(0.46f));
                p.CubicTo(X(0.34f), Y(0.45f), X(0.18f), Y(0.56f), X(0.14f), Y(0.70f));
                list.Add((p, 1.0f));
                break;
            }
            case '7':
            {
                var p = P();
                p.MoveTo(X(0.12f), Y(0.14f));
                p.QuadTo(X(0.48f), Y(0.07f), X(0.88f), Y(0.06f));
                p.CubicTo(X(0.72f), Y(0.34f), X(0.50f), Y(0.68f), X(0.36f), Y(0.96f));
                list.Add((p, 1.03f));
                break;
            }
            case '8':
            {
                var p = P();
                p.MoveTo(X(0.54f), Y(0.45f));
                p.CubicTo(X(0.16f), Y(0.38f), X(0.16f), Y(0.05f), X(0.52f), Y(0.04f));
                p.CubicTo(X(0.86f), Y(0.03f), X(0.88f), Y(0.32f), X(0.54f), Y(0.45f));
                p.CubicTo(X(0.14f), Y(0.58f), X(0.08f), Y(0.91f), X(0.46f), Y(0.96f));
                p.CubicTo(X(0.84f), Y(1.01f), X(0.94f), Y(0.68f), X(0.60f), Y(0.48f));
                list.Add((p, 1.0f));
                break;
            }
            case '9':
            {
                var p = P();
                p.MoveTo(X(0.80f), Y(0.24f));
                p.CubicTo(X(0.72f), Y(0.01f), X(0.20f), Y(0.02f), X(0.14f), Y(0.29f));
                p.CubicTo(X(0.09f), Y(0.51f), X(0.45f), Y(0.57f), X(0.78f), Y(0.35f));
                p.MoveTo(X(0.81f), Y(0.24f));
                p.CubicTo(X(0.73f), Y(0.55f), X(0.56f), Y(0.82f), X(0.34f), Y(0.97f));
                list.Add((p, 1.02f));
                break;
            }
            case '.':
            {
                var p = P();
                p.MoveTo(X(0.46f), Y(0.84f));
                p.QuadTo(X(0.56f), Y(0.88f), X(0.49f), Y(0.94f));
                list.Add((p, 1.45f));
                break;
            }
            case '%':
            {
                var o1 = P();
                o1.AddOval(new SKRect(X(0.08f), Y(0.12f), X(0.38f), Y(0.38f)));
                list.Add((o1, 0.78f));

                var slash = P();
                slash.MoveTo(X(0.86f), Y(0.08f));
                slash.QuadTo(X(0.48f), Y(0.48f), X(0.14f), Y(0.94f));
                list.Add((slash, 0.88f));

                var o2 = P();
                o2.AddOval(new SKRect(X(0.60f), Y(0.64f), X(0.90f), Y(0.90f)));
                list.Add((o2, 0.78f));
                break;
            }
            case '/':
            {
                var p = P();
                p.MoveTo(X(0.84f), Y(0.06f));
                p.QuadTo(X(0.50f), Y(0.50f), X(0.16f), Y(0.95f));
                list.Add((p, 0.90f));
                break;
            }
            case '-':
            {
                var p = P();
                p.MoveTo(X(0.12f), Y(0.52f));
                p.QuadTo(X(0.50f), Y(0.49f), X(0.88f), Y(0.48f));
                list.Add((p, 0.95f));
                break;
            }
            case '+':
            {
                var hLine = P();
                hLine.MoveTo(X(0.12f), Y(0.52f));
                hLine.QuadTo(X(0.50f), Y(0.49f), X(0.88f), Y(0.48f));
                list.Add((hLine, 0.92f));

                var vLine = P();
                vLine.MoveTo(X(0.50f), Y(0.24f));
                vLine.QuadTo(X(0.49f), Y(0.50f), X(0.48f), Y(0.78f));
                list.Add((vLine, 0.92f));
                break;
            }
            case 'A':
            {
                var p1 = P();
                p1.MoveTo(X(0.12f), Y(0.94f));
                p1.QuadTo(X(0.32f), Y(0.46f), X(0.52f), Y(0.06f));
                p1.QuadTo(X(0.68f), Y(0.48f), X(0.88f), Y(0.94f));
                list.Add((p1, 1.04f));

                var bar = P();
                bar.MoveTo(X(0.24f), Y(0.62f));
                bar.QuadTo(X(0.54f), Y(0.58f), X(0.80f), Y(0.56f));
                list.Add((bar, 0.94f));
                break;
            }
            case 'B':
            {
                var stem = P();
                stem.MoveTo(X(0.20f), Y(0.08f));
                stem.QuadTo(X(0.19f), Y(0.52f), X(0.18f), Y(0.94f));
                list.Add((stem, 1.04f));

                var loops = P();
                loops.MoveTo(X(0.16f), Y(0.11f));
                loops.CubicTo(X(0.76f), Y(0.02f), X(0.84f), Y(0.42f), X(0.24f), Y(0.49f));
                loops.CubicTo(X(0.90f), Y(0.46f), X(0.94f), Y(0.92f), X(0.18f), Y(0.92f));
                list.Add((loops, 0.98f));
                break;
            }
            case 'C':
            {
                var p = P();
                p.MoveTo(X(0.86f), Y(0.20f));
                p.CubicTo(X(0.66f), Y(0.00f), X(0.16f), Y(0.08f), X(0.14f), Y(0.52f));
                p.CubicTo(X(0.12f), Y(0.92f), X(0.60f), Y(1.02f), X(0.88f), Y(0.78f));
                list.Add((p, 1.02f));
                break;
            }
            case 'D':
            {
                var stem = P();
                stem.MoveTo(X(0.20f), Y(0.08f));
                stem.QuadTo(X(0.19f), Y(0.52f), X(0.18f), Y(0.94f));
                list.Add((stem, 1.04f));

                var arc = P();
                arc.MoveTo(X(0.14f), Y(0.10f));
                arc.CubicTo(X(0.88f), Y(0.02f), X(0.96f), Y(0.88f), X(0.14f), Y(0.92f));
                list.Add((arc, 0.98f));
                break;
            }
            case 'E':
            {
                var backbone = P();
                backbone.MoveTo(X(0.82f), Y(0.08f));
                backbone.QuadTo(X(0.48f), Y(0.08f), X(0.20f), Y(0.11f));
                backbone.QuadTo(X(0.19f), Y(0.52f), X(0.18f), Y(0.92f));
                backbone.QuadTo(X(0.54f), Y(0.90f), X(0.88f), Y(0.88f));
                list.Add((backbone, 1.0f));

                var mid = P();
                mid.MoveTo(X(0.20f), Y(0.50f));
                mid.QuadTo(X(0.48f), Y(0.48f), X(0.72f), Y(0.47f));
                list.Add((mid, 0.92f));
                break;
            }
        }

        return list;
    }

    private static int ComputeStableSeed(string text)
    {
        var hash = 2166136261u;
        foreach (var ch in text)
        {
            hash ^= ch;
            hash *= 16777619u;
        }
        return (int)(hash & 0x7FFF_FFFFu);
    }

    private static float StableNoise(int seed, int index, int channel)
    {
        unchecked
        {
            var v = (uint)(seed ^ (index * 73856093) ^ (channel * 19349663));
            v ^= v >> 13;
            v *= 1274126177u;
            v ^= v >> 16;
            return ((v & 0xFFFFu) / 32767.5f) - 1f;
        }
    }
}
