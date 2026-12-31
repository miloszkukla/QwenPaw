using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Acp;

internal sealed partial class AgentConnection
{
    private sealed class ActiveSession(string id, bool noTools)
    {
        internal readonly string Id = id;
        internal bool NoTools = noTools;
        internal volatile bool Busy;
        internal volatile LiveRun? Active;

        internal LiveRun? Cancel(PawRuntime runtime)
        {
            var run = Active;
            if (run != null)
                runtime.Stop(Id, run.Snapshot.Info.Id);
            return run;
        }
    }

    private async Task<object> PromptAsync(ActiveSession session, JsonElement args, CancellationToken token)
    {
        if (session.Busy)
            throw AcpException.Busy();
        var chat = Chat(session.Id);
        var (prompt, attachments) = PromptBlocks.Read(args);
        long cursor = (_store.Rows(chat.Id).LastOrDefault()?.Seq ?? 0) + 1;
        var updates = new TurnUpdates(_peer, session.Id);
        CancellationTokenSource? decision = null;
        Task? answer = null;
        string? pendingId = null;
        session.Busy = true;
        try
        {
            LiveRun run;
            try
            {
                run = _runtime.Start(chat.Id, prompt, attachments, new RunOptions(
                    Interactive: true, AllowDelegation: false, EnableTools: !session.NoTools));
            }
            catch (ChatBusyException)
            {
                throw AcpException.Busy();
            }
            session.Active = run;
            using var stop = token.Register(() => _runtime.Stop(session.Id, run.Snapshot.Info.Id));
            int messages = 0;
            await foreach (var snapshot in run.WatchAsync(token).ConfigureAwait(false))
            {
                // WatchAsync coalesces frames. Catch up from the durable log before publishing the latest draft.
                if (messages != snapshot.Messages || snapshot.IsTerminal)
                {
                    foreach (var row in _store.Rows(chat.Id, cursor))
                    {
                        if (row.Message.IsPartial && !snapshot.IsTerminal)
                            break;
                        if (row.Message.Role != Role.User)
                            await updates.MessageAsync(row.Message, token).ConfigureAwait(false);
                        cursor = row.Seq + 1;
                    }
                    messages = snapshot.Messages;
                }
                if (snapshot.Partial != null)
                    await updates.MessageAsync(snapshot.Partial, token).ConfigureAwait(false);

                if (snapshot.Approval?.Id != pendingId)
                {
                    await ClearDecisionAsync().ConfigureAwait(false);
                    if (snapshot.Approval is { } pending)
                    {
                        await updates.ToolAsync(pending.Call, token).ConfigureAwait(false);
                        pendingId = pending.Id;
                        decision = CancellationTokenSource.CreateLinkedTokenSource(token);
                        answer = DecideAsync(pending, decision.Token);
                    }
                }
            }

            var info = await run.Completion.WaitAsync(token).ConfigureAwait(false);
            if (info.State is not (RunState.Completed or RunState.Cancelled))
                throw new AcpException(-32603, "QwenPaw could not complete this turn.");
            var result = new Dictionary<string, object>
            {
                ["stopReason"] = info.State == RunState.Cancelled ? "cancelled" : "end_turn"
            };
            if (info.Usage is { } usage)
            {
                var size = _store.Providers().FirstOrDefault(p => p.Id == info.ProviderId)?.ContextSize ?? 0;
                if (size > 0)
                    await updates.UsageAsync(usage, size, token).ConfigureAwait(false);
                var totals = new
                {
                    inputTokens = usage.InputTokens,
                    outputTokens = usage.OutputTokens,
                    cachedReadTokens = usage.CachedTokens,
                    totalTokens = usage.InputTokens + usage.OutputTokens
                };
                result["usage"] = totals;
                result["_meta"] = new { usage = totals };
            }
            return result;
        }
        finally
        {
            if (session.Active is { } run && !run.Snapshot.IsTerminal)
                session.Cancel(_runtime);
            await ClearDecisionAsync().ConfigureAwait(false);
            session.Active = null;
            session.Busy = false;
        }

        async Task ClearDecisionAsync()
        {
            if (decision == null)
                return;
            await decision.CancelAsync().ConfigureAwait(false);
            await answer!.ConfigureAwait(false);
            decision.Dispose();
            decision = null;
            answer = null;
            pendingId = null;
        }
    }

    private async Task DecideAsync(ToolApproval approval, CancellationToken token)
    {
        bool approved = false;
        try
        {
            var remaining = approval.ExpiresAt - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(remaining);
            var tool = TurnUpdates.Tool(approval.Call, false);
            tool["_meta"] = new Dictionary<string, object> { ["qwenpaw.approval_expires_at"] = approval.ExpiresAt };
            var response = await _peer.CallAsync("session/request_permission", new
            {
                sessionId = approval.ChatId,
                toolCall = tool,
                options = new[]
                {
                    new { optionId = "allow_once", name = "Allow once", kind = "allow_once" },
                    new { optionId = "reject_once", name = "Reject", kind = "reject_once" }
                }
            }, timeout.Token).ConfigureAwait(false);
            var outcome = response.Field("outcome");
            approved = outcome.Text("outcome") == "selected" && outcome.Text("optionId") == "allow_once";
        }
        catch (Exception ex) when (ex is AcpException or IOException or OperationCanceledException)
        {
            // Missing, expired or unrecognized permission responses never authorize a tool.
        }
        finally
        {
            if (!token.IsCancellationRequested)
                _runtime.Decide(approval.ChatId, approval.RunId, approval.Id, approved);
        }
    }
}
