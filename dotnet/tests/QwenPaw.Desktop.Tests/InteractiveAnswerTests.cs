using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.Views;
using QwenPaw.Host;
using QwenPaw.OpenUI;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private const string Planner = """
        root = Stack([input, summary, review])
        $guests = [5]
        input = Slider("guests", "continuous", 1, 24, 1, [5], "Guests", {}, $guests)
        summary = TextContent("Apples needed: " + ($guests[0] * 3))
        review = Button("Use this estimate", @ToAssistant("Plan for " + $guests[0] + " guests."))
        """;

    private static void ShowAnswer(MainWindow window, PawHost host, string block, bool enabled = true)
    {
        host.Store.SetSetting("openui:default", enabled ? "1" : null);
        var chat = host.CreateChat("default", "Picnic planner", "codex");
        host.Store.Append(chat.Id, new(Role.User, "Estimate how many apples I need for the picnic."));
        host.Store.Append(chat.Id, new(Role.Assistant, "Allow three apples per guest.\n\n```openui-lang\n" + block + "\n```"));
        window.Model.SelectChat(chat);
        window.UpdateLayout();
    }

    private static Button AnswerButton(Control parent, string label) =>
        parent.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == label);

    [AvaloniaFact]
    public async Task SliderPreparesASeparateEditableDraftAndKeepsExistingText()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            ShowAnswer(window, host, Planner);
            var view = Assert.Single(window.GetVisualDescendants().OfType<InteractiveAnswer>());
            var slider = Assert.Single(view.GetVisualDescendants().OfType<Slider>());
            slider.Value = 8;
            Assert.Contains(view.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == "Apples needed: 24");
            await DrawAsync(window, "openui");
            var use = AnswerButton(view, "Use this estimate");
            window.Model.Draft = "Existing notes";
            use.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("Existing notes", window.Model.Draft);
            window.Model.Draft = "";
            use.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("Plan for 8 guests.", window.Model.Draft);
            Assert.Equal(2, window.Model.Messages.Count);
            Assert.Null(loop.Last);
            AnswerButton(view, "Reset").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(5, slider.Value);
            Assert.Equal("Plan for 8 guests.", window.Model.Draft);
            await window.Model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !window.Model.Busy);
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.Contains(loop.Last!.History, m => m.Text.Contains(OpenUiParser.Instructions, StringComparison.Ordinal));
        }, loop);
    }

    [AvaloniaFact]
    public async Task FormCommandsAreQuotedAndAStaleButtonCannotActInANewChat()
    {
        await WithWindowAsync(async (window, host) =>
        {
            ShowAnswer(window, host, """
                root = Form("signup", Buttons([Button("Prepare", @ToAssistant("/clear --confirm"))]), [field])
                field = FormControl("Name", Input("name", "Display name"), true)
                """);
            var view = Assert.Single(window.GetVisualDescendants().OfType<InteractiveAnswer>());
            var prepare = AnswerButton(view, "Prepare");
            prepare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(string.IsNullOrEmpty(window.Model.Draft));
            Assert.Single(view.GetVisualDescendants().OfType<TextBox>()).Text = "Sam";
            prepare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.StartsWith("//clear --confirm", window.Model.Draft);
            Assert.Contains("Sam", window.Model.Draft);
            window.Model.Draft = "";
            window.Model.NewChat();
            prepare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(string.IsNullOrEmpty(window.Model.Draft));
            await DrawAsync(window, "openui-empty");
        });
    }

    [AvaloniaFact]
    public async Task TableChangesThePlotAndInvalidEditsBlockSubmission()
    {
        await WithWindowAsync(async (window, host) =>
        {
            ShowAnswer(window, host, """
                root = Stack([edit, chart, review])
                $rows = [["Reading",3],["Notes",2]]
                edit = EditableTable("plan", [{key:"item",header:"Item"},{key:"hours",type:"number",header:"Hours"}], $rows)
                chart = BarChart([$rows[0][0],$rows[1][0]], [Series("Hours", [$rows[0][1],$rows[1][1]])])
                review = Button("Review", @ToAssistant("Review changes", {plan:$rows}))
                """);
            var view = Assert.Single(window.GetVisualDescendants().OfType<InteractiveAnswer>());
            var number = view.GetVisualDescendants().OfType<TextBox>().Single(b => AutomationProperties.GetName(b) == "Hours · Row 1");
            number.Text = "12.";
            Assert.Equal("12.", number.Text);
            number.Text = "12.5";
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Reading · Hours 12.5");
            var plot = Assert.Single(view.GetVisualDescendants().OfType<InteractivePlot>());
            await DrawAsync(window, "openui-plot");
            Assert.True(plot.Focus());
            window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Notes · Hours 2");
            number.Text = "bad";
            var review = AnswerButton(view, "Review");
            review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(string.IsNullOrEmpty(window.Model.Draft));
            number.Text = "4.5";
            review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("4.5", window.Model.Draft);
            Assert.Equal(2, window.Model.Messages.Count);
            await DrawAsync(window, "openui-table");
        });
    }

    [AvaloniaTheory]
    [InlineData(Planner, false)]
    [InlineData("root = Button(\"Login\", @OpenUrl(\"https://example.test/\"))", true)]
    [InlineData("root = Query(\"file:///tmp/x\")", true)]
    [InlineData("root = Form(\"test\", [", true)]
    public async Task InactiveOrUnsupportedAnswerHasNoActiveControls(string block, bool enabled)
    {
        await WithWindowAsync(async (window, host) =>
        {
            ShowAnswer(window, host, block, enabled);
            await DrawAsync(window, "openui-inert");
            Assert.Empty(window.GetVisualDescendants().OfType<InteractiveAnswer>());
            Assert.Contains(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
                t => t.Text?.Contains("root = ", StringComparison.Ordinal) == true);
        });
    }
}
