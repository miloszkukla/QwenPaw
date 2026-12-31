using System.Net.Sockets;
using System.Security.Cryptography;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Chrome;

/// <summary>One opt-in, short-lived, visible tab share for one owner and one local chat.</summary>
public sealed partial class ChromeBridge : IAsyncDisposable
{
    private readonly object _gate = new();
    private Share? _share;
    private bool _disposed;

    private sealed class Share(ChatSpec chat, ChromeOptions options, Socket listener, DateTimeOffset expiresAt)
    {
        internal readonly ChatSpec Chat = chat;
        internal readonly ChromeOptions Options = options;
        internal readonly Socket Listener = listener;
        internal readonly string Session = Guid.NewGuid().ToString("N");
        internal readonly CancellationTokenSource Stop = new(TimeSpan.FromSeconds(options.PairingSeconds));
        internal readonly TaskCompletionSource<NetworkStream> Connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal DateTimeOffset Deadline = expiresAt;
        internal DateTimeOffset ExpiresAt = expiresAt;
        internal ChromeState State = ChromeState.Pairing;
        internal ChromeTarget? Target;
        internal Task Worker = Task.CompletedTask;
        internal Request? Pending;

        internal bool Active => State is ChromeState.Pairing or ChromeState.Connected or ChromeState.Pending;
        internal bool Matches(ChatSpec other) => IsLocal(other) && Chat.Id == other.Id && Chat.AgentId == other.AgentId
            && Chat.StorageId == other.StorageId && Chat.SessionId == other.SessionId;
    }

    private static bool IsLocal(ChatSpec chat) =>
        chat is { Channel: "console", Source: "chat", UserId: "local", Archived: false }
        && !string.IsNullOrWhiteSpace(chat.Id) && !string.IsNullOrWhiteSpace(chat.AgentId)
        && !string.IsNullOrWhiteSpace(chat.StorageId) && !string.IsNullOrWhiteSpace(chat.SessionId);

    public ChromeStatus Status
    {
        get
        {
            lock (_gate)
            {
                if (_share is not { } s)
                    return new(ChromeState.Disabled);
                return new(s.State, s.Chat.AgentId, s.Chat.Id, s.Options.Origin, s.Target?.TabId, s.Pending?.Action,
                    s.Active ? s.Deadline : null);
            }
        }
    }

    public ChromePairing Enable(ChatSpec chat, ChromeOptions options)
    {
        if (!IsLocal(chat))
            throw new ArgumentException("Share a tab only with an active local console chat.", nameof(chat));
        ArgumentNullException.ThrowIfNull(options);
        options = options.Validate();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_share is { Active: true })
                throw new InvalidOperationException("Disable the current Chrome share before starting another.");
            byte[] key = RandomNumberGenerator.GetBytes(32);
            Socket? listener = null;
            try
            {
                var endpoint = ChromeWire.Endpoint(key);
                listener = ChromeWire.LocalSocket();
                listener.Bind(endpoint);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(endpoint.ToString(), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                listener.Listen(1);
                var pairing = new ChromePairing(ChromeWire.Encode(key), DateTimeOffset.UtcNow.AddSeconds(options.PairingSeconds));
                var share = new Share(chat, options, listener, pairing.ExpiresAt);
                _share = share;
                share.Worker = Task.Run(() => ServeAsync(share, key));
                return pairing;
            }
            catch
            {
                listener?.Dispose();
                CryptographicOperations.ZeroMemory(key);
                throw;
            }
        }
    }

    public IReadOnlyList<ToolBinding> BindTools(ChatSpec chat)
    {
        lock (_gate)
        {
            if (_share is not { Active: true } s || !s.Matches(chat))
                return [];
            // The one required approval happens in Chrome. Moving to another window revokes the grant.
            return [new ToolBinding(Definition, (call, token) => ExecuteAsync(s, call, token)) { Delegates = true }];
        }
    }

    public Task DisableAsync()
    {
        lock (_gate)
        {
            if (_share is not { } s)
                return Task.CompletedTask;
            EndLocked(s, ChromeState.Disconnected);
            _share = null;
            return s.Worker;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            return new(DisableAsync());
        }
    }

    private static void EndLocked(Share share, ChromeState reason)
    {
        if (!share.Active)
            return;
        share.State = reason;
        share.Connected.TrySetCanceled();
        share.Pending?.Done.TrySetResult(new(Role.Tool,
            "Chrome disconnected or timed out. Check the visible tab before retrying.", IsError: true));
        share.Pending = null;
        share.Stop.Cancel();
    }

    private async Task ServeAsync(Share share, byte[] key)
    {
        var token = share.Stop.Token;
        try
        {
            var (connection, target) = await AcceptAsync(share, key, token).ConfigureAwait(false);
            using var pipe = connection;
            share.Listener.Dispose();
            CryptographicOperations.ZeroMemory(key);
            var expires = DateTimeOffset.UtcNow.AddSeconds(share.Options.ShareSeconds);
            // Publish the authenticated target before the popup can observe hello_ack.
            // Queued commands still wait until the entire acknowledgement has been written.
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                share.State = ChromeState.Connected;
                share.Target = target;
                share.ExpiresAt = share.Deadline = expires;
                share.Stop.CancelAfter(TimeSpan.FromSeconds(share.Options.ShareSeconds));
            }
            await ChromeWire.WriteAsync(pipe, new
            {
                type = "hello_ack", protocolVersion = ChromeWire.Version, entryId = ChromePackage.ExtensionId,
                status = "ok", sessionId = share.Session, tabId = target.TabId, origin = target.Origin,
                documentId = target.DocumentId, expiresAt = expires.ToUnixTimeMilliseconds()
            }, token).ConfigureAwait(false);

            share.Connected.TrySetResult(pipe);

            while (true)
            {
                var frame = await ChromeWire.ReadAsync(pipe, token).ConfigureAwait(false);
                var commit = Receive(share, frame);
                if (commit != null)
                    await ChromeWire.WriteAsync(pipe, commit, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ChromeWire.IsWireFailure(ex)) { }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            share.Listener.Dispose();
            lock (_gate)
            {
                EndLocked(share, token.IsCancellationRequested ? ChromeState.Expired : ChromeState.Disconnected);
                share.Stop.Dispose();
            }
        }
    }

    private static async Task<(NetworkStream, ChromeTarget)> AcceptAsync(Share share, byte[] key, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var socket = await share.Listener.AcceptAsync(token).ConfigureAwait(false);
            var pipe = new NetworkStream(socket, ownsSocket: true);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                var target = await ChromeTarget.AcceptAsync(pipe, key, share.Options.Origin, timeout.Token).ConfigureAwait(false);
                return (pipe, target);
            }
            catch (Exception ex) when (ChromeWire.IsWireFailure(ex))
            {
                pipe.Dispose();
            }
        }
    }
}