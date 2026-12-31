using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.RemoteAccess;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private readonly MobileIdentity _phone = new("local-profile", "phone-owner", Guid.NewGuid());

    private MobileChatSession Share(string provider = "codex")
    {
        var chat = ChatSpec.Create("default", "Mobile notes", userId: _phone.Owner, channel: "mobile", source: "mobile")
            with { ProviderId = provider };
        _host.Store.SaveChat(chat);
        return new(_host, _phone, chat);
    }

    private RemoteChatRequest Phone(MobileChatSession session, RemoteChatOperation operation = RemoteChatOperation.SendText) =>
        new(_phone.Profile, _phone.Account, _phone.Node, Guid.NewGuid().ToString("N"), "default", operation,
            session.Chat.Id, operation == RemoteChatOperation.SendText ? "How many days are in March?" : null);

    private static async Task<string> Body(RemoteChatResponse response)
    {
        using var buffer = new MemoryStream();
        await foreach (var bytes in response.Body.WithCancellation(Token))
            await buffer.WriteAsync(bytes, Token);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    [Fact]
    public async Task MobileGrantSeesOneConversationAndHasNoCommandsToolsFallbackOrWorkspaceContext()
    {
        var desktop = _host.CreateChat("default", "private laptop notes");
        _host.Store.Append(desktop.Id, new(Role.User, "SECRET-DESKTOP"));
        _host.SaveAgent(_host.CurrentAgent with { Instructions = "SECRET-OWNER", FallbackProviderId = "ollama" });
        await _host.Workspace("default").WriteTextAsync("AGENTS.md", "SECRET-WORKSPACE", Token);
        var shared = Share();
        var other = Share();
        var listing = await shared.HandleAsync(Phone(shared, RemoteChatOperation.ListChats), Token);
        using var chats = JsonDocument.Parse(await Body(listing!));
        Assert.Equal(shared.Chat.Id, Assert.Single(chats.RootElement.EnumerateArray()).GetProperty("id").GetString());
        var send = Phone(shared);
        foreach (var denied in new[] { send with { ProfileId = "other" }, send with { AccountId = "other" },
            send with { NodeId = Guid.NewGuid() }, send with { AgentId = "other" }, send with { ChatId = desktop.Id },
            send with { ChatId = other.Chat.Id }, send with { Text = "/clear --confirm" },
            send with { Text = "  \t/goal change files" }, send with { Text = "X\0Y" },
            send with { Text = "" }, send with { Text = new string('你', 11000) } })
            Assert.Null(await shared.HandleAsync(denied, Token));
        Assert.False(_loop.Started.Task.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => _host.Runtime.Start(shared.Chat.Id, "local tools"));
        Assert.Throws<ArgumentException>(() => new MobileChatSession(_host, _phone, desktop));
        var accepted = await shared.HandleAsync(send, Token);
        Assert.Equal("text/event-stream", accepted!.ContentType);
        string body = await Body(accepted);
        Assert.Contains("answer", body);
        Assert.Contains("completed", body);
        Assert.Contains(accepted.RunId!, body);
        Assert.DoesNotContain("headline", body);
        Assert.DoesNotContain(_phone.Account, body);
        Assert.Empty(_loop.Tools);
        Assert.Null(_loop.Fallback);
        Assert.DoesNotContain(_loop.Input, m => m.Text.Contains("SECRET"));
        Assert.Equal(send.Text, Assert.Single(_loop.Input, m => m.IsRequest).Text);
        var page = await shared.HandleAsync(Phone(shared, RemoteChatOperation.ReadChat), Token);
        var chat = await Body(page!);
        Assert.DoesNotContain("SECRET", chat);
        Assert.DoesNotContain(_phone.Owner, chat);
        Assert.DoesNotContain("headline", chat);
        Assert.Contains("answer", chat);
        Assert.Contains(_host.Store.History(desktop.Id), m => m.Text == "SECRET-DESKTOP");
    }

    [Fact]
    public async Task MobileReplaysAreRejectedAcrossConnectionsAndHostRestarts()
    {
        var session = Share();
        var request = Phone(session) with { RelayRunId = "mobile-run-id" };
        var first = await session.HandleAsync(request, Token);
        Assert.Contains("completed", await Body(first!));
        await session.CloseAsync();
        Assert.Null(await session.HandleAsync(Phone(session), Token));
        await using var reopened = new PawHost(_root.FullName, _loop);
        var successor = new MobileChatSession(reopened, _phone, session.Chat);
        foreach (var duplicate in new[] { request, request with { Text = "different", RelayRunId = null },
            request with { RequestId = "new-transport" } })
            Assert.Equal(409, (await successor.HandleAsync(duplicate, Token))!.Status);
        Assert.Single(reopened.Store.Runs(session.Chat.Id));
    }

    [Fact]
    public async Task MobilePaginationBindsCursorsAndHidesInternalRowsAndReasoning()
    {
        var shared = Share();
        var other = Share();
        var first = new ChatMessage(Role.User, "first");
        var second = new ChatMessage(Role.Assistant, "second\n⟦ hidden headline ⟧", Reasoning: "internal reasoning");
        var foreign = new ChatMessage(Role.User, "foreign");
        _host.Store.Append(shared.Chat.Id, first);
        _host.Store.Append(shared.Chat.Id, new(Role.Tool, "private output", ToolName: "read_file"));
        _host.Store.Append(shared.Chat.Id, second);
        _host.Store.Append(other.Chat.Id, foreign);
        var read = Phone(shared, RemoteChatOperation.ReadMessages) with { Limit = 1 };
        Assert.Null(await shared.HandleAsync(read with { Before = foreign.Id }, Token));
        Assert.Null(await shared.HandleAsync(read with { Limit = 101 }, Token));
        var latest = await Body((await shared.HandleAsync(read, Token))!);
        Assert.Contains("second", latest);
        Assert.DoesNotContain("first", latest);
        Assert.DoesNotContain("internal reasoning", latest);
        Assert.DoesNotContain("hidden headline", latest);
        using var json = JsonDocument.Parse(latest);
        Assert.Equal(second.Id, json.RootElement.GetProperty("next_before").GetString());
        var earlier = await Body((await shared.HandleAsync(read with { Before = second.Id, Limit = 2 }, Token))!);
        Assert.Contains("first", earlier);
        Assert.DoesNotContain("second", earlier);
        Assert.DoesNotContain("private output", earlier);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheExactMobileRunCanBeStoppedAndClosingTheGrantDrainsWork(bool stopByRequest)
    {
        _loop.Pause = true;
        var shared = Share();
        var response = await shared.HandleAsync(Phone(shared), Token);
        var run = _host.Runtime.Find(shared.Chat.Id)!;
        await _loop.Started.Task.WaitAsync(Token);
        var status = Phone(shared, RemoteChatOperation.ReadStatus);
        Assert.Contains(response!.RunId!, await Body((await shared.HandleAsync(status, Token))!));
        Assert.Equal(409, (await shared.HandleAsync(Phone(shared), Token))!.Status);
        var stop = Phone(shared, RemoteChatOperation.StopRun);
        Assert.Null(await shared.HandleAsync(stop with { ExpectedRunId = "wrong" }, Token));
        Assert.Null(await shared.HandleAsync(stop, Token));
        Assert.False(run.Completion.IsCompleted);
        if (stopByRequest)
        {
            var stopped = await shared.HandleAsync(stop with { ExpectedRunId = response.RunId }, Token);
            Assert.Contains("true", await Body(stopped!));
        }
        else await shared.CloseAsync();
        Assert.Equal(RunState.Cancelled, (await run.Completion.WaitAsync(Token)).State);
        Assert.Null(_host.Runtime.Find(shared.Chat.Id));
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("provider")]
    [InlineData("delete")]
    [InlineData("endpoint")]
    public async Task MobileGrantIsInvalidatedWhenItsTargetChanges(string change)
    {
        var shared = Share("ollama");
        var original = _host.Provider("ollama");
        switch (change)
        {
            case "archive": _host.Store.SaveChat(shared.Chat with { Archived = true }); break;
            case "provider": _host.Store.SaveChat(shared.Chat with { ProviderId = "codex" }); break;
            case "delete": _host.Store.DeleteChat(shared.Chat.Id); break;
            case "endpoint": _host.SaveProvider(original with { BaseUrl = "https://changed.example/v1" }); break;
        }
        Assert.Null(await shared.HandleAsync(Phone(shared), Token));
        Assert.Null(await shared.HandleAsync(Phone(shared, RemoteChatOperation.ListChats), Token));
        Assert.False(_loop.Started.Task.IsCompleted);
    }
}
