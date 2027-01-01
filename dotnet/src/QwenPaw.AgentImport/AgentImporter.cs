using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.AgentImport;

/// <summary>Import into an existing, host-authorized agent. No provider, agent or runtime configuration is activated.</summary>
public sealed partial class AgentImporter(PawStore store)
{
    private readonly PawStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private sealed record Candidate(ImportAsset Asset, Conversation? Conversation = null, Draft? Draft = null);
    private sealed record Plan(ImportPreview Preview, Candidate[] Candidates, string Owner, string AgentDigest);

    public ImportPreview Preview(AgentSource source, string agentId, CancellationToken ct = default) =>
        Discover(source, agentId, ct, reviewing: true).Preview;

    private AgentProfile Agent(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return _store.Agents().SingleOrDefault(a => a.Id == id) ??
            throw new KeyNotFoundException("Choose an existing destination agent.");
    }

    private void RequireOwner(string agentId, string owner, string agentDigest)
    {
        if (_store.Setting("variable-scope:" + agentId) != owner || ImportScan.Digest(Agent(agentId)) != agentDigest)
            throw new InvalidOperationException("The destination agent changed. Review again before importing.");
    }

    private Plan Discover(AgentSource source, string agentId, CancellationToken ct, bool reviewing = false)
    {
        ct.ThrowIfCancellationRequested();
        var scan = new ImportScan(source, ct);
        var agent = Agent(agentId);
        string agentDigest = ImportScan.Digest(agent);
        string owner = _store.Setting("variable-scope:" + agentId) ?? (reviewing ?
            _store.VariableScope(agentId) : throw new InvalidOperationException("Review this agent before importing."));
        if (scan.Provider == ImportProvider.Codex) CodexReader.Read(scan);
        else QoderReader.Read(scan);
        ResourceReader.Read(scan);
        ct.ThrowIfCancellationRequested();

        string scope = scan.Scope(agentId);
        string Key(ImportKind kind, string id) => "ai-" + ImportScan.Digest(new
        {
            scope, kind, id, UserData = kind == ImportKind.Schedule ? scan.UserData?.Root : null
        });
        var result = new List<Candidate>();
        foreach (var chat in scan.Conversations)
        {
            ct.ThrowIfCancellationRequested();
            string key = Key(ImportKind.Conversation, chat.SourceId);
            bool exists = Existing(agentId, source.Provider, key);
            string sample = chat.Messages.FirstOrDefault(m => m.Role == Role.User)?.Text ?? chat.Messages[0].Text;
            var asset = new ImportAsset(key, ImportKind.Conversation, chat.SourceId, chat.Title,
                ImportScan.Short(sample, 256), exists, chat.Messages.Length, chat.OmittedTools, chat.Archived, chat.Updated);
            result.Add(new(asset, chat));
        }
        var drafts = ReadDrafts(owner).Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var draft in scan.Drafts)
        {
            string key = Key(draft.Kind, draft.SourceId);
            var asset = new ImportAsset(key, draft.Kind, draft.SourceId, draft.Name, ImportScan.Short(draft.Content, 256),
                drafts.Contains(key), Schedule: draft.Schedule, TimeZone: draft.TimeZone);
            result.Add(new(asset, Draft: draft));
        }
        string fingerprint = ImportScan.Digest(new { owner, Content = scan.Fingerprint(agent) });
        RequireOwner(agentId, owner, agentDigest);
        ct.ThrowIfCancellationRequested();
        return new(new(fingerprint, result.Select(r => r.Asset).ToArray(), [.. scan.Warnings]), [.. result], owner, agentDigest);
    }

    private static string Origin(ImportProvider provider) => provider == ImportProvider.Codex ? "import-codex" : "import-qoder";

    private bool Existing(string agentId, ImportProvider provider, string key)
    {
        if (_store.GetChat(key) is not { } found) return false;
        if (found.AgentId != agentId || found.StorageId != key || found.Channel != "console" ||
            found.SessionId != key || found.UserId != key || found.Source != Origin(provider) || found.ParentChatId != null)
            throw new InvalidDataException("A destination ID belongs to an unrelated conversation.");
        return true;
    }

    /// <summary>Revalidate the complete preview and publish only selected keys. Existing assets are never overwritten.</summary>
    public ImportReceipt Apply(AgentSource source, string agentId, string fingerprint,
        IReadOnlyList<string> selectedKeys, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        ArgumentNullException.ThrowIfNull(selectedKeys);
        if (selectedKeys.Count is 0 or > 1500) throw new ArgumentException("Select between 1 and 1500 items.");
        var selected = selectedKeys.ToHashSet(StringComparer.Ordinal);
        if (selected.Count != selectedKeys.Count) throw new ArgumentException("Duplicate selection.");
        var plan = Discover(source, agentId, ct);
        if (fingerprint != plan.Preview.Fingerprint)
            throw new InvalidOperationException("The source or destination changed. Review a new preview.");
        var items = plan.Candidates.Where(c => selected.Contains(c.Asset.Key)).ToArray();
        if (items.Length != selected.Count) throw new ArgumentException("Unknown import selection.");

        return Locked(agentId, ct, () =>
        {
            void ValidateOwner() => RequireOwner(agentId, plan.Owner, plan.AgentDigest);
            ValidateOwner();
            var drafts = ReadDrafts(plan.Owner).ToDictionary(d => d.Key, StringComparer.Ordinal);
            List<string> skipped = [], added = [];
            List<Candidate> chats = [];
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                string key = item.Asset.Key;
                if (item.Draft != null)
                {
                    if (drafts.TryAdd(key, new(key, source.Provider, item.Draft))) added.Add(key);
                    else skipped.Add(key);
                }
                else if (Existing(agentId, source.Provider, key)) skipped.Add(key);
                else chats.Add(item);
            }

            // Validate and serialize drafts before publishing any chats. The two native writes are retryable.
            string? json = added.Count == 0 ? null : EncodeDrafts(drafts.Values);
            int messages = WriteChats(source.Provider, agentId, chats, ValidateOwner, ct);
            ValidateOwner();
            if (json != null)
            {
                _store.SetSetting(DraftKey(plan.Owner), json);
                ValidateOwner();
            }
            return new ImportReceipt(chats.Select(c => c.Asset.Key).ToArray(), messages, [.. added], [.. skipped]);
        });
    }

    /// <summary>Use this same local lock when deleting or replacing an agent that can receive an import.</summary>
    public static void CoordinateAgentChange(string agentId, Action change, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(change);
        Locked(agentId, ct, () => { change(); return true; });
    }

    private static T Locked<T>(string agentId, CancellationToken ct, Func<T> body)
    {
        using var gate = new Mutex(false, "QwenPaw.AgentImport." + ImportScan.Digest(agentId), ProfileSynchronization.Scope);
        for (int i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { if (gate.WaitOne(100)) break; }
            catch (AbandonedMutexException) { break; }
            if (i >= 99) throw new TimeoutException("The destination agent is busy importing.");
        }
        try { ct.ThrowIfCancellationRequested(); return body(); }
        finally { gate.ReleaseMutex(); }
    }

    private static readonly JsonSerializerOptions DraftJson = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private static string DraftKey(string scope) => Guid.TryParseExact(scope, "N", out _) ?
        "agent-import:drafts:" + scope : throw new InvalidDataException("Invalid destination scope.");

    /// <summary>Return disabled review copies for the current agent incarnation.</summary>
    public SavedDraft[] Drafts(string agentId)
    {
        Agent(agentId);
        if (_store.Setting("variable-scope:" + agentId) is not { } owner) return [];
        var drafts = ReadDrafts(owner);
        if (_store.Setting("variable-scope:" + agentId) != owner)
            throw new InvalidOperationException("The destination agent changed.");
        return drafts;
    }

    private SavedDraft[] ReadDrafts(string owner)
    {
        if (_store.Setting(DraftKey(owner)) is not { } json) return [];
        if (json.Length > 32 << 20) throw new InvalidDataException("Draft review storage exceeds the limit.");
        var drafts = JsonSerializer.Deserialize<SavedDraft[]>(json, DraftJson);
        if (drafts == null || drafts.Length > 2000 ||
            drafts.Any(d => d == null || d.Key.Length != 67 || !d.Key.StartsWith("ai-", StringComparison.Ordinal) ||
                !Enum.IsDefined(d.Provider) || !ImportScan.Valid(d.Draft)) ||
            drafts.Select(d => d.Key).Distinct(StringComparer.Ordinal).Count() != drafts.Length)
            throw new InvalidDataException("Invalid imported draft records.");
        return drafts;
    }

    private static string EncodeDrafts(ICollection<SavedDraft> drafts)
    {
        if (drafts.Count > 2000) throw new InvalidOperationException("Review and remove old drafts first.");
        string json = JsonSerializer.Serialize(drafts, DraftJson);
        if (json.Length > 32 << 20) throw new InvalidOperationException("The draft review store is full.");
        return json;
    }

    /// <summary>Discard one reviewed draft. This has no effect on active settings or imported conversations.</summary>
    public bool DiscardDraft(string agentId, string key) => Locked(agentId, default, () =>
    {
        string agentDigest = ImportScan.Digest(Agent(agentId));
        if (_store.Setting("variable-scope:" + agentId) is not { } owner) return false;
        var drafts = ReadDrafts(owner);
        var kept = drafts.Where(d => d.Key != key).ToArray();
        if (drafts.Length == kept.Length) return false;
        RequireOwner(agentId, owner, agentDigest);
        _store.SetSetting(DraftKey(owner), kept.Length == 0 ? null : EncodeDrafts(kept));
        return true;
    });
}
