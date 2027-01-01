using System.Globalization;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

internal static class AgentStatsDate
{
    private static readonly string[] Formats =
        ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd HH:mm:ss.FFFFFFFK", "yyyy-MM-dd"];

    internal static DateOnly? Parse(string? text) =>
        text is { Length: >= 10 and <= 40 } && DateTimeOffset.TryParseExact(text, Formats,
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? DateOnly.FromDateTime(time.UtcDateTime) : null;
}

internal readonly record struct AgentStatsMessage(DateOnly Date, Role Role, long Requests);

/// <summary>Project one message from an incremental SQLite blob without materializing its text or attachments.</summary>
internal sealed class AgentStatsMessageReader : IDisposable
{
    private const int Chunk = 16384;
    private const int StringLimit = 1024;
    private readonly byte[] _input = new byte[Chunk];
    private readonly byte[] _json = new byte[Chunk * 2];

    public void Dispose()
    {
        Array.Clear(_input);
        Array.Clear(_json);
    }

    internal AgentStatsMessage? Read(Stream source, CancellationToken token)
    {
        Projection projection = default;
        var state = new JsonReaderState();
        int remaining = 0, quote = -1;
        bool escaped = false, discard = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = source.Read(_input, 0, Chunk);
            int length = remaining;
            // Utf8JsonReader needs a complete token, including skipped strings. Replace long
            // values with "" while streaming. Never retain a prefix that could become a key.
            for (int i = 0; i < count; i++)
            {
                if (discard && !escaped)
                {
                    int next = _input.AsSpan(i, count - i).IndexOfAny((byte)'"', (byte)'\\');
                    if (next < 0) break;
                    i += next;
                }
                byte b = _input[i];
                if (quote < 0)
                {
                    if (b == '"') quote = length;
                    _json[length++] = b;
                    continue;
                }
                if (!escaped && b == '"')
                {
                    _json[length++] = b;
                    quote = -1;
                    discard = false;
                    continue;
                }
                if (!discard && length - quote > StringLimit)
                {
                    discard = true;
                    length = quote + 1;
                }
                if (!discard) _json[length++] = b;
                escaped = !escaped && b == '\\';
            }

            var reader = new Utf8JsonReader(_json.AsSpan(0, length), count == 0, state);
            try
            {
                while (reader.Read()) projection.Visit(ref reader);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return null;
            }
            if (count == 0) return projection.Result;
            state = reader.CurrentState;
            int consumed = (int)reader.BytesConsumed;
            remaining = length - consumed;
            if (remaining > Chunk) return null;
            if (quote >= 0) quote -= consumed;
            _json.AsSpan(consumed, remaining).CopyTo(_json);
        }
    }

    private enum Field { Other, Role, Date, Calls, Partial, Id, Name, Arguments }

    private struct Projection
    {
        private Field _field;
        private int _messageFields, _requestFields;
        private Role? _role;
        private DateOnly? _day;
        private bool _partial, _calls, _request, _id, _name, _arguments;
        private long _requests;

        internal readonly AgentStatsMessage? Result => _day.HasValue && _role.HasValue
            ? new(_day.Value, _role.Value, _role == Role.Assistant && !_partial ? _requests : 0) : null;

        private static bool Duplicate(Field next, ref int seen)
        {
            if (next == Field.Other) return false;
            int bit = 1 << (int)next;
            bool duplicate = (seen & bit) != 0;
            seen |= bit;
            return duplicate;
        }

        internal void Visit(ref Utf8JsonReader reader)
        {
            var type = reader.TokenType;
            switch (reader.CurrentDepth)
            {
                case 1:
                    if (type == JsonTokenType.PropertyName)
                    {
                        _field = reader.ValueTextEquals("Role"u8) ? Field.Role
                            : reader.ValueTextEquals("CreatedAt"u8) ? Field.Date
                            : reader.ValueTextEquals("ToolCalls"u8) ? Field.Calls
                            : reader.ValueTextEquals("IsPartial"u8) ? Field.Partial : Field.Other;
                        if (Duplicate(_field, ref _messageFields)) throw new JsonException();
                    }
                    else if (type == JsonTokenType.EndArray) _calls = false;
                    else if (_field == Field.Calls && type == JsonTokenType.StartArray) _calls = true;
                    else if (_field == Field.Partial) _partial = type == JsonTokenType.True;
                    else if (_field == Field.Date && type == JsonTokenType.String)
                        _day = AgentStatsDate.Parse(reader.GetString());
                    else if (_field == Field.Role && type == JsonTokenType.String)
                        _role = reader.GetString() switch
                        {
                            "User" or "user" => Role.User,
                            "Assistant" or "assistant" => Role.Assistant,
                            "System" or "system" => Role.System,
                            "Tool" or "tool" => Role.Tool,
                            _ => null
                        };
                    break;
                case 2 when _calls:
                    if (type == JsonTokenType.StartObject)
                    {
                        _request = true;
                        _requestFields = 0;
                        _id = _name = _arguments = false;
                    }
                    else if (type == JsonTokenType.EndObject)
                    {
                        if (_request && _id && _name && _arguments) _requests++;
                        _request = false;
                    }
                    break;
                case 3 when _request:
                    if (type == JsonTokenType.PropertyName)
                    {
                        _field = reader.ValueTextEquals("Id"u8) ? Field.Id
                            : reader.ValueTextEquals("Name"u8) ? Field.Name
                            : reader.ValueTextEquals("Arguments"u8) ? Field.Arguments : Field.Other;
                        if (Duplicate(_field, ref _requestFields)) _request = false;
                    }
                    else if (type == JsonTokenType.String)
                    {
                        if (_field == Field.Id) _id = !string.IsNullOrWhiteSpace(reader.GetString());
                        else if (_field == Field.Name) _name = !string.IsNullOrWhiteSpace(reader.GetString());
                        else if (_field == Field.Arguments) _arguments = true;
                    }
                    break;
            }
        }
    }
}
