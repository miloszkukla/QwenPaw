using System.Text.Json.Serialization;

namespace QwenPaw.Core;

/// <summary>A non-overlapping portion of one run's usage. Missing timestamps use the run start.</summary>
public sealed record UsageSlice(string ProviderId, string Model, string Purpose, TokenUsage Usage,
    DateTimeOffset? RecordedAt = null);

public sealed partial record RunInfo
{
    private readonly SliceSequence? _slices;

    /// <summary>A complete usage snapshot, or null for a legacy run with only aggregate counters.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UsageSlice[]? UsageSlices
    {
        get => _slices?.Copy();
        init => _slices = value is { Length: > 0 } ? new(value) : null;
    }

    // Keep snapshots independent of caller-owned arrays and retain record equality across storage round trips.
    private sealed class SliceSequence(UsageSlice[] source) : IEquatable<SliceSequence>
    {
        private readonly UsageSlice[] _values = [.. source];
        internal UsageSlice[] Copy() => [.. _values];

        public bool Equals(SliceSequence? other) => other != null && _values.SequenceEqual(other._values);
        public override bool Equals(object? obj) => obj is SliceSequence other && Equals(other);
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var item in _values) hash.Add(item);
            return hash.ToHashCode();
        }
    }
}
