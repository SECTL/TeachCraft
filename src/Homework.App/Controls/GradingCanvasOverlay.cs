using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Homework.App.Grading;
using Homework.Core.Grading;
using TeachCraft.Shared;

namespace Homework.App.Controls;

/// <summary>
/// 作业画布上的矢量交互批改层：叠在透明标记位图之上，负责四件事——
/// 1) 显示精细题目区域框与题号角标，保持学生手写笔迹清晰不被遮挡；
/// 2) 批改进行中对「正在分析的那一题」绘制取景角标与柔和扫描光束（减弱动效时静态展示）；
/// 3) 鼠标悬停或选中某道题时显示纸墨浮层摘要（作答 / 答案 / 置信度）；
/// 4) 点击题目区域即选中并联动右侧「逐题复核」，点在区域外则放行平移。
/// </summary>
public sealed class GradingCanvasOverlay : Control
{
    public static readonly StyledProperty<IReadOnlyList<GradingCanvasItem>?> ItemsProperty =
        AvaloniaProperty.Register<GradingCanvasOverlay, IReadOnlyList<GradingCanvasItem>?>(nameof(Items));

    public static readonly StyledProperty<GradingCanvasActiveQuestion?> ActiveLiveQuestionProperty =
        AvaloniaProperty.Register<GradingCanvasOverlay, GradingCanvasActiveQuestion?>(nameof(ActiveLiveQuestion));

    public static readonly StyledProperty<string?> SelectedQuestionIdProperty =
        AvaloniaProperty.Register<GradingCanvasOverlay, string?>(nameof(SelectedQuestionId));

    public static readonly StyledProperty<string?> HoveredQuestionIdProperty =
        AvaloniaProperty.Register<GradingCanvasOverlay, string?>(nameof(HoveredQuestionId));

    public static readonly StyledProperty<bool> ShowRegionFramesProperty =
        AvaloniaProperty.Register<GradingCanvasOverlay, bool>(nameof(ShowRegionFrames), true);

    private const double ScanCycleMs = 1500;

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
    private static readonly Typeface MonoFace = new("Anthropic Mono, Consolas, Menlo, monospace");
    private static readonly Typeface UiFace = new("Microsoft YaHei UI, Microsoft YaHei, PingFang SC, sans-serif");

    private static readonly IPen ScanFramePen = new Pen(GradingPalette.AccentBrush, 1.5);
    private static readonly IPen ScanCornerPen = new Pen(GradingPalette.AccentBrush, 2.5, lineCap: PenLineCap.Round);
    private static readonly IBrush ScanTintBrush = new SolidColorBrush(Color.FromArgb(0x14, 0xD9, 0x77, 0x57));
    private static readonly IBrush ScanBeamBrush = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.FromArgb(0x00, 0xD9, 0x77, 0x57), 0),
            new GradientStop(Color.FromArgb(0x38, 0xD9, 0x77, 0x57), 0.72),
            new GradientStop(Color.FromArgb(0x99, 0xD9, 0x77, 0x57), 1),
        ],
    };
    private static readonly IBrush ScanPillBg = new SolidColorBrush(Color.FromArgb(0xEC, 0x14, 0x14, 0x13));
    private static readonly IBrush CalloutBg = new SolidColorBrush(Color.FromArgb(0xF6, 0xFA, 0xF9, 0xF5));
    private static readonly IPen CalloutBorderPen = new Pen(GradingPalette.LineBrush, 1);
    private static readonly IBrush TagBg = new SolidColorBrush(Color.FromArgb(0xEC, 0xFA, 0xF9, 0xF5));
    private static readonly IPen HaloPen = new Pen(new SolidColorBrush(Color.FromArgb(0xD9, 0xFA, 0xF9, 0xF5)), 3.5);
    private static readonly DashStyle ReviewDashStyle = new([4, 3], 0);

    private sealed record SemanticBrushes(
        Color BaseColor,
        IBrush Solid,
        IBrush FillSelected,
        IBrush FillHover,
        IBrush FillSubtle,
        IPen StrokeSelected,
        IPen StrokeSelectedBracket,
        IPen StrokeHover,
        IPen StrokeRest,
        IPen StrokeReviewDashed,
        IPen TagBorder,
        IPen TagEmphasizedBorder);

    private static readonly SemanticBrushes MossSet = BuildSet(GradingPalette.MossColor);
    private static readonly SemanticBrushes CrimsonSet = BuildSet(GradingPalette.CrimsonColor);
    private static readonly SemanticBrushes AccentSet = BuildSet(GradingPalette.AccentColor);
    private static readonly SemanticBrushes StoneSet = BuildSet(GradingPalette.StoneColor);

    private static SemanticBrushes BuildSet(Color c)
    {
        var solid = new SolidColorBrush(c);
        return new SemanticBrushes(
            BaseColor: c,
            Solid: solid,
            FillSelected: new SolidColorBrush(Color.FromArgb(0x1A, c.R, c.G, c.B)),
            FillHover: new SolidColorBrush(Color.FromArgb(0x12, c.R, c.G, c.B)),
            FillSubtle: new SolidColorBrush(Color.FromArgb(0x0B, c.R, c.G, c.B)),
            StrokeSelected: new Pen(new SolidColorBrush(Color.FromArgb(0xF2, c.R, c.G, c.B)), 2.0),
            StrokeSelectedBracket: new Pen(solid, 2.5, lineCap: PenLineCap.Round),
            StrokeHover: new Pen(new SolidColorBrush(Color.FromArgb(0xCC, c.R, c.G, c.B)), 1.6),
            StrokeRest: new Pen(new SolidColorBrush(Color.FromArgb(0x52, c.R, c.G, c.B)), 1.0),
            StrokeReviewDashed: new Pen(new SolidColorBrush(Color.FromArgb(0xC4, c.R, c.G, c.B)), 1.35, ReviewDashStyle),
            TagBorder: new Pen(new SolidColorBrush(Color.FromArgb(0x99, c.R, c.G, c.B)), 1.0),
            TagEmphasizedBorder: new Pen(GradingPalette.PaperBrush, 1.0));
    }

    private static SemanticBrushes BrushesFor(GradingResult result)
    {
        if (result.NeedsManualReview || result.Verdict == GradingVerdict.Unreadable) return AccentSet;
        if (result.Unstable) return StoneSet;
        return result.Verdict switch
        {
            GradingVerdict.Correct => MossSet,
            GradingVerdict.Incorrect => CrimsonSet,
            GradingVerdict.Partial => AccentSet,
            _ => StoneSet,
        };
    }

    private DispatcherTimer? _scanTimer;
    private Stopwatch? _scanClock;
    private double _scanPhase;

    public event EventHandler<string>? QuestionClicked;

    static GradingCanvasOverlay()
    {
        AffectsRender<GradingCanvasOverlay>(
            ItemsProperty,
            ActiveLiveQuestionProperty,
            SelectedQuestionIdProperty,
            HoveredQuestionIdProperty,
            ShowRegionFramesProperty);
    }

    public IReadOnlyList<GradingCanvasItem>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public GradingCanvasActiveQuestion? ActiveLiveQuestion
    {
        get => GetValue(ActiveLiveQuestionProperty);
        set => SetValue(ActiveLiveQuestionProperty, value);
    }

    public string? SelectedQuestionId
    {
        get => GetValue(SelectedQuestionIdProperty);
        set => SetValue(SelectedQuestionIdProperty, value);
    }

    public string? HoveredQuestionId
    {
        get => GetValue(HoveredQuestionIdProperty);
        set => SetValue(HoveredQuestionIdProperty, value);
    }

    public bool ShowRegionFrames
    {
        get => GetValue(ShowRegionFramesProperty);
        set => SetValue(ShowRegionFramesProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncScanTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopScanTimer();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActiveLiveQuestionProperty) SyncScanTimer();
    }

    private void SyncScanTimer()
    {
        if (ActiveLiveQuestion is null || MotionPreference.ReduceMotion || VisualRoot is null)
        {
            StopScanTimer();
            _scanPhase = 0;
            InvalidateVisual();
            return;
        }

        if (_scanTimer is null)
        {
            _scanTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            _scanTimer.Tick += OnScanTick;
            _scanClock = Stopwatch.StartNew();
        }
        else
        {
            _scanClock?.Restart();
        }

        if (!_scanTimer.IsEnabled) _scanTimer.Start();
    }

    private void OnScanTick(object? sender, EventArgs e)
    {
        if (ActiveLiveQuestion is null || MotionPreference.ReduceMotion || VisualRoot is null)
        {
            StopScanTimer();
            return;
        }

        _scanPhase = (_scanClock!.Elapsed.TotalMilliseconds % ScanCycleMs) / ScanCycleMs;
        InvalidateVisual();
    }

    private void StopScanTimer() => _scanTimer?.Stop();

    // ----------------------------- 指针命中（小区域优先，点空白放行平移） -----------------------------

    public string? HitTestQuestion(Point point)
    {
        var items = Items;
        var size = Bounds.Size;
        if (items is null || items.Count == 0 || size.Width <= 0 || size.Height <= 0)
            return null;

        string? bestId = null;
        var bestArea = double.MaxValue;
        foreach (var item in items)
        {
            var rect = ToPixelRect(item.Result.Rect, size);
            if (rect.Width <= 0 || rect.Height <= 0 || !rect.Contains(point)) continue;
            var area = rect.Width * rect.Height;
            if (area < bestArea)
            {
                bestArea = area;
                bestId = item.QuestionId;
            }
        }
        return bestId;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var hit = HitTestQuestion(e.GetPosition(this));
        if (!string.Equals(HoveredQuestionId, hit, StringComparison.Ordinal))
            HoveredQuestionId = hit;
        Cursor = hit is not null ? HandCursor : ArrowCursor;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (HoveredQuestionId is not null) HoveredQuestionId = null;
        Cursor = ArrowCursor;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var hit = HitTestQuestion(e.GetPosition(this));
        if (hit is null) return;

        SelectedQuestionId = hit;
        QuestionClicked?.Invoke(this, hit);
        e.Handled = true;
    }

    // ----------------------------- 绘制 -----------------------------

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var size = Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0) return;

        // 透明命中层：只让有已批题的区域接管点击 / 悬停。
        var items = Items;
        if (items is { Count: > 0 })
            context.FillRectangle(Brushes.Transparent, new Rect(size));

        var selectedId = SelectedQuestionId;
        var hoveredId = HoveredQuestionId;
        GradingCanvasItem? activeCalloutItem = null;
        Rect activeCalloutRect = default;

        if (items is { Count: > 0 })
        {
            foreach (var item in items)
            {
                var pixel = ToPixelRect(item.Result.Rect, size);
                if (pixel.Width <= 1 || pixel.Height <= 1) continue;

                var isSelected = string.Equals(item.QuestionId, selectedId, StringComparison.Ordinal);
                var isHovered = string.Equals(item.QuestionId, hoveredId, StringComparison.Ordinal);
                var isAttention = item.Result.NeedsManualReview || item.Result.Unstable;

                if (ShowRegionFrames || isSelected || isHovered || isAttention)
                {
                    DrawQuestionFrame(context, item, pixel, isSelected, isHovered);
                }

                if (isSelected || isHovered)
                {
                    // 悬停优先于纯选中，避免同时弹两个浮层互相遮挡。
                    if (isHovered || activeCalloutItem is null)
                    {
                        activeCalloutItem = item;
                        activeCalloutRect = pixel;
                    }
                }
            }
        }

        if (ActiveLiveQuestion is { } live)
            DrawLiveScanner(context, live, size);

        if (activeCalloutItem is not null && (ActiveLiveQuestion is null || HoveredQuestionId is not null))
            DrawInspectionCallout(context, activeCalloutItem, activeCalloutRect, size);
    }

    private static void DrawQuestionFrame(
        DrawingContext context, GradingCanvasItem item, Rect pixel, bool isSelected, bool isHovered)
    {
        var result = item.Result;
        var set = BrushesFor(result);

        var fill = isSelected ? set.FillSelected
            : isHovered ? set.FillHover
            : (result.NeedsManualReview || result.Verdict == GradingVerdict.Incorrect) ? set.FillSubtle
            : null;
        if (fill is not null)
            context.DrawRectangle(fill, null, pixel, 4, 4);

        var pen = isSelected ? set.StrokeSelected
            : isHovered ? set.StrokeHover
            : result.NeedsManualReview ? set.StrokeReviewDashed
            : set.StrokeRest;

        if (isSelected)
            context.DrawRectangle(null, HaloPen, pixel, 4, 4);

        context.DrawRectangle(null, pen, pixel, 4, 4);

        if (isSelected)
            DrawCornerBrackets(context, pixel, set.StrokeSelectedBracket, 10);

        DrawQuestionTag(context, item.QuestionId, set, pixel, isSelected || isHovered);
    }

    private static void DrawQuestionTag(
        DrawingContext context, string questionId, SemanticBrushes set, Rect pixel, bool emphasized)
    {
        var label = $"Q{questionId}";
        var text = new FormattedText(
            label,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            MonoFace,
            emphasized ? 10.5 : 9.5,
            emphasized ? GradingPalette.PaperBrush : GradingPalette.InkBrush);

        const double dotSize = 5;
        const double padX = 5;
        const double padY = 2;
        var width = padX * 2 + dotSize + 4 + text.Width;
        var height = text.Height + padY * 2;
        var x = Math.Max(2, pixel.Left);
        var y = pixel.Top - height - 3;
        if (y < 2) y = pixel.Top + 3;

        var pill = new Rect(x, y, width, height);
        var bg = emphasized ? set.Solid : TagBg;
        var border = emphasized ? set.TagEmphasizedBorder : set.TagBorder;

        context.DrawRectangle(bg, border, pill, 4, 4);

        var dotBrush = emphasized ? GradingPalette.PaperBrush : set.Solid;
        var dotCenter = new Point(pill.Left + padX + dotSize / 2, pill.Top + pill.Height / 2);
        context.DrawEllipse(dotBrush, null, dotCenter, dotSize / 2, dotSize / 2);
        context.DrawText(text, new Point(pill.Left + padX + dotSize + 4, pill.Top + padY));
    }

    private void DrawLiveScanner(
        DrawingContext context, GradingCanvasActiveQuestion live, Size size)
    {
        var pixel = ToPixelRect(live.Rect, size);
        if (pixel.Width <= 2 || pixel.Height <= 2) return;

        context.DrawRectangle(ScanTintBrush, ScanFramePen, pixel, 4, 4);
        DrawCornerBrackets(context, pixel, ScanCornerPen, Math.Min(14, Math.Min(pixel.Width, pixel.Height) * 0.28));

        if (!MotionPreference.ReduceMotion)
        {
            // 扫描光束自上而下柔和扫过当前裁切区域。
            var beamHeight = Math.Clamp(pixel.Height * 0.26, 12, 34);
            var beamY = pixel.Top + (pixel.Height - beamHeight) * _scanPhase;
            var beamRect = new Rect(pixel.Left + 1, beamY, Math.Max(1, pixel.Width - 2), beamHeight);
            using (context.PushClip(new RoundedRect(pixel, 4)))
            {
                context.FillRectangle(ScanBeamBrush, beamRect);
                var lineY = beamRect.Bottom;
                context.DrawLine(ScanFramePen, new Point(pixel.Left + 2, lineY), new Point(pixel.Right - 2, lineY));
            }
        }

        var badgeText = new FormattedText(
            $"第 {live.QuestionId} 题 · AI 批改中",
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            UiFace,
            10.5,
            GradingPalette.PaperBrush);

        const double padX = 7;
        const double padY = 3;
        const double dot = 5;
        var pillWidth = padX * 2 + dot + 5 + badgeText.Width;
        var pillHeight = badgeText.Height + padY * 2;
        var pillX = Math.Clamp(pixel.Left, 4, Math.Max(4, size.Width - pillWidth - 4));
        var pillY = pixel.Top - pillHeight - 5;
        if (pillY < 4) pillY = Math.Min(size.Height - pillHeight - 4, pixel.Top + 4);

        var pillRect = new Rect(pillX, pillY, pillWidth, pillHeight);
        context.DrawRectangle(ScanPillBg, null, pillRect, 4, 4);
        context.DrawEllipse(
            GradingPalette.AccentBrush,
            null,
            new Point(pillRect.Left + padX + dot / 2, pillRect.Top + pillRect.Height / 2),
            dot / 2,
            dot / 2);
        context.DrawText(badgeText, new Point(pillRect.Left + padX + dot + 5, pillRect.Top + padY));
    }

    private static void DrawInspectionCallout(
        DrawingContext context, GradingCanvasItem item, Rect pixel, Size canvasSize)
    {
        var r = item.Result;
        var verdictLabel = GradingVerdictOption.LabelFor(r.Verdict);
        var parts = new List<string> { $"第 {item.QuestionId} 题 · {verdictLabel}" };
        if (!string.IsNullOrWhiteSpace(r.StudentAnswer))
            parts.Add($"作答 {TrimSnippet(r.StudentAnswer)}");
        if (!string.IsNullOrWhiteSpace(r.CorrectAnswer))
            parts.Add($"参考 {TrimSnippet(r.CorrectAnswer)}");
        if (r.Confidence is double c)
            parts.Add($"{c * 100d:0}%");
        if (r.NeedsManualReview)
            parts.Add("待人工审查");
        else if (r.Unstable)
            parts.Add("两次不一致");

        var text = new FormattedText(
            string.Join("  ·  ", parts),
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            UiFace,
            11,
            GradingPalette.InkBrush);

        const double padX = 10;
        const double padY = 5;
        const double stripeW = 3;
        var w = Math.Min(canvasSize.Width - 12, text.Width + padX * 2 + stripeW + 4);
        var h = text.Height + padY * 2;

        var x = Math.Clamp(pixel.Left, 6, Math.Max(6, canvasSize.Width - w - 6));
        var y = pixel.Bottom + 6;
        if (y + h > canvasSize.Height - 6)
            y = Math.Max(6, pixel.Top - h - 6);

        var cardRect = new Rect(x, y, w, h);
        context.DrawRectangle(CalloutBg, CalloutBorderPen, cardRect, 6, 6);

        var semantic = GradingPalette.VerdictSolidBrush(r.Verdict, r.NeedsManualReview, r.Unstable);
        context.DrawRectangle(semantic, null, new Rect(cardRect.Left + 4, cardRect.Top + 4, stripeW, cardRect.Height - 8), 1.5, 1.5);

        using (context.PushClip(new Rect(cardRect.Left + padX + stripeW + 2, cardRect.Top, Math.Max(1, cardRect.Width - padX * 2 - stripeW - 2), cardRect.Height)))
        {
            context.DrawText(text, new Point(cardRect.Left + padX + stripeW + 2, cardRect.Top + padY));
        }
    }

    private static void DrawCornerBrackets(DrawingContext context, Rect r, IPen pen, double arm)
    {
        if (arm <= 1) return;
        // 左上
        context.DrawLine(pen, new Point(r.Left, r.Top + arm), new Point(r.Left, r.Top));
        context.DrawLine(pen, new Point(r.Left, r.Top), new Point(r.Left + arm, r.Top));
        // 右上
        context.DrawLine(pen, new Point(r.Right - arm, r.Top), new Point(r.Right, r.Top));
        context.DrawLine(pen, new Point(r.Right, r.Top), new Point(r.Right, r.Top + arm));
        // 左下
        context.DrawLine(pen, new Point(r.Left, r.Bottom - arm), new Point(r.Left, r.Bottom));
        context.DrawLine(pen, new Point(r.Left, r.Bottom), new Point(r.Left + arm, r.Bottom));
        // 右下
        context.DrawLine(pen, new Point(r.Right - arm, r.Bottom), new Point(r.Right, r.Bottom));
        context.DrawLine(pen, new Point(r.Right, r.Bottom - arm), new Point(r.Right, r.Bottom));
    }

    private static string TrimSnippet(string value)
    {
        var singleLine = value.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= 14 ? singleLine : singleLine[..14] + "…";
    }

    private static Rect ToPixelRect(Homework.Core.Recognition.NormalizedRect normalized, Size size)
    {
        var rect = normalized.Clamp();
        return new Rect(
            rect.X * size.Width,
            rect.Y * size.Height,
            rect.Width * size.Width,
            rect.Height * size.Height);
    }
}
