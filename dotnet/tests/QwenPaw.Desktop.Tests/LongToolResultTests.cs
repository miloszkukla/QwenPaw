using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task LongToolResultsOfferASaveActionWithoutLayingOutTheFullTranscript()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "June inventory");
            host.Store.Append(chat.Id, new(Role.User, "Read inventory.md"));
            host.Store.Append(chat.Id, new(Role.Assistant, "", [new("call", "read_file", "{}")]));
            var content = new string('A', 7999) + "📔" + new string('B', 70_000) + "Record 103";
            host.Store.Append(chat.Id, new(Role.Tool, content, ToolCallId: "call", ToolName: "read_file")
            {
                ContextTag = ScrollContextManager.LongToolResult
            });
            window.Model.SelectChat(chat);
            var tool = Assert.Single(window.Model.Messages, item => item.IsTool);
            Assert.Equal(content, tool.Raw.Text);
            Assert.Equal(new string('A', 7999) + "…", tool.ToolPreview);
            await UntilAsync(() => window.GetVisualDescendants().OfType<Expander>().Any(e => e.Header?.ToString() == tool.ToolLabel));
            var expander = Assert.Single(window.GetVisualDescendants().OfType<Expander>(), e => e.Header?.ToString() == tool.ToolLabel);
            expander.IsExpanded = true;
            window.UpdateLayout();
            Assert.True(Element<Button>(window, "SaveToolResult").IsVisible);
            Assert.Contains(expander.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == tool.ToolPreview);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == content);
        });
    }
}
