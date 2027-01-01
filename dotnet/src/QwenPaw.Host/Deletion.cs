using QwenPaw.Runtime;
using QwenPaw.Scheduling;
using QwenPaw.Storage;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    public Task DeleteConversationAsync(string chatId) => DeleteConversationAsync(chatId, null, null);

    private async Task<bool> DeleteConversationAsync(string chatId, string? agentId, SessionSnapshot? reviewed)
    {
        using var lease = Runtime.ReserveIdle(chatId);
        var chat = reviewed == null ? Chat(chatId) :
            await Store.VerifySessionAsync(agentId!, reviewed).ConfigureAwait(false);
        if (reviewed != null) CheckSessionTools(chat);
        else if (Inbox.HasToolTask(chat, runningOnly: true))
            throw new InvalidOperationException("Finish or cancel the background tool before deleting this chat.");
        using var workspace = reviewed == null ? WorkspaceLease.Acquire(Root, chat.AgentId) : SessionWorkspace(chat.AgentId);
        ReceivedFile[]? received = null;
        if (reviewed != null)
        {
            var raw = Store.Setting("delivery:" + chat.Id);
            received = DecodeFiles(raw);
            // Recheck the review and the captured delivery inventory in the deleting transaction.
            // No session resources may be removed if the selected conversation changed.
            Store.DeleteSession(agentId!, reviewed, raw);
        }
        bool incomplete = await CleanupConversationAsync(chat, received).ConfigureAwait(false);
        if (reviewed == null) Store.DeleteChat(chat.Id);
        lock (_channelLock)
            if (_destinations.GetValueOrDefault(chat.AgentId)?.ChatId == chat.Id)
                _destinations.Remove(chat.AgentId);
        return incomplete;
    }

    /// <summary>Remove conversations and grants. Leave workspace files, exports and paused schedules on disk.</summary>
    public async Task DeleteAgentAsync(string agentId)
    {
        var agent = Agent(agentId);
        if (agent.Id.Equals("default", StringComparison.OrdinalIgnoreCase) || Store.Agents().Count == 1)
            throw new InvalidOperationException("Keep the default agent and at least one profile.");
        using var workspace = WorkspaceLease.Acquire(Root, agentId, exclusive: true);
        lock (_channelLock)
            if (_listeners.Values.Any(item => item.AgentId == agentId))
                throw new InvalidOperationException("Disconnect this agent’s channels before deleting it.");
        JobInfo[] jobs = _scheduler.IsValueCreated || File.Exists(Path.Combine(Root, "jobs.json"))
            ? Scheduler.ListJobs().Where(j => JobPlan.From(j.Job).AgentId == agentId).ToArray() : [];
        if (jobs.Any(j => j.Running != null))
            throw new InvalidOperationException("Wait for this agent’s scheduled tasks to finish.");
        var chats = Store.Chats(agentId, includeArchived: true);
        var leases = new List<IDisposable>();
        try
        {
            // Chat-only runs do not hold workspace leases.
            foreach (var chat in chats) leases.Add(Runtime.ReserveIdle(chat.Id));
            foreach (var job in jobs.Where(j => j.Job.Enabled)) Scheduler.Pause(job.Job.Id);
            foreach (var key in _mcp.Keys.Where(key => key.Agent == agentId))
                await DisconnectAsync(agentId, key.Name).ConfigureAwait(false);
            await Browser.DisableAsync(agentId).ConfigureAwait(false);
            await DisconnectRunnersAsync(agentId).ConfigureAwait(false);
            foreach (var chat in chats) await DisconnectCloudAsync(chat.Id).ConfigureAwait(false);
            Proactive.Clear(agentId);
            Plugins.RevokeAllTrust(agentId);
            foreach (var chat in chats) ForgetAdvisor(chat);
            foreach (var chat in chats) DeleteReceived(chat.Id);
            AgentImport.AgentImporter.CoordinateAgentChange(agentId, () => Store.DeleteAgent(agentId));
            _files.TryRemove(agentId, out _);
            lock (_channelLock) _destinations.Remove(agentId);
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
    }
}
