using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    /// <summary>Change only the active conversation/provider/model choice. Null restores its profile default.</summary>
    public ChatSpec SetChatReasoning(ChatSpec expected, ProviderProfile provider, string? effort) => Write(db =>
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(provider);
        var chat = CurrentChat(db, expected);
        RequireIdle(db, chat.Id);
        var console = chat.Channel == "console" && (chat.Source == "chat" || chat.ImportedDialogue);
        if (chat.Archived || !console && chat is not { Channel: "acp", Source: "acp" })
            throw new InvalidOperationException("Choose an active console or ACP conversation to change reasoning.");

        string? selected = chat.ProviderId ?? ById<AgentProfile>(db, "agents", chat.AgentId)?.ProviderId;
        if (chat.ProviderId != expected.ProviderId || selected != provider.Id ||
            ById<ProviderProfile>(db, "providers", provider.Id) is not { } current ||
            current.Kind != provider.Kind || current.Model != provider.Model || current.BaseUrl != provider.BaseUrl)
            throw new InvalidOperationException("The selected model changed. Reload the conversation first.");
        if (effort != null && !ChatReasoning.Options(current).Contains(effort, StringComparer.Ordinal))
            throw new ArgumentException("Choose a supported reasoning effort for this model.", nameof(effort));

        var entries = chat.ReasoningPreferences?.ToList() ?? [];
        var previous = entries.FirstOrDefault(p => p.Matches(current));
        if (previous?.Effort == effort) return chat;
        if (previous != expected.ReasoningPreferences?.FirstOrDefault(p => p.Matches(current)))
            throw new InvalidOperationException("The reasoning preference changed. Reload the conversation first.");
        if (previous != null) entries.Remove(previous);
        if (effort != null)
        {
            if (entries.Count == ChatReasoning.MaxPreferences) entries.RemoveAt(0);
            entries.Add(new(current.Id, current.Model, current.Kind, effort));
        }

        // Patch just this property. Preserve timestamps, the model pin and unrelated chat metadata.
        var update = chat with { ReasoningPreferences = [.. entries] };
        if (update.ReasoningPreferences is { } preferences)
            db.Execute("UPDATE chats SET payload = json_set(payload, '$.ReasoningPreferences', json($2)) WHERE id = $1",
                chat.Id, JsonSerializer.Serialize(preferences, Json));
        else
            db.Execute("UPDATE chats SET payload = json_remove(payload, '$.ReasoningPreferences') WHERE id = $1", chat.Id);
        return update;
    });
}
