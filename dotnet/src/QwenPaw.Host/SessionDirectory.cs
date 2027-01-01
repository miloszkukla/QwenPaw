using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Host;

public enum SessionDeleteStatus { Deleted, Changed, Busy, Missing, WrongAgent, Failed, Cancelled }

public sealed record SessionDeleteResult(string ChatId, SessionDeleteStatus Status, string Message)
{
    public bool Deleted => Status == SessionDeleteStatus.Deleted;
    public bool CleanupIncomplete { get; init; }
}

public sealed partial class PawHost
{
    private static void CheckSessionOwner(string agentId, SessionSnapshot reviewed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(reviewed);
        ArgumentNullException.ThrowIfNull(reviewed.Chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewed.Chat.Id);
        if (reviewed.Chat.AgentId != agentId) throw new SessionConflictException(SessionConflict.WrongAgent);
    }

    private IDisposable SessionWorkspace(string agentId)
    {
        try { return WorkspaceLease.Acquire(Root, agentId); }
        catch (InvalidOperationException) { throw new SessionConflictException(SessionConflict.Busy); }
    }

    private void CheckSessionTools(ChatSpec chat)
    {
        if (Inbox.HasToolTask(chat, runningOnly: true)) throw new SessionConflictException(SessionConflict.Busy);
    }

    public ChatSpec RenameSession(string agentId, SessionSnapshot reviewed, string name)
    {
        CheckSessionOwner(agentId, reviewed);
        using var lease = Runtime.ReserveIdle(reviewed.Chat.Id);
        using var workspace = SessionWorkspace(agentId);
        CheckSessionTools(reviewed.Chat);
        return Store.RenameSession(agentId, reviewed, name);
    }

    public async Task<ChatSpec> SetSessionArchivedAsync(string agentId, SessionSnapshot reviewed, bool archived)
    {
        CheckSessionOwner(agentId, reviewed);
        using var lease = Runtime.ReserveIdle(reviewed.Chat.Id);
        using var workspace = SessionWorkspace(agentId);
        var chat = await Store.VerifySessionAsync(agentId, reviewed).ConfigureAwait(false);
        CheckSessionTools(chat);
        if (archived && !chat.Archived)
        {
            await CloseExternalSessionsAsync(chat).ConfigureAwait(false);
            CheckSessionTools(chat);
        }
        return Store.SetSessionArchived(agentId, reviewed, archived);
    }

    // The original single-delete operation still stops on any error before removing its database row.
    // A reviewed delete has already committed. Continue independent cleanup and report any failure.
    private async Task<bool> CleanupConversationAsync(ChatSpec chat, ReceivedFile[]? received)
    {
        bool incomplete = false;
        async Task CloseAsync(Func<Task> action)
        {
            try { await action().ConfigureAwait(false); }
            catch (Exception ex) when (received != null && ex is not OutOfMemoryException) { incomplete = true; }
        }

        void Clear(Action action)
        {
            try { action(); }
            catch (Exception ex) when (received != null && ex is not OutOfMemoryException) { incomplete = true; }
        }

        await CloseAsync(() => Browser.CloseAsync(chat.AgentId, chat.Id)).ConfigureAwait(false);
        await CloseAsync(() => CloseExternalSessionsAsync(chat)).ConfigureAwait(false);
        Clear(() => Proactive.Clear(chat.AgentId, chat.Id));
        Clear(() => ForgetAdvisor(chat));
        if (received == null) DeleteReceived(chat.Id);
        else Clear(() => DeleteReceived(chat.Id, received));
        return incomplete;
    }

    /// <summary>Delete only explicit, unique reviewed rows. Finish each started cleanup before processing cancellation.</summary>
    public async Task<IReadOnlyList<SessionDeleteResult>> DeleteSessionsAsync(string agentId,
        IReadOnlyList<SessionSnapshot> reviewed, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(reviewed);
        cancellationToken.ThrowIfCancellationRequested();
        var rows = reviewed.Take(101).ToArray();
        if (rows.Length is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(reviewed), "Select between 1 and 100 conversations.");
        if (rows.Any(row => string.IsNullOrWhiteSpace(row?.Chat?.Id)) ||
            rows.DistinctBy(row => row.Chat.Id, StringComparer.Ordinal).Count() != rows.Length)
            throw new ArgumentException("Select each conversation exactly once.", nameof(reviewed));

        var results = new List<SessionDeleteResult>(rows.Length);
        foreach (var row in rows)
        {
            string id = row.Chat.Id;
            if (cancellationToken.IsCancellationRequested)
            {
                results.Add(new(id, SessionDeleteStatus.Cancelled, "Cancelled before deletion."));
                continue;
            }

            try
            {
                CheckSessionOwner(agentId, row);
                bool incomplete = await DeleteConversationAsync(id, agentId, row).ConfigureAwait(false);
                results.Add(new(id, SessionDeleteStatus.Deleted, incomplete
                    ? "The conversation was deleted. Some local cleanup could not be completed." : "Deleted.")
                {
                    CleanupIncomplete = incomplete
                });
            }
            catch (SessionConflictException ex)
            {
                var status = ex.Reason switch
                {
                    SessionConflict.Missing => SessionDeleteStatus.Missing,
                    SessionConflict.Busy => SessionDeleteStatus.Busy,
                    SessionConflict.WrongAgent => SessionDeleteStatus.WrongAgent,
                    _ => SessionDeleteStatus.Changed
                };
                results.Add(new(id, status, ex.Message));
            }
            catch (ChatBusyException)
            {
                results.Add(new(id, SessionDeleteStatus.Busy, "This conversation is busy. Try again when it is idle."));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                results.Add(new(id, SessionDeleteStatus.Failed, "Could not finish deletion. Check the profile and reload."));
            }
        }
        return results.AsReadOnly();
    }
}
