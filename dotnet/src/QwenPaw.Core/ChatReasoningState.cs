using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.Core;

public sealed partial record ChatSpec
{
    private readonly ReasoningSequence? _preferences;

    /// <summary>Oldest edit first. A missing property inherits every provider default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(ReasoningPreferencesConverter))]
    public ChatReasoningPreference[]? ReasoningPreferences
    {
        get => _preferences?.Copy();
        init => _preferences = value is { Length: > 0 } ? new(value) : null;
    }

    // Use value equality after a database round trip and never expose the record's backing array.
    private sealed class ReasoningSequence : IEquatable<ReasoningSequence>
    {
        private readonly ChatReasoningPreference[] _values;

        internal ReasoningSequence(ChatReasoningPreference[] values)
        {
            if (values.Length > ChatReasoning.MaxPreferences)
                throw new InvalidDataException("Too many conversation reasoning preferences.");
            _values = [.. values];
            ChatReasoning.ValidateEntries(_values);
        }

        internal ChatReasoningPreference[] Copy() => [.. _values];
        public bool Equals(ReasoningSequence? other) => other != null && _values.SequenceEqual(other._values);
        public override bool Equals(object? obj) => obj is ReasoningSequence other && Equals(other);
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var item in _values) hash.Add(item);
            return hash.ToHashCode();
        }
    }

    private sealed class ReasoningPreferencesConverter : JsonConverter<ChatReasoningPreference[]>
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions>
            EntryOptions = new();

        public override ChatReasoningPreference[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException();
            // Restrict only these new entries. Preserve the host's property naming and enum representation.
            var strict = EntryOptions.GetValue(options, static source => new JsonSerializerOptions(source)
            {
                AllowDuplicateProperties = false,
                RespectNullableAnnotations = true,
                RespectRequiredConstructorParameters = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            });
            var items = new List<ChatReasoningPreference>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (items.Count >= ChatReasoning.MaxPreferences) throw new JsonException("Too many reasoning preferences.");
                items.Add(JsonSerializer.Deserialize<ChatReasoningPreference>(ref reader, strict) ?? throw new JsonException());
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw new JsonException();
            return [.. items];
        }

        public override void Write(Utf8JsonWriter writer, ChatReasoningPreference[] value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, options);
    }
}
