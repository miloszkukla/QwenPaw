using System.Security.Cryptography;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.ModelChecks;

[Flags]
public enum ModelProbe
{
    None = 0, Text = 1, Tools = 2, Image = 4, Structured = 8, Video = 16,
    // Preserve the original four checks. Request All | Video to include the optional video turn.
    All = Text | Tools | Image | Structured
}

public enum CapabilityStatus { Unknown, Supported, Unsupported }

public enum AvailabilityStatus
{
    Unverified, Available, PermissionDenied, ModelNotFound, IncompatibleApi, RateLimited, TransientError
}

public sealed record ModelAvailability(
    AvailabilityStatus Status, string Message, int? HttpStatus, bool Retryable, DateTimeOffset CheckedAt,
    string Verification);

public sealed record ModelObservation(
    ModelProbe Probe, CapabilityStatus Status, string Message, long ElapsedMilliseconds, TokenUsage? Usage,
    int? HttpStatus = null, long? FirstOutputMilliseconds = null);

/// <summary>Contains no raw request, provider profile, reply, tool arguments or exception details.</summary>
public sealed record ModelReport(
    string Fingerprint, DateTimeOffset CheckedAt, ModelAvailability Availability,
    IReadOnlyList<ModelObservation> Results, long ElapsedMilliseconds, TokenUsage? Usage)
{
    public CapabilityStatus StatusOf(ModelProbe probe) =>
        Results.FirstOrDefault(x => x.Probe == probe)?.Status ?? CapabilityStatus.Unknown;

    public bool Matches(ProviderProfile provider, string? agentId = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return Availability != null && Results is { Count: >= 1 and <= 5 } &&
            Results.All(result => result != null) && string.Equals(Fingerprint, Identity(provider, agentId), StringComparison.Ordinal);
    }

    // Hash only the profile configuration and routing scope. Never resolve a credential or include the display name.
    internal static string Identity(ProviderProfile provider, string? agentId)
    {
        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, AgentId = agentId, Provider = provider with { Name = "" }
        });
        try { return Convert.ToHexString(SHA256.HashData(serialized)); }
        finally { CryptographicOperations.ZeroMemory(serialized); }
    }
}