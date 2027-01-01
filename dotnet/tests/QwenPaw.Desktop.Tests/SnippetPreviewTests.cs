using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.Desktop.Views;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private const string Flow = "flowchart LR\nA[Live turns] -->|archive| B[Scroll index] -->|expand| C[Original rows]";
    private const string Expression = @"m=\frac{x_1 + x_2}{2}";
    private const string Sequence = """
        sequenceDiagram
        participant U as User
        participant A as Agent
        participant H as History
        U->>A: Find a receipt
        A->>H: Expand range
        H-->>A: Saved receipt
        A-->>U: Receipt code
        """;

    [AvaloniaTheory]
    [InlineData("flowchart TD\nA-->B\nA-->C\nB-->D\nC-->D", false)]
    [InlineData("graph LR;A-->B-->C", true)]
    [InlineData(Flow, true)]
    public void DiagramArrowsConnectTheCorrectFaces(string source, bool right)
    {
        var scene = DiagramLayout.Build(DiagramSyntax.Parse(source)!);
        Assert.True(scene.Fits());
        var diagram = DiagramSyntax.Parse(source)!;
        Assert.Equal(diagram.Nodes.Count, scene.Nodes.Count);
        Assert.Equal(3 * diagram.Edges.Count, scene.Lines.Count);
        for (int i = 0; i < diagram.Edges.Count; i++)
        {
            var edge = diagram.Edges[i];
            var segment = scene.Lines[i * 3];
            var from = scene.Nodes[edge.From];
            var to = scene.Nodes[edge.To];
            Assert.Equal(right ? from.Right : from.Bottom, right ? segment.Start.X : segment.Start.Y, 4);
            Assert.Equal(right ? to.Left : to.Top, right ? segment.End.X : segment.End.Y, 4);
            Assert.Equal(segment.End, scene.Lines[i * 3 + 1].End);
            Assert.Equal(segment.End, scene.Lines[i * 3 + 2].End);
            Assert.True(right ? segment.End.X > segment.Start.X : segment.End.Y > segment.Start.Y);
        }
    }

    [AvaloniaFact]
    public void DiagramRejectsALabelThatWouldCoverAnotherSlopingConnector()
    {
        const string flow = "flowchart LR\nA-->B\nA-->|A long label branching to the second of five rows|C\nA-->D\nA-->E\nA-->F";
        Assert.NotNull(DiagramSyntax.Parse(flow));
        Assert.Null(SnippetPreview.Create("mermaid", flow));
    }

    [AvaloniaFact]
    public void FormulaDoesNotTruncateWideOrOverBudgetSource()
    {
        var wide = string.Join("+", Enumerable.Repeat("123456789", 46));
        Assert.NotNull(FormulaSyntax.Parse(wide));
        foreach (var source in new[] { wide, "x" + new string(' ', 512) + "=42" })
        {
            var remaining = 900;
            var snippet = new CodeSnippet("math", source, ref remaining, true);
            Assert.False(snippet.FindControl<ToggleButton>("PreviewToggle")!.IsVisible);
            Assert.Equal(source, snippet.FindControl<QuoteText>("Body")!.Text);
            Assert.True(snippet.FindControl<QuoteText>("Body")!.IsVisible);
        }
    }

    [AvaloniaFact]
    public void FormulaRefusesUnknownGlyphsAndOversizedScenes()
    {
        var scene = new PreviewScene("A preview");
        Assert.Throws<InvalidDataException>(() => scene.Measure("\uFFFD", 20, Typeface.Default));
        scene.Center(scene.Measure("x", 20, Typeface.Default), new(30, 30));
        scene.Size = new(2048, 1220);
        Assert.True(scene.Fits());
        scene.Size = new(2049, 1220);
        Assert.False(scene.Fits());
        scene.Size = new(2048, 1221);
        Assert.False(scene.Fits());
        scene.Size = new(double.NaN, 10);
        Assert.False(scene.Fits());
    }

    [AvaloniaFact]
    public void SequencePreservesSenderReceiverOrderAndReplyStyle()
    {
        var preview = Assert.IsType<SnippetPreview>(SnippetPreview.Create("mermaid", Sequence));
        var scene = preview.Scene;
        Assert.Equal(3, scene.Nodes.Count);
        var messages = scene.Lines.Skip(3).Where((_, i) => i % 3 == 0).ToArray();
        Assert.Equal(4, messages.Length);
        Assert.Equal([StrokeKind.Arrow, StrokeKind.Arrow, StrokeKind.Dashed, StrokeKind.Dashed],
            messages.Select(l => l.Style));
        Assert.True(messages[0].Start.X < messages[0].End.X);
        Assert.True(messages[2].Start.X > messages[2].End.X);
        Assert.Equal(messages[0].Start.X, messages[3].End.X);
        Assert.True(messages.Zip(messages.Skip(1)).All(pair => pair.First.End.Y < pair.Second.Start.Y));
        Assert.Contains("Saved receipt", AutomationProperties.GetName(preview));
        Assert.Equal(4, scene.Labels.Count(l => l.Backed));
    }

    [AvaloniaFact]
    public void FractionScriptsAndRootsKeepTheirRelativePositions()
    {
        var formula = FormulaSyntax.Parse(@"x_i^2=\frac{a}{\sqrt{b}}");
        Assert.NotNull(formula);
        var scene = FormulaLayout.Build(formula, "Example");
        Assert.True(scene.Fits());
        Rect At(string value) => Assert.Single(scene.Labels, l => l.Text.Value == value).Rect;
        Assert.True(At("2").Bottom < At("i").Top);
        Assert.True(At("x").Right < At("2").Left);
        Assert.True(At("a").Bottom < At("b").Top);
        var bar = scene.Lines[^1];
        Assert.InRange(bar.Start.Y, At("a").Bottom, At("b").Top);
        Assert.Equal(bar.Start.Y, bar.End.Y);
        Assert.Equal(5, scene.Lines.Count);
        Assert.True(scene.Lines[3].End.X > At("b").Right);
        Assert.True(scene.Lines[3].End.Y < At("b").Top);
    }

    [AvaloniaTheory]
    [InlineData("mermaid", "flowchart TD\nA-->B\nB-->A")]
    [InlineData("mermaid", "graph LR;A-->B-->C;A-->C")]
    [InlineData("mermaid", "graph LR;A-->B;click A callback")]
    [InlineData("latex", @"\frac{a}")]
    [InlineData("latex", @"x^2\unknown{y}")]
    [InlineData("latex", @"\input{other}")]
    [InlineData("unknown", "x=2")]
    public void UnsupportedOrAmbiguousBlocksHaveOnlySource(string key, string source)
    {
        Assert.Null(SnippetPreview.Create(key, source));
        var remaining = 900;
        var snippet = new CodeSnippet(key, source, ref remaining, true);
        Assert.False(snippet.FindControl<ToggleButton>("PreviewToggle")!.IsVisible);
        Assert.Equal(source, snippet.FindControl<QuoteText>("Body")!.Text);
        Assert.True(snippet.FindControl<QuoteText>("Body")!.IsVisible);
    }

    [AvaloniaFact]
    public async Task ToggleWithSpaceAndKeepCopySaveAndQuoteBoundToTheSource()
    {
        await WithWindowAsync(async (window, host) =>
        {
            string answer = "~~~mermaid\n" + Flow + "\n~~~\n\n~~~math\n" + Expression + "\n~~~";
            var actions = new SnippetActions { Accept = true };
            using var shell = new ShellModel(host, actions);
            var model = new MessageModel(new(Role.Assistant, answer, IsPartial: true), shell);
            var markdown = new MessageMarkdown { Source = model.Markdown, DataContext = model };
            var dialog = new Window { Width = 430, Height = 400, Content = markdown };
            try
            {
                dialog.Show(window);
                dialog.UpdateLayout();
                Assert.Empty(markdown.GetVisualDescendants().OfType<CodeSnippet>());
                model.Update(model.Raw with { IsPartial = false });
                markdown.Source = model.Markdown;
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                dialog.UpdateLayout();
                var blocks = markdown.GetVisualDescendants().OfType<CodeSnippet>().ToArray();
                Assert.Equal(2, blocks.Length);
                var expected = new[] { Flow, Expression };
                for (int i = 0; i < blocks.Length; i++)
                {
                    var snippet = blocks[i];
                    var toggle = snippet.FindControl<ToggleButton>("PreviewToggle")!;
                    var text = snippet.FindControl<QuoteText>("Body")!;
                    Assert.True(toggle.IsChecked);
                    Assert.Equal(Loc.Get("Chat.PreviewCode"), AutomationProperties.GetName(toggle));
                    Assert.False(text.IsEffectivelyVisible);
                    void Click(string id) => Assert.Single(snippet.GetVisualDescendants().OfType<Button>(),
                        b => AutomationProperties.GetAutomationId(b) == id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Click("CopyCode");
                    Assert.Equal(expected[i], actions.Copied);
                    Click("SaveCode");
                    Assert.Equal(expected[i], actions.Saved);
                    Assert.Equal(i == 0 ? "block.mmd" : "block.tex", actions.Suggested);
                    toggle.Focus();
                    dialog.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                    dialog.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                    dialog.UpdateLayout();
                    Assert.False(toggle.IsChecked);
                    Assert.True(text.IsEffectivelyVisible);
                    text.Focus();
                    text.SelectAll();
                    Assert.Equal(expected[i], text.SelectedText);
                    toggle.IsChecked = true;
                    Assert.Empty(text.SelectedText);
                }
            }
            finally { dialog.Close(); }
        });
    }

    [AvaloniaFact]
    public async Task PreviewBudgetIsSharedAndResetOnReplacement()
    {
        var markdown = new MessageMarkdown { Source = string.Concat(Enumerable.Repeat("~~~math\nx=2\n~~~\n\n", 6)) };
        var window = new Window { Width = 640, Height = 820, Content = new ScrollViewer { Content = markdown } };
        try
        {
            window.Show();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            window.UpdateLayout();
            var blocks = markdown.GetVisualDescendants().OfType<CodeSnippet>().ToArray();
            Assert.Equal(6, blocks.Length);
            Assert.Equal(4, blocks.Count(b => b.FindControl<ToggleButton>("PreviewToggle")!.IsVisible));
            Assert.True(blocks[^1].FindControl<QuoteText>("Body")!.IsVisible);
            markdown.Source = "~~~tex\nx=3\n~~~";
            await DrawAsync(window, "formula-replacement");
            var replacement = Assert.Single(markdown.GetVisualDescendants().OfType<CodeSnippet>());
            Assert.True(replacement.FindControl<ToggleButton>("PreviewToggle")!.IsChecked);
            Assert.IsType<SnippetPreview>(replacement.FindControl<ScrollViewer>("PreviewPane")!.Content);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewRendersDiagramsAndEquationsWithTheirSourceAvailable(bool sequence)
    {
        await WithWindowAsync(async (window, host) =>
        {
            string question = sequence ? "How does the agent find a receipt?" : "Show the Scroll workflow and the mean of two token counts.";
            string answer = sequence ? "The agent asks history for the original rows.\n\n~~~mermaid\n" + Sequence + "\n~~~"
                : "### From a live turn to the original evidence\n\n~~~mermaid\n" + Flow +
                  "\n~~~\n\nThe mean of two token counts is\n\n~~~latex\n" + Expression + "\n~~~";
            var chat = host.CreateChat("default", sequence ? "Receipt lookup" : "Scroll workflow", "codex");
            host.Store.Append(chat.Id, new(Role.User, question));
            host.Store.Append(chat.Id, new(Role.Assistant, answer));
            if (sequence) window.Height = 930;
            window.RequestedThemeVariant = ThemeVariant.Light;
            window.Model.SelectChat(chat);
            string name = sequence ? "sequence" : "formula";
            await DrawAsync(window, name + "-light");
            var previews = window.GetVisualDescendants().OfType<SnippetPreview>().ToArray();
            Assert.Equal(sequence ? 1 : 2, previews.Length);
            Assert.All(previews, p => Assert.True(p.IsEffectivelyVisible && p.Scene.Fits()));
            window.RequestedThemeVariant = ThemeVariant.Dark;
            await DrawAsync(window, name + "-dark");
            Assert.All(previews, p => Assert.Equal(ThemeVariant.Dark, p.ActualThemeVariant));
        });
    }
}
