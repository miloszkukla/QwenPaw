using System.Collections.Frozen;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using static QwenPaw.RemoteAccess.RemotePlatform;

namespace QwenPaw.RemoteAccess;

public sealed partial class RemoteAccessClient
{
    private Binding RequireNode() =>
        _current is { NodeId: not null, Recovery: false, Credential: not null, Nonce: not null } binding
            ? binding : throw new InvalidOperationException("Enroll or recover the Platform node first.");

    private async Task<ConnectTicket> GetTicketAsync(Binding binding, CancellationToken ct)
    {
        // Persist a fence before consuming the rolling credential. A timeout cannot resurrect its old nonce.
        Save(binding with { Recovery = true, Credential = null, Nonce = null });
        var result = await _platform.ProofPostAsync(Tickets, "RelayNode", binding.Seed, binding.Credential!,
            binding.Nonce!, new { }, ct);
        if (Text(result, "role") != "node") throw Invalid();
        string next = Text(result, "next_credential_dpop_nonce");
        if (next == binding.Nonce) throw Invalid();
        SaveReceipt(binding with { Nonce = next });
        if (!Uri.TryCreate(Text(result, "websocket_url"), UriKind.Absolute, out var url) ||
            !url.IsWellFormedOriginalString() || url.Scheme != "wss" || url.IdnHost != _relay.IdnHost ||
            url.Port != _relay.Port || url.UserInfo.Length != 0 || url.OriginalString.IndexOfAny(['?', '#', '@']) >= 0)
            throw Invalid();
        string ticket = Text(result, "connect_ticket");
        var now = _clock.GetUtcNow();
        return new(url, ticket, PlatformProof.Create(binding.Seed, "GET", url, ticket, Text(result, "dpop_nonce"), now),
            now.AddSeconds(Math.Min(Positive(result, "expires_in"), 30)));
    }

    /// <summary>Open one outbound relay connection. Reconnect only by explicitly starting a new run.</summary>
    public async Task RunAsync(IEnumerable<string> allowedAgentIds, RemoteChatHandler handler,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(allowedAgentIds);
        var agents = allowedAgentIds.ToFrozenSet(StringComparer.Ordinal);
        if (agents.Count == 0 || agents.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Supply an exact set of allowed agent IDs.", nameof(allowedAgentIds));

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        var token = lifetime.Token;
        try
        {
            var (account, node, ticket) = await LockedAsync(async session =>
            {
                if (_drained is { Task.IsCompleted: false })
                    throw new InvalidOperationException("The relay is already active.");
                var binding = RequireNode();
                _drained = completion;
                var connect = await GetTicketAsync(binding, session);
                return (binding.AccountId, binding.NodeId!.Value, connect);
            }, token);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            TimeSpan remaining = ticket.Expires - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("Relay ticket expired.");
            timeout.CancelAfter(remaining);
            timeout.Token.ThrowIfCancellationRequested();
            using WebSocket socket = await _connect(ticket, timeout.Token);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            token.ThrowIfCancellationRequested();
            _running = true;
            try
            {
                await RelayTransport.RunAsync(socket, Dispatch, token);
            }
            finally { _running = false; }

            ValueTask<RemoteChatResponse?> Dispatch(string id, ReadOnlyMemory<byte> payload, CancellationToken stream)
            {
                stream.ThrowIfCancellationRequested();
                var request = ChatDispatcher.Parse(payload, id, node, account, _profile);
                if (_closed || token.IsCancellationRequested || request == null || !agents.Contains(request.AgentId))
                    return ValueTask.FromResult<RemoteChatResponse?>(null);
                return handler(request, stream);
            }
        }
        finally { completion.TrySetResult(); }
    }

    /// <summary>Terminal local disconnect. False means remote cleanup could not be confirmed.</summary>
    public Task<bool> RevokeAsync(CancellationToken ct = default)
    {
        lock (_closeGate)
        {
            if (_closing != null)
                return _revoking ? _closing : throw new ObjectDisposedException(nameof(RemoteAccessClient));
            _closed = _revoking = true;
            return _closing = CloseAsync(true, ct);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_closeGate)
        {
            _closed = true;
            return new ValueTask(_closing ??= CloseAsync(false, CancellationToken.None));
        }
    }

    private async Task<bool> CloseAsync(bool revoke, CancellationToken ct)
    {
        await Task.Yield();
        var canceling = _stop.CancelAsync();
        await _gate.WaitAsync(CancellationToken.None);
        Binding? snapshot = _unsaved ?? _current;
        var mobile = _mobile;
        _pending = null;
        _unsaved = null;
        _current = null;
        _mobile = null;
        try
        {
            try
            {
                if (revoke) _vault.Delete();
            }
            finally
            {
                _gate.Release();
                await canceling;
                if (_drained != null) await _drained.Task;
            }

            return !revoke || snapshot == null || await RevokeRemoteAsync(snapshot, mobile?.RequestId, ct);
        }
        finally
        {
            if (snapshot != null) CryptographicOperations.ZeroMemory(snapshot.Seed);
            _platform.Dispose();
            _vault.Dispose();
            _stop.Dispose();
        }
    }

    private async Task<bool> RevokeRemoteAsync(Binding snapshot, Guid? mobile, CancellationToken ct)
    {
        if (snapshot.Session is not { } login) return snapshot.NodeId == null && !snapshot.Recovery;
        bool confirmed = snapshot.NodeId != null || !snapshot.Recovery;
        try
        {
            if (login.Expires <= _clock.GetUtcNow().AddSeconds(30))
                login = await _platform.RefreshAsync(snapshot.AccountId, login, ct);
            if (mobile.HasValue) confirmed &= await DeleteAsync($"{Mobile}/{mobile:D}", login.Access, ct);
            if (snapshot.NodeId is { } id) confirmed &= await DeleteAsync($"{Nodes}/{id:D}", login.Access, ct);
            return await _platform.LogoutAsync(login, ct) && confirmed;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<bool> DeleteAsync(string path, string access, CancellationToken ct)
    {
        try
        {
            await _platform.AccountAsync(HttpMethod.Delete, path, access, null, ct);
            return true;
        }
        catch (HttpRequestException ex) { return ex.StatusCode == HttpStatusCode.NotFound; }
        catch (InvalidDataException) { return false; }
    }
}
