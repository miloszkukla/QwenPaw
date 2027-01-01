using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using QwenPaw.Api;
using QwenPaw.Core;
using QwenPaw.Hub;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.HubClient.Tests;

/// <summary>One disposable native API pipeline. No socket, provider, tools or owner profile.</summary>
internal sealed class MemberApi : IAgentLoop, IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-hub-member-");
    private readonly PawStore _store;
    private readonly PawRuntime _runtime;
    private readonly WebApplication _app;
    private readonly string _name;
    internal IServiceProvider Services => _app.Services;
    internal string Authorization { get; }
    internal RequestDelegate Handle { get; }

    internal MemberApi(string name)
    {
        _name = name;
        string credential = Guid.NewGuid().ToString("N");
        Authorization = "Bearer " + credential;
        _store = new PawStore(_root.FullName);
        _store.SaveProvider(new ProviderProfile("test", "Fixture", ProviderKind.OpenAI, "https://offline.invalid", "synthetic"));
        _store.SaveAgent(new AgentProfile("main", "Research", "Fixture", "test"));
        WorkspaceService Files(string id) => new(Path.Combine(_root.FullName, "workspaces", id));
        _runtime = new PawRuntime(_root.FullName, _store, this, a => Files(a.Id));
        _app = PawApi.Build(_store, _runtime, Files, credential, port: 0);
        _app.UseRouting();
        _app.UseEndpoints(static _ => { });
        Handle = ((IApplicationBuilder)_app).Build();
    }

    public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield return new(TurnEventKind.Text, Text: _name);
        yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, _name));
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(["synthetic"]);

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _runtime.DisposeAsync();
        _store.Dispose();
        _root.Delete(true);
    }
}

public sealed class NativeChatTests
{
    [Fact]
    public async Task NativeApiUnderstandsFreshAndContinuingChatsAndKeepsAccountsSeparate()
    {
        var token = TestContext.Current.CancellationToken;
        await using var test = new ControlFixture();
        var member = test.Hub.Accounts.CreateUser("member", ControlFixture.Passphrase);
        await using var first = new MemberApi("admin reply");
        await using var second = new MemberApi("member reply");
        MemberApi Route(HubUser user) => user.UserId == member.UserId ? second :
            user.IsAdmin ? first : throw new InvalidOperationException();
        using var owner = new HubConnection("http://127.0.0.1:8000", test.Client(Route));
        using var colleague = new HubConnection("http://127.0.0.1:8000", test.Client(Route));
        await owner.LoginAsync("owner", ControlFixture.Passphrase, token);
        await colleague.LoginAsync("member", ControlFixture.Passphrase, token);
        var adminChat = new HubChat(owner);
        var memberChat = new HubChat(colleague);
        Assert.Equal("main", Assert.Single(await memberChat.AgentsAsync(token)).Id);
        List<ChatPulse> pulses = [];
        Task Receive(ChatPulse pulse)
        {
            pulses.Add(pulse);
            return Task.CompletedTask;
        }

        Assert.Equal("completed", await memberChat.SendAsync("main", null, "private question", Receive, token));
        var thread = Assert.Single(await memberChat.ListAsync("main", token));
        Assert.All(pulses, p => Assert.Equal(thread.Id, p.ChatId));
        Assert.Equal("member reply", pulses.Last().Message?.Text);
        Assert.Empty(await adminChat.ListAsync("main", token));
        await Assert.ThrowsAsync<HubClientException>(() => adminChat.HistoryAsync("main", thread.Id, null, token));

        string previousRun = pulses[0].RunId;
        pulses.Clear();
        Assert.Equal("completed", await memberChat.SendAsync("main", thread.Id, "follow-up", Receive, token));
        Assert.NotEqual(previousRun, pulses[0].RunId);
        Assert.Null(await memberChat.ActiveRunAsync("main", thread.Id, token));
        var page = await memberChat.HistoryAsync("main", thread.Id, null, token);
        Assert.Equal(["private question", "member reply", "follow-up", "member reply"], page.Messages.Select(m => m.Text));
        Assert.Null(page.Before);
        pulses.Clear();
        Assert.Equal("completed", await adminChat.SendAsync("main", null, "admin question", Receive, token));
        Assert.NotEqual(thread.Id, pulses[0].ChatId);
        Assert.Equal("admin reply", pulses.Last().Message?.Text);
        Assert.Equal(thread.Id, Assert.Single(await memberChat.ListAsync("main", token)).Id);
    }
}
