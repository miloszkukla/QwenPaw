using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Scroll;

namespace QwenPaw.ManagementApi;

public sealed partial class DesktopApi
{
    private static readonly Regex Credentials = new(
        """-----BEGIN [A-Z ]*PRIVATE KEY-----|(?:\b|_)(?:api[_-]?key|client[_-]?secret|secret[_-]?access[_-]?key|password|token|secret)["']?\s*[:=]\s*["']?[^\s"']+|""" +
        """\bBearer\s+[A-Za-z0-9._-]+|\b(?:sk-|gh[psuor]_|github_pat_|xox[baprs]-)[A-Za-z0-9_-]{12,}|\bhttps?://[^/\s]+@""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static bool Protected(string value) => Credentials.IsMatch(value);
    private static string Display(string value) => Protected(value) ? "[private]" : value;

    private void Settings(RouteGroupBuilder group)
    {
        Map(group, "GET", "/config/scroll", call => ScrollOptions.Load(_host.Store, call.AgentId));
        Map(group, "PUT", "/config/scroll", SaveScroll);
        Map(group, "PATCH", "/config/scroll", SaveScroll);

        const string proactive = "/chats/{chatId}/proactive";
        Map(group, "GET", proactive, call => _host.Proactive.Status(call.AgentId, Chat(call, call.Route("chatId")).Id));
        Map(group, "PUT", proactive, call =>
        {
            var chat = Chat(call, call.Route("chatId"));
            call.Body.Only("enabled", "idle_minutes", "confirm");
            var enabled = call.Body.Flag("enabled") ?? throw new Rejected(400, "Specify enabled.");
            if (enabled) call.Confirm();
            return _host.Proactive.Configure(call.AgentId, chat.Id, enabled, call.Body.Number("idle_minutes") ?? 30);
        });
        Map(group, "POST", proactive + "/cancel", call =>
        {
            call.Body.Only("confirm");
            var chat = Chat(call, call.Route("chatId"));
            call.Confirm();
            return new { cancelled = _host.Proactive.Cancel(call.AgentId, chat.Id) };
        });
        Advisor(group);
    }

    private object SaveScroll(Call call)
    {
        var body = call.Body;
        body.Only("enabled", "trigger_ratio", "reserve_ratio", "generate_summaries", "summary_timeout_seconds",
            "tool_preview_bytes", "recall_page_bytes", "allow_cross_agent_recall", "summary_provider_id", "enable_history_queries",
            "history_retention_days", "prune_tool_results");
        if (body.Flag("enable_history_queries") == true)
            throw new Rejected(403, "History analysis cannot be granted by this endpoint.");
        if (body.Flag("allow_cross_agent_recall") == true)
            throw new Rejected(403, "Cross-agent recall cannot be granted by this endpoint.");
        var current = ScrollOptions.Load(_host.Store, call.AgentId);
        var provider = body.Has("summary_provider_id") ? body.Text("summary_provider_id", 128) : current.SummaryProviderId;
        if (provider != null) _host.Provider(provider);
        var updated = current with
        {
            Enabled = body.Flag("enabled") ?? current.Enabled,
            TriggerRatio = body.Real("trigger_ratio") ?? current.TriggerRatio,
            ReserveRatio = body.Real("reserve_ratio") ?? current.ReserveRatio,
            GenerateSummaries = body.Flag("generate_summaries") ?? current.GenerateSummaries,
            SummaryTimeoutSeconds = body.Real("summary_timeout_seconds") ?? current.SummaryTimeoutSeconds,
            ToolPreviewBytes = body.Number("tool_preview_bytes") ?? current.ToolPreviewBytes,
            PruneToolResults = body.Flag("prune_tool_results") ?? current.PruneToolResults,
            RecallPageBytes = body.Number("recall_page_bytes") ?? current.RecallPageBytes,
            HistoryRetentionDays = body.Number("history_retention_days") ?? current.HistoryRetentionDays,
            AllowCrossAgentRecall = body.Flag("allow_cross_agent_recall") ?? current.AllowCrossAgentRecall,
            EnableHistoryQueries = body.Flag("enable_history_queries") ?? current.EnableHistoryQueries,
            SummaryProviderId = provider
        };
        updated.Validate();
        if (current.HistoryRetentionDays > 0 &&
            (updated.HistoryRetentionDays == 0 || updated.HistoryRetentionDays > current.HistoryRetentionDays))
            throw new Rejected(403, "Extend the Scroll recall period in the desktop app or CLI.");
        updated.Save(_host.Store, call.AgentId);
        return updated;
    }
}
