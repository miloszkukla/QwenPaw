using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Tui.Tests;

public sealed class CommandTests
{
    [Fact]
    public async Task HelpAndCompletionAreLocalAndALiteralSlashCanStillReachTheModel()
    {
        await using var app = new TuiFixture();
        app.Session.Editor.Set("/he");
        Assert.Contains("/help", app.Screen());
        await app.Key(ConsoleKey.Tab);
        Assert.Equal("/help ", app.Session.Editor.Text);
        await app.Key(ConsoleKey.Enter);
        Assert.Contains("Keyboard", app.Screen());
        Assert.Contains("/resume", app.Screen());
        Assert.Empty(app.Host.Store.Chats("default"));
        await app.Send("/not-a-command");
        Assert.Contains("Unknown command", app.Screen());
        Assert.Empty(app.Prompts);
        await app.Send("//help");
        await app.Idle();
        Assert.Equal("/help", Assert.Single(app.Prompts));
    }

    [Fact]
    public async Task ThemePickerSupportsLivePreviewCancelAndRememberedNames()
    {
        await using var app = new TuiFixture();
        await app.Send("/theme gallery");
        Assert.Equal(10, app.Session.Menu!.Items.Length);
        await app.Key(ConsoleKey.DownArrow);
        Assert.Equal("funky", app.Draw().Theme.Id);
        await app.Key(ConsoleKey.Escape);
        Assert.Equal("original", app.Draw().Theme.Id);

        await app.Send("/theme");
        await app.Key(ConsoleKey.Z, c: 'z');
        Assert.Equal("zen", Assert.Single(app.Session.Menu!.Items).Id);
        await app.Key(ConsoleKey.Enter);
        Assert.Equal("zen", app.Session.Theme.Id);
        await app.Send("/theme Deep Sea Synth");
        await using var reopened = new TerminalSession(app.Host);
        Assert.Equal("ocean", reopened.Theme.Id);
        await app.Send("/theme tiny clouds");
        Assert.Equal(TerminalTheme.Resolve("tiny clouds"), app.Session.Theme);
        Assert.Empty(app.Host.Store.Chats("default"));
    }

    [Fact]
    public async Task ResumePickerAndDirectPrefixesStayWithinTheAgentAndSkipArchivedChats()
    {
        await using var app = new TuiFixture();
        var original = app.Host.CreateChat("default", "A pleasant evening");
        app.Host.Store.Append(original.Id, new ChatMessage(Role.User, "Hello again"));
        var archived = app.Host.CreateChat("default", "Old conversation");
        app.Host.Store.SaveChat(archived with { Archived = true });
        app.Host.Store.SaveAgent(app.Host.CurrentAgent with { Id = "second" });
        var secret = app.Host.CreateChat("second", "A different agent");
        await app.Send("/resume list");
        Assert.Equal(original.Id, Assert.Single(app.Session.Menu!.Items).Id);
        await app.Key(ConsoleKey.Enter);
        Assert.Contains("Hello again", app.Screen());
        await app.Send("/clear");
        Assert.Null(app.Session.Chat);
        Assert.NotNull(app.Host.Store.GetChat(original.Id));
        await app.Send("/resume " + secret.Id);
        Assert.Null(app.Session.Chat);
        Assert.Contains("No matching", app.Screen());
        await app.Send("/resume " + original.Id[..8]);
        Assert.Equal(original.Id, app.Session.Chat!.Id);
        await using var reopened = new TerminalSession(app.Host, chatId: original.Id);
        Assert.Equal("Hello again", Assert.Single(reopened.History).Message.Text);
        Assert.Throws<KeyNotFoundException>(() => new TerminalSession(app.Host, chatId: archived.Id));
    }

    [Fact]
    public async Task ChoosingAndResettingModelPresetsAffectsOnlyTheCurrentChat()
    {
        await using var app = new TuiFixture();
        var agent = app.Host.CurrentAgent;
        var provider = app.Host.Store.Providers().First(p => p.Id != agent.ProviderId);
        await app.Send("/model list");
        Assert.Contains(provider.Id, app.Screen());
        await app.Key(ConsoleKey.Escape);
        await app.Send($"/model {provider.Id}:{provider.Model}");
        Assert.Empty(app.Host.Store.Chats(agent.Id));
        await app.Send("hello");
        await app.Idle();
        Assert.Equal(provider.Id, app.Host.Chat(app.Session.Chat!.Id).ProviderId);
        Assert.Equal(agent.ProviderId, app.Host.CurrentAgent.ProviderId);
        await app.Send("/model provider:unknown");
        Assert.Contains("configured provider", app.Screen());
        using (app.Host.Runtime.ReserveIdle(app.Session.Chat.Id))
            await app.Send("/model reset");
        Assert.Equal(provider.Id, app.Session.Model.Id);
        Assert.Equal(provider.Id, app.Host.Chat(app.Session.Chat.Id).ProviderId);
        await app.Send("/model reset");
        Assert.Null(app.Host.Chat(app.Session.Chat.Id).ProviderId);
        Assert.Equal(agent.ProviderId, app.Session.Model.Id);
    }

    [Fact]
    public async Task HistoryUsageAndContextUseTheSharedHostAndNeverSendCommandsAsPrompts()
    {
        await using var app = new TuiFixture();
        await app.Send("look up");
        await app.Idle();
        await app.Send("/usage");
        await app.Idle();
        Assert.Contains("13 input", app.Screen());
        Assert.Contains("3 cached", app.Screen());
        await app.Send("/history");
        await app.Idle();
        Assert.Contains("Reply to look up", app.Session.Info);
        Assert.DoesNotContain("private headline", app.Session.Info);
        await app.Send("/context");
        await app.Idle();
        Assert.Equal(await app.Host.ChatCommandAsync(app.Session.Chat!, "/context", TestContext.Current.CancellationToken),
            app.Session.Info);
        Assert.Equal("look up", Assert.Single(app.Prompts));
    }

    [Fact]
    public async Task ExplicitWorkspaceAttachmentsAndLongPastesAreStagedAndRequireAnExplicitSend()
    {
        await using var app = new TuiFixture();
        var files = app.Host.Workspace("default");
        await files.WriteTextAsync("review.md", "workspace document", TestContext.Current.CancellationToken);
        await app.Send("/attach ../outside.md");
        Assert.NotNull(app.Session.Alert);
        Assert.Empty(app.Session.Files);
        await app.Send("/attach review.md");
        Assert.Equal("review.md", Assert.Single(app.Session.Files).Name);
        var paste = new string('a', 2001);
        await app.Session.PasteAsync(paste);
        Assert.Equal(2, app.Session.Files.Count);
        Assert.Empty(app.Prompts);
        await app.Send("read the files");
        await app.Idle();
        var submitted = app.Session.History.First().Message;
        Assert.Empty(app.Session.Files);
        Assert.Equal(2, submitted.Attachments!.Length);
        Assert.Equal(paste, Encoding.UTF8.GetString(Convert.FromBase64String(submitted.Attachments[1].DataBase64)));
        await app.Send("/attach review.md");
        await app.Send("/detach");
        Assert.Empty(app.Session.Files);
    }

    [Fact]
    public async Task PagingBackLoadsOlderMessagesAndReturnsToTheLatestMessage()
    {
        await using var app = new TuiFixture();
        var chat = app.Host.CreateChat("default");
        for (var index = 0; index < 70; index++)
            app.Host.Store.Append(chat.Id, new ChatMessage(Role.User, $"Row {index:D2}"));
        await app.Send("/resume " + chat.Id);
        Assert.Contains("Row 69", app.Screen());
        Assert.True(app.Session.HasOlder);
        for (var i = 0; i < 15; i++)
        {
            await app.Key(ConsoleKey.PageUp);
            app.Draw();
        }
        Assert.False(app.Session.HasOlder);
        Assert.Contains("Row 00", app.Screen());
        await app.Key(ConsoleKey.End, ctrl: true);
        Assert.Contains("Row 69", app.Screen());
    }
}
