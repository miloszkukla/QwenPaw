using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using QwenPaw.Core;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task<Window> RetryDialogAsync(MainWindow window)
    {
        await UntilAsync(() => window.OwnedWindows.Count > 0);
        var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
        Assert.Equal(Loc.Get("Retry.Title"), dialog.Title);
        return dialog;
    }

    private static void ConfirmRetry(Window dialog) => Press(dialog.GetVisualDescendants().OfType<Button>()
        .Single(button => button.Content as string == Loc.Get("Retry.Review")));

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryLastPreservesTheParentAndOpensAnUnsentLiteralDraftWithAttachments(bool first)
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.ChooseProviderCommand.Execute(host.Provider("codex"));
            if (!first)
            {
                model.Draft = "Summarize the survey.";
                await model.SendCommand.ExecuteAsync(null);
                await UntilAsync(() => !model.Busy);
            }
            var file = new Attachment("notes.md", "text/markdown", "YQ==");
            model.Draft = "//clear --confirm";
            model.Attachments.Add(file);
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !model.Busy);
            Assert.False(model.Error, model.Notice);
            var original = model.Chat!;
            var saved = host.Store.History(original.Id);
            Assert.Equal("/clear --confirm", saved[^2].Text);
            model.Draft = "Keep this in the original conversation.";
            Assert.True(model.CanRetryLast);
            var retry = model.RetryLastCommand.ExecuteAsync(null);
            var dialog = await RetryDialogAsync(window);
            Assert.Single(host.Store.Chats(original.AgentId));
            ConfirmRetry(dialog);
            await retry;
            Assert.False(model.Error, model.Notice);
            var branch = model.Chat!;
            Assert.Equal(original.Id, branch.ParentChatId);
            Assert.NotEqual(original.Id, branch.Id);
            Assert.Equal("//clear --confirm", model.Draft);
            Assert.Equal(file, Assert.Single(model.Attachments));
            Assert.Empty(host.Store.Runs(branch.Id));
            Assert.False(model.CanRetryLast);
            Assert.Null(host.Store.Setting("scroll:" + branch.Id));
            Assert.Equal(saved.SkipLast(2).Select(m => m.Id), host.Store.History(branch.Id).Select(m => m.Id));
            Assert.Equal(saved.Select(m => m.Id), host.Store.History(original.Id).Select(m => m.Id));
            model.SelectChat(original);
            Assert.True(model.CanRetryLast);
            Assert.Equal("Keep this in the original conversation.", model.Draft);
            Assert.Empty(model.Attachments);
            model.SelectChat(branch);
            Assert.False(model.CanRetryLast);
            Assert.Equal(file, Assert.Single(model.Attachments));
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !model.Busy);
            Assert.Equal("/clear --confirm", host.Store.History(branch.Id)[^2].Text);
            Assert.Single(host.Store.Runs(branch.Id));
            Assert.True(model.CanRetryLast);
            Assert.Equal(saved.Count, host.Store.History(original.Id).Count);
        });
    }

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("intervening")]
    [InlineData("navigation")]
    public async Task RetryLastConfirmationIsBoundToOneReviewAndConversationVisit(string change)
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.ChooseProviderCommand.Execute(host.Provider("codex"));
            model.Draft = "Check the shipment";
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !model.Busy);
            var chat = model.Chat!;
            var retry = model.RetryLastCommand.ExecuteAsync(null);
            var dialog = await RetryDialogAsync(window);
            switch (change)
            {
                case "decline":
                    dialog.Close(false);
                    break;
                case "intervening":
                    await host.Runtime.Start(chat.Id, "An independent CLI turn").Completion;
                    ConfirmRetry(dialog);
                    break;
                case "navigation":
                    model.NewChat();
                    model.SelectChat(chat);
                    ConfirmRetry(dialog);
                    break;
            }
            await retry;
            Assert.Equal(change == "intervening", model.Error);
            Assert.Single(host.Store.Chats(chat.AgentId));
            Assert.Equal(chat.Id, model.Chat!.Id);
            Assert.Empty(model.Draft);
            Assert.Empty(model.Attachments);
        });
    }

    [AvaloniaFact]
    public async Task RetryLastRecoversStoppedInputWithoutResumingTheInterruptedReply()
    {
        var loop = new FollowUpLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.ChooseProviderCommand.Execute(host.Provider("codex"));
            model.Draft = "Review the map.";
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => model.Messages.LastOrDefault()?.Raw.IsPartial == true);
            Assert.False(model.CanRetryLast);
            model.StopCommand.Execute(null);
            await UntilAsync(() => !model.Busy);
            var original = model.Chat!;
            Assert.Equal(RunState.Cancelled, Assert.Single(host.Store.Runs(original.Id)).State);
            var retry = model.RetryLastCommand.ExecuteAsync(null);
            var dialog = await RetryDialogAsync(window);
            ConfirmRetry(dialog);
            await retry;
            Assert.False(model.Error, model.Notice);
            Assert.Equal("Review the map.", model.Draft);
            Assert.Empty(model.Messages);
            Assert.Equal(original.Id, model.Chat!.ParentChatId);
            Assert.Single(loop.Requests);
        }, loop);
    }
}
