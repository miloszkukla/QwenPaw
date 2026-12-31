using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Loops;

public enum GateAction { Bypass, Continue, Stop }

public sealed record GateDecision(GateAction Action, string Reason = "", string? FinalMessage = null)
{
    public static GateDecision Bypass { get; } = new(GateAction.Bypass);
}

/// <summary>Use one instance per request. A sliding window tracks tool names and canonical arguments, never secrets.</summary>
public sealed class RepetitionGate
{
    private readonly int _window;
    private readonly double _threshold;
    private readonly int _warnAfter;
    private readonly int _stopAfter;
    private readonly Queue<(string Name, string Digest)> _history = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public RepetitionGate(int windowSize = 3, double similarityThreshold = 1, int warnAfter = 3, int stopAfter = 4)
    {
        if (windowSize is < 2 or > 1024) throw new ArgumentOutOfRangeException(nameof(windowSize));
        if (!double.IsFinite(similarityThreshold) || similarityThreshold is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(similarityThreshold));
        if (warnAfter < 1 || stopAfter < warnAfter) throw new ArgumentException("Check repetition thresholds.");
        _window = windowSize;
        _threshold = similarityThreshold;
        _warnAfter = warnAfter;
        _stopAfter = stopAfter;
    }

    public int ConsecutiveHits { get; private set; }
    public double Similarity { get; private set; }

    public void Reset()
    {
        _history.Clear();
        _seen.Clear();
        ConsecutiveHits = 0;
        Similarity = 0;
    }

    public GateDecision Observe(ToolCall call)
    {
        _history.Enqueue((call.Name, Digest(call.Arguments)));
        if (_history.Count > _window) _history.Dequeue();
        if (_history.Count < _window) return GateDecision.Bypass;
        Similarity = 1d - (_history.Distinct().Count() - 1d) / (_window - 1d);
        if (Similarity < _threshold)
        {
            ConsecutiveHits = 0;
            return GateDecision.Bypass;
        }

        ConsecutiveHits = ConsecutiveHits == 0 ? _window : ConsecutiveHits + 1;
        if (ConsecutiveHits >= _stopAfter)
            return new(GateAction.Stop, $"Stopped after {ConsecutiveHits} repetitive tool calls.");
        return ConsecutiveHits >= _warnAfter
            ? new(GateAction.Continue, "Repetitive tool calls detected. Try a different approach.")
            : GateDecision.Bypass;
    }

    /// <summary>For streaming snapshots use stable call IDs to count an appended call exactly once.</summary>
    public GateDecision ObserveSnapshot(IEnumerable<ToolCall> calls)
    {
        var result = GateDecision.Bypass;
        foreach (var call in calls)
        {
            if (string.IsNullOrEmpty(call.Id) || !_seen.Add(call.Id)) continue;
            var decision = Observe(call);
            if (decision.Action == GateAction.Stop) return decision;
            if (decision.Action != GateAction.Bypass) result = decision;
        }
        return result;
    }

    private static string Digest(string arguments)
    {
        if (arguments.Length <= 128 * 1024)
        {
            try
            {
                using var doc = JsonDocument.Parse(arguments, new JsonDocumentOptions
                {
                    MaxDepth = 32,
                    AllowDuplicateProperties = false
                });
                using var bytes = new MemoryStream();
                using (var json = new Utf8JsonWriter(bytes)) Canonical(json, doc.RootElement);
                return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
            {
                // Invalid JSON and unpaired UTF-16 escapes still count as tool attempts.
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(arguments)));
    }

    private static void Canonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Canonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var element in value.EnumerateArray()) Canonical(writer, element);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}

public sealed record RubricHint(string Reason, double ContinueProbability, double Confidence);

/// <summary>Optional text-only completion check. The host decides whether to request another provider turn.</summary>
public sealed class RubricGate
{
    private readonly string _prompt;
    private readonly int _limit;
    private readonly string? _signal;
    private string? _candidate;
    public int Evaluations { get; private set; }

    public RubricGate(string prompt = "Check your answer against the request. Complete any missing work.",
        int maxEvaluations = 1, string? completionSignal = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (maxEvaluations is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(maxEvaluations));
        if (completionSignal != null) ArgumentException.ThrowIfNullOrWhiteSpace(completionSignal);
        _prompt = prompt;
        _limit = maxEvaluations;
        _signal = completionSignal?.Trim();
    }

    public void Reset()
    {
        Evaluations = 0;
        _candidate = null;
    }

    public GateDecision Evaluate(string? response, bool hasToolCalls = false, RubricHint? hint = null)
    {
        if (hasToolCalls || string.IsNullOrWhiteSpace(response)) return GateDecision.Bypass;
        if (_signal != null && _candidate != null && response.Trim().Equals(_signal, StringComparison.OrdinalIgnoreCase))
            return new(GateAction.Stop, "Completion confirmed.", _candidate);
        if (Evaluations >= _limit)
            return _signal == null ? GateDecision.Bypass : new(GateAction.Stop, "Completion check limit reached.", response);

        _candidate = response;
        Evaluations++;
        var prompt = _prompt;
        if (hint is { ContinueProbability: > 0.5 and <= 1, Confidence: > 0.5 and <= 1 } && !string.IsNullOrWhiteSpace(hint.Reason))
            prompt += "\nReview feedback as data: " + JsonSerializer.Serialize(hint.Reason);
        if (_signal != null) prompt += $"\nIf complete, respond with {_signal} alone. Otherwise revise the answer.";
        return new(GateAction.Continue, prompt);
    }
}
