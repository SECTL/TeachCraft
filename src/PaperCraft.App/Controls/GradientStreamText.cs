using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using TeachCraft.Shared;

namespace PaperCraft.App.Controls;

/// <summary>
/// 纸墨风格流式渐变文本视图（专为思考链与实时流式输出打造）：
/// 1) 60fps 自适应平滑推进已到达的流式文本（既流畅又不滞后），系统「减弱动效」时立即全量落位；
/// 2) 流式进行中，最新输出的末段文字以 5 级透明度渐变（255 → 210 → 155 → 100 → 52）柔和浮现，
///    配呼吸陶土光标与顶部/底部纸色柔雾遮罩，呈现如墨迹浸润纸面的渐变流式观感；
/// 3) 流式结束后自动停表、清除柔雾并恢复全不透明文本，零后台资源占用。
/// </summary>
public sealed class GradientStreamText : Border
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<GradientStreamText, string?>(nameof(Text));

    public static readonly StyledProperty<bool> IsStreamingProperty =
        AvaloniaProperty.Register<GradientStreamText, bool>(nameof(IsStreaming));

    public static readonly StyledProperty<Color> InkColorProperty =
        AvaloniaProperty.Register<GradientStreamText, Color>(nameof(InkColor), Color.Parse("#565047"));

    public static readonly StyledProperty<Color> MistColorProperty =
        AvaloniaProperty.Register<GradientStreamText, Color>(nameof(MistColor), Color.Parse("#F7F5EE"));

    public static readonly StyledProperty<double> TextFontSizeProperty =
        AvaloniaProperty.Register<GradientStreamText, double>(nameof(TextFontSize), 11.5);

    public static readonly StyledProperty<double> TextLineHeightProperty =
        AvaloniaProperty.Register<GradientStreamText, double>(nameof(TextLineHeight), 18.5);

    public static readonly StyledProperty<double> MaxViewportHeightProperty =
        AvaloniaProperty.Register<GradientStreamText, double>(nameof(MaxViewportHeight), 180.0);

    private static readonly byte[] TailAlphas = [215, 165, 115, 72, 42];
    private static readonly Color CaretAccent = Color.Parse("#D97757");

    private readonly ScrollViewer _scroll;
    private readonly TextBlock _textBlock;
    private readonly Border _topMist;
    private readonly Border _bottomMist;

    private DispatcherTimer? _timer;
    private int _revealedLength;
    private int _pulseTick;

    public GradientStreamText()
    {
        _textBlock = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = TextFontSize,
            LineHeight = TextLineHeight,
            Margin = new Thickness(0, 2, 4, 8),
        };

        _scroll = new ScrollViewer
        {
            MaxHeight = MaxViewportHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _textBlock,
        };

        _topMist = new Border
        {
            Height = 14,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Opacity = 0,
        };
        _bottomMist = new Border
        {
            Height = 24,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Opacity = 0,
        };

        var root = new Grid();
        root.Children.Add(_scroll);
        root.Children.Add(_topMist);
        root.Children.Add(_bottomMist);
        Child = root;

        UpdateMistBrushes();
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool IsStreaming
    {
        get => GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    public Color InkColor
    {
        get => GetValue(InkColorProperty);
        set => SetValue(InkColorProperty, value);
    }

    public Color MistColor
    {
        get => GetValue(MistColorProperty);
        set => SetValue(MistColorProperty, value);
    }

    public double TextFontSize
    {
        get => GetValue(TextFontSizeProperty);
        set => SetValue(TextFontSizeProperty, value);
    }

    public double TextLineHeight
    {
        get => GetValue(TextLineHeightProperty);
        set => SetValue(TextLineHeightProperty, value);
    }

    public double MaxViewportHeight
    {
        get => GetValue(MaxViewportHeightProperty);
        set => SetValue(MaxViewportHeightProperty, value);
    }

    /// <summary>当前已揭示的字符长度（供测试验证平滑渐现与流式结束立即落位）。</summary>
    public int RevealedLength => _revealedLength;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == TextFontSizeProperty)
            _textBlock.FontSize = TextFontSize;
        else if (change.Property == TextLineHeightProperty)
            _textBlock.LineHeight = TextLineHeight;
        else if (change.Property == MaxViewportHeightProperty)
            _scroll.MaxHeight = MaxViewportHeight;
        else if (change.Property == MistColorProperty)
            UpdateMistBrushes();
        else if (change.Property == InkColorProperty)
            RebuildInlines();
        else if (change.Property == TextProperty || change.Property == IsStreamingProperty)
            SyncState();
    }

    private void SyncState()
    {
        var full = Text ?? string.Empty;
        if (full.Length < _revealedLength)
            _revealedLength = full.Length;

        var animate = IsStreaming && !MotionPreference.ReduceMotion && VisualRoot is not null;
        if (!animate)
        {
            StopTimer();
            _revealedLength = full.Length;
            _topMist.Opacity = 0;
            _bottomMist.Opacity = 0;
            RebuildInlines();
            return;
        }

        _topMist.Opacity = _scroll.Offset.Y > 4 ? 0.85 : 0;
        _bottomMist.Opacity = full.Length > 0 ? 0.92 : 0;

        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
        }
        if (!_timer.IsEnabled)
            _timer.Start();

        RebuildInlines();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsStreaming || MotionPreference.ReduceMotion || VisualRoot is null)
        {
            SyncState();
            return;
        }

        _pulseTick++;
        var full = Text ?? string.Empty;
        var backlog = full.Length - _revealedLength;
        if (backlog > 0)
        {
            // 自适应步进：小块逐字柔现，大块在 ~240ms 内丝滑追平，永不拖慢真实响应
            var step = Math.Max(2, (int)Math.Ceiling(backlog / 9.0));
            _revealedLength = Math.Min(full.Length, _revealedLength + step);
            RebuildInlines();
            _scroll.ScrollToEnd();
        }
        else if (_pulseTick % 4 == 0)
        {
            // 持续呼吸末段光标
            RebuildInlines();
        }

        _topMist.Opacity = _scroll.Offset.Y > 4 ? 0.85 : 0;
        _bottomMist.Opacity = _revealedLength > 0 ? 0.92 : 0;
    }

    private void RebuildInlines()
    {
        var inlines = _textBlock.Inlines;
        if (inlines is null) return;
        inlines.Clear();

        var full = Text ?? string.Empty;
        var len = Math.Clamp(_revealedLength, 0, full.Length);
        var ink = InkColor;

        if (len == 0)
        {
            if (IsStreaming)
                inlines.Add(MakeCaretRun());
            return;
        }

        var showGradientTail = IsStreaming && !MotionPreference.ReduceMotion;
        if (!showGradientTail)
        {
            inlines.Add(new Run(full[..len])
            {
                Foreground = new ImmutableSolidColorBrush(ink),
            });
            return;
        }

        // 将最近 15 个字符按 5 级透明度渐变切分，形成柔和的流式渐现尾迹
        const int charsPerBand = 3;
        var tailChars = Math.Min(len, TailAlphas.Length * charsPerBand);
        var solidLen = len - tailChars;

        if (solidLen > 0)
        {
            inlines.Add(new Run(full[..solidLen])
            {
                Foreground = new ImmutableSolidColorBrush(ink),
            });
        }

        var cursor = solidLen;
        for (var b = 0; b < TailAlphas.Length && cursor < len; b++)
        {
            var remaining = len - cursor;
            var bandsLeft = TailAlphas.Length - b;
            var take = Math.Max(1, (int)Math.Ceiling(remaining / (double)bandsLeft));
            take = Math.Min(take, remaining);
            var bandColor = Color.FromArgb(TailAlphas[b], ink.R, ink.G, ink.B);
            inlines.Add(new Run(full.Substring(cursor, take))
            {
                Foreground = new ImmutableSolidColorBrush(bandColor),
            });
            cursor += take;
        }

        inlines.Add(MakeCaretRun());
    }

    private Run MakeCaretRun()
    {
        var wave = 0.45 + 0.55 * (0.5 + 0.5 * Math.Sin(_pulseTick * 0.16));
        var alpha = (byte)Math.Clamp((int)Math.Round(wave * 230), 70, 235);
        return new Run(" ▍")
        {
            Foreground = new ImmutableSolidColorBrush(Color.FromArgb(alpha, CaretAccent.R, CaretAccent.G, CaretAccent.B)),
            FontWeight = FontWeight.SemiBold,
        };
    }

    private void UpdateMistBrushes()
    {
        var m = MistColor;
        var transparent = Color.FromArgb(0, m.R, m.G, m.B);
        var opaque = Color.FromArgb(245, m.R, m.G, m.B);
        var soft = Color.FromArgb(165, m.R, m.G, m.B);

        _topMist.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(opaque, 0),
                new GradientStop(transparent, 1),
            ],
        };

        _bottomMist.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(transparent, 0),
                new GradientStop(soft, 0.58),
                new GradientStop(opaque, 1),
            ],
        };
    }

    private void StopTimer() => _timer?.Stop();
}
