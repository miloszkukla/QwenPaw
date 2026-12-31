using System.Text.RegularExpressions;
using QwenPaw.Core;

namespace QwenPaw.Decisions;

public sealed record DecisionOptions(string Model, string? BaseUrl = null, string? KeyVariable = null,
    bool ReviewEnabled = false, bool CompactionEnabled = false, double ReviewTimeoutSeconds = 7,
    double CompactionTimeoutSeconds = 30, double DropThreshold = .1, int PreserveRecentMessages = 6,
    int PreviewChars = 300, int EvidenceChars = 2000)
{
    public DecisionOptions Validate()
    {
        if (string.IsNullOrWhiteSpace(Model) || Model.Length > 256 ||
            Model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '/' or ':')))
            throw new ArgumentException("Supply the local decision model's name or configured alias.");
        if (KeyVariable != null && (KeyVariable.Length is < 1 or > 128 ||
            !Regex.IsMatch(KeyVariable, @"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)))
            throw new ArgumentException("Supply a credential variable name for the decision service.");
        if (!double.IsFinite(ReviewTimeoutSeconds) || ReviewTimeoutSeconds is < .001 or > 300 ||
            !double.IsFinite(CompactionTimeoutSeconds) || CompactionTimeoutSeconds is < .001 or > 300 ||
            !double.IsFinite(DropThreshold) || DropThreshold is < 0 or > 1 ||
            PreserveRecentMessages is < 0 or > 10000 || PreviewChars is < 0 or > 16000 ||
            EvidenceChars is < 1 or > 16000)
            throw new ArgumentException("Check the decision timeouts, preservation window, threshold and excerpt sizes.");
        _ = Endpoint();
        return this;
    }

    internal Uri? Endpoint()
    {
        if (BaseUrl == null)
            return null;
        const string pattern = @"\Ahttps?://(?:127\.0\.0\.1|\[::1\]|localhost)(?::[0-9]{1,5})?(?:/v1(?:/systemone)?)?/?\z";
        if (BaseUrl.Length > 128 || !Regex.IsMatch(BaseUrl, pattern, RegexOptions.CultureInvariant) ||
            !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Port <= 0)
            throw new ArgumentException("Choose a local decision endpoint on 127.0.0.1, [::1] or localhost.");
        var builder = new UriBuilder(uri) { Path = "/v1/systemone" };
        if (uri.Host == "localhost")
            builder.Host = "127.0.0.1";
        return builder.Uri;
    }
}

/// <summary>Send one uncompressed SystemOne JSON request and return the UTF-8 response body.</summary>
public delegate Task<byte[]> DecisionTransport(ReadOnlyMemory<byte> request, CancellationToken cancellationToken);

public enum DecisionStatus { Disabled, NoCandidates, Withheld, Unavailable, TimedOut, InvalidResponse, Completed }

/// <summary>Advice can raise an approval requirement. Authorization always belongs to the host.</summary>
public sealed record ToolReview(bool RequiresApproval, string Reason, DecisionStatus Status, TokenUsage? Usage = null,
    string? Impact = null, double? Confidence = null, bool LowRisk = false);

public sealed record DecisionPreview(string CallId, string MessageId, string Text, string SourceReference, double Probability);

public sealed record DecisionSelection(IReadOnlyList<DecisionPreview> Previews, DecisionStatus Status,
    TokenUsage? Usage = null);
