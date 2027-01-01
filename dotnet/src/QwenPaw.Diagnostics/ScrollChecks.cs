using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Scroll;

namespace QwenPaw.Diagnostics;

internal sealed partial class Inspection
{
    private void CheckScroll(string root, PawHost? host, Snapshot db, AgentProfile agent, ChatSpec? chat)
    {
        Check("scroll.options", "Scroll", "The context thresholds, page sizes or summary timeout are invalid.",
            "Review Scroll settings and keep the reserve below the trigger.", () =>
            {
                var options = JsonSerializer.Deserialize<ScrollOptions>(db.Setting("scroll-options:" + agent.Id) ?? "{}")
                    ?? throw new InvalidDataException();
                options.Validate();
                if (!options.Enabled)
                {
                    Skip("scroll.options", "Scroll", "Scroll is disabled for this agent.");
                    return;
                }
                if (!agent.ToolsEnabled || agent.DisabledTools?.Contains(RecallHistory.Definition.Name) == true)
                {
                    Warn("scroll.options", "Scroll", "Scroll is enabled but history recall is unavailable.",
                        "Enable agent tools and recall_history to use Scroll.");
                    return;
                }
                Pass("scroll.options", "Scroll", "Context thresholds and recall limits are valid.");
                if (options.AllowCrossAgentRecall)
                    Warn("scroll.scope", "Scroll", "Cross-agent history recall is enabled.",
                        "Turn it off if local owner conversations should stay separate.");
                if (options.GenerateSummaries && options.SummaryProviderId is { } summary &&
                    summary != (chat?.ProviderId ?? agent.ProviderId))
                    CheckProvider(root, host, db, agent.Id, summary, "scroll.provider", "Summary model");
                if (chat == null) return;

                Check("scroll.history", "Scroll", "The saved context index could not be decoded.",
                    "Back up the profile before rebuilding the context.", () =>
                    {
                        if (db.Setting("scroll:" + chat.Id) is not { } json)
                        {
                            Skip("scroll.history", "Scroll", "This chat has no saved context index.");
                            return;
                        }
                        var state = JsonSerializer.Deserialize<ScrollState>(json);
                        if (!ValidState(db, chat.Id, state))
                            Warn("scroll.history", "Scroll", "The saved context no longer matches this chat’s history.",
                                "Back up the profile and rebuild the context from chat history.");
                        else
                            Pass("scroll.history", "Scroll", "Saved context and history boundaries agree.");
                    });
            });
    }

    private static bool ValidState(Snapshot db, string chat, ScrollState? state)
    {
        if (state?.Index == null || !state.Index.Covers(state.Through) ||
            state.Folded == null || state.FoldedReasoning == null || state.DecisionLimits == null ||
            state.DecisionLimits.Any(p => p.Key <= state.Through || p.Value is < 0 or > 16000) ||
            state.Margin < 0 || state.Margin > state.ContextSize || state.ContextSize > 32_000_000 ||
            state.EvictedRows < 0 || state.InputTokens < 0 || state.AcknowledgedThrough < 0)
            return false;
        if (state.Through > 0 && (!db.HasMessage(chat, state.Through) || !db.HasRequestAfter(chat, state.Through)))
            return false;
        if (state.AcknowledgedThrough > 0 && !db.HasMessage(chat, state.AcknowledgedThrough))
            return false;
        if (state.Summary is { } summary && (summary.Lo <= 0 || summary.Hi < summary.Lo ||
            summary.Hi > state.Through || !db.HasMessage(chat, summary.Lo) || !db.HasMessage(chat, summary.Hi) ||
            ContinuationSummary.CheckStructure(summary.Markdown, QwenTokenCounter.Instance) != null))
            return false;
        return true;
    }
}
