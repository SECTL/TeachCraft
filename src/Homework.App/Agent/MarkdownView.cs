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

    static MarkdownView()
    {
        MarkdownProperty.Changed.AddClassHandler<MarkdownView>((view, _) => view.Rebuild());
        CompactProperty.Changed.AddClassHandler<MarkdownView>((view, _) => view.Rebuild());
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
        var compact = Compact;
        _root.Spacing = compact ? 5 : 7;

        var blocks = MarkdownParser.Parse(Markdown);
        foreach (var block in blocks)
            _root.Children.Add(BuildBlockControl(block, compact));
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
