using System.Text;
using System.Text.RegularExpressions;
using QwenPaw.Storage;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    private static readonly Regex DeliveryCredentials = new(
        """-----BEGIN [A-Z ]*PRIVATE KEY-----|(?:\b|_)(?:api[_-]?key|authorization|client[_-]?secret|secret[_-]?access[_-]?key|password|token|secret|cookie)["']?\s*[:=]\s*\S|""" +
        """\bBearer\s+[A-Za-z0-9._+/=-]{4,}|\bBasic\s+[A-Za-z0-9+/]{8,}=+|\b(?:sk-|gh[psuor]_|github_pat_|xox[baprs]-)[A-Za-z0-9_-]{10,}|""" +
        """\b[A-Z][A-Z0-9+.-]*://[^\s/@]+@|\b\d{5,}:[A-Za-z0-9_-]{20,}|\beyJ[\w-]+\.[\w-]+\.[\w-]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static bool IsValidUnicode(string note)
    {
        try { _ = new UTF8Encoding(false, true).GetByteCount(note); return true; }
        catch (EncoderFallbackException) { return false; }
    }

    public IReadOnlyList<DeliveryReceipt> DeliveryReceipts(string agentId, string? channel = null,
        bool unresolvedOnly = false, int limit = 100, int offset = 0)
    {
        Agent(agentId);
        if (channel != null) ValidateId(channel);
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return Store.DeliveryReceipts(agentId, channel, unresolvedOnly, limit, offset);
    }

    public DeliveryReceipt? GetDeliveryReceipt(string agentId, string id)
    {
        Agent(agentId);
        return Store.InspectDelivery(agentId, id);
    }

    /// <summary>Annotate an uncertain result without changing its outcome or contacting the channel.</summary>
    public DeliveryReceipt ResolveDeliveryReceipt(string agentId, string id, string note)
    {
        Agent(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(note);
        note = note.Trim();
        if (note.Length > DeliveryReceipt.MaxNoteLength)
            throw new ArgumentException($"Limit the note to {DeliveryReceipt.MaxNoteLength} characters.", nameof(note));
        if (note.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) ||
            !IsValidUnicode(note) || DeliveryCredentials.IsMatch(note))
            throw new ArgumentException("Use plain text without credentials in the resolution note.", nameof(note));

        return Store.InspectDelivery(agentId, id, note)
            ?? throw new KeyNotFoundException("The delivery receipt was not found.");
    }
}
