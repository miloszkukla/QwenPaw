using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.OpenUI;

namespace QwenPaw.Desktop.Views;

/// <summary>Render the safe, native subset of Markdown. Never load a remote image, browser or HTML.</summary>
public sealed class MessageMarkdown : ContentControl
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder { MaximumNestingDepth = 24 }
        .DisableHtml().UsePipeTables().Build();
    private static readonly FontFamily Monospace = new("Cascadia Mono,Menlo,DejaVu Sans Mono,monospace");
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<MessageMarkdown, string?>(nameof(Source));
    public string? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public static readonly StyledProperty<bool> AllowInteractiveProperty =
        AvaloniaProperty.Register<MessageMarkdown, bool>(nameof(AllowInteractive));
    public bool AllowInteractive { get => GetValue(AllowInteractiveProperty); set => SetValue(AllowInteractiveProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SourceProperty && change.Property != AllowInteractiveProperty) return;
        string text = Source ?? "";
        if (text.Length == 0) { Content = null; return; }
        if (text.Length <= 128 * 1024)
        {
            try
            {
                if (AllowInteractive && text.Contains("openui-lang", StringComparison.Ordinal) &&
                    InteractiveBlocks(text) is { } interactive)
                {
                    Content = interactive;
                    return;
                }
                var document = Markdown.Parse(text, Pipeline);
                if (document.Descendants().Take(1201).Count() <= 1200)
                {
                    Content = Blocks(document);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Unexpected model data must not prevent the transcript from opening.
            }
        }
        Content = Plain(text);
    }

    private StackPanel? InteractiveBlocks(string text)
    {
        var segments = OpenUiParser.SplitMarkdown(text);
        if (!segments.Any(s => s.IsOpenUi)) return null;
        var panel = new StackPanel { Spacing = 12 };
        int remaining = 1200;
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment.Text)) continue;
            if (segment.IsOpenUi && OpenUiParser.TryParse(segment.Text, out var answer, out _))
            {
                remaining -= InteractiveAnswer.Weight(answer.Root);
                if (remaining < 0) return null;
                panel.Children.Add(new InteractiveAnswer(answer, segment.Text,
                    draft => DataContext is MessageModel model && model.Shell.StageInteractiveReply(model, draft)));
            }
            else if (segment.IsOpenUi) panel.Children.Add(Plain(segment.Text));
            else
            {
                var part = Markdown.Parse(segment.Text, Pipeline);
                remaining -= part.Descendants().Take(remaining + 1).Count();
                if (remaining < 0) return null;
                panel.Children.Add(Blocks(part));
            }
        }
        return panel;
    }

    private static SelectableTextBlock Plain(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 24, FontSize = 15
    };

    private Control Blocks(ContainerBlock blocks, double spacing = 10)
    {
        var result = new StackPanel { Spacing = spacing };
        foreach (var block in blocks)
        {
            var control = block switch
            {
                Table table => RenderTable(table),
                CodeBlock code => Code(code),
                ThematicBreakBlock => new Border { Classes = { "rule" } },
                QuoteBlock quote => new Border { Classes = { "quote" }, Child = Blocks(quote) },
                ListBlock list => List(list),
                ContainerBlock nested => Blocks(nested),
                LeafBlock { Inline: { } inline } leaf => Paragraph(leaf, inline),
                _ => null
            };
            if (control != null) result.Children.Add(control);
        }
        return result;
    }

    private Control RenderTable(Table table)
    {
        int columns = table.OfType<TableRow>().Select(r => r.Count).DefaultIfEmpty().Max();
        if (columns is 0 or > 20 || table.Count > 120) throw new InvalidDataException();
        var grid = new Grid { ColumnDefinitions = new(string.Join(',', Enumerable.Repeat("*", columns))) };
        foreach (var row in table.OfType<TableRow>())
        {
            int y = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new(GridLength.Auto));
            int x = 0;
            foreach (var item in row.OfType<TableCell>())
            {
                var cell = new Border { Classes = { "cell" }, Child = Blocks(item, 3) };
                if (row.IsHeader) cell.Classes.Add("head");
                Grid.SetColumn(cell, x++);
                Grid.SetRow(cell, y);
                grid.Children.Add(cell);
            }
        }
        return grid;
    }

    private Control List(ListBlock list)
    {
        var items = new StackPanel { Spacing = 4 };
        int number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var grid = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 9 };
            grid.Children.Add(new TextBlock
            {
                Text = list.IsOrdered ? $"{number++}." : "•", MinWidth = 12, FontSize = 15,
                LineHeight = 24, TextAlignment = TextAlignment.Right
            });
            var body = Blocks(item, 4);
            Grid.SetColumn(body, 1);
            grid.Children.Add(body);
            items.Children.Add(grid);
        }
        return items;
    }

    private static SelectableTextBlock Paragraph(LeafBlock leaf, ContainerInline inline)
    {
        var paragraph = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 15, LineHeight = 24,
            Inlines = new InlineCollection() };
        if (leaf is HeadingBlock heading)
        {
            paragraph.FontSize = heading.Level switch { 1 => 22, 2 => 19, _ => 16 };
            paragraph.FontWeight = FontWeight.SemiBold;
            paragraph.LineHeight = paragraph.FontSize + 8;
        }
        Inlines(paragraph.Inlines, inline);
        return paragraph;
    }

    private static void Inlines(InlineCollection result, ContainerInline source)
    {
        foreach (var inline in source)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    result.Add(new Run(literal.Content.ToString()));
                    break;
                case CodeInline code:
                    result.Add(new Run(code.Content) { FontFamily = Monospace, FontSize = 14 });
                    break;
                case LineBreakInline:
                    result.Add(new LineBreak());
                    break;
                case HtmlEntityInline entity:
                    result.Add(new Run(entity.Transcoded.ToString()));
                    break;
                case AutolinkInline auto:
                    result.Add(new Run(auto.Url) { TextDecorations = TextDecorations.Underline });
                    break;
                case ContainerInline nested:
                    var span = new Span();
                    if (nested is EmphasisInline emphasis)
                    {
                        if (emphasis.DelimiterCount > 1) span.FontWeight = FontWeight.Bold;
                        if (emphasis.DelimiterCount % 2 == 1) span.FontStyle = FontStyle.Italic;
                    }
                    if (nested is LinkInline link)
                    {
                        span.TextDecorations = TextDecorations.Underline;
                        Inlines(span.Inlines, link);
                        if (!string.IsNullOrEmpty(link.Url) && !link.IsImage)
                            span.Inlines.Add(new Run(" (" + link.Url + ")"));
                    }
                    else Inlines(span.Inlines, nested);
                    result.Add(span);
                    break;
            }
        }
    }

    private Control Code(CodeBlock code)
    {
        var content = code.Lines.ToString();
        var caption = new TextBlock { Text = (code as FencedCodeBlock)?.Info ?? "Code",
            Classes = { "label" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var copy = new Button { Content = "Copy code", Classes = { "flat" } };
        copy.Click += async (_, _) =>
        {
            if (DataContext is not MessageModel model) return;
            await model.Shell.GuardAsync(async () =>
            {
                await model.Shell.Actions.CopyAsync(content);
                model.Shell.Report("Code copied.", false);
            });
        };
        var header = new Grid { ColumnDefinitions = new("*,Auto"), Children = { caption, copy } };
        Grid.SetColumn(copy, 1);
        return new Border
        {
            Classes = { "snippet" },
            Child = new StackPanel
            {
                Spacing = 6, Children = { header, new SelectableTextBlock { Classes = { "code" }, Text = content } }
            }
        };
    }
}
