using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Runtime;

/// <summary>Host-owned account boundary. A null ChatId means the current agent, never the entire profile.</summary>
public sealed record TokenUsageQuery(string AgentId, string? ChatId, DateOnly From, DateOnly To,
    string? ProviderId, string? ModelName, TimeZoneInfo TimeZone);

public sealed record TokenUsagePoint(DateOnly Date, string ProviderId, string ModelName,
    long InputTokens, long OutputTokens, long CachedTokens);

/// <summary>Distinct run count and non-overlapping daily token subtotals across purposes.</summary>
public sealed record TokenUsageReport(long Runs, IReadOnlyList<TokenUsagePoint> Points);

public sealed partial class PawRuntime
{
    public Func<TokenUsageQuery, CancellationToken, Task<TokenUsageReport>>? QueryTokenUsage { get; init; }
    public Func<TimeZoneInfo>? UsageTimeZone { get; init; }
    public TimeProvider UsageClock { get; init; } = TimeProvider.System;

    private const int UsagePointLimit = 65536;
    private const int UsageProviderLimit = 128;
    private const int UsageModelLimit = 256;
    private const string UsageName = "get_token_usage";
    private const string UsageDescription = "Use {} for this chat's all-time input and output tokens.";
    private static readonly ToolDefinition BasicUsageTool = new(UsageName, UsageDescription,
        """{"type":"object","properties":{},"additionalProperties":false}""");

    private static ToolDefinition UsageDefinition(bool agentScope) => new(UsageName,
        UsageDescription + " With filters, show totals by model and recent date for 1–365 calendar days including today. " +
        "Defaults to 30 days in this chat. Provider and model filters match exactly." +
        (agentScope ? " Request scope=agent only for usage across the current agent's chats." : ""),
        JsonSerializer.Serialize(new
        {
            type = "object",
            properties = new
            {
                days = new { type = "integer", minimum = 1, maximum = 365 },
                provider_id = new { type = "string", minLength = 1, maxLength = UsageProviderLimit },
                model_name = new { type = "string", minLength = 1, maxLength = UsageModelLimit },
                scope = new { type = "string", @enum = agentScope ? new[] { "chat", "agent" } : ["chat"] }
            },
            additionalProperties = false
        }));

    private ToolBinding BindTokenUsage(ChatSpec chat, AgentProfile agent, RunOptions options)
    {
        bool owner = chat is { Channel: "console", Source: "chat", UserId: "local", Archived: false }
            && chat.AgentId == agent.Id && agent.ToolsEnabled && options.Interactive && options.EnableTools
            && options.IncludeWorkspace && options.IncludeWorkspaceContext && options.AllowDelegation
            && options.AllowedTools == null && !options.SelectedToolsOnly && !options.DirectSkillOnly
            && options.OnlyShellCommand == null && options.MaxToolCalls == null;
        bool agentScope = owner && QueryTokenUsage != null;
        return new(owner ? UsageDefinition(agentScope) : BasicUsageTool, async (call, token) =>
        {
            ChatMessage Reply(string text, bool error = false) =>
                new(Role.Tool, text, ToolCallId: call.Id, ToolName: call.Name, IsError: error);

            token.ThrowIfCancellationRequested();
            var filter = ParseUsageFilter(call.Arguments, owner, agentScope);
            if (filter == null)
                return Reply(owner ? "Use only the listed usage filters, a permitted scope and 1–365 whole days."
                    : "Only {} is available for this conversation.", true);
            try
            {
                if (filter.Empty)
                {
                    long input = 0, output = 0;
                    foreach (var run in _store.Runs(chat.Id))
                    {
                        token.ThrowIfCancellationRequested();
                        input = checked(input + (run.Usage?.InputTokens ?? 0));
                        output = checked(output + (run.Usage?.OutputTokens ?? 0));
                    }
                    return Reply(JsonSerializer.Serialize(new { input, output }));
                }

                var zone = UsageTimeZone?.Invoke() ?? TimeZoneInfo.Utc;
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(UsageClock.GetUtcNow(), zone).DateTime);
                var query = new TokenUsageQuery(chat.AgentId, filter.Agent ? null : chat.Id, today.AddDays(1 - filter.Days),
                    today, filter.Provider, filter.Model, zone);
                var report = QueryTokenUsage != null
                    ? await QueryTokenUsage(query, token).ConfigureAwait(false)
                    : ChatUsage(query, token);
                token.ThrowIfCancellationRequested();
                return Reply(FormatUsage(query, report, token));
            }
            catch (Exception)
            {
                // Storage and callback exceptions can contain local paths or account information.
                token.ThrowIfCancellationRequested();
                return Reply("Usage is unavailable for this request. Try a shorter range or a specific provider and model.", true);
            }
        });
    }

    private sealed record UsageArguments(bool Empty, int Days, string? Provider, string? Model, bool Agent);

    private static bool UsageLabel(string? value, int limit) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= limit && value.Trim() == value && !value.Any(char.IsControl);

    private static UsageArguments? ParseUsageFilter(string arguments, bool owner, bool agentScope)
    {
        if (arguments == null || arguments.Length > 4096) return null;
        try
        {
            using var json = JsonDocument.Parse(arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            int days = 30;
            string? provider = null, model = null;
            bool empty = true, agent = false;
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (!owner) return null;
                empty = false;
                var field = property.Value;
                string? value = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
                switch (property.Name)
                {
                    case "days" when field.ValueKind == JsonValueKind.Number &&
                        field.TryGetInt32(out days) && days is >= 1 and <= 365:
                        break;
                    case "provider_id" when UsageLabel(value, UsageProviderLimit):
                        provider = value;
                        break;
                    case "model_name" when UsageLabel(value, UsageModelLimit):
                        model = value;
                        break;
                    case "scope" when value == "chat" || agentScope && value == "agent":
                        agent = value == "agent";
                        break;
                    default:
                        return null;
                }
            }
            return new(empty, days, provider, model, agent);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    // Standalone runtimes have only IPawStore. Keep that path strictly bound to this chat.
    private TokenUsageReport ChatUsage(TokenUsageQuery query, CancellationToken token)
    {
        if (query.ChatId == null) throw new InvalidOperationException();
        var rows = new List<TokenUsagePoint>();
        long runs = 0;
        foreach (var run in _store.Runs(query.ChatId))
        {
            token.ThrowIfCancellationRequested();
            int before = rows.Count;
            if (run.UsageSlices is { Length: > 0 } slices)
            {
                foreach (var slice in slices)
                    Add(slice.RecordedAt ?? run.StartedAt, slice.ProviderId, slice.Model, slice.Usage);
            }
            else Add(run.StartedAt, run.ProviderId, run.Model, run.Usage ?? new());
            if (rows.Count != before) runs++;
        }
        return new(runs, rows);

        void Add(DateTimeOffset recorded, string provider, string model, TokenUsage usage)
        {
            token.ThrowIfCancellationRequested();
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(recorded, query.TimeZone).DateTime);
            if (!MatchesUsage(query, date, provider, model)) return;
            if (rows.Count >= UsagePointLimit) throw new InvalidDataException();
            rows.Add(new(date, provider, model, usage.InputTokens, usage.OutputTokens, usage.CachedTokens));
        }
    }
}
