using QwenPaw.Core;

namespace QwenPaw.Scroll;

/// <summary>Retained history before the next request, independent of the next tool selection and workspace.</summary>
public sealed record ScrollUsage(long Messages, long UserTokens, long AssistantTokens, long ToolTokens,
    int ArchiveTokens, int ContextSize, int? LastInputTokens)
{
    public long Tokens => UserTokens + AssistantTokens + ToolTokens + ArchiveTokens;
    public double Percent => 100d * Tokens / ContextSize;
}

public sealed partial class ScrollContextManager
{
    private static string ModelKey(ProviderProfile provider) =>
        $"{provider.Id}/{provider.Model}/{provider.ContextSize}";

    /// <summary>Use the same committed rows, projections and counter as preparation. Do not update
    /// the provider watermark, reclaim space, run a summarizer, or cache a copy of the transcript.</summary>
    public ScrollUsage Estimate(ProviderProfile provider, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (provider.ContextSize is < 256 or > 32_000_000) throw new ArgumentException("Choose a valid model context size.");
        long count = 0, requests = 0, replies = 0, tools = 0;
        foreach (var row in LiveRows(token))
        {
            token.ThrowIfCancellationRequested();
            var message = Project(row, provider.ContextSize);
            int tokens = _counter.Count(message);
            switch (message.Role)
            {
                case Role.User: requests += tokens; break;
                case Role.Assistant: replies += tokens; break;
                case Role.Tool: tools += tokens; break;
                default: continue;
            }
            count++;
        }
        int archive = BuildBanner(provider.ContextSize) is { } banner ? _counter.Count(banner) : 0;
        token.ThrowIfCancellationRequested();
        return new(count, requests, replies, tools, archive, provider.ContextSize,
            ModelKey(provider) == State.ModelKey ? State.InputTokens : null);
    }

    public string Describe(ScrollUsage usage) =>
        $"{usage.Tokens:N0} / {usage.ContextSize:N0} estimated retained tokens · {usage.Messages:N0} messages\n" +
        $"User {usage.UserTokens:N0} · assistant {usage.AssistantTokens:N0} · tools {usage.ToolTokens:N0} · " +
        $"archive index and summary {usage.ArchiveTokens:N0}\n" +
        "Excludes the next prompt, system instructions, workspace and tool definitions.\n" +
        (usage.LastInputTokens is { } last ? $"Last Scroll input estimate · {last:N0} tokens\n" : "") +
        ArchiveDescription();
}
