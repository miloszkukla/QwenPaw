using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.CloudPlans;

/// <summary>Chat-owned planning records. No plan transition grants permission to run or provision anything.</summary>
public sealed partial class CloudPlanService
{
    private const int MaxJournalBytes = 1024 * 1024;
    public const int MaxSnapshots = 24;
    private readonly PawStore _store;
    private readonly TimeProvider _clock;
    private readonly string? _draftPermission;

    public CloudPlanService(PawStore store, TimeProvider? clock = null, string? draftPermission = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? TimeProvider.System;
        _draftPermission = draftPermission;
    }

    private sealed record Journal(int Schema, string ChatId, string StorageId, string SessionId, string AgentId,
        DateTimeOffset CreatedAt, CloudPlan[] Snapshots);

    private static readonly JsonSerializerOptions StorageJson = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        IgnoreReadOnlyProperties = true,
        MaxDepth = 20,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private static string Key(string chatId) => "cloud-plan:" + chatId;

    private ChatSpec OwnerChat(string chatId, bool write = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chatId);
        var chat = _store.GetChat(chatId) ?? throw new KeyNotFoundException("Chat not found.");
        if (chat.UserId != "local" || chat.Channel != "console" || chat.Source != "chat")
            throw new UnauthorizedAccessException("Cloud planning requires an owner-initiated local chat.");
        if (write && chat.Archived) throw new InvalidOperationException("Unarchive this chat before editing plans.");
        return chat;
    }

    private static bool Owns(ChatSpec chat, Journal journal) =>
        journal.ChatId == chat.Id && journal.StorageId == chat.StorageId && journal.AgentId == chat.AgentId &&
        journal.SessionId == chat.SessionId && journal.CreatedAt == chat.CreatedAt;

    private Journal Read(ChatSpec chat, out string? raw)
    {
        raw = _store.Setting(Key(chat.Id));
        if (raw == null) return new(1, chat.Id, chat.StorageId, chat.SessionId, chat.AgentId, chat.CreatedAt, []);
        try
        {
            if (raw.Length > MaxJournalBytes || Encoding.UTF8.GetByteCount(raw) > MaxJournalBytes)
                throw new InvalidDataException("The saved cloud plan exceeds its storage limit.");
            var journal = JsonSerializer.Deserialize<Journal>(raw, StorageJson);
            if (journal is not { Schema: 1, Snapshots.Length: > 0 and <= MaxSnapshots } || !Owns(chat, journal))
                throw new InvalidDataException("The cloud plan does not match the selected chat.");
            CloudPlan? newer = null;
            foreach (var snapshot in journal.Snapshots)
            {
                if (snapshot == null || newer != null &&
                    (snapshot.Revision != newer.Revision - 1 || snapshot.UpdatedAt > newer.UpdatedAt))
                    throw new InvalidDataException("Invalid cloud plan history.");
                Validate(snapshot);
                newer = snapshot;
            }
            return journal;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException("The saved cloud plan is invalid. No changes were made.", ex);
        }
    }

    public CloudPlan Load(string chatId, long? revision = null)
    {
        var snapshots = Read(OwnerChat(chatId), out _).Snapshots;
        if (snapshots.Length == 0 && revision is null or 0) return new();
        var snapshot = snapshots.FirstOrDefault(p => revision == null || p.Revision == revision)
            ?? throw new KeyNotFoundException("That plan revision is unavailable.");
        return Visible(snapshot, _clock.GetUtcNow());
    }

    public IReadOnlyList<CloudPlan> History(string chatId)
    {
        var snapshots = Read(OwnerChat(chatId), out _).Snapshots;
        var now = _clock.GetUtcNow();
        return snapshots.Select(p => Visible(p, now)).ToArray();
    }

    private static CloudPlan Visible(CloudPlan plan, DateTimeOffset now) =>
        plan.Comparison is { Status: ProposalStatus.Pending } pending && now >= pending.ExpiresAt
            ? plan with { Comparison = pending with { Status = ProposalStatus.Expired } } : plan;

    private CloudPlan Change(string chatId, long expectedRevision, Func<CloudPlan, DateTimeOffset, CloudPlan> transform,
        CancellationToken token)
    {
        const string conflict = "The plan changed. Reload the current revision and review it before trying again.";
        token.ThrowIfCancellationRequested();
        var chat = OwnerChat(chatId, write: true);
        var journal = Read(chat, out var raw);
        var previous = journal.Snapshots.FirstOrDefault() ?? new();
        if (previous.Revision != expectedRevision) throw new InvalidOperationException(conflict);
        var now = _clock.GetUtcNow();
        if (now < previous.UpdatedAt) throw new InvalidOperationException("The clock precedes the last saved revision.");
        var updated = transform(Visible(previous, now), now) with
        {
            Revision = checked(previous.Revision + 1),
            UpdatedAt = now
        };
        Validate(updated);
        if (JsonSerializer.SerializeToUtf8Bytes(updated, StorageJson).Length > PlanInput.MaxBytes)
            throw new ArgumentException("The combined proposal and PRD must fit in 192 KiB.");
        var retained = Math.Min(MaxSnapshots - 1, journal.Snapshots.Length);
        byte[] encoded;
        do
        {
            token.ThrowIfCancellationRequested();
            encoded = JsonSerializer.SerializeToUtf8Bytes(journal with
            {
                Snapshots = [updated, .. journal.Snapshots.Take(retained)]
            }, StorageJson);
        } while (encoded.Length > MaxJournalBytes && retained-- > 0);
        if (encoded.Length > MaxJournalBytes) throw new ArgumentException("The plan exceeds its storage budget.");

        // One SQLite compare-and-swap covers the complete edit and its history, including
        // changes made from another desktop or CLI process between review and execution.
        token.ThrowIfCancellationRequested();
        if (!_store.ReplaceLocalChatSetting(chat, Key(chatId), raw, Encoding.UTF8.GetString(encoded),
            _draftPermission == null ? null : new("cloud-tools:" + chatId, _draftPermission)))
            throw new InvalidOperationException(conflict);
        return updated;
    }

    private static void Validate(CloudPlan plan)
    {
        if (plan.Revision is <= 0 or long.MaxValue || plan.UpdatedAt == null ||
            plan.Prd == null && plan.Comparison == null)
            throw new InvalidDataException("Invalid cloud plan revision.");
        if (plan.Prd != null)
        {
            PrdEdits.Validate(plan.Prd);
            if (plan.PrdRevision < 1 || plan.PrdRevision > plan.Revision || plan.Passed > 0 && plan.Review == null)
                throw new InvalidDataException("Invalid PRD revision.");
        }
        else if (plan.PrdRevision != 0 || plan.Review != null)
            throw new InvalidDataException("A PRD review needs a document.");
        if (plan.Review is { } review)
        {
            if (review.Revision < 1 || review.Revision > plan.PrdRevision ||
                review.Revision >= plan.Revision || review.ReviewedAt > plan.UpdatedAt)
                throw new InvalidDataException("Invalid PRD review.");
            PlanInput.OptionalNotes(review.Notes);
        }
        if (plan.Comparison is { } comparison) ValidateComparison(comparison, plan.UpdatedAt.Value);

        bool Decision(ProposalStatus status) =>
            plan.Comparison?.Status == status && plan.Comparison.Choice?.DecidedAt == plan.UpdatedAt;
        bool consistent = plan.Operation switch
        {
            "compare" => plan.Comparison?.Status == ProposalStatus.Pending && plan.Comparison.CreatedAt == plan.UpdatedAt,
            "choose" => Decision(ProposalStatus.Selected),
            "request_changes" => Decision(ProposalStatus.ChangesRequested),
            "decline" => Decision(ProposalStatus.Declined),
            "create" => plan.PrdRevision == plan.Revision && plan.Review == null && plan.Total > 0,
            "add" or "update" or "delete" => plan.PrdRevision == plan.Revision,
            "review" => plan.IsReviewed && plan.Total > 0 && plan.Review?.ReviewedAt == plan.UpdatedAt,
            "mark_passed" => plan.IsReviewed && plan.Passed > 0,
            _ => false
        };
        if (!consistent) throw new InvalidDataException("The saved action does not match the recorded plan.");
    }
}
