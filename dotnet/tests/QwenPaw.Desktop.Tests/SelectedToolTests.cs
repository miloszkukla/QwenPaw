using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task SelectionFollowsItsOwnDraftAndAppliesOnce()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.ChooseProviderCommand.Execute(host.Provider("codex"));
            model.Draft = "Check the invoice in this workspace.";
            var choosing = model.ChooseToolsCommand.ExecuteAsync(null);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            Element<CheckBox>(dialog, "SelectTool-read_file").IsChecked = true;
            Element<CheckBox>(dialog, "SelectTool-list_files").IsChecked = true;
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<CheckBox>(),
                b => AutomationProperties.GetName(b) == "recall_history_sql");
            await DrawAsync(dialog, "choose-tools");
            Press(Named(dialog, "Use for next message")!);
            await choosing;
            Assert.True(model.HasToolSelection);
            var other = host.CreateChat("default", "Different draft");
            model.SelectChat(other);
            Assert.False(model.HasToolSelection);
            model.NewChat();
            Assert.True(model.HasToolSelection);
            Assert.Contains("read_file", model.SelectionLabel);
            Assert.Equal("Check the invoice in this workspace.", model.Draft);
            await DrawAsync(window, "selected-tools");
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !model.Busy && loop.Last != null);
            Assert.Equal(["read_file", "list_files"], loop.Last!.Tools.Select(t => t.Name));
            Assert.False(model.HasToolSelection);
            Assert.Equal("Tools on", model.ToolLabel);
            model.Draft = "Continue";
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !model.Busy && loop.Last.Tools.Count > 2);
            Assert.Contains(loop.Last.Tools, t => t.Name == "recall_history");
        }, loop);
    }

    [AvaloniaFact]
    public async Task CancelledSelectionAndCommandsNeverExpandADraftWithoutConsent()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.ToggleToolsCommand.Execute(null);
            Assert.True(model.PlainChat);
            var choosing = model.ChooseToolsCommand.ExecuteAsync(null);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            Element<CheckBox>(dialog, "SelectTool-read_file").IsChecked = true;
            Press(Named(dialog, "Use for next message")!);
            await choosing;
            var edit = model.ChooseToolsCommand.ExecuteAsync(null);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var editor = Assert.Single(window.OwnedWindows.OfType<Window>());
            Element<CheckBox>(editor, "SelectTool-write_file").IsChecked = true;
            editor.Close(false);
            await edit;
            Assert.DoesNotContain("write_file", model.SelectionLabel);
            model.Draft = "/goal create a file";
            await model.SendCommand.ExecuteAsync(null);
            Assert.True(model.HasToolSelection);
            Assert.Null(loop.Last);
            Assert.Empty(host.Store.Chats("default"));
            model.ClearToolsCommand.Execute(null);
            Assert.Equal("Chat only", model.ToolLabel);
            Assert.Equal("/goal create a file", model.Draft);
        }, loop);
    }
}
