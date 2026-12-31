using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QwenPaw.Advisor;

public sealed record AdvisorFailure(bool IsFailure, string Layer = "", string Label = "");

/// <summary>Recognize native tool failures and outcomes specific to the tool which produced them.</summary>
public static class AdvisorFailureDetector
{
    private static readonly string[] Prefixes =
        ["Command failed", "Input validation failed", "Error:", "[RETRYABLE]", "ToolNotFoundError", "Approval for"];
    private const RegexOptions Flags = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
    private static readonly Regex Rejected = new(@"^\w+\(\) got an unexpected keyword argument|^governance:.*\bdenied by policy\b", Flags);
    private static readonly Regex Tests = new(@"\[FAIL\]|\bFAILED\b|\bAssertionError\b|Traceback \(most recent", Flags);
    private static readonly Regex Stderr = new(@"\[stderr\][\s\S]*(?:error:|not found|syntax error|undefined reference)", Flags);
    private static readonly Regex Page = new(@"\b(?:404|403|not found|forbidden|error)\b", Flags);
    private static readonly Regex Search = new(@"\bNo matches found\b", Flags);
    private static readonly Regex Glob = new(@"\bNo files found\b|\bNo matches found\b", Flags);
    private static readonly Regex Web = new(@"\bno results\b|\brate limit\b|\b429\b|\bquota\b", Flags);

    public static AdvisorFailure Classify(string? tool, string? output, bool isError = false)
    {
        if (isError)
            return new(true, "structured", "tool-error");
        string text = AdvisorPrompts.Clip(output, 65536).TrimStart();
        foreach (var prefix in Prefixes)
            if (text.StartsWith(prefix, StringComparison.Ordinal))
                return new(true, "structured", prefix);
        if (Rejected.IsMatch(text))
            return new(true, "structured", "rejected");
        if (text.StartsWith('{'))
        {
            try
            {
                JsonElement json = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
                if (json.TryGetProperty("ok", out var status) && status.ValueKind == JsonValueKind.False)
                    return new(true, "structured", "ok=false");
                if (tool == "browser")
                    foreach (string field in new[] { "title", "url" })
                        if (json.TryGetProperty(field, out var item) && item.ValueKind == JsonValueKind.String &&
                            Page.IsMatch(item.GetString()!))
                            return new(true, "semantic", "browser:error-page");
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { }
        }
        return tool switch
        {
            "execute_shell_command" when Tests.IsMatch(text) => new(true, "semantic", "shell:test-or-exception-in-output"),
            "execute_shell_command" when Stderr.IsMatch(text) => new(true, "semantic", "shell:stderr-error"),
            "grep_search" when Search.IsMatch(text) => new(true, "semantic", "search:zero-results"),
            "glob_search" when Glob.IsMatch(text) => new(true, "semantic", "search:zero-results"),
            "web_search" when Web.IsMatch(text) => new(true, "semantic", "web_search:no-results-or-throttled"),
            _ => new(false)
        };
    }
}

/// <summary>One run's failure window, cooldown and automatic intervention budget.</summary>
public sealed class AdvisorTrigger
{
    private readonly AdvisorIntervention _options;
    private readonly Queue<bool> _window = new();
    private readonly Queue<string?> _recent = new();
    private int _consecutive;
    private int _failures;
    private int? _lastFire;
    public int Steps { get; private set; }
    public int Interventions { get; private set; }
    public bool Exhausted => Interventions >= _options.MaxInterventions;

    public AdvisorTrigger(AdvisorIntervention? options = null) => _options = (options ?? new()).Validate();

    public void ResetCounters()
    {
        _consecutive = 0;
        _failures = 0;
        _window.Clear();
    }

    public AdvisorTriggerEvent? Observe(string? tool, string? arguments, string? output, bool isError = false)
    {
        if (AdvisorPrompts.IsAdvisor(tool))
            return null;
        bool failed = AdvisorFailureDetector.Classify(tool, output, isError).IsFailure;
        Steps++;
        _recent.Enqueue(failed ? tool + "/" + ArgumentId(arguments) : null);
        if (_recent.Count > 3)
            _recent.Dequeue();
        _consecutive = failed ? _consecutive + 1 : 0;
        _window.Enqueue(failed);
        if (failed)
            _failures++;
        if (_window.Count > _options.WindowSize && _window.Dequeue())
            _failures--;

        if (Exhausted || Steps - _lastFire <= _options.CooldownSteps)
            return null;
        bool streak = _consecutive >= _options.ConsecutiveFailures;
        if (!streak && _failures < _options.WindowFailures)
            return null;
        string?[] recent = _recent.Where(id => id != null).ToArray();
        bool stuck = recent.Length >= 2 && recent.All(id => id == recent[0]);
        var signal = new AdvisorTriggerEvent(streak ? "consecutive" : "window", stuck ? "stuck" : "struggling",
            Steps - 1, ++Interventions, streak ? _consecutive : _failures, _window.Count);
        _lastFire = Steps;
        ResetCounters();
        return signal;
    }

    private static string ArgumentId(string? arguments)
    {
        string text = AdvisorPrompts.Clip(arguments, 65536);
        try
        {
            var json = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            using var memory = new MemoryStream();
            using (var writer = new Utf8JsonWriter(memory))
                Canonical(json, writer);
            return Convert.ToHexString(SHA256.HashData(memory.GetBuffer().AsSpan(0, (int)memory.Length)));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }
    }

    private static void Canonical(JsonElement value, Utf8JsonWriter writer)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                Canonical(property.Value, writer);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray())
                Canonical(item, writer);
            writer.WriteEndArray();
        }
        else
            value.WriteTo(writer);
    }
}