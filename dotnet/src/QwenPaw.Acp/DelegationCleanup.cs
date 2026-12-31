namespace QwenPaw.Acp;

public sealed partial class AcpDelegation
{
    /// <summary>Revoke outstanding bindings and stop every process belonging to the chat.</summary>
    public Task CloseChatAsync(string chatId)
    {
        lock (_gate)
        {
            _bindings.Remove(chatId);
            return Task.WhenAll(_sessions.Values.Where(s => s.Scope.Id == chatId)
                .Select(s => CloseLocked(s, s.Runner.Name)));
        }
    }

    private Task<Reply> CloseLocked(Conversation? session, string runner)
    {
        if (session == null)
            return Task.FromResult(Snapshot(null, runner));
        if (session.Closing != null)
            return session.Closing;
        var turn = session.Turn;
        session.Closing = Task.Run(() => ShutdownSessionAsync(session, turn));
        if (turn != null)
            CancelLocked(turn);
        return session.Closing;
    }

    private async Task<Reply> ShutdownSessionAsync(Conversation session, Turn? turn)
    {
        var runner = session.Runner.Name;
        try
        {
            if (turn != null)
                await turn.Finished.Task.ConfigureAwait(false);
            if (session.Client is { } client)
            {
                if (client.IsConnected && client.Capabilities.CloseSession && session.SessionId is { } id)
                {
                    using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await client.CloseSessionAsync(id, grace.Token).ConfigureAwait(false); }
                    catch (Exception) { } // Connection teardown still owns the child process.
                }
                await client.DisposeAsync().ConfigureAwait(false);
            }
            return Snapshot(null, runner);
        }
        catch (Exception)
        {
            return new("ACP process cleanup failed. Check the trusted runner.", true);
        }
        finally
        {
            lock (_gate)
            {
                session.Secrets = [];
                session.Output.Clear();
                _sessions.Remove((session.Scope.Id, runner));
            }
        }
    }

    private async Task ReapAsync()
    {
        while (await _timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            lock (_gate)
            {
                var since = DateTimeOffset.UtcNow - _idleTimeout;
                foreach (var session in _sessions.Values)
                    if (session.Turn == null && (session.Updated <= since || session.Client is { IsConnected: false }))
                        _ = CloseLocked(session, session.Runner.Name);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_shutdown == null)
            {
                _timer.Dispose();
                _bindings.Clear();
                _shutdown = Task.WhenAll(_sessions.Values.Select(s => (Task)CloseLocked(s, s.Runner.Name)).Append(_reaper));
            }
            return new(_shutdown);
        }
    }
}