using System.Globalization;
using QwenPaw.Core;

namespace QwenPaw.Hub;

/// <summary>Operator-owned configuration. No URI or credentials are loaded from member storage.</summary>
internal sealed class LoopbackModel
{
    internal Uri Completions { get; }
    internal string Model { get; }
    internal int Context { get; }
    internal int Output { get; }
    internal bool Verified { get; }

    internal LoopbackModel(Uri endpoint, string model, int? contextTokens, int maxTokens)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != "http" || endpoint.Host != "127.0.0.1" ||
            endpoint.Port is < 1 or > 65535)
            throw InvalidEndpoint();
        var root = "http://127.0.0.1:" + endpoint.Port.ToString(CultureInfo.InvariantCulture);
        var original = endpoint.OriginalString;
        if (original != root && original != root + "/" && original != root + "/v1" &&
            original != root + "/v1/" && original != root + "/v1/chat/completions")
            throw InvalidEndpoint();
        if (string.IsNullOrWhiteSpace(model) || model.Length > 256 ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or ':' or '/')))
            throw new ArgumentException("Supply a local model identifier.", nameof(model));
        Context = contextTokens ?? 8192;
        if (Context is < 256 or > 1048576)
            throw new ArgumentOutOfRangeException(nameof(contextTokens));
        if (maxTokens < 1 || maxTokens > 65536 || maxTokens > Context)
            throw new ArgumentOutOfRangeException(nameof(maxTokens));
        Verified = contextTokens.HasValue;
        Output = maxTokens;
        Model = model;
        Completions = new(root + "/v1/chat/completions");
    }

    private static ArgumentException InvalidEndpoint() =>
        new("Use http://127.0.0.1:<port>/v1 without credentials, query or fragment.");

    internal ProviderProfile Profile(string id) =>
        new(id, "Local inference", ProviderKind.OpenAI, "hub://loopback", Model,
            MaxTokens: Output, ContextSize: Context);

    internal HubBudgetPolicy Policy(ProviderProfile pinned) =>
        new((long)Context + Output, Verified, CompleteUsage: true,
            Covers: request => request.Provider == pinned && request.Fallback == null &&
                request.RefreshContext == null && request.Tools.Count == 0 && Accepts(request.History));

    private bool Accepts(IReadOnlyList<ChatMessage> history)
    {
        // This is a transport cap. Token verification relies on the operator's server-side input limit.
        long remaining = 8L * Context;
        if (history.Count is 0 or > 4096) return false;
        foreach (var message in history)
        {
            if (message.Role is not (Role.System or Role.User or Role.Assistant) ||
                message.ToolCalls is { Length: > 0 } || message.Attachments is { Length: > 0 } ||
                message.ToolCallId != null || message.ToolName != null ||
                (remaining -= System.Text.Encoding.UTF8.GetByteCount(message.Text)) < 0)
                return false;
        }
        return true;
    }
}
