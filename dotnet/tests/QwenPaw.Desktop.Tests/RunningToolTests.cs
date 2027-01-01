using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnerStopsOnlyTheReviewedToolAndTheChatReceivesAReceipt(bool inbox)
    {
        var loop = new MockLoop { Call = new("request-42", "check_totals", """{"note":"synthetic-private-input"}""") };
        await WithWindowAsync(async (window, host) =>
        {
            var pending = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var binding = new ToolBinding(new("check_totals", "Verify totals", "{}", true),
                (_, ct) => pending.Task.WaitAsync(ct)) { OffloadTimeout = TimeSpan.FromMinutes(1) };
            host.Offloads.SetAutomatic("default", true);
            var chat = host.CreateChat("default", "Check design quantities");
            var run = host.Runtime.Start(chat.Id, "Verify the totals", options: new() { ScopedTools = [binding] });
            window.Model.SelectChat(chat);
            await UntilAsync(() => window.Model.Approval != null);
            Assert.Empty(host.Offloads.ActiveCalls("default"));
            window.Model.DecideCommand.Execute("allow");
            await UntilAsync(() => window.Model.PendingTool != null);
            var active = Assert.Single(host.Offloads.ActiveCalls("default"));
            Assert.Equal(run.Snapshot.Info.Id, active.RunId);
            Assert.True(active.CanCancel);
            if (inbox)
            {
                window.Model.Navigate("Inbox");
                await UntilAsync(() => Named(window, "Running tools") != null);
                Press(Named(window, "Running tools")!);
                await UntilAsync(() => Named(window, "Keep in chat") != null);
                await DrawAsync(window, "running-tools");
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), item =>
                    item.IsEffectivelyVisible && item.Text?.Contains("synthetic-private-input") == true);
                Press(Named(window, "Keep in chat")!);
                await UntilAsync(() => Named(window, "Keep in chat") == null);
                Assert.Equal(ToolCallStatus.Kept, Assert.Single(host.Offloads.ActiveCalls("default")).Status);
                Press(Named(window, "Cancel tool")!);
            }
            else
            {
                var cancel = Element<Button>(window, "CancelTool");
                Assert.True(cancel.IsEffectivelyVisible);
                cancel.Command!.Execute(cancel.CommandParameter);
            }
            await UntilAsync(() => run.Completion.IsCompleted && !window.Model.Busy);
            Assert.Equal(RunState.Completed, (await run.Completion).State);
            var messages = host.Store.History(chat.Id);
            var receipt = Assert.Single(messages, m => m.Role == Role.Tool);
            Assert.True(receipt.IsError);
            Assert.Equal("request-42", receipt.ToolCallId);
            Assert.Contains("cancel", receipt.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Ready for review", messages.Last().Text);
            Assert.Empty(host.Offloads.ActiveCalls("default"));
            Assert.False(host.Offloads.Control("default", active.RunId, active.Id, ToolCallAction.Move, chat.Id));
            Assert.Empty(host.Inbox.Tasks("default").Tasks);
            Assert.Null(window.Model.PendingTool);
            if (inbox)
            {
                await UntilAsync(() => Named(window, "Cancel tool") == null);
                Assert.Equal("Inbox", window.Model.Page);
            }
        }, loop);
    }
}
