using System.Text;

namespace QwenPaw.Acp;

public sealed partial class AcpDelegation
{
    private sealed class Conversation(Scope scope, AcpRunner runner)
    {
        internal readonly Scope Scope = scope;
        internal readonly AcpRunner Runner = runner;
        internal readonly StringBuilder Output = new();
        internal AcpClient? Client;
        internal string? SessionId;
        internal string[] Secrets = [];
        internal Turn? Turn;
        internal Task<Reply>? Closing;
        internal string State = "running";
        internal bool Truncated;
        internal DateTimeOffset Started;
        internal DateTimeOffset Updated;

        internal bool ContainsSecret(string text) => Secrets.Any(s => text.Contains(s, StringComparison.Ordinal));
    }

    internal TimeProvider DeadlineClock { get; init; } = TimeProvider.System;

    private sealed class Turn(TimeSpan deadline, TimeProvider clock)
    {
        internal readonly CancellationTokenSource Stop = new(deadline, clock);
        internal readonly TaskCompletionSource<Reply> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Reply> Next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal PendingPermission? Pending;
        internal bool Cancelled;
    }

    private Turn StartLocked(Conversation session, Command command)
    {
        var turn = new Turn(TimeSpan.FromSeconds(command.Seconds ?? session.Runner.MaxRuntimeSeconds), DeadlineClock);
        session.Turn = turn;
        session.State = "running";
        session.Started = session.Updated = DateTimeOffset.UtcNow;
        session.Output.Clear();
        session.Truncated = false;
        _ = Task.Run(() => RunAsync(session, turn, command.Message));
        return turn;
    }

    private async Task RunAsync(Conversation session, Turn turn, string prompt)
    {
        var token = turn.Stop.Token;
        string state = "failed";
        try
        {
            token.ThrowIfCancellationRequested();
            var client = session.Client;
            var id = session.SessionId;
            if (client == null)
            {
                var launch = session.Runner.Launch;
                client = await _launch(launch, token, secrets => session.Secrets = secrets).ConfigureAwait(false);
                lock (_gate)
                    session.Client = client;
                _ = ObserveExitAsync(session, client);
                id = (await client.NewSessionAsync(launch.WorkingDirectory, token).ConfigureAwait(false)).SessionId;
                lock (_gate)
                    session.SessionId = id;
            }

            var result = await client.PromptAsync(id!, prompt, update => Record(session, turn, update),
                (request, ct) => AskAsync(session, turn, request, ct), token).ConfigureAwait(false);
            state = result.StopReason switch
            {
                "end_turn" => "completed",
                "cancelled" => "cancelled",
                "max_tokens" or "max_turn_requests" or "refusal" => result.StopReason,
                _ => "failed"
            };
        }
        catch (Exception)
        {
            // Neither process diagnostics nor remote exceptions are safe tool output.
        }

        lock (_gate)
        {
            if (token.IsCancellationRequested)
                state = turn.Cancelled ? "cancelled" : "timed_out";
            turn.Pending?.Decision.TrySetResult(null);
            turn.Pending = null;
            session.Turn = null;
            session.State = state;
            session.Updated = DateTimeOffset.UtcNow;
            var reply = Snapshot(session, session.Runner.Name) with { Error = state is "failed" or "timed_out" };
            turn.Next.TrySetResult(reply);
            turn.Finished.TrySetResult(reply);
            turn.Stop.Dispose();
            if (session.SessionId == null || session.Client is not { IsConnected: true })
                _ = CloseLocked(session, session.Runner.Name);
        }
    }

    private async Task ObserveExitAsync(Conversation session, AcpClient client)
    {
        // A pending prompt can fail before the reader finishes draining. Recheck
        // after EOF so the session slot is released even when the turn ended first.
        await client.Disconnected.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_gate)
        {
            var key = (session.Scope.Id, session.Runner.Name);
            if (session.Turn == null && ReferenceEquals(_sessions.GetValueOrDefault(key), session))
                _ = CloseLocked(session, session.Runner.Name);
        }
    }

    private void Record(Conversation session, Turn turn, AcpUpdate update)
    {
        if (update.Kind != "agent_message_chunk" || string.IsNullOrEmpty(update.Text))
            return;
        lock (_gate)
        {
            if (!ReferenceEquals(turn, session.Turn) || turn.Stop.IsCancellationRequested || session.Truncated)
                return;
            const int limit = 12000;
            int count = Math.Min(limit - session.Output.Length, update.Text.Length);
            if (count < update.Text.Length)
            {
                session.Truncated = true;
                if (count > 0 && char.IsHighSurrogate(update.Text[count - 1]))
                    count--;
            }
            session.Output.Append(update.Text, 0, count);
            session.Updated = DateTimeOffset.UtcNow;
        }
    }

    private static void CancelLocked(Turn turn)
    {
        if (turn.Finished.Task.IsCompleted || turn.Stop.IsCancellationRequested)
            return;
        turn.Cancelled = true;
        turn.Stop.Cancel();
    }

    private static string Status(Conversation? session) => session switch
    {
        null => "closed",
        { Closing: not null } => "closing",
        { Turn.Stop.IsCancellationRequested: true } => "cancelling",
        { Client.IsConnected: false, Turn: null } => "exited",
        _ => session.State
    };

    private object[] Summaries(Scope scope) => _runners.Values.Select(r =>
    {
        var session = _sessions.GetValueOrDefault((scope.Id, r.Name));
        return (object)new
        {
            runner = r.Name,
            status = Status(ReferenceEquals(session?.Scope, scope) ? session : null),
            max_runtime = r.MaxRuntimeSeconds
        };
    }).ToArray();

    private static Reply Snapshot(Conversation? session, string runner)
    {
        string status = Status(session);
        if (session == null)
            return Reply.Data(new { runner, status });
        string output = session.Output.ToString();
        if (session.Secrets.Length > 0 && status is "running" or "cancelling")
            output = "";
        else if (session.ContainsSecret(output))
            output = "[Runner credential omitted]";
        return Reply.Data(new
        {
            runner,
            status,
            started_at = session.Started,
            updated_at = session.Updated,
            output,
            truncated = session.Truncated,
            permission = status == "permission_required" ? session.Turn?.Pending?.Summary : null
        });
    }
}
