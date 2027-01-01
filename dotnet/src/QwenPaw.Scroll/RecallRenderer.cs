using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Scroll;

/// <summary>Hash a consistent observation while retaining only the requested UTF-8 page.</summary>
internal sealed class RecallRenderer : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly StringBuilder _page = new();
    private readonly string _request;
    private readonly string? _expected;
    private readonly int _offset;
    private int _remaining;

    public int Length { get; private set; }

    public RecallRenderer(string chatId, RecallQuery query, int pageBytes, bool display, bool includeCurrentTurn)
    {
        var scope = display ? (includeCurrentTurn ? "display:all:" : "display:past:") + chatId :
            includeCurrentTurn ? "inspection:all:" + chatId : chatId;
        var input = scope + JsonSerializer.Serialize(query with { Cursor = null });
        _request = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..24];
        _remaining = pageBytes - 120;
        if (query.Cursor == null) return;
        var parts = query.Cursor.Split('.');
        if (parts.Length != 3 || parts[0] != _request || parts[1].Length != 24 ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out _offset) || _offset <= 0)
            throw InvalidCursor();
        _expected = parts[1];
    }

    private static ArgumentException InvalidCursor() =>
        new("Invalid cursor. Reuse the original request parameters.");

    public void AppendLine(string? value = null)
    {
        if (!string.IsNullOrEmpty(value)) Append(value);
        // Generated separators are part of the snapshot and page budget. Keep message text verbatim.
        Append("\n");
    }

    private void Append(ReadOnlySpan<char> value)
    {
        if (value.Length > int.MaxValue - Length)
            throw new InvalidDataException("This result is too large. Request a smaller range.");
        if (_remaining > 0 && Length + value.Length > _offset)
        {
            int start = Math.Max(0, _offset - Length);
            if (char.IsLowSurrogate(value[start])) throw InvalidCursor();
            var available = value[start..];
            var page = available[..TextBounds.Utf8Prefix(available, _remaining)];
            _page.Append(page);
            _remaining = page.Length == available.Length ? _remaining - Encoding.UTF8.GetByteCount(page) : 0;
        }
        Length += value.Length;
        Span<byte> buffer = stackalloc byte[3072];
        while (value.Length > 0)
        {
            int count = Math.Min(1024, value.Length);
            if (count < value.Length && char.IsHighSurrogate(value[count - 1])) count--;
            var written = Encoding.UTF8.GetBytes(value[..count], buffer);
            _hash.AppendData(buffer[..written]);
            value = value[count..];
        }
    }

    public RecallPage Finish(Attachment[]? media)
    {
        if (Length == 0) Append("No recorded history matched this request.");
        string snapshot = Convert.ToHexStringLower(_hash.GetHashAndReset())[..24];
        if (_expected != null && _expected != snapshot)
            throw new InvalidDataException("History changed. Restart the query without a cursor.");
        if (_offset >= Length) throw InvalidCursor();
        int end = _offset + _page.Length;
        string? next = end < Length ? $"{_request}.{snapshot}.{end}" : null;
        return new(_page.ToString(), next, media);
    }

    public void Dispose() => _hash.Dispose();
}
