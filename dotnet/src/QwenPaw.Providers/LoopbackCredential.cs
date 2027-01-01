using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using QwenPaw.Core;

[assembly: InternalsVisibleTo("QwenPaw.Local")]
[assembly: InternalsVisibleTo("QwenPaw.Providers.Tests")]

namespace QwenPaw.Providers;

/// <summary>Ephemeral capabilities for managed native model servers. No secret is written to a profile.</summary>
internal sealed class LoopbackCredential : IDisposable
{
    internal const string Prefix = "QWENPAW_LOCAL_SESSION_";
    private static readonly ConcurrentDictionary<string, LoopbackCredential> Active = new();
    private readonly string _baseUrl;
    private readonly bool _budgetedReasoning;
    internal string Name { get; } = Prefix + Guid.NewGuid().ToString("N");
    internal HttpClient Client { get; }

    internal LoopbackCredential(int port, string key, bool budgetedReasoning = false)
    {
        _baseUrl = $"http://127.0.0.1:{port}/v1";
        _budgetedReasoning = budgetedReasoning;
        Client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false
        }) { Timeout = Timeout.InfiniteTimeSpan };
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Active.TryAdd(Name, this);
    }

    private static LoopbackCredential? Find(Endpoint endpoint) =>
        endpoint.Profile.Kind == ProviderKind.OpenAI
        && endpoint.Profile.KeyVariable is { } name && Active.TryGetValue(name, out var credential)
        && credential._baseUrl == endpoint.BaseUrl ? credential : null;

    internal static HttpClient Resolve(Endpoint endpoint) => Find(endpoint)?.Client
        ?? throw new ProviderException("This local model session is unavailable. Start the model again.");

    internal static bool HasReasoningBudget(Endpoint endpoint) => Find(endpoint)?._budgetedReasoning == true;

    public void Dispose()
    {
        if (Active.TryRemove(Name, out _))
            Client.Dispose();
    }
}
