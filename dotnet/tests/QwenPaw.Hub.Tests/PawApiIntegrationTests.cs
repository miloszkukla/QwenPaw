using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using QwenPaw.Api;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using QwenPaw.Workspace;
using static QwenPaw.Hub.Tests.HubHttpFixture;

namespace QwenPaw.Hub.Tests;

public sealed class PawApiIntegrationTests
{
    [Fact]
    public async Task SameSessionAndPayloadUserReachIndependentApisAndModelLedgers()
    {
        var servers = new Dictionary<int, LocalApi>();
        Task<HubRuntime> Start(HubLaunch launch, CancellationToken token)
        {
            int port = 31200 + servers.Count;
            var instance = new LocalApi(launch);
            servers.Add(port, instance);
            return Task.FromResult(new HubRuntime(new Uri($"http://127.0.0.1:{port}"), instance));
        }

        await using var hub = new HubHttpFixture((request, token) =>
            servers[request.RequestUri!.Port].Send(request, token), Start);
        var owner = hub.Hub.Accounts.Login("owner", Password);
        var member = hub.Hub.Accounts.CreateUser("member", Password);
        string second = hub.Hub.Accounts.Login("member", Password).Token;
        hub.Hub.Budgets.SetLimit("organization", 100);
        hub.Hub.Budgets.SetLimit(owner.User.UserId, 20);

        var first = await hub.Call("POST", "/api/console/chat", owner.Token,
            new { session_id = "same", user_id = member.UserId, prompt = "first question" });
        Assert.Equal(200, first.Response.StatusCode);
        Assert.StartsWith("text/event-stream", first.Response.ContentType);
        Assert.Contains("data: ", Text(first));
        Assert.Contains(owner.User.UserId, Text(first));
        var runId = first.Response.Headers["X-QwenPaw-Run-Id"].Single();
        Assert.False(string.IsNullOrEmpty(runId));
        Assert.Equal(404, (await hub.Call("GET", $"/api/runs/{runId}", second)).Response.StatusCode);
        var other = await hub.Call("POST", "/api/console/chat", second,
            new { session_id = "same", user_id = member.UserId, prompt = "second question" });
        Assert.Equal(200, other.Response.StatusCode);
        Assert.NotEqual(first.Response.Headers["X-QwenPaw-Chat-Id"].ToString(),
            other.Response.Headers["X-QwenPaw-Chat-Id"].ToString());
        Assert.Contains(member.UserId, Text(other));
        Assert.DoesNotContain(owner.User.UserId, Text(other));

        var report = hub.Hub.Budgets.Summary(owner.User.UserId);
        Assert.Equal(7, report.Member.Charged);
        Assert.Equal(14, report.Organization.Charged);
        Assert.Equal(0, report.Organization.Reserved);
        var blocked = await hub.Call("POST", "/api/console/chat", owner.Token, new { prompt = "over budget" });
        Assert.DoesNotContain(owner.User.UserId, Text(blocked));
        Assert.Equal(1, servers[31200].Calls);

        await hub.Hub.Profiles.RestartAsync(owner.User.UserId, TestContext.Current.CancellationToken);
        var replay = await hub.Call("GET", $"/api/runs/{runId}/events", owner.Token);
        Assert.Contains(owner.User.UserId, Text(replay));
        Assert.Equal(14, hub.Hub.Budgets.Report().Organization.Charged);
    }

    private sealed class LocalApi : IAsyncDisposable, IAgentLoop
    {
        private readonly PawStore _store;
        private readonly PawRuntime _runtime;
        private readonly WebApplication _app;
        private readonly RequestDelegate _handle;
        private readonly string _owner;
        public int Calls { get; private set; }

        public LocalApi(HubLaunch launch)
        {
            _owner = launch.UserId;
            _store = new PawStore(launch.ProfileRoot);
            _store.SaveProvider(new ProviderProfile("test", "Offline", ProviderKind.OpenAI, "https://offline.invalid", "tiny"));
            _store.SaveAgent(new AgentProfile("default", "Default", "Offline", "test"));
            WorkspaceService Files(string id) => new(Path.Combine(launch.ProfileRoot, "workspaces", id));
            var loop = launch.Wrap(this, new(20, Verified: true, CompleteUsage: true));
            _runtime = new PawRuntime(launch.ProfileRoot, _store, loop, a => Files(a.Id));
            _app = PawApi.Build(_store, _runtime, Files, launch.ApiToken, port: 0);
            _app.UseRouting();
            _handle = Pipeline(_app);
        }

        public async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            var body = request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(token);
            var context = Context(_app, uri.Port, request.Method.Method, uri.PathAndQuery,
                request.Headers.Authorization?.Parameter, body);
            context.RequestAborted = token;
            await _handle(context);
            var response = new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode)
            {
                Content = new ByteArrayContent(((MemoryStream)context.Response.Body).ToArray())
            };
            foreach (var header in context.Response.Headers)
                if (!response.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                    response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            return response;
        }

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new(TurnEventKind.Text, Text: _owner);
            yield return new(TurnEventKind.Usage, Usage: new TokenUsage(5, 2));
            yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, _owner));
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(["tiny"]);

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            await _runtime.DisposeAsync();
            _store.Dispose();
        }
    }
}
