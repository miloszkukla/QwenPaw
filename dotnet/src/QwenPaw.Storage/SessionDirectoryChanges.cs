using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    private static void CheckReviewOwner(string agentId, SessionSnapshot reviewed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(reviewed);
        ArgumentNullException.ThrowIfNull(reviewed.Chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewed.Chat.Id);
        if (reviewed.Chat.AgentId != agentId) throw new SessionConflictException(SessionConflict.WrongAgent);
    }

    private static ChatSpec CheckReview(SessionSnapshot reviewed, SessionSnapshot? current)
    {
        if (current == null) throw new SessionConflictException(SessionConflict.Missing);
        if (current.Running) throw new SessionConflictException(SessionConflict.Busy);
        if (reviewed.Running || reviewed.Revision != current.Revision || reviewed.MessageCount != current.MessageCount ||
            JsonSerializer.Serialize(reviewed.Chat, Json) != JsonSerializer.Serialize(current.Chat, Json))
            throw new SessionConflictException(SessionConflict.Changed);
        return current.Chat;
    }

    /// <summary>Preflight before closing external sessions. Every mutation repeats the check in its write transaction.</summary>
    public async Task<ChatSpec> VerifySessionAsync(string agentId, SessionSnapshot reviewed,
        CancellationToken cancellationToken = default)
    {
        CheckReviewOwner(agentId, reviewed);
        var current = await GetSessionAsync(agentId, reviewed.Chat.Id, cancellationToken).ConfigureAwait(false);
        return CheckReview(reviewed, current);
    }

    private ChatSpec ReviewedForUpdate(Database db, string agentId, SessionSnapshot reviewed)
    {
        CheckReviewOwner(agentId, reviewed);
        return CheckReview(reviewed, SessionRow(db, _connection, agentId, reviewed.Chat.Id, CancellationToken.None));
    }

    public ChatSpec RenameSession(string agentId, SessionSnapshot reviewed, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 200 || name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new ArgumentException("Enter a single-line name of at most 200 characters.", nameof(name));
        _ = new UTF8Encoding(false, true).GetByteCount(name);
        return Write(db =>
        {
            var chat = ReviewedForUpdate(db, agentId, reviewed);
            if (chat.Archived) throw new InvalidOperationException("Unarchive this conversation before renaming it.");
            var update = chat with { Name = name.Trim() };
            if (update.Name != chat.Name) SaveChat(db, update);
            return update;
        });
    }

    public ChatSpec SetSessionArchived(string agentId, SessionSnapshot reviewed, bool archived) => Write(db =>
    {
        var chat = ReviewedForUpdate(db, agentId, reviewed);
        if (chat.Archived == archived) return chat;
        var now = DateTimeOffset.UtcNow;
        var update = chat with { Archived = archived, UpdatedAt = now > chat.UpdatedAt ? now : chat.UpdatedAt };
        SaveChat(db, update);
        return update;
    });

    private static string? SessionDelivery(Database db, string id) =>
        db.Scalar("SELECT value FROM settings WHERE key = 'delivery:' || $1", id) as string;

    /// <summary>Database portion only. Desktop and CLI callers use PawHost.DeleteSessionsAsync for full cleanup.</summary>
    public void DeleteSession(string agentId, SessionSnapshot reviewed, string? expectedDelivery = null) => Write(db =>
    {
        var chat = ReviewedForUpdate(db, agentId, reviewed);
        if (expectedDelivery != SessionDelivery(db, chat.Id)) throw new SessionConflictException(SessionConflict.Changed);
        DeleteChat(db, chat.Id);
    });
}
