using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Scroll;

namespace QwenPaw.Cli.Tests;

public sealed partial class ProfileCommandTests
{
    [Fact]
    public async Task ContextReflectsTheSelectedModelAndTheLastAnswerWithoutWritingAScrollState()
    {
        ChatSpec chat;
        ProviderProfile selected;
        await using (var app = new PawHost(Profile))
        {
            selected = app.Provider("codex");
            chat = app.CreateChat("default", "A test conversation", selected.Id);
            app.Store.Append(chat.Id, new(Role.User, "Opening"));
            app.Store.Append(chat.Id, new(Role.Assistant, "Final answer"));
        }
        var estimate = await CliAsync("context", chat.Id, "--json");
        Assert.Equal(2, estimate.GetProperty("messages").GetInt32());
        Assert.Equal(selected.ContextSize, estimate.GetProperty("context_size").GetInt32());
        Assert.True(estimate.GetProperty("assistant_tokens").GetInt32() > 0);
        Assert.DoesNotContain("Final answer", estimate.GetRawText());
        await using var opened = new PawHost(Profile);
        Assert.Null(opened.Store.Setting("scroll:" + chat.Id));
        string? command = await opened.ChatCommandAsync(chat, "/context", TestContext.Current.CancellationToken);
        Assert.Contains("2 messages", command);
        Assert.DoesNotContain("Final answer", command);
        Assert.Null(opened.Store.Setting("scroll:" + chat.Id));
    }

    [Fact]
    public async Task ReopenAndInspectACompleteRetainedSessionAndCountOnlyTheEnabledAgents()
    {
        ChatSpec chat;
        await using (var app = new PawHost(Profile))
        {
            app.SaveAgent(app.CurrentAgent with { Id = "studio", Name = "Studio" }, create: true);
            chat = app.CreateChat("default", "A test conversation");
            app.Store.Append(chat.Id, new(Role.User, "An opening question"));
            app.Store.Append(chat.Id, new(Role.Assistant, "Answer " + new string('A', 750) + " tail"));
            var previous = ChatSpec.Create("studio", "Previous", "demo");
            app.Store.SaveChat(previous);
            app.Store.Append(previous.Id, new(Role.User, "Private studio request"));
            new ScrollOptions(RecallPageBytes: 512).Save(app.Store, "default");
        }
        var counts = await CliAsync("history", chat.Id, "agents", "--json");
        var text = counts.GetProperty("text").GetString();
        Assert.Contains("agent_id=default sessions=1 rows=2", text);
        Assert.DoesNotContain("studio", text);
        var failure = await RunCliAsync(false, "history", chat.Id, "agents", "--all-agents", "--json");
        Assert.Contains("Cross-agent recall is disabled", failure.GetString());
        var first = await CliAsync("history", chat.Id, "session", chat.SessionId, "--json");
        Assert.Contains("An opening question", first.GetProperty("text").GetString());
        var cursor = first.GetProperty("next_cursor").GetString();
        Assert.NotEmpty(cursor!);
        var page = await CliAsync("history", chat.Id, "session", chat.SessionId, "--cursor", cursor!, "--json");
        Assert.Contains("AAA", page.GetProperty("text").GetString());
        await using (var app = new PawHost(Profile))
            new ScrollOptions(AllowCrossAgentRecall: true).Save(app.Store, "default");
        var wide = await CliAsync("history", chat.Id, "agents", "--all-agents", "--json");
        Assert.Contains("agent_id=studio sessions=1 rows=1", wide.GetProperty("text").GetString());
        var exact = await CliAsync("history", chat.Id, "session", "demo", "--source-agent", "studio", "--json");
        Assert.Contains("Private studio request", exact.GetProperty("text").GetString());
    }
}
