using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TeachCraft.Shared;

namespace Homework.App.Agent;

/// <summary>
/// 纸墨主题原生 Markdown 渲染控件：
/// 支持标题、加粗/斜体/删除线/行内代码/可点击外链、多级列表与复选框、围栏代码块（带一键复制）、
/// 引用/提示块以及对齐表格，全部段落文本可直接拖选复制。
/// </summary>
public sealed class MarkdownView : UserControl
{
    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownView, string?>(nameof(Markdown));

    public static readonly StyledProperty<bool> CompactProperty =
        AvaloniaProperty.Register<MarkdownView, bool>(nameof(Compact));

    public static readonly StyledProperty<bool> IsStreamingProperty =
        AvaloniaProperty.Register<MarkdownView, bool>(nameof(IsStreaming));

    private static readonly byte[] StreamTailAlphas = [215, 165, 115, 72, 42];
    private static readonly Color CaretAccent = Color.Parse("#D97757");

    private static readonly IBrush InkBrush = new ImmutableSolidColorBrush(Color.Parse("#141413"));
    private static readonly IBrush InkSoftBrush = new ImmutableSolidColorBrush(Color.Parse("#57554E"));
    private static readonly IBrush MutedBrush = new ImmutableSolidColorBrush(Color.Parse("#858074"));
    private static readonly IBrush PaperBrush = new ImmutableSolidColorBrush(Color.Parse("#FAF9F5"));
    private static readonly IBrush CodeBgBrush = new ImmutableSolidColorBrush(Color.Parse("#F3F0E7"));
    private static readonly IBrush CodeBorderBrush = new ImmutableSolidColorBrush(Color.Parse("#DDD8CA"));
    private static readonly IBrush InlineCodeBgBrush = new ImmutableSolidColorBrush(Color.Parse("#EFEBE0"));
    private static readonly IBrush QuoteBgBrush = new ImmutableSolidColorBrush(Color.Parse("#FAF8F2"));
    private static readonly IBrush QuoteBorderBrush = new ImmutableSolidColorBrush(Color.Parse("#C9C2B0"));
    private static readonly IBrush TableHeaderBgBrush = new ImmutableSolidColorBrush(Color.Parse("#EFECE2"));
    private static readonly IBrush TableBorderBrush = new ImmutableSolidColorBrush(Color.Parse("#DFDBD0"));
    private static readonly IBrush AccentBrush = new ImmutableSolidColorBrush(Color.Parse("#D97757"));
    private static readonly IBrush AccentDeepBrush = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    private readonly StackPanel _root;
    private DispatcherTimer? _caretTimer;
    private Run? _caretRun;
    private int _pulseTick;

    static MarkdownView()
    {
        MarkdownProperty.Changed.AddClassHandler<MarkdownView>((view, _) => view.OnContentOrModeChanged());
        CompactProperty.Changed.AddClassHandler<MarkdownView>((view, _) => view.OnContentOrModeChanged());
        IsStreamingProperty.Changed.AddClassHandler<MarkdownView>((view, _) => view.OnContentOrModeChanged());
    }

    public MarkdownView()
    {
        _root = new StackPanel { Spacing = 7 };
        Content = _root;
    }

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public bool Compact
    {
        get => GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    public bool IsStreaming
    {
        get => GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncCaretTimer();
        if (IsStreaming)
            Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopCaretTimer();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnContentOrModeChanged()
    {
        Rebuild();
        SyncCaretTimer();
    }

    private void SyncCaretTimer()
    {
        var animate = IsStreaming && !MotionPreference.ReduceMotion && VisualRoot is not null;
        if (!animate)
        {
            StopCaretTimer();
            return;
        }

        if (_caretTimer is null)
        {
            _caretTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
            _caretTimer.Tick += (_, _) =>
            {
                if (!IsStreaming || MotionPreference.ReduceMotion || VisualRoot is null)
                {
                    StopCaretTimer();
                    return;
                }
                _pulseTick++;
                if (_caretRun is not null)
                    _caretRun.Foreground = BuildCaretBrush(_pulseTick);
            };
        }

        if (!_caretTimer.IsEnabled)
            _caretTimer.Start();
    }

    private void StopCaretTimer() => _caretTimer?.Stop();

    private static IBrush BuildCaretBrush(int tick)
    {
        var wave = 0.45 + 0.55 * (0.5 + 0.5 * Math.Sin(tick * 0.28));
        var alpha = (byte)Math.Clamp((int)Math.Round(wave * 230), 70, 235);
        return new ImmutableSolidColorBrush(Color.FromArgb(alpha, CaretAccent.R, CaretAccent.G, CaretAccent.B));
    }

    private FontFamily ResolveMonoFont() =>
        Application.Current?.TryFindResource("MonoFont", ActualThemeVariant, out var res) == true && res is FontFamily ff
            ? ff
            : new FontFamily("Consolas, Cascadia Mono, monospace");

    private FontFamily ResolveSerifFont() =>
        Application.Current?.TryFindResource("SerifFont", ActualThemeVariant, out var res) == true && res is FontFamily ff
            ? ff
            : FontFamily.Default;

    private void Rebuild()
    {
        _root.Children.Clear();
        _caretRun = null;
        var compact = Compact;
        _root.Spacing = compact ? 5 : 7;

        var blocks = MarkdownParser.Parse(Markdown);
        foreach (var block in blocks)
            _root.Children.Add(BuildBlockControl(block, compact));

        if (IsStreaming && !MotionPreference.ReduceMotion)
            ApplyStreamingGradientTail();
    }

    private void ApplyStreamingGradientTail()
    {
        var target = FindLastSelectableTextBlock(_root);
        if (target?.Inlines is not { Count: > 0 } inlines)
        {
            _caretRun = new Run("▍") { Foreground = BuildCaretBrush(_pulseTick), FontWeight = FontWeight.SemiBold };
            _root.Children.Add(new TextBlock
            {
                Inlines = [_caretRun],
                FontSize = Compact ? 11.2 : 12.6,
            });
            return;
        }

        var lastRun = inlines.OfType<Run>().LastOrDefault(r => !string.IsNullOrEmpty(r.Text));
        if (lastRun is not null && lastRun.Text is { Length: > 0 } full)
        {
            var baseColor = ((lastRun.Foreground ?? target.Foreground) as ISolidColorBrush)?.Color
                ?? Color.Parse("#141413");
            const int charsPerBand = 3;
            var tailLen = Math.Min(full.Length, StreamTailAlphas.Length * charsPerBand);
            var solidLen = full.Length - tailLen;
            var insertIdx = inlines.IndexOf(lastRun);
            inlines.RemoveAt(insertIdx);

            if (solidLen > 0)
            {
                inlines.Insert(insertIdx++, CloneRun(lastRun, full[..solidLen], lastRun.Foreground));
            }

            var cursor = solidLen;
            for (var b = 0; b < StreamTailAlphas.Length && cursor < full.Length; b++)
            {
                var remaining = full.Length - cursor;
                var bandsLeft = StreamTailAlphas.Length - b;
                var take = Math.Max(1, (int)Math.Ceiling(remaining / (double)bandsLeft));
                take = Math.Min(take, remaining);
                var fg = new ImmutableSolidColorBrush(Color.FromArgb(StreamTailAlphas[b], baseColor.R, baseColor.G, baseColor.B));
                inlines.Insert(insertIdx++, CloneRun(lastRun, full.Substring(cursor, take), fg));
                cursor += take;
            }
        }

        _caretRun = new Run(" ▍")
        {
            Foreground = BuildCaretBrush(_pulseTick),
            FontWeight = FontWeight.SemiBold,
        };
        inlines.Add(_caretRun);
    }

    private static Run CloneRun(Run src, string text, IBrush? fg) => new(text)
    {
        Foreground = fg,
        Background = src.Background,
        FontWeight = src.FontWeight,
        FontStyle = src.FontStyle,
        FontFamily = src.FontFamily,
        FontSize = src.FontSize,
        TextDecorations = src.TextDecorations,
    };

    private static SelectableTextBlock? FindLastSelectableTextBlock(Control root)
    {
        if (root is SelectableTextBlock stb)
            return stb;

        switch (root)
        {
            case Panel panel:
                for (var i = panel.Children.Count - 1; i >= 0; i--)
                {
                    if (FindLastSelectableTextBlock(panel.Children[i]) is { } found)
                        return found;
                }
                break;
            case Border { Child: { } child }:
                return FindLastSelectableTextBlock(child);
            case ScrollViewer { Content: Control svChild }:
                return FindLastSelectableTextBlock(svChild);
        }

        return null;
    }

    private Control BuildBlockControl(MarkdownBlock block, bool compact)
    {
        var baseSize = compact ? 11.2 : 12.6;
        var baseLineHeight = compact ? 17.5 : 20.5;
        var mono = ResolveMonoFont();
        var serif = ResolveSerifFont();

        switch (block)
        {
            case MarkdownHeadingBlock heading:
            {
                var fontSize = heading.Level switch
                {
                    1 => compact ? 14.5 : 17.0,
                    2 => compact ? 13.0 : 15.0,
                    3 => compact ? 12.0 : 13.6,
                    _ => baseSize,
                };
                var tb = CreateRichText(heading.Inlines, fontSize, fontSize * 1.4, FontWeight.SemiBold, InkBrush, mono);
                tb.FontFamily = heading.Level <= 2 ? serif : FontFamily;
                tb.Margin = new Thickness(0, compact ? 3 : 5, 0, 1);
                return tb;
            }

            case MarkdownParagraphBlock para:
                return CreateRichText(para.Inlines, baseSize, baseLineHeight, FontWeight.Normal,
                    compact ? InkSoftBrush : InkBrush, mono);

            case MarkdownRuleBlock:
                return new Border
                {
                    Height = 1,
                    Background = TableBorderBrush,
                    Margin = new Thickness(0, 4),
                };

            case MarkdownCodeBlock codeBlock:
                return BuildCodeBlock(codeBlock, compact, mono);

            case MarkdownListBlock listBlock:
                return BuildListBlock(listBlock, baseSize, baseLineHeight, compact, mono);

            case MarkdownQuoteBlock quoteBlock:
                return BuildQuoteBlock(quoteBlock, compact);

            case MarkdownTableBlock tableBlock:
                return BuildTableBlock(tableBlock, compact, mono);

            default:
                return new Border();
        }
    }

    private SelectableTextBlock CreateRichText(
        IReadOnlyList<MarkdownSpan> spans,
        double fontSize,
        double lineHeight,
        FontWeight defaultWeight,
        IBrush defaultFg,
        FontFamily mono)
    {
        var tb = new SelectableTextBlock
        {
            FontSize = fontSize,
            LineHeight = lineHeight,
            FontWeight = defaultWeight,
            Foreground = defaultFg,
            TextWrapping = TextWrapping.Wrap,
        };

        if (tb.Inlines is null) return tb;

        foreach (var span in spans)
        {
            if (span.LinkUrl is { } url)
            {
                var linkText = new TextBlock
                {
                    Text = span.Text,
                    FontSize = fontSize,
                    Foreground = AccentDeepBrush,
                    TextDecorations = TextDecorations.Underline,
                    FontWeight = span.Bold ? FontWeight.SemiBold : FontWeight.Normal,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                linkText.Tapped += async (_, _) => await OpenExternalLinkAsync(url);
                tb.Inlines.Add(new InlineUIContainer(linkText)
                {
                    BaselineAlignment = BaselineAlignment.Center,
                });
                continue;
            }

            var run = new Run(span.Text);
            if (span.Bold) run.FontWeight = FontWeight.SemiBold;
            if (span.Italic) run.FontStyle = FontStyle.Italic;
            if (span.Strike) run.TextDecorations = TextDecorations.Strikethrough;
            if (span.Code)
            {
                run.FontFamily = mono;
                run.FontSize = Math.Max(9.5, fontSize - 0.8);
                run.Foreground = AccentDeepBrush;
                run.Background = InlineCodeBgBrush;
            }
            tb.Inlines.Add(run);
        }

        return tb;
    }

    private Control BuildCodeBlock(MarkdownCodeBlock block, bool compact, FontFamily mono)
    {
        var copyBtn = new Button
        {
            Content = "复制",
            Padding = new Thickness(7, 2),
            FontSize = 9.5,
        };
        copyBtn.Classes.Add("ghost");
        copyBtn.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is not null)
            {
                try
                {
                    await top.Clipboard.SetValueAsync(DataFormat.Text, block.Code);
                    copyBtn.Content = "已复制";
                    _ = DispatcherTimer.RunOnce(() => copyBtn.Content = "复制", TimeSpan.FromSeconds(1.5));
                }
                catch (Exception)
                {
                }
            }
        };

        var header = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(block.Language) ? "CODE" : block.Language.ToUpperInvariant(),
            FontFamily = mono,
            FontSize = 9.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(copyBtn, 1);
        header.Children.Add(copyBtn);

        var codeViewer = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new SelectableTextBlock
            {
                Text = block.Code,
                FontFamily = mono,
                FontSize = compact ? 10.5 : 11.2,
                LineHeight = compact ? 16 : 17.5,
                Foreground = InkBrush,
            },
        };

        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(header);
        stack.Children.Add(codeViewer);

        return new Border
        {
            Background = CodeBgBrush,
            BorderBrush = CodeBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7),
            Child = stack,
        };
    }

    private Control BuildListBlock(
        MarkdownListBlock listBlock, double fontSize, double lineHeight, bool compact, FontFamily mono)
    {
        var stack = new StackPanel { Spacing = compact ? 3 : 4 };
        foreach (var item in listBlock.Items)
        {
            var row = new Grid
            {
                ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"),
                ColumnSpacing = 7,
                Margin = new Thickness(item.IndentLevel * 14, 0, 0, 0),
            };

            string markerText;
            IBrush markerFg = listBlock.Ordered ? AccentDeepBrush : InkSoftBrush;
            if (item.IsChecked.HasValue)
            {
                markerText = item.IsChecked.Value ? "☑" : "☐";
                markerFg = item.IsChecked.Value ? new ImmutableSolidColorBrush(Color.Parse("#446038")) : MutedBrush;
            }
            else
            {
                markerText = item.Marker;
            }

            var markerCtrl = new TextBlock
            {
                Text = markerText,
                FontFamily = listBlock.Ordered ? mono : FontFamily,
                FontSize = fontSize,
                LineHeight = lineHeight,
                FontWeight = listBlock.Ordered ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = markerFg,
                VerticalAlignment = VerticalAlignment.Top,
                MinWidth = listBlock.Ordered ? 18 : 10,
            };
            row.Children.Add(markerCtrl);

            var contentCtrl = CreateRichText(item.Inlines, fontSize, lineHeight, FontWeight.Normal,
                compact ? InkSoftBrush : InkBrush, mono);
            Grid.SetColumn(contentCtrl, 1);
            row.Children.Add(contentCtrl);

            stack.Children.Add(row);
        }
        return stack;
    }

    private Control BuildQuoteBlock(MarkdownQuoteBlock quote, bool compact)
    {
        var borderColor = quote.CalloutKind switch
        {
            "WARNING" or "CAUTION" or "IMPORTANT" => AccentBrush,
            "TIP" => new ImmutableSolidColorBrush(Color.Parse("#446038")),
            _ => QuoteBorderBrush,
        };

        var stack = new StackPanel { Spacing = 4 };
        if (!string.IsNullOrEmpty(quote.CalloutKind))
        {
            stack.Children.Add(new TextBlock
            {
                Text = quote.CalloutKind switch
                {
                    "NOTE" => "说明",
                    "TIP" => "提示",
                    "IMPORTANT" => "重要",
                    "WARNING" => "注意",
                    "CAUTION" => "警示",
                    _ => quote.CalloutKind,
                },
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = borderColor,
            });
        }

        foreach (var child in quote.Children)
            stack.Children.Add(BuildBlockControl(child, compact));

        return new Border
        {
            Background = QuoteBgBrush,
            BorderBrush = borderColor,
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(0, 5, 5, 0),
            Padding = new Thickness(10, 6),
            Child = stack,
        };
    }

    private Control BuildTableBlock(MarkdownTableBlock table, bool compact, FontFamily mono)
    {
        var colCount = table.Headers.Count;
        var grid = new Grid();
        for (var c = 0; c < colCount; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var r = 0; r < table.Rows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        var cellSize = compact ? 10.8 : 11.8;
        var cellLine = compact ? 16.5 : 18.0;

        for (var c = 0; c < colCount; c++)
        {
            var align = table.Alignments[c];
            var hdrCell = CreateRichText(table.Headers[c], cellSize, cellLine, FontWeight.SemiBold, InkBrush, mono);
            hdrCell.HorizontalAlignment = ToHorizontalAlignment(align);
            hdrCell.MaxWidth = 240;

            var hdrBox = new Border
            {
                Background = TableHeaderBgBrush,
                BorderBrush = TableBorderBrush,
                BorderThickness = new Thickness(c == 0 ? 0 : 1, 0, 0, 1),
                Padding = new Thickness(9, 6),
                Child = hdrCell,
            };
            Grid.SetRow(hdrBox, 0);
            Grid.SetColumn(hdrBox, c);
            grid.Children.Add(hdrBox);
        }

        for (var r = 0; r < table.Rows.Count; r++)
        {
            var rowBg = r % 2 == 1 ? PaperBrush : Brushes.White;
            for (var c = 0; c < colCount; c++)
            {
                var align = table.Alignments[c];
                var cellCtrl = CreateRichText(table.Rows[r][c], cellSize, cellLine, FontWeight.Normal, InkBrush, mono);
                cellCtrl.HorizontalAlignment = ToHorizontalAlignment(align);
                cellCtrl.MaxWidth = 240;

                var cellBox = new Border
                {
                    Background = rowBg,
                    BorderBrush = TableBorderBrush,
                    BorderThickness = new Thickness(c == 0 ? 0 : 1, 0, 0, r + 1 < table.Rows.Count ? 1 : 0),
                    Padding = new Thickness(9, 5),
                    Child = cellCtrl,
                };
                Grid.SetRow(cellBox, r + 1);
                Grid.SetColumn(cellBox, c);
                grid.Children.Add(cellBox);
            }
        }

        return new Border
        {
            BorderBrush = TableBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = grid,
            },
        };
    }

    private static HorizontalAlignment ToHorizontalAlignment(MarkdownColumnAlignment align) => align switch
    {
        MarkdownColumnAlignment.Center => HorizontalAlignment.Center,
        MarkdownColumnAlignment.Right => HorizontalAlignment.Right,
        _ => HorizontalAlignment.Left,
    };

    private async Task OpenExternalLinkAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme is not ("http" or "https")) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Launcher is { } launcher)
            await launcher.LaunchUriAsync(uri);
    }
}
