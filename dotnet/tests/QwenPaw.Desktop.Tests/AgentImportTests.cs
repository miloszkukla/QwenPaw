using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.AgentImport;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task AgentImportNeedsExplicitFolderAndCheckedItemsAndLeavesTheResultArchived()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            window.Model.Navigate("Settings");
            async Task ClickAsync(Window owner, string title)
            {
                Button? Find() => owner.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                    b.Content?.ToString() == title && b.IsEffectivelyVisible && b.IsEnabled);
                await UntilAsync(() => Find() != null);
                Find()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            async Task<Window> DialogAsync(string title)
            {
                Window? Find() => window.OwnedWindows.OfType<Window>().FirstOrDefault(w => w.Title == title);
                await UntilAsync(() => Find() != null);
                return Find()!;
            }
            await ClickAsync(window, "Import Codex or Qoder");
            var source = await DialogAsync("Import Codex or Qoder");
            await ClickAsync(source, "Preview");
            Assert.True(source.IsVisible);
            var folder = Assert.Single(source.GetVisualDescendants().OfType<TextBox>(),
                t => AutomationProperties.GetName(t) == "Source folder");
            folder.Text = Path.GetFullPath("../../../../../../tests/fixtures/portability/codex-mini", AppContext.BaseDirectory);
            await ClickAsync(source, "Preview");
            var review = await DialogAsync("Review Codex import");
            await ClickAsync(review, "Import selected");
            Assert.True(review.IsVisible);
            var choices = review.GetVisualDescendants().OfType<CheckBox>().ToArray();
            Assert.All(choices, item => Assert.False(item.IsChecked));
            Assert.Single(choices, item => item.Content?.ToString() == "Conversation").IsChecked = true;
            await DrawAsync(review, "agent-import");
            await ClickAsync(review, "Import selected");
            var done = await DialogAsync("Import complete");
            await ClickAsync(done, "Close");
            var chat = Assert.Single(host.Store.Chats("default", true), c => c.ImportedDialogue);
            Assert.True(chat.Archived);
            Assert.Equal(2, host.Store.History(chat.Id).Count);
            Assert.Empty(new AgentImporter(host.Store).Drafts("default"));
            var restored = await host.ArchiveConversationAsync(chat.Id, false);
            window.Model.SelectChat(restored);
            Assert.True(window.Model.ImportedDialogue);
            Assert.Equal("Imported chat", window.Model.ToolLabel);
            window.Model.ToggleToolsCommand.Execute(null);
            Assert.Equal("Chat only", window.Model.ToolLabel);
            Assert.Null(loop.Last);
        }, loop);
    }
}
