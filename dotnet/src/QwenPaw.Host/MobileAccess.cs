using System.Security.Cryptography;
using System.Text;
using QwenPaw.Authorization;
using QwenPaw.Core;
using QwenPaw.RemoteAccess;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    private readonly Lock _mobileGate = new();
    private MobileAccess? _mobile;
    public event Action<string>? MobileTurnStarted;

    internal void NotifyMobileTurn(string chatId) => MobileTurnStarted?.Invoke(chatId);

    public MobileAccess Mobile
    {
        get
        {
            lock (_mobileGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_mobile is { Closed: false }) return _mobile;
                return _mobile = new MobileAccess(this);
            }
        }
    }
}

/// <summary>One outbound connection, one explicitly shared conversation, no automatic reconnection.</summary>
public sealed class MobileAccess : IAsyncDisposable
{
    private readonly PawHost _host;
    private readonly string _profile;
    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _stop;
    private Task? _connection;
    private ChatSpec? _shared;
    private volatile bool _closed;

    public const string KeyName = "QWENPAW_MOBILE_KEY";
    public static bool Configured => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KeyName));
    public Uri Platform { get; }
    public Uri Relay { get; }
    public RemoteAccessClient Client { get; }
    internal bool Closed => _closed;
    public ChatSpec? Shared { get { lock (_gate) return _shared; } }

    internal MobileAccess(PawHost host, string profile, Uri platform, Uri relay, RemoteAccessClient client,
        TimeProvider clock)
    {
        _host = host;
        _profile = profile;
        Platform = platform;
        Relay = relay;
        Client = client;
        _clock = clock;
    }

    internal MobileAccess(PawHost host)
    {
        _host = host;
        _profile = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(host.Root))));
        Platform = new Uri(Environment.GetEnvironmentVariable("QWENPAW_PLATFORM_URL") ?? "https://platform.agentscope.io");
        Relay = new Uri(Environment.GetEnvironmentVariable("QWENPAW_RELAY_URL") ??
            new UriBuilder(Platform) { Scheme = "wss", Port = Platform.Port }.Uri.AbsoluteUri);
        Span<byte> key = stackalloc byte[32];
        try
        {
            var value = Environment.GetEnvironmentVariable(KeyName);
            if (value == null || !Convert.TryFromBase64String(value, key, out var length) || length != key.Length)
                throw new InvalidOperationException($"Set {KeyName} to 32 random bytes encoded in Base64 outside this profile.");
            Client = new RemoteAccessClient(Platform, Relay, Path.Combine(host.Root, "mobile"), _profile, key);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public async Task<RemoteAccessStatus> EnrollAsync(string name, Func<Uri, CancellationToken, Task> openBrowser,
        CancellationToken token)
    {
        try
        {
            var reply = await EnrollmentCallback.ReceiveAsync(Platform, async (origin, ct) =>
                (await Client.BeginEnrollmentAsync(name, origin, ct).ConfigureAwait(false)).AuthorizationUrl,
                openBrowser, token).ConfigureAwait(false);
            return await Client.CompleteEnrollmentAsync(reply.Nonce, reply.State, reply.Code, token).ConfigureAwait(false);
        }
        finally
        {
            if (!_closed) await Client.CancelEnrollmentAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<bool> SignInPhoneAsync(Func<RemoteMobileLogin, CancellationToken, Task<bool>> show,
        Func<RemoteMobileStatus, CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        var link = await Client.CreateMobileLoginAsync(token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(Math.Clamp((link.ExpiresAt - _clock.GetUtcNow()).TotalSeconds, 0, 120)));
        bool complete = false, approved = false;
        try
        {
            if (!await show(link, limit.Token)) return false;
            while (true)
            {
                var status = await Client.GetMobileStatusAsync(link.RequestId, limit.Token);
                if (status.Status == "exchanged")
                {
                    complete = true;
                    return true;
                }
                if (!approved && status is { Status: "claimed", VerificationCode: { } digits })
                {
                    if (!await confirm(status, limit.Token)) return false;
                    await Client.ApproveMobileLoginAsync(link.RequestId, digits, limit.Token);
                    approved = true;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), limit.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The phone sign-in expired. Start again for a new code.");
        }
        finally
        {
            if (!complete && !_closed && link.ExpiresAt > _clock.GetUtcNow())
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                if (!await Client.CancelMobileLoginAsync(link.RequestId, cleanup.Token))
                    throw new InvalidOperationException("The platform did not confirm cancellation. Check signed-in devices.");
            }
        }
    }

    private MobileIdentity Identity()
    {
        if (Client.Status is not { Enrolled: true, AccountId: { } account, NodeId: { } node })
            throw new InvalidOperationException("Enroll this device before choosing a mobile conversation.");
        return new(_profile, account, node);
    }

    public IReadOnlyList<ChatSpec> Chats(string agentId)
    {
        var owner = Identity().Owner;
        return _host.Store.Chats(_host.Agent(agentId).Id)
            .Where(c => c is { Source: "mobile", Channel: "mobile", ParentChatId: null } && c.UserId == owner).ToArray();
    }

    public ChatSpec CreateChat(string agentId, string providerId, string name = "Mobile chat")
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl))
            throw new ArgumentException("Choose a mobile chat name of up to 120 characters.");
        var chat = ChatSpec.Create(_host.Agent(agentId).Id, name.Trim(), userId: Identity().Owner,
            channel: "mobile", source: "mobile") with { ProviderId = _host.Provider(providerId).Id };
        _host.Store.SaveChat(chat);
        return chat;
    }

    public Task ConnectAsync(string agentId, string chatId, CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            token.ThrowIfCancellationRequested();
            if (_connection is { IsCompleted: false }) throw new InvalidOperationException("Stop the current connection first.");
            var chat = Chats(agentId).SingleOrDefault(c => c.Id == chatId) ??
                throw new ArgumentException("Choose an active mobile conversation belonging to this device and agent.");
            var grant = new MobileChatSession(_host, Identity(), chat);
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            _shared = chat;
            return _connection = RunAsync(grant, _stop);
        }
    }

    private async Task RunAsync(MobileChatSession grant, CancellationTokenSource stop)
    {
        await Task.Yield();
        try { await Client.RunAsync([grant.Chat.AgentId], grant.HandleAsync, stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            await grant.CloseAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _shared = null;
                _stop = null;
                stop.Dispose();
            }
        }
    }

    public async Task StopAsync()
    {
        Task? pending;
        lock (_gate)
        {
            if (_stop == null) return;
            _stop.Cancel();
            pending = _connection;
        }
        if (pending != null) await pending.ConfigureAwait(false);
    }

    public async Task<bool> RevokeAsync(CancellationToken token)
    {
        _closed = true;
        bool confirmed;
        try { await StopAsync().ConfigureAwait(false); }
        finally { confirmed = await Client.RevokeAsync(token).ConfigureAwait(false); }
        return confirmed;
    }

    public async ValueTask DisposeAsync()
    {
        _closed = true;
        try { await StopAsync().ConfigureAwait(false); }
        finally { await Client.DisposeAsync().ConfigureAwait(false); }
    }
}
