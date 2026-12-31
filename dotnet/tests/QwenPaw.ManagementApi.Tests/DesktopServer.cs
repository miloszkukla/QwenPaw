using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using QwenPaw.Api;
using QwenPaw.Core;
using QwenPaw.Host;

namespace QwenPaw.ManagementApi.Tests;

internal sealed class DesktopServer : IAsyncDisposable
{
    internal const string Token = "disposable-owner-token";
    internal const string Secret = "opaque-management-fixture";
    private readonly WebApplication _app;
    private readonly string _root = Directory.CreateTempSubdirectory("paw-management-").FullName;
    internal static CancellationToken Stop => TestContext.Current.CancellationToken;
    internal PawHost Host { get; }
    internal ChatSpec Chat { get; }
    internal ChatSpec Other { get; }
    internal FakeModel Model { get; } = new();
    internal HttpClient Http { get; } = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private DesktopServer(bool limited)
    {
        Host = new PawHost(_root, Model);
        Host.Store.SaveProvider(new("fixture", "Offline", ProviderKind.OpenAI,
            "https://offline.invalid/private?key=" + Secret, "small", "PRIVATE_KEY_NAME"));
        Host.SaveAgent(new("default", "Default", "Offline", "fixture"));
        Host.SaveAgent(new("other", "Other", "Isolated", "fixture"));
        Host.SelectAgent("default");
        Chat = Host.CreateChat("default", "Local chat");
        Other = Host.CreateChat("other", "Other chat");
        _app = limited ? PawApi.Build(Host.Store, Host.Runtime, Host.Workspace, Token, 0) : DesktopApi.Build(Host, Token, 0);
    }

    internal static async Task<DesktopServer> Open(bool limited = false)
    {
        var server = new DesktopServer(limited);
        try
        {
            await server._app.StartAsync(Stop);
            server.Http.BaseAddress = new Uri(server._app.Urls.Single() + "/api/");
            server.Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    internal Task<JsonElement> Get(string path) => Send(HttpMethod.Get, path);
    internal Task<JsonElement> Post(string path, object? body = null) => Send(HttpMethod.Post, path, body);

    internal async Task<JsonElement> Send(HttpMethod method, string path, object? body = null,
        HttpStatusCode expected = HttpStatusCode.OK, string? agent = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = body is string raw ?
            new StringContent(raw, Encoding.UTF8, "application/json") : JsonContent.Create(body);
        if (agent != null) request.Headers.Add("X-Agent-Id", agent);
        using var result = await Http.SendAsync(request, Stop);
        var text = await result.Content.ReadAsStringAsync(Stop);
        Assert.DoesNotContain(Secret, text);
        Assert.DoesNotContain(_root, text);
        Assert.DoesNotContain("PRIVATE_KEY_NAME", text);
        Assert.True(result.StatusCode == expected, $"{method} {path} returned {result.StatusCode} instead of {expected}. {text}");
        return text.Length == 0 ? default : JsonElement.Parse(text);
    }

    internal async Task<RunInfo> Finished(string id)
    {
        var info = Host.Store.GetRun(id)!;
        if (Host.Runtime.Find(info.ChatId) is { } run && run.Snapshot.Info.Id == id)
            return await run.Completion.WaitAsync(TimeSpan.FromSeconds(15), Stop);
        return Host.Store.GetRun(id)!;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        await Host.DisposeAsync();
        Directory.Delete(_root, true);
    }

    internal sealed class FakeModel : IAgentLoop
    {
        internal ConcurrentQueue<TurnRequest> Requests { get; } = [];
        internal bool AskForWrite { get; set; }
        internal bool? Refused { get; private set; }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(["small"]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            var prompt = request.History.Last(m => m.Role == Role.User).Text;
            string reply;
            if (prompt.StartsWith("Plan this mission", StringComparison.Ordinal))
                reply = """{"userStories":[{"id":"US-1","title":"Review","acceptanceCriteria":["A local report"]}]}""";
            else if (prompt.Contains("Independently verify", StringComparison.Ordinal))
                reply = """{"verdict":"PASS","feedback":"The report matches the request."}""";
            else
            {
                if (AskForWrite && prompt.StartsWith("Work only", StringComparison.Ordinal))
                {
                    var call = new ToolCall("write-id", "write_file", """{"file_path":"report.md","content":"checked"}""");
                    yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
                    var result = await execute(call, cancellationToken);
                    Refused = result.IsError;
                    yield return new(TurnEventKind.Message, Message: result);
                }
                reply = "offline reply";
            }
            yield return new(TurnEventKind.Usage, Usage: new(10, 2));
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, reply));
        }
    }
}
