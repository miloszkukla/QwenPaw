using QwenPaw.Channels;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Scheduling;
using QwenPaw.Scroll;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    private sealed record Destination(ITextChannel Channel, ChannelTarget Target, string ChatId);
    private readonly Dictionary<string, Destination> _destinations = [];

    internal void RememberDestination(string agentId, ITextChannel channel, ChannelTarget target, string chatId)
    {
        lock (_channelLock) _destinations[agentId] = new(channel, target, chatId);
    }

    private void ForgetDestination(string agentId, ITextChannel channel)
    {
        lock (_channelLock)
            if (_destinations.GetValueOrDefault(agentId)?.Channel == channel)
                _destinations.Remove(agentId);
    }

    private Destination? LastDestination(string agentId)
    {
        lock (_channelLock) return _destinations.GetValueOrDefault(agentId);
    }

    public JobInfo? Heartbeat(string agentId) =>
        Scheduler.ListJobs().SingleOrDefault(j => j.Job.Id == HeartbeatRule.JobId(agentId)
            && JobPlan.From(j.Job) is { Heartbeat: not null } plan && plan.AgentId == agentId);

    public ScheduledJob SaveHeartbeat(string agentId, HeartbeatRule rule, bool enabled)
    {
        Agent(agentId);
        var job = rule.Create(agentId, enabled, DateTimeOffset.UtcNow);
        if (Heartbeat(agentId) is { } old && old.Job.Schedule.RepeatEverySeconds == job.Schedule.RepeatEverySeconds
            && job.Schedule.RepeatEverySeconds != null)
            job = job with { Schedule = old.Job.Schedule };
        Scheduler.Upsert(job);
        return job;
    }

    private static bool HasChecklist(string markdown)
    {
        bool header = false, first = true;
        foreach (var raw in markdown.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (first && line.SequenceEqual("---")) { header = true; first = false; continue; }
            first = false;
            if (header)
            {
                if (line.SequenceEqual("---")) header = false;
                continue;
            }
            if (!line.IsEmpty && line[0] != '#' && !(line.StartsWith("<!--") && line.EndsWith("-->"))) return true;
        }
        return false;
    }

    private async Task ExecuteHeartbeatAsync(string agentId, HeartbeatRule rule, CancellationToken token)
    {
        if (!rule.Active(DateTimeOffset.UtcNow)) throw new SkipJobException("Outside active hours.");
        string prompt;
        try { prompt = await Workspace(agentId).ReadTextAsync("HEARTBEAT.md", token).ConfigureAwait(false); }
        catch (FileNotFoundException) { throw new SkipJobException("No HEARTBEAT.md file."); }
        if (!HasChecklist(prompt)) throw new SkipJobException("The heartbeat checklist is empty.");

        // External delivery is limited to a successful conversation on a still-connected
        // channel. Never reuse a local check's workspace context in a channel response.
        var external = rule.Target == HeartbeatTarget.Last;
        var destination = external ? LastDestination(agentId) : null;
        var session = external ? "heartbeat:last:" + (destination?.ChatId ?? "local") : "heartbeat:main";
        var chat = Store.FindChat(agentId, session, "local", "console");
        if (chat == null)
        {
            chat = ChatSpec.Create(agentId, "Heartbeat", session, source: "heartbeat") with { GroupId = "heartbeat" };
            Store.SaveChat(chat);
        }
        var run = Runtime.Start(chat.Id, prompt, options: new(false, false, !external, !external));
        using var cancel = token.Register(() => Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
        var info = await run.Completion.ConfigureAwait(false);
        var messages = Store.Messages(chat.Id, info.Id, limit: 1001).Select(m => m.Message).ToArray();
        var reply = messages.LastOrDefault(m => m.Role == Role.Assistant && !m.IsPartial);
        var text = reply == null ? "" : EvictionIndex.VisibleText(reply).Trim();
        if (rule.Target == HeartbeatTarget.Inbox)
        {
            var success = info.State == RunState.Completed;
            var status = success ? "success" : token.IsCancellationRequested ? "timeout" : "error";
            Inbox.SaveTrace(agentId, info.Id, messages, status, info.Error);
            Inbox.Publish(new InboxMessage(agentId, "heartbeat", HeartbeatRule.JobId(agentId),
                success ? "heartbeat_result" : "heartbeat_" + status, status,
                success ? "Heartbeat result" : "Heartbeat " + status,
                info.Error ?? (text == "" ? "Heartbeat task finished successfully." : TextBounds.Clip(text, 1024)),
                success ? "info" : "error", info.Id, chat.SessionId));
        }
        token.ThrowIfCancellationRequested();
        if (info.State != RunState.Completed)
            throw new InvalidOperationException(info.Error ?? $"Heartbeat ended with {info.State}.");
        if (destination != null && text is not ("" or "HEARTBEAT_OK"))
        {
            if (LastDestination(agentId) != destination)
                throw new InvalidOperationException("The last channel changed during this heartbeat. The reply stayed local.");
            await destination.Channel.SendAsync(destination.Target, text, token).ConfigureAwait(false);
        }
    }
}
