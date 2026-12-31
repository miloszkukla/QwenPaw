using System.Buffers.Text;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static QwenPaw.RemoteAccess.RemotePlatform;

namespace QwenPaw.RemoteAccess;

/// <summary>One explicitly enrolled profile. The host owns the local callback, key and chat grants.</summary>
public sealed partial class RemoteAccessClient : IAsyncDisposable
{
    private sealed record Pending(string Name, string Nonce, string State, string Verifier, string Redirect, long Start)
    {
        public override string ToString() => "Pending authorization";
    }

    private readonly BindingVault _vault;
    private readonly string _profile;
    private readonly Uri _origin;
    private readonly Uri _relay;
    private readonly TimeProvider _clock;
    private readonly RemotePlatform _platform;
    private readonly Func<ConnectTicket, CancellationToken, Task<WebSocket>> _connect;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _closeGate = new();
    private readonly CancellationTokenSource _stop = new();
    private volatile Binding? _current;
    private Pending? _pending;
    private Binding? _unsaved;
    private TaskCompletionSource? _drained;
    private volatile bool _running;
    private volatile bool _closed;
    private Task<bool>? _closing;
    private bool _revoking;

    public RemoteAccessClient(Uri platformOrigin, Uri relayOrigin, string directory, string profileId,
        ReadOnlySpan<byte> protectionKey)
        : this(platformOrigin, relayOrigin, directory, profileId, protectionKey, TimeProvider.System,
            null, RemotePlatform.ConnectAsync) { }

    internal RemoteAccessClient(Uri platformOrigin, Uri relayOrigin, string directory, string profileId,
        ReadOnlySpan<byte> protectionKey, TimeProvider clock, HttpMessageHandler? transport,
        Func<ConnectTicket, CancellationToken, Task<WebSocket>> connect)
    {
        _origin = Origin(platformOrigin, "https");
        _relay = Origin(relayOrigin, "wss");
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        if (profileId.Length > 256 || profileId.Any(char.IsControl))
            throw new ArgumentException("Expected an immutable profile identifier.", nameof(profileId));
        _profile = profileId;
        _clock = clock;
        _connect = connect;
        _vault = new BindingVault(directory, profileId, _origin, _relay, protectionKey);
        try
        {
            _current = Load();
            _platform = new RemotePlatform(_origin, clock, transport);
        }
        catch
        {
            _vault.Dispose();
            throw;
        }
    }

    private Binding? Load()
    {
        if (_vault.Read() is not { } bytes) return null;
        try
        {
            var value = JsonSerializer.Deserialize<Binding>(bytes, new JsonSerializerOptions
            {
                AllowDuplicateProperties = false,
                RespectRequiredConstructorParameters = true,
                RespectNullableAnnotations = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            });
            if (value == null || value.Seed.Length != 32 || value.LocalId == Guid.Empty ||
                string.IsNullOrWhiteSpace(value.AccountId) || string.IsNullOrWhiteSpace(value.Name) ||
                value.NodeId == Guid.Empty || !value.Recovery && value.NodeId.HasValue &&
                    (value.Generation <= 0 || string.IsNullOrWhiteSpace(value.Credential) ||
                        string.IsNullOrWhiteSpace(value.Nonce)))
                throw new JsonException();
            return value;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Invalid remote binding. Explicit recovery is required.");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void Save(Binding value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            _vault.Write(bytes);
            _current = value;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // The server returns the registration or rotated nonce only once. Never request it a second time.
    private void SaveReceipt(Binding receipt)
    {
        _unsaved = receipt;
        Save(receipt);
        _unsaved = null;
    }

    public Task RetrySaveAsync(CancellationToken ct = default) => LockedAsync(token =>
    {
        SaveReceipt(_unsaved ?? throw new InvalidOperationException("No unsaved registration or rotation."));
        return Task.FromResult(true);
    }, ct);

    private async Task<T> LockedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        await _gate.WaitAsync(lifetime.Token);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            lifetime.Token.ThrowIfCancellationRequested();
            return await action(lifetime.Token);
        }
        finally { _gate.Release(); }
    }

    public RemoteAccessStatus Status
    {
        get
        {
            var current = _closed ? null : _current;
            return new(current is { NodeId: not null, Recovery: false }, current?.Session != null,
                !_closed && _running, current?.Recovery == true, current?.NodeId, current?.AccountId, current?.Name);
        }
    }

    private static string RandomText(int bytes) => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(bytes));

    private static bool Equal(string? value, string expected) =>
        value?.Length == expected.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value), Encoding.UTF8.GetBytes(expected));

    public Task<RemoteEnrollment> BeginEnrollmentAsync(string name, Uri callbackOrigin, CancellationToken ct = default) =>
        LockedAsync(token =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (name.Length > 128 || name.Any(char.IsControl)) throw new ArgumentException("Invalid node name.");
            if (_current?.Session != null || _unsaved != null)
                throw new InvalidOperationException("A login or unsaved binding already exists.");
            var callback = Origin(callbackOrigin, "http");
            if (callback.Host is not ("127.0.0.1" or "[::1]"))
                throw new ArgumentException("The OAuth callback must use a literal loopback address.");
            string nonce = RandomText(24), state = RandomText(32), verifier = RandomText(64);
            string redirect = new Uri(callback, "/callback/" + nonce).AbsoluteUri;
            string challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var url = new Uri(_origin, $"/cli/login?client_id={ClientId}&redirect_uri={Uri.EscapeDataString(redirect)}" +
                $"&response_type=code&state={state}&code_challenge={challenge}&code_challenge_method=S256&scope=platform%3Acontrol");
            _pending = new(name, nonce, state, verifier, redirect, _clock.GetTimestamp());
            return Task.FromResult(new RemoteEnrollment(url, _clock.GetUtcNow().AddMinutes(10)));
        }, ct);

    public Task CancelEnrollmentAsync(CancellationToken ct = default) => LockedAsync(token =>
    {
        _pending = null;
        return Task.FromResult(true);
    }, ct);

    public Task<RemoteAccessStatus> CompleteEnrollmentAsync(string nonce, string state, string code,
        CancellationToken ct = default) => LockedAsync(async token =>
    {
        var pending = _pending;
        if (pending == null || _clock.GetElapsedTime(pending.Start) >= TimeSpan.FromMinutes(10) ||
            !Equal(nonce, pending.Nonce) || !Equal(state, pending.State) || string.IsNullOrWhiteSpace(code) ||
            code.Length > 4096 || code.Any(char.IsControl))
            throw new InvalidOperationException("Invalid or expired Platform authorization.");
        _pending = null;
        var (account, login) = await _platform.ExchangeAsync(code, pending.Verifier, pending.Redirect, token);
        if (_current != null && _current.AccountId != account)
        {
            await _platform.LogoutAsync(login, token);
            throw new InvalidOperationException("Disconnect before switching Platform accounts.");
        }
        var binding = _current ?? new Binding(Guid.NewGuid(), pending.Name, RandomNumberGenerator.GetBytes(32),
            account, null);
        Save(binding with { Session = login });
        if (binding is { NodeId: null, Recovery: false }) await RegisterAsync(token);
        return Status;
    }, ct);

    public Task<RemoteAccessStatus> BindAsync(CancellationToken ct = default) => LockedAsync(async token =>
    {
        await RegisterAsync(token);
        return Status;
    }, ct);

    private async Task RegisterAsync(CancellationToken ct)
    {
        if (_current is not { NodeId: null, Recovery: false })
            throw new InvalidOperationException("Cannot overwrite a binding. Disconnect it first.");
        var binding = await ActiveSessionAsync(ct);
        var challenge = await _platform.AccountAsync(HttpMethod.Post, Enrollments, binding.Session!.Access,
            new { qwenpaw_id = binding.LocalId, name = binding.Name, protocol_version = 1,
                public_key_jwk = PlatformProof.PublicJwk(binding.Seed) }, ct);
        if (Text(challenge, "token_type") != "RelayEnrollment") throw Invalid();
        int generation = Positive(challenge, "credential_generation");
        _ = Positive(challenge, "expires_in");
        string enrollment = Text(challenge, "enrollment_token"), nonce = Text(challenge, "dpop_nonce");
        Save(binding with { Recovery = true });
        var result = await _platform.ProofPostAsync(Nodes, "RelayEnrollment", binding.Seed, enrollment, nonce,
            new { qwenpaw_id = binding.LocalId, name = binding.Name, protocol_version = 1 }, ct);
        var node = Object(result, "node");
        Guid id = Id(node, "id");
        bool matches = node.TryGetProperty("qwenpaw_id", out _);
        bool hasThumbprint = node.TryGetProperty("public_key_thumbprint", out _);
        if (matches && Id(node, "qwenpaw_id") != binding.LocalId ||
            hasThumbprint && Text(node, "public_key_thumbprint") != PlatformProof.Thumbprint(binding.Seed))
            throw Invalid();
        if (!result.TryGetProperty("node_credential", out var credential) || credential.ValueKind == JsonValueKind.Null)
        {
            if (!matches || !hasThumbprint ||
                result.TryGetProperty("dpop_nonce", out var n) && n.ValueKind != JsonValueKind.Null) throw Invalid();
            SaveReceipt(binding with { NodeId = id, Recovery = true });
            return;
        }
        if (Positive(node, "credential_generation") != generation) throw Invalid();
        SaveReceipt(binding with { NodeId = id, Generation = generation, Credential = Text(result, "node_credential"),
            Nonce = Text(result, "dpop_nonce") });
    }

    private async Task<Binding> ActiveSessionAsync(CancellationToken ct)
    {
        if (_unsaved != null) throw new InvalidOperationException("Save or revoke the pending binding first.");
        if (_current is not { Session: { } login } binding)
            throw new InvalidOperationException("Sign in to the Platform first.");
        if (login.Expires > _clock.GetUtcNow().AddSeconds(30)) return binding;
        Save(binding with { Session = null });
        var refresh = await _platform.RefreshAsync(binding.AccountId, login, ct);
        Save(binding with { Session = refresh });
        return _current!;
    }
}
