using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Proactive;

/// <summary>One opt-in per local conversation. The host owns the timer, model and inbox.</summary>
public sealed partial class ProactiveService
{
    private readonly PawStore _store;
    private readonly Func<ProactivePrompt, CancellationToken, Task<string?>> _generate;
    private readonly Func<ProactiveSuggestion, CancellationToken, Task> _deliver;
    private readonly TimeProvider _clock;

    public ProactiveService(PawStore store, Func<ProactivePrompt, CancellationToken, Task<string?>> generate,
        Func<ProactiveSuggestion, CancellationToken, Task> deliver, TimeProvider? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _generate = generate ?? throw new ArgumentNullException(nameof(generate));
        _deliver = deliver ?? throw new ArgumentNullException(nameof(deliver));
        _clock = clock ?? TimeProvider.System;
    }

    public ProactiveStatus Configure(string agentId, string chatId, bool enabled, int idleMinutes = 30)
    {
        ValidateScope(agentId, chatId);
        if (!enabled)
        {
            Clear(agentId, chatId);
            return Disabled(agentId, chatId);
        }
        if (idleMinutes is < 1 or > 1440)
            throw new ArgumentOutOfRangeException(nameof(idleMinutes), "Choose an idle interval of 1 to 1,440 minutes.");
        Access(entries =>
        {
            var chat = Local(agentId, chatId) ??
                throw new InvalidOperationException("Choose an unarchived, local console chat owned by this agent.");
            var key = Owner(chat);
            var prior = entries.GetValueOrDefault(chatId);
            if (prior?.Owner != key) prior = null;
            if (prior == null && entries.Count >= MaxChats)
                throw new InvalidOperationException("Too many chats have proactive suggestions enabled.");
            Lease.Stop(prior?.Runner);
            entries[chatId] = new Subscription(agentId, key, idleMinutes, _clock.GetUtcNow(),
                prior?.Handled ?? 0, prior?.LastSentAt, prior?.Recent ?? []);
            return true;
        });
        return Status(agentId, chatId);
    }

    public ProactiveStatus Status(string agentId, string chatId)
    {
        ValidateScope(agentId, chatId);
        return Access(entries =>
        {
            var entry = Find(entries, agentId, chatId);
            if (entry == null) return Disabled(agentId, chatId);
            var latest = Activity(chatId);
            return new ProactiveStatus(agentId, chatId, true, entry.Minutes, latest?.At, Due(entry, latest),
                entry.LastSentAt, entry.Runner != null);
        });
    }

    /// <summary>Suppress this attempt until another user turn, retaining the chat's opt-in.</summary>
    public bool Cancel(string agentId, string chatId)
    {
        ValidateScope(agentId, chatId);
        return Access(entries =>
        {
            var entry = Find(entries, agentId, chatId);
            if (entry == null || entry.Runner == null && entry.Pending == null && entry.RetryAt == null) return false;
            entries[chatId] = Complete(entry);
            Lease.Stop(entry.Runner);
            return true;
        });
    }

    /// <summary>Remove one chat, an agent's subscriptions, or all subscriptions from this profile.</summary>
    public int Clear(string? agentId = null, string? chatId = null)
    {
        if (agentId != null) ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        if (chatId != null) ValidateScope(agentId!, chatId);
        return Access(entries =>
        {
            var remove = entries.Where(pair => (agentId == null || pair.Value.Agent == agentId) &&
                (chatId == null || pair.Key == chatId)).ToArray();
            foreach (var (id, entry) in remove)
            {
                entries.Remove(id);
                Lease.Stop(entry.Runner);
            }
            return remove.Length;
        });
    }

    public async Task<int> TickAsync(string? agentId = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (agentId != null) ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var selected = Access(entries => entries.Where(pair => agentId == null || pair.Value.Agent == agentId)
            .Select(pair => (pair.Value.Agent, ChatId: pair.Key)).ToArray());
        var count = 0;
        List<Exception>? failures = null;
        foreach (var item in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await CheckAsync(item.Agent, item.ChatId, cancellationToken).ConfigureAwait(false)) count++;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                (failures ??= []).Add(ex);
            }
        }
        if (failures is [var error]) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        if (failures != null) throw new AggregateException("Some proactive checks failed.", failures);
        return count;
    }

    private static void ValidateScope(string agentId, string chatId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(chatId);
    }

    private static ProactiveStatus Disabled(string agent, string chat) =>
        new(agent, chat, false, 30, null, null, null, false);

    private ChatSpec? Local(string agent, string chatId) =>
        _store.GetChat(chatId) is { Archived: false, Channel: "console", UserId: "local", Source: "chat" } chat &&
        chat.AgentId == agent ? chat : null;

    private bool Busy(string chatId) => _store.Runs(chatId)
        .Any(run => run.State is RunState.Running or RunState.WaitingForApproval);

    private static DateTimeOffset? Due(Subscription entry, Marker? latest)
    {
        if (latest == null || latest.Seq <= entry.Handled || latest.Suppressed) return null;
        var start = latest.At > entry.EnabledAt ? latest.At : entry.EnabledAt;
        if (start > DateTimeOffset.MaxValue.AddMinutes(-entry.Minutes)) return null;
        var due = start.AddMinutes(entry.Minutes);
        return latest.Seq == entry.Attempt && entry.RetryAt > due ? entry.RetryAt : due;
    }
}
