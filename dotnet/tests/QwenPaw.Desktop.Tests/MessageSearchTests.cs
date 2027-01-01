using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.Views;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task MessageSearchOpensAnArchivedTurnInContextWithoutReplacingTheLiveTailOrDraft()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var owner = window.Model;
            var chat = host.CreateChat("default", "New library opening");
            var phrase = new ChatMessage(Role.User, "The opening date is 14 June. Keep the two reading rooms separate.");
            await Task.Run(() =>
            {
                for (int i = 0; i < 80; i++)
                {
                    host.Store.Append(chat.Id, i == 19 ? phrase : new(Role.User, $"Review part {i + 1} of the plan."));
                    host.Store.Append(chat.Id, new(Role.Assistant, i == 19
                        ? "Both rooms are listed separately in the schedule.\n⟦ Private protocol headline ⟧"
                        : "I’ll include it in the checklist."));
                }
            }, TestContext.Current.CancellationToken);
            var scroll = new ScrollContextManager(host.Store, chat);
            var archive = await scroll.PrepareAsync(host.Provider("qwenpaw-local"), "", [], force: true,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(archive.Evicted > 40);
            var scrollState = host.Store.Setting("scroll:" + chat.Id);
            owner.SelectChat(chat);
            owner.Draft = "Continue drafting the invitation";
            owner.Search = "14 June";
            await DrawAsync(window, "message-search-start");
            Element<Button>(window, "FindMessages").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var search = Assert.Single(window.OwnedWindows.OfType<MessageSearch>());
            Button[] Hits() => search.GetVisualDescendants().OfType<Button>().Where(b => b.DataContext is SearchResult).ToArray();
            await UntilAsync(() => Hits().Length == 1);
            var result = Assert.IsType<SearchResult>(Hits()[0].DataContext);
            Assert.Equal("14 June", result.Term);
            Assert.Equal(phrase.Id, result.Hit.MessageId);
            await DrawAsync(search, "message-search");
            Hits()[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => owner.BrowsingHistory);
            Assert.DoesNotContain(owner.Messages, row => row.Id == phrase.Id);
            Assert.Equal(phrase.Id, Assert.Single(owner.TranscriptMessages, row => row.IsSearchHit).Id);
            Assert.True(owner.CanLookAhead && owner.CanLookBack);
            await DrawAsync(window, "message-match");
            await UntilAsync(() => window.GetVisualDescendants().OfType<MessageView>()
                .Any(view => view.DataContext is ViewModels.MessageModel { IsSearchHit: true }));
            var first = owner.TranscriptMessages[0].Id;
            await owner.PageHistoryCommand.ExecuteAsync("earlier");
            Assert.DoesNotContain(owner.TranscriptMessages, row => row.Id == first);
            Assert.False(owner.CanLookBack);
            await owner.PageHistoryCommand.ExecuteAsync("later");
            Assert.Equal(first, owner.TranscriptMessages[0].Id);
            Assert.Equal(phrase.Id, Assert.Single(owner.TranscriptMessages, row => row.IsSearchHit).Id);
            owner.LatestCommand.Execute(null);
            Assert.False(owner.BrowsingHistory);
            Assert.Same(owner.Messages, owner.TranscriptMessages);
            Assert.Equal("Continue drafting the invitation", owner.Draft);
            Assert.Equal(scrollState, host.Store.Setting("scroll:" + chat.Id));
            Assert.Null(loop.Last);
        }, loop);
    }

    [AvaloniaFact]
    public async Task MessageSearchScopesAndCancelsWithoutRestoringChatsOrRevealingProtocolText()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var owner = window.Model;
            var archived = host.CreateChat("default", "Previously archived");
            host.Store.Append(archived.Id, new(Role.Assistant, "Archived note\n⟦ Private protocol headline ⟧"));
            await host.ArchiveConversationAsync(archived.Id, true);
            var current = host.CreateChat("default", "Active chat");
            host.Store.Append(current.Id, new(Role.User, "Active note"));
            owner.SelectChat(current);
            var firstSearch = window.FindMessagesAsync(true);
            var search = Assert.Single(window.OwnedWindows.OfType<MessageSearch>());
            var query = Element<TextBox>(search, "MessageQuery");
            var scope = search.FindControl<ComboBox>("Scope")!;
            Assert.Equal(2, scope.SelectedIndex);
            query.Text = "note";
            SearchResult? Top() => search.GetVisualDescendants().OfType<Button>()
                .Select(button => button.DataContext).OfType<SearchResult>().FirstOrDefault();
            await UntilAsync(() => Top()?.Title == current.Name);
            scope.SelectedIndex = 1;
            query.Text = "Archived";
            query.Text = "Private protocol headline";
            await UntilAsync(() => search.FindControl<TextBlock>("Status")?.Text == "No matching messages.");
            Assert.Null(Top());
            query.Text = "note";
            await UntilAsync(() => Top()?.Title == archived.Name);
            Assert.Equal("Archived note", Top()!.Hit.Snippet);
            var hit = Top()!.Hit;
            search.Close();
            await firstSearch;
            Assert.Equal(current.Id, owner.Chat!.Id);
            await owner.OpenMatchAsync(hit);
            Assert.True(owner.Archived && owner.BrowsingHistory);
            Assert.True(host.Chat(archived.Id).Archived);
            owner.NewChat();
            Assert.False(owner.BrowsingHistory);
            Assert.Empty(owner.TranscriptMessages);
            await host.ArchiveConversationAsync(archived.Id, false);
            await Assert.ThrowsAsync<InvalidOperationException>(() => owner.OpenMatchAsync(hit));
            Assert.Null(owner.Chat);
        });
    }
}
