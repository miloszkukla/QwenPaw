using System.Text.Json;

namespace QwenPaw.OpenUI.Tests;

public class InteractionTests
{
    [Fact]
    public void DraftIncludesOnlyExplicitContextAndActiveForm()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([person, other, Button("Standalone", @ToAssistant("Ready"))])
            $private = "private state"
            $count = 8
            person = Form("person", submit, [name, optIn, Color, selected, disabled])
            submit = Buttons([Button("Apply", @ToAssistant("  Send  ", {count: $count}))])
            name = FormControl("Name", Input("name", "Type your name"), true)
            optIn = Switch("optIn", "Accept")
            Color = Select("color", [Option("blue","Blue"), {value:"red",label:"Red"}])
            selected = CheckboxGroup("selected", ["One", "Two", "Three"])
            disabled = Input("disabled", "hint", {disabled: true, defaultValue: "ignored"})
            other = Form("other", submit, [Input("name")])
            """);
        var form = document.Root.Children[0];
        var fields = form.Children;
        var submit = fields[5].Children[0];
        Assert.Throws<OpenUiException>(() => document.Activate(submit.Id));
        document.SetValue(document.Root.Children[1].Children[0].Id, "sibling");
        document.SetValue(fields[0].Id, "Ada \"例\"");
        document.SetChecked(fields[1].Id, true);
        document.SetValue(fields[2].Id, "blue");
        document.SetValues(fields[3].Id, ["Two", "Three"]);
        Assert.Throws<OpenUiException>(() => document.SetValue(fields[4].Id, "bad"));
        Assert.Equal("Ready", document.Activate(document.Root.Children[2].Id));
        var draft = document.Activate(submit.Id)!;
        Assert.StartsWith("Send\n\n", draft, StringComparison.Ordinal);
        Assert.DoesNotContain("private state", draft, StringComparison.Ordinal);
        Assert.DoesNotContain("sibling", draft, StringComparison.Ordinal);
        Assert.DoesNotContain("ignored", draft, StringComparison.Ordinal);
        using var payload = JsonDocument.Parse(draft[6..]);
        Assert.Equal(8, payload.RootElement.GetProperty("context").GetProperty("count").GetInt32());
        var values = payload.RootElement.GetProperty("form");
        Assert.Equal("Ada \"例\"", values.GetProperty("name").GetString());
        Assert.True(values.GetProperty("optIn").GetBoolean());
        Assert.Equal("blue", values.GetProperty("color").GetString());
        Assert.Equal(["Two", "Three"], values.GetProperty("selected").EnumerateArray().Select(i => i.GetString()));
        Assert.False(values.TryGetProperty("disabled", out _));
    }

    [Fact]
    public void LocalMutationIsExplicitAndChainedActionsReadUpdatedState()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([TextContent("Count " + $count), plus, send, reset])
            $count = 1
            plus = Button("Plus one", @Set($count, $count + 1))
            send = Button("Send", Action([@Set($count, $count * 2), @ToAssistant("Count " + $count)]))
            reset = Button("Reset", @Reset($count))
            """);
        Assert.Equal("Count 1", document.Root.Children[0].Text);
        Assert.Null(document.Activate("root/1"));
        Assert.Equal("Count 2", document.Root.Children[0].Text);
        Assert.Equal("Count 4", document.Activate("root/2"));
        Assert.Equal("Count 4", document.Root.Children[0].Text);
        Assert.Null(document.Activate("root/3"));
        Assert.Equal("Count 1", document.Root.Children[0].Text);
    }

    [Fact]
    public void FailedInteractionIsTransactional()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([slider, result, failed])
            $x = 2
            slider = Slider("x", 0, 10, 1, 2, "X", $x)
            result = TextContent(10 / $x)
            failed = Button("Bad", Action([@Set($x, 5), @ToAssistant(" "), @Reset()]))
            """);
        var original = document.Root;
        Assert.Throws<OpenUiException>(() => document.SetNumber("root/0", 0));
        Assert.Same(original, document.Root);
        Assert.Throws<OpenUiException>(() => document.Activate("root/2"));
        Assert.Same(original, document.Root);
        Assert.Equal("5", document.Root.Children[1].Text);
        document.SetNumber("root/0", 5);
        Assert.Equal("2", document.Root.Children[1].Text);
    }

    [Fact]
    public void EditableFieldsShareOnlyExplicitBindings()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([Input("a","A",$name), TextArea("b","B",$name), TextContent("Hi, " + $name), reset])
            $name = "Ada"
            reset = Button("Clear", @Reset())
            """);
        document.SetValue("root/0", "Grace");
        Assert.Equal("Grace", document.Root.Children[1].Value);
        Assert.Equal("Hi, Grace", document.Root.Children[2].Text);
        Assert.Null(document.Activate("root/3"));
        Assert.Equal("Ada", document.Root.Children[0].Value);
    }

    [Fact]
    public void GroupValidationAndPrimitiveTypesWorkForEveryControl()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([
              DatePicker("birthday"),
              RadioGroup("color", [Radio("red", "Red"), Radio("blue", "Blue")]),
              Checkbox("checked", "Confirmed", false),
              NumberInput("age", 5, 0, 20, 0.5),
              CheckboxGroup("sizes", [Option("s", "Small"), Option("m", "Medium")]),
              TextArea("note", "Optional"),
              Button("Disabled", @ToAssistant("No"), {disabled:true})
            ])
            """);
        document.SetValue("root/0", "2024-02-29");
        document.SetValue("root/1", "blue");
        document.SetChecked("root/2", true);
        document.SetNumber("root/3", 9.5);
        document.SetValues("root/4", ["m", "s"]);
        document.SetValue("root/5", "multiple\nlines");
        var result = document.Root.Children;
        Assert.Equal("2024-02-29", result[0].Value);
        Assert.Equal("Blue", result[1].Options[1].Label);
        Assert.Equal("blue", Assert.Single(result[1].Selected));
        Assert.True(result[2].Checked);
        Assert.Equal(9.5, result[3].Number);
        Assert.Equal(["m", "s"], result[4].Selected);
        Assert.Equal("multiple\nlines", result[5].Value);
        Assert.True(result[6].Disabled);
        Assert.Throws<OpenUiException>(() => document.SetValue("root/0", "2025-02-29"));
        Assert.Throws<OpenUiException>(() => document.SetValue("root/1", "missing"));
        Assert.Throws<OpenUiException>(() => document.SetNumber("root/2", 1));
        Assert.Throws<OpenUiException>(() => document.SetNumber("root/3", 9.1));
        Assert.Throws<OpenUiException>(() => document.SetNumber("root/3", -1));
        Assert.Throws<OpenUiException>(() => document.SetNumber("root/3", double.NaN));
        Assert.Throws<OpenUiException>(() => document.SetValues("root/4", ["s", "s"]));
        Assert.Throws<OpenUiException>(() => document.SetValues("root/4", ["bad"]));
        Assert.Throws<OpenUiException>(() => document.SetChecked("root/5", true));
        Assert.Throws<OpenUiException>(() => document.SetValue("root/5", new string('x', 4097)));
        Assert.Throws<OpenUiException>(() => document.Activate("root/6"));
        Assert.Throws<OpenUiException>(() => document.Activate("missing"));
        Assert.Throws<OpenUiException>(() => document.SetValue("missing", ""));
        Assert.Same(result, document.Root.Children);
    }

    [Fact]
    public void OverlongDraftIsRejectedWithoutCommittingEarlierMutations()
    {
        var message = new string('a', 8192);
        var document = OpenUiParser.Parse($$"""
            root = Stack([TextContent($value), button])
            $value = 1
            message = "{{message}}"
            button = Button("Go", Action([@Set($value, 2), @ToAssistant(message), @ToAssistant(message)]))
            """);
        Assert.Throws<OpenUiException>(() => document.Activate("root/1"));
        Assert.Equal("1", document.Root.Children[0].Text);
    }

    [Fact]
    public void TooManySelectionsDoNotEnumerateAnUnboundedInput()
    {
        var document = OpenUiParser.Parse("""root = CheckboxGroup("tags", ["blue", "green"])""");
        Assert.Throws<OpenUiException>(() => document.SetValues("root", UnexpectedEnd()));
        Assert.Empty(document.Root.Selected);

        static IEnumerable<string> UnexpectedEnd()
        {
            yield return "blue";
            yield return "green";
            yield return "another";
            throw new InvalidOperationException("Should never enumerate the rest of the sequence.");
        }
    }
}
