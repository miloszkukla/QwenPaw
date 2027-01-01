using System.Text.Json;
using QwenPaw.Scroll;

namespace QwenPaw.Portability;

public static partial class UpstreamMigration
{
    // Match build_fallback_agent_profile_config. A complete agent.json replaces root runtime
    // defaults, even when it omits some fields. Read settings only from the captured copies.
    private static Dictionary<string, MigrationScroll> ReadScrollSettings(string scratch, SourcePlan source,
        Dictionary<string, HistorySource> histories, List<string> warnings, CancellationToken token)
    {
        var settings = new Dictionary<string, MigrationScroll>(StringComparer.Ordinal);
        VisitScrollProfiles(scratch, source, token, (agent, config, profile) =>
        {
            var selected = histories[agent.Id];
            if (HistoryPath(agent, config, profile) != selected.Request)
                throw new IOException($"The history selection for agent {agent.Id} changed during review. Preview again.");
            selected.Describe(agent.Id, warnings);
            if (profile.ValueKind == JsonValueKind.Undefined) return;
            var reader = new ScrollReader(agent.Id, config, warnings);
            if (reader.Read(profile) is { } scroll)
                settings.Add(agent.Id, scroll);
        });
        if (settings.Count > 0)
            warnings.Add("Scroll uses the local model. Separate providers, scripts, SQL and cross-agent recall stay off.");
        return settings;
    }

    private static void VisitScrollProfiles(string root, SourcePlan source, CancellationToken token,
        Action<SourceAgent, string, JsonElement> visit)
    {
        var configPath = Path.Combine(root, "config.json");
        using var config = File.Exists(configPath) ? Document(configPath) : null;
        var defaults = config != null && config.RootElement.TryGetProperty("agents", out var agents)
            ? agents : default;
        foreach (var agent in source.Agents)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(root, agent.Relative, "agent.json");
            using var metadata = File.Exists(path) ? Document(path) : null;
            visit(agent, metadata == null ? "config.json" : "agent.json", metadata?.RootElement ?? defaults);
        }
    }

    private static ScrollOptions NativeScroll(MigrationScroll value) => new(
        Enabled: value.Enabled, TriggerRatio: value.TriggerRatio, ReserveRatio: value.ReserveRatio,
        GenerateSummaries: value.GenerateSummaries, SummaryTimeoutSeconds: value.SummaryTimeoutSeconds,
        ToolPreviewBytes: value.ToolPreviewBytes, AllowCrossAgentRecall: false, SummaryProviderId: null,
        EnableHistoryQueries: false, HistoryRetentionDays: value.HistoryRetentionDays, PruneToolResults: value.PruneToolResults);

    private sealed class ScrollReader(string agent, string source, List<string> warnings)
    {
        internal MigrationScroll? Read(JsonElement profile)
        {
            if (profile.ValueKind != JsonValueKind.Object)
                throw Invalid(source, "an object");
            var running = Section(profile, "running");
            var light = Section(running, "light_context_config");
            if (light.ValueKind == JsonValueKind.Undefined) return null;
            var compact = Section(light, "context_compact_config");
            var scroll = Section(light, "scroll_config");
            var pruning = Section(light, "tool_result_pruning_config");

            var strategy = light.TryGetProperty("strategy", out _) ? Field(light, "strategy") : "scroll";
            if (strategy is not ("scroll" or "native"))
                throw Invalid("strategy", "scroll or native");
            var enabled = strategy == "scroll";
            if (source == "agent.json" && profile.TryGetProperty("backend", out _) && Field(profile, "backend") != "qwenpaw")
            {
                enabled = false;
                warnings.Add($"Agent {agent} keeps Scroll off because its original backend was external.");
            }

            var trigger = Number(compact, "compact_threshold_ratio", .8, .1, .9);
            var reserve = Number(compact, "reserve_threshold_ratio", .1, 0, .3, positive: true);
            // The upstream builder keeps reserve strictly below trigger, even for equal ratios.
            if (reserve > trigger - .000001)
            {
                reserve = trigger - .000001;
                warnings.Add($"Agent {agent} has overlapping Scroll thresholds. The preview uses the upstream reserve limit.");
            }
            var automatic = Flag(compact, "enabled", true);
            if (enabled && !automatic)
                warnings.Add($"Agent {agent} disables native compression. Its separate Scroll strategy stays on.");

            // Current Scroll generates summaries with the active model. Respect an explicit
            // opt-out in extended profiles, without bringing over a different model or provider.
            var summaries = Flag(scroll, "generate_summaries", true);
            var timeout = Number(scroll, "summary_timeout_seconds", 300, 0, 3600, positive: true);
            var days = Integer(scroll, "history_retention_days", enabled ? 30 : 0, 0, 36500);
            var preview = Integer(pruning, "pruning_recent_msg_max_bytes", 50000, 1000, 4_000_000);
            var prune = Flag(pruning, "enabled", true);
            if (!prune)
                warnings.Add($"Agent {agent} disabled tool pruning. Long tool results can fill the active context.");
            if (!enabled && days != 0)
                warnings.Add($"Agent {agent} has Scroll off. Its explicit retention window still limits manual recall.");
            if (Has(scroll, "tool_output_token_cap"))
                warnings.Add($"Agent {agent} uses the deprecated tool_output_token_cap. Only preview byte limits carry over.");
            if (Flag(scroll, "allow_unsandboxed", false))
                warnings.Add($"Agent {agent} requested unsandboxed Python recall. Script execution stays off.");
            if (Flag(scroll, "offload_dialog", false))
                warnings.Add($"Agent {agent} requested legacy dialog archives. No additional files will be written.");

            return new MigrationScroll(source, enabled, trigger, reserve, enabled && summaries, timeout, days, preview, prune);
        }

        private JsonElement Section(JsonElement record, string name)
        {
            if (!Has(record, name)) return default;
            var section = record.GetProperty(name);
            return section.ValueKind == JsonValueKind.Object ? section : throw Invalid(name, "an object");
        }

        private static bool Has(JsonElement section, string name) =>
            section.ValueKind == JsonValueKind.Object && section.TryGetProperty(name, out _);

        private bool Flag(JsonElement section, string name, bool fallback)
        {
            if (!Has(section, name)) return fallback;
            return section.GetProperty(name).ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw Invalid(name, "true or false")
            };
        }

        private int Integer(JsonElement section, string name, int fallback, int minimum, int maximum)
        {
            if (!Has(section, name)) return fallback;
            var field = section.GetProperty(name);
            if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt32(out var value) ||
                value < minimum || value > maximum)
                throw Invalid(name, $"a whole number from {minimum} to {maximum}");
            return value;
        }

        private double Number(JsonElement section, string name, double fallback, double minimum, double maximum,
            bool positive = false)
        {
            if (!Has(section, name)) return fallback;
            var field = section.GetProperty(name);
            if (field.ValueKind != JsonValueKind.Number || !field.TryGetDouble(out var value) ||
                !double.IsFinite(value) || value < minimum || value > maximum || positive && value <= 0)
                throw Invalid(name, positive ? $"a positive number up to {maximum}" : $"a number from {minimum} to {maximum}");
            return value;
        }

        private InvalidDataException Invalid(string name, string expected) =>
            new($"Agent {agent} has invalid Scroll settings in {source}. The field {name} requires {expected}.");
    }
}
