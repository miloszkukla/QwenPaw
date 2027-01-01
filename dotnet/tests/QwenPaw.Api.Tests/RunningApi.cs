using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Api.Tests;

internal sealed class RunningApi : IAsyncDisposable
{
    internal const string Token = "test-profile-local-bearer";
    internal readonly string Profile;
    private readonly bool _ownsProfile;
    internal readonly QwenPaw.Inbox.InboxStore Inbox;
    internal readonly QwenPaw.Inbox.BackgroundTasks Tasks;
    internal readonly PawStore Store;
    internal readonly PawRuntime Runtime;
    internal readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };
    internal readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Invocations;
    private readonly WebApplication _app;

    private RunningApi(string? profile)
    {
        _ownsProfile = profile is null;
        Profile = profile ?? Directory.CreateTempSubdirectory("paw-http-").FullName;
        Store = new PawStore(Profile);
        Store.SaveProvider(new ProviderProfile("test", "Local model", ProviderKind.OpenAI,
            "https://name:hidden-password@provider.example/private-path?key=hidden-query", "tiny", "PRIVATE_KEY_NAME"));
        Store.SaveAgent(new AgentProfile("default", "Default", "Offline", "test"));
        Store.SaveAgent(new AgentProfile("other", "Other", "Isolated", "test"));
        Runtime = new PawRuntime(Profile, Store, new ScriptedLoop(this), a => Workspace(a.Id),
            (_, _) => Task.FromResult<IReadOnlyList<ToolBinding>>([
                new(new ToolDefinition("add_entry", "Add entry", "{}", true), (_, _) =>
                {
                    Interlocked.Increment(ref Invocations);
                    return Task.FromResult(new ChatMessage(Role.Tool, "added"));
                })
            ]));
        Inbox = new QwenPaw.Inbox.InboxStore(Profile);
        Tasks = new QwenPaw.Inbox.BackgroundTasks(Inbox, Store, Runtime);
        _app = PawApi.Build(Store, Runtime, Workspace, Token, port: 0, tasks: Tasks);
    }

    internal WorkspaceService Workspace(string id) => new(Path.Combine(Profile, "workspaces", id));

    internal static async Task<RunningApi> Open(string? profile = null)
    {
        var host = new RunningApi(profile);
        try
        {
            await host._app.StartAsync();
            host.Http.BaseAddress = new Uri(host._app.Urls.Single() + "/api/");
            host.Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    internal async Task<JsonElement> Get(string path) => await Http.GetFromJsonAsync<JsonElement>(path);

    internal async Task<JsonElement> Post(string path, object body)
    {
        using var response = await Http.PostAsJsonAsync(path, body);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    internal async Task<JsonElement> WaitForApproval()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var pending = (await Get("approval/list")).GetProperty("pending_approvals");
            if (pending.GetArrayLength() > 0)
                return pending[0];
            await Task.Delay(20, timeout.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await Tasks.DisposeAsync();
        await Runtime.DisposeAsync();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Inbox.Dispose();
        Store.Dispose();
        if (_ownsProfile) Directory.Delete(Profile, recursive: true);
    }

    private sealed class ScriptedLoop(RunningApi host) : IAgentLoop
    {
        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(["tiny"]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var prompt = request.History.Last(item => item.Role == Role.User).Text;
            if (prompt == "fail")
                throw new InvalidOperationException("private-provider-details");
            if (prompt is "ask" or "project")
            {
                var call = prompt == "project" ? new ToolCall("project-call", "project_read", """{"path":"sample.md"}""") :
                    new ToolCall("my-call", "add_entry", """{"name":"one"}""");
                yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, "", [call]));
                var result = await execute(call, cancellationToken);
                yield return new(TurnEventKind.Message, Message: result);
            }
            yield return new(TurnEventKind.Text, Text: "hello");
            if (prompt == "hold")
                await host.Continue.Task.WaitAsync(cancellationToken);
            yield return new(TurnEventKind.Text, Text: " world\n⟦private headline⟧");
            yield return new(TurnEventKind.Message,
                Message: new ChatMessage(Role.Assistant, "hello world\n⟦private headline⟧", Reasoning: "internal reasoning"));
            yield return new(TurnEventKind.Usage, Usage: new TokenUsage(13, 7, 3));
        }
    }
}
