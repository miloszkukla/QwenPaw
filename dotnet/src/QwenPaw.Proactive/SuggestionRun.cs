namespace QwenPaw.Proactive;

public sealed partial class ProactiveService
{
    private sealed record Claim(string Chat, string Agent, string Runner, Marker Marker, Subscription Entry);

    public async Task<bool> CheckAsync(string agentId, string chatId, CancellationToken cancellationToken = default)
    {
        ValidateScope(agentId, chatId);
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = new Lease(cancellationToken);
        var claim = TryClaim(agentId, chatId, lease);
        if (claim == null) return false;

        using var finished = new CancellationTokenSource();
        var monitor = WatchAsync(claim, finished.Token);
        var token = lease.Token;
        try
        {
            var pending = claim.Entry.Pending;
            if (pending == null)
            {
                var prompt = BuildPrompt(agentId, chatId, claim.Marker);
                if (!Current(claim)) return false;
                token.ThrowIfCancellationRequested();
                var text = prompt == null ? null :
                    Suggestion(await _generate(prompt, token).WaitAsync(token).ConfigureAwait(false));
                token.ThrowIfCancellationRequested();
                if (text == null || claim.Entry.Recent.Contains(Digest(text)))
                {
                    Edit(claim, Complete);
                    return false;
                }

                if (!Current(claim)) return false;
                // Save the exact callback payload before crossing the boundary into the inbox database.
                pending = new ProactiveSuggestion(Guid.NewGuid().ToString("N"), agentId, chatId, text, _clock.GetUtcNow());
                if (!Edit(claim, entry => entry with { Pending = pending })) return false;
            }

            if (!Current(claim)) return false;
            token.ThrowIfCancellationRequested();
            await _deliver(pending, token).WaitAsync(token).ConfigureAwait(false);
            return Edit(claim, entry => Complete(entry) with
            {
                LastSentAt = _clock.GetUtcNow(),
                Recent = [Digest(pending.Text), .. entry.Recent.Take(3)]
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
        catch
        {
            Edit(claim, entry => entry.Failures >= 2 ? Complete(entry) : entry with
            {
                Failures = entry.Failures + 1,
                RetryAt = _clock.GetUtcNow().AddMinutes(1),
                Runner = null
            });
            throw;
        }
        finally
        {
            finished.Cancel();
            await monitor.ConfigureAwait(false);
            Edit(claim, entry => entry with { Runner = null });
        }
    }

    private Claim? TryClaim(string agent, string chat, Lease lease) => Access<Claim?>(entries =>
    {
        var entry = Find(entries, agent, chat);
        if (entry == null || entry.Runner != null) return null;
        var activity = Activity(chat);
        if (activity == null || Due(entry, activity) is not { } due || due > _clock.GetUtcNow() || Busy(chat))
            return null;
        if (entry.Attempt != activity.Seq)
            entry = entry with { Attempt = activity.Seq, Pending = null, Failures = 0, RetryAt = null };
        if (entry.Pending != null && entry.Head != activity.Head)
        {
            entries[chat] = Complete(entry);
            return null;
        }
        entries[chat] = entry with { Runner = lease.Id, Head = activity.Head };
        return new Claim(chat, agent, lease.Id, activity, entry);
    });

    private bool Edit(Claim claim, Func<Subscription, Subscription> change) => Access(entries =>
    {
        var entry = Find(entries, claim.Agent, claim.Chat);
        if (entry?.Runner != claim.Runner) return false;
        entries[claim.Chat] = change(entry);
        return true;
    });

    private bool Current(Claim claim) => Access(entries =>
    {
        var entry = Find(entries, claim.Agent, claim.Chat);
        return entry?.Runner == claim.Runner && Activity(claim.Chat) == claim.Marker && !Busy(claim.Chat);
    });

    private async Task WatchAsync(Claim claim, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150), stop).ConfigureAwait(false);
                var owned = Access(entries => Find(entries, claim.Agent, claim.Chat)?.Runner == claim.Runner);
                if (!owned || _store.Scan(claim.Chat, claim.Marker.Head + 1).Any())
                {
                    Lease.Stop(claim.Runner);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch
        {
            // Loss of the journal or profile must interrupt an outstanding callback.
            Lease.Stop(claim.Runner);
            throw;
        }
    }
}
