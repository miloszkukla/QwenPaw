using System.Text.Json;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Inbox;

public sealed partial class InboxStore
{
    public InboxMessage RequestApproval(ToolApproval approval, string sessionId) =>
        approval.LocalOnly ? throw new InvalidOperationException("Review this operation in the local project chat.") :
        Publish(new InboxMessage(approval.AgentId, "approval", approval.Id, "approval_pending", "pending",
            approval.Call.Name, approval.Warning == null ? approval.Call.Arguments :
                approval.Warning + "\n" + approval.Call.Arguments, RunId: approval.RunId, SessionId: sessionId,
            Payload: JsonSerializer.SerializeToElement(new
            {
                request_id = approval.Id,
                chat_id = approval.ChatId,
                run_id = approval.RunId,
                tool_name = approval.Call.Name,
                arguments = approval.Call.Arguments,
                warning = approval.Warning
            }), Decision: new Decision(approval.Id, ExpiresAt: approval.ExpiresAt)));

    private static InboxMessage? FindDecision(Database db, string agentId, string id) =>
        db.Query("SELECT data FROM inbox WHERE agent = $1 AND decision_id = $2",
            row => Decode<InboxMessage>(row.GetString(0)), agentId, id).SingleOrDefault();

    public IReadOnlyList<InboxMessage> Pending(string agentId) => Write(db =>
    {
        var requests = db.Query("""
            SELECT data FROM inbox WHERE agent = $1 AND decision_state = 'Pending' ORDER BY seq
            """, row => Decode<InboxMessage>(row.GetString(0)), agentId).ToArray();
        var now = Clock.GetUtcNow();
        foreach (var request in requests.Where(r => r.Decision!.ExpiresAt <= now))
            CloseDecision(db, request, DecisionState.Expired);
        return requests.Where(r => r.Decision!.ExpiresAt is null || r.Decision.ExpiresAt > now).ToArray();
    });

    /// <summary>Records the outcome of an externally handled action. Never executes the action.</summary>
    public bool ResolveDecision(string agentId, string decisionId, DecisionState outcome) =>
        ResolveDecision(agentId, decisionId, outcome, null);

    internal bool ResolveDecision(string agentId, string decisionId, DecisionState outcome, Func<bool>? deliver)
    {
        if (!Enum.IsDefined(outcome) || outcome == DecisionState.Pending)
            throw new ArgumentOutOfRangeException(nameof(outcome));
        return Write(db =>
        {
            var item = FindDecision(db, agentId, decisionId);
            if (item?.Decision is not { State: DecisionState.Pending } pending)
                return false;
            var state = pending.ExpiresAt <= Clock.GetUtcNow() ? DecisionState.Expired : outcome;
            // A fast tool may complete as soon as the live approval is delivered.
            // Serialize that decision with the terminal write that expires abandoned requests.
            if (state == outcome && deliver is not null && !deliver()) return false;
            return CloseDecision(db, item, state) && state == outcome;
        });
    }

    private static bool CloseDecision(Database db, InboxMessage message, DecisionState state)
    {
        var item = message with
        {
            Decision = message.Decision! with { State = state },
            Status = state.ToString().ToLowerInvariant(),
            Read = true
        };
        db.Execute("DELETE FROM notifications WHERE json_extract(data,'$.InboxEventId') = $1", item.Id);
        return db.Execute("UPDATE inbox SET data = $1 WHERE id = $2 AND decision_state = 'Pending'",
            Encode(item), item.Id) == 1;
    }

    private static void CloseDecisions(Database db, string agentId, string? runId)
    {
        if (runId is null) return;
        var requests = db.Query("""
            SELECT data FROM inbox WHERE agent = $1 AND run_id = $2 AND decision_state = 'Pending'
            """, row => Decode<InboxMessage>(row.GetString(0)), agentId, runId).ToArray();
        foreach (var item in requests)
            CloseDecision(db, item, DecisionState.Expired);
    }
}
