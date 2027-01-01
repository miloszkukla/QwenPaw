using System.Security.Cryptography;
using System.Text.Json;
using QwenPaw.Authorization;
using QwenPaw.Core;

namespace QwenPaw.Host;

/// <summary>Bind the active login to the owning agent and exact source. Only public client metadata enters settings.</summary>
public sealed class AccountAccess : IDisposable
{
    private readonly IPawStore _store;
    private readonly IOAuthTokenStore _tokens;
    private readonly OAuthClient _client;
    private sealed record Selection(OAuthOptions Options, bool Encrypted);
    public bool Persistent { get; }

    internal AccountAccess(string root, IPawStore store)
    {
        _store = store;
        if (Environment.GetEnvironmentVariable("QWENPAW_OAUTH_KEY") is { Length: > 0 } value)
        {
            var key = new byte[32];
            try
            {
                if (!Convert.TryFromBase64String(value, key, out var length) || length != key.Length)
                    throw new ArgumentException("QWENPAW_OAUTH_KEY must contain 32 random bytes encoded in Base64.");
                _tokens = new EncryptedTokenStore(Path.Combine(root, "oauth"), key);
                Persistent = true;
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        else _tokens = new MemoryTokenStore();
        _client = new OAuthClient(_tokens);
    }

    private static string Setting(string agentId, string source, bool mcp) =>
        $"login:{agentId}:{(mcp ? "mcp" : "provider")}:{source}";

    public OAuthOptions? Selected(string agentId, string source, bool mcp = false)
    {
        var setting = Setting(agentId, source, mcp);
        if (_store.Setting(setting) is not { } json) return null;
        var options = JsonSerializer.Deserialize<Selection>(json, PawHost.Json)?.Options;
        if (options?.Key == null || options.Key.AgentId != agentId || options.Key.SourceId != source ||
            (options.Key.Purpose == OAuthPurpose.Mcp) != mcp)
            throw new InvalidDataException("This login belongs to a different source.");
        return options;
    }

    private void CheckStore(string setting)
    {
        if (!Persistent && _store.Setting(setting) is { } json &&
            JsonSerializer.Deserialize<Selection>(json, PawHost.Json)?.Encrypted == true)
            throw new InvalidOperationException("Set QWENPAW_OAUTH_KEY before changing a saved login.");
    }

    public Task<OAuthStatus> StatusAsync(string agentId, string source, bool mcp, CancellationToken token) =>
        Selected(agentId, source, mcp) is { } options ? _client.StatusAsync(options, token) :
            Task.FromResult(new OAuthStatus(false, null, false, null));

    public static bool IsOpenRouter(ProviderProfile provider) =>
        provider.Kind == ProviderKind.OpenAI &&
        provider.BaseUrl.TrimEnd('/') == "https://openrouter.ai/api/v1";

    private static void Match(OAuthOptions options, string source, string endpoint, bool mcp)
    {
        var key = options.Key;
        if (key.SourceId != source || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || (mcp ? uri.AbsoluteUri != key.Resource.AbsoluteUri :
                uri.AbsoluteUri.TrimEnd('/') != key.Resource.AbsoluteUri.TrimEnd('/')))
            throw new InvalidOperationException("The signed-in endpoint has changed. Disconnect its login first.");
    }

    public async Task<OAuthStatus> SignInAsync(string agentId, string source, OAuthOptions options,
        Func<Uri, CancellationToken, Task> openBrowser, CancellationToken token,
        Func<DevicePrompt, CancellationToken, Task>? device = null)
    {
        var mcp = options.Key.Purpose == OAuthPurpose.Mcp;
        if (options.Key.AgentId != agentId || options.Key.SourceId != source ||
            !_store.Agents().Any(a => a.Id == agentId))
            throw new ArgumentException("Choose the owning agent and source.");
        string setting = Setting(agentId, source, mcp);
        CheckStore(setting);
        var previous = Selected(agentId, source, mcp);
        options = options with { Key = options.Key with { SourceRevision = RandomNumberGenerator.GetInt32(1, int.MaxValue) } };
        void ValidateSource()
        {
            if (mcp)
            {
                var connectors = JsonSerializer.Deserialize<List<Connector>>(_store.Setting("mcp:" + agentId) ?? "[]") ?? [];
                var connection = connectors.SingleOrDefault(c => c.Name == source)
                    ?? throw new InvalidOperationException("Choose a saved HTTP connector.");
                if (Path.IsPathFullyQualified(connection.Endpoint) || connection.TokenVariable != null)
                    throw new InvalidOperationException("Choose an HTTP connector without a token variable.");
                Match(options, source, connection.Endpoint, true);
            }
            else
            {
                var provider = _store.Providers().SingleOrDefault(p => p.Id == source);
                if (provider?.Kind is not (ProviderKind.OpenAI or ProviderKind.Responses) ||
                    provider.ManagedLocal ||
                    options.Key.Purpose == OAuthPurpose.OpenRouter && !IsOpenRouter(provider))
                    throw new InvalidOperationException("Choose a compatible HTTP provider. Codex uses the signed-in CLI.");
                Match(options, source, provider.BaseUrl, false);
            }
        }
        ValidateSource();
        var status = device == null ? await _client.SignInAsync(options, openBrowser, token).ConfigureAwait(false) :
            await _client.SignInDeviceAsync(options, device, token).ConfigureAwait(false);
        try
        {
            ValidateSource();
            if (Selected(agentId, source, mcp) != previous || !_store.Agents().Any(a => a.Id == agentId))
                throw new InvalidOperationException("The account changed during login.");
            _store.SetSetting(setting, JsonSerializer.Serialize(new Selection(options, Persistent), PawHost.Json));
        }
        catch
        {
            await _client.SignOutAsync(options, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        if (previous != null) await _client.SignOutAsync(previous, token).ConfigureAwait(false);
        return status;
    }

    public async Task SignOutAsync(string agentId, string source, bool mcp, CancellationToken token)
    {
        string setting = Setting(agentId, source, mcp);
        if (Selected(agentId, source, mcp) is not { } options) return;
        CheckStore(setting);
        await _client.SignOutAsync(options, token).ConfigureAwait(false);
        if (Selected(agentId, source, mcp) == options) _store.SetSetting(setting, null);
    }

    internal HttpClient? ProviderClient(string? agentId, ProviderProfile? provider)
    {
        if (agentId == null || provider == null || provider.ManagedLocal ||
            Selected(agentId, provider.Id) is not { } options) return null;
        if (provider.Kind is not (ProviderKind.OpenAI or ProviderKind.Responses))
            throw new InvalidOperationException("The signed-in provider protocol has changed. Disconnect its login first.");
        Match(options, provider.Id, provider.BaseUrl, false);
        return new(_client.CreateHandler(options)) { Timeout = TimeSpan.FromMinutes(10) };
    }

    internal Func<HttpMessageHandler>? ConnectorHandler(string agentId, Connector spec)
    {
        if (Selected(agentId, spec.Name, true) is not { } options) return null;
        Match(options, spec.Name, spec.Endpoint, true);
        if (spec.TokenVariable != null)
            throw new InvalidOperationException("Choose one authorization method for this connector.");
        return () => _client.CreateHandler(options);
    }

    public void Dispose()
    {
        if (_tokens is IDisposable owner) owner.Dispose();
    }
}
