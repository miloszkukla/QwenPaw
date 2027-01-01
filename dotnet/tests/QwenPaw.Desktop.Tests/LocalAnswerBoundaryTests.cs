using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.Views;
using QwenPaw.Host;
using QwenPaw.Storage;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task OriginalLocalAnswerSurvivesAStoreReopenAndCanBeSelected(string newline)
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "A literal marker");
            string prefix = $"alpha{newline}</think>{newline}{newline}";
            var message = new ChatMessage(Role.Assistant, "omega", Reasoning: "separate") { LocalAnswerPrefix = prefix };
            host.Store.Append(chat.Id, new(Role.User, "Show me the marker"));
            host.Store.Append(chat.Id, message);
            using (var reopened = new PawStore(host.Root))
            {
                var saved = reopened.History(chat.Id).Last();
                Assert.Equal(message, saved);
            }
            var json = JsonDocument.Parse(host.ExportChat(chat.Id, json: true));
            using (json)
            {
                var rows = json.RootElement.GetProperty("rows");
                Assert.False(rows[0].GetProperty("message").TryGetProperty("local_answer_prefix", out _));
                var stored = rows[1].GetProperty("message");
                Assert.Equal(prefix + "omega", stored.GetProperty("local_answer_prefix").GetString() +
                    stored.GetProperty("text").GetString());
                Assert.Equal("separate", stored.GetProperty("reasoning").GetString());
            }

            window.Model.SelectChat(chat);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            window.UpdateLayout();
            var reply = window.Model.Messages.Last();
            Assert.Equal("omega", reply.Content);
            Assert.Equal(prefix + "omega", reply.OriginalReply);
            Assert.False(window.Model.Messages.First().HasOriginalReply);
            var original = Assert.Single(window.GetVisualDescendants().OfType<Expander>(),
                e => e.IsEffectivelyVisible && AutomationProperties.GetAutomationId(e) == "OriginalLocalReply");
            Assert.False(original.IsExpanded);
            original.IsExpanded = true;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var text = Assert.IsType<SelectableTextBlock>(original.Content);
            text.Focus();
            text.SelectAll();
            Assert.Equal(prefix + "omega", text.SelectedText);
            Assert.Single(window.GetVisualDescendants().OfType<MessageMarkdown>(), m => m.IsEffectivelyVisible);
        });
    }
}
