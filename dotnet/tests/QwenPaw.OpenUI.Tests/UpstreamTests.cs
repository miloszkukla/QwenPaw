using System.Text.Json;

namespace QwenPaw.OpenUI.Tests;

public class UpstreamTests
{
    [Fact]
    public void BundledSeedRecomputesTheTotalAndOnlyCreatesADraftOnClick()
    {
        using var source = new StreamReader(typeof(UpstreamTests).Assembly.GetManifestResourceStream("seeds.openui")!);
        var text = source.ReadToEnd();
        var document = OpenUiParser.Parse(text);
        var original = document.Root;
        var slider = original.Children[0];
        Assert.Equal(OpenUiKind.Slider, slider.Kind);
        Assert.Equal("Seeds", slider.Label);
        Assert.Equal(1, slider.Min);
        Assert.Equal(20, slider.Max);
        Assert.Equal(1, slider.Step);
        Assert.Equal(5, slider.Number);
        Assert.Equal("Total Runs: 35", original.Children[1].Text);
        var next = original.Children[2];
        Assert.Equal("Continue analysis", next.Label);
        document.SetNumber(slider.Id, 8);
        Assert.Equal("Total Runs: 56", document.Root.Children[1].Text);
        Assert.Equal("Continue the analysis using 8 seeds", document.Activate(next.Id));
        Assert.Equal("Total Runs: 35", original.Children[1].Text);
        Assert.Equal(5, OpenUiParser.Parse(text).Root.Children[0].Number);
        document.Reset();
        Assert.Equal("Continue the analysis using 5 seeds", document.Activate(next.Id));
    }

    [Fact]
    public void UpstreamFormUsesTheSecondArgumentForButtons()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([form])
            form = Form("registration", buttons, [field])
            buttons = Buttons([Button("Submit", @ToAssistant("Register"))])
            field = FormControl("Name", Input("name", "Your name"))
            """);
        var form = Assert.Single(document.Root.Children);
        var field = form.Children[0];
        Assert.Equal("Name", field.Label);
        Assert.Equal("Your name", field.Placeholder);
        document.SetValue(field.Id, "Ada");
        var draft = document.Activate(Assert.Single(form.Children[1].Children).Id);
        Assert.Equal("Register\n\n{\n  \"form\": {\n    \"name\": \"Ada\"\n  }\n}", draft?.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void PureFunctionWorksInTextAndDraft()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([TextContent("Total: " + @Sum([1, 2, 3])), Button("Continue", @ToAssistant("Total: " + @Sum([1, 2, 3])))])
            """);
        Assert.Equal("Total: 6", document.Root.Children[0].Text);
        Assert.Equal("Total: 6", document.Activate(document.Root.Children[1].Id));
    }

    [Fact]
    public void RepeatedReferencesHaveIndependentOccurrenceIdsAndFieldValues()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([heading, tabs, tabs])
            tabs = Tabs([TabItem("a", "Tab A", [TextContent("Panel A")]), TabItem("b", "Tab B", [field])])
            heading = Card([TextContent("Title")])
            field = Input("name", "Your name")
            """);
        var first = document.Root.Children[1];
        var second = document.Root.Children[2];
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("Tab A", first.Children[0].Label);
        Assert.Equal("Panel A", first.Children[0].Children[0].Text);
        var input = first.Children[1].Children[0];
        document.SetValue(input.Id, "Local edit");
        Assert.Equal("Local edit", document.Root.Children[1].Children[1].Children[0].Value);
        Assert.Empty(document.Root.Children[2].Children[1].Children[0].Value);
        Assert.Equal(second.Id, document.Root.Children[2].Id);
    }

    [Fact]
    public void MultipleSubmissionsAreInOneDraftAndNothingIsSent()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([Button("Go", Action([@ToAssistant("First"), @ToAssistant("Second")]))])
            """);
        Assert.Equal("First\n\nSecond", document.Activate("root/0"));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("java\tscript:alert(1)")]
    [InlineData("\n javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("file:///tmp/example.html")]
    public void EditableTableUrlCellsAreInertStrings(string url)
    {
        var document = OpenUiParser.Parse($$"""
            root = EditableTable("links", [{type: "url", key: "url", header: "Link"}], [{id:"1", values:[{{JsonSerializer.Serialize(url)}}]}])
            """);
        Assert.Equal(OpenUiKind.Table, document.Root.Kind);
        Assert.Equal("Link", Assert.Single(document.Root.Columns));
        Assert.Equal(url, Assert.Single(Assert.Single(document.Root.Rows)));
        Assert.Throws<OpenUiException>(() => document.Activate(document.Root.Id));
    }

    [Theory]
    [InlineData("TextContent")]
    [InlineData("MarkDownRenderer")]
    [InlineData("CodeBlock")]
    public void PlainStringsDoNotCreateNodes(string component)
    {
        const string text = "<img src=\"x\" onerror=\"window.__openuiExecuted=true\"><script>run()</script>";
        var language = component == "CodeBlock" ? "\"javascript\", " : "";
        var node = OpenUiParser.Parse($"root = {component}({language}{JsonSerializer.Serialize(text)})").Root;
        Assert.Empty(node.Children);
        Assert.Equal(text, node.Text);
        Assert.Equal(component == "CodeBlock" ? OpenUiKind.Code : OpenUiKind.Text, node.Kind);
    }

    [Fact]
    public void PromptExamplesMatchTheNativeParser()
    {
        var examples = OpenUiParser.Instructions.Split('\n')
            .Where(s => s.Contains(" = ", StringComparison.Ordinal)).ToArray();
        foreach (var group in new[] { examples[..5], examples[5..] })
        {
            var example = OpenUiParser.Parse(string.Join('\n', group));
            Assert.NotEmpty(example.Root.Children);
        }
    }
}
