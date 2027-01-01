using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Visual;

public sealed partial class VisualCompactService
{
    private sealed record ModelKey(string Id, ProviderKind Kind, string BaseUrl, string Model, string? KeyVariable)
    {
        internal static ModelKey Of(ProviderProfile provider) =>
            new(provider.Id, provider.Kind, provider.BaseUrl, provider.Model, provider.KeyVariable);
    }

    private sealed class ProbeState
    {
        public volatile bool Verified;
    }

    private readonly ConcurrentDictionary<ModelKey, ProbeState> probes = new();

    public bool SupportsImages(ProviderProfile provider) =>
        probes.TryGetValue(ModelKey.Of(provider), out var state) && state.Verified;

    public void Invalidate(ProviderProfile provider) => probes.TryRemove(ModelKey.Of(provider), out _);

    /// <summary>Send one isolated challenge through a trusted host callback. No model is contacted implicitly.</summary>
    public async Task<bool> ProbeAsync(ProviderProfile provider,
        Func<ChatMessage, CancellationToken, Task<string>> respond, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(respond);
        cancellationToken.ThrowIfCancellationRequested();
        if (provider.TextOnlyTransport) return false;
        var key = ModelKey.Of(provider);
        var attempt = new ProbeState();
        probes[key] = attempt;
        if (string.IsNullOrWhiteSpace(provider.Model) || string.IsNullOrWhiteSpace(provider.Id)) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            string code = RandomNumberGenerator.GetString("ACDEFGHJKMNPQRTUVWXY346789", 6);
            byte[] png = await Task.Run(() => VisualRenderer.Challenge(code, budget.Token), budget.Token).ConfigureAwait(false);
            var prompt = new ChatMessage(Role.User,
                "Read the six characters printed in this image. Reply with exactly those characters, without spaces or commentary.",
                Attachments: [new Attachment("image.png", "image/png", Convert.ToBase64String(png))]);
            string answer = await respond(prompt, budget.Token).WaitAsync(budget.Token).ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            attempt.Verified = string.Equals(answer?.Trim(), code, StringComparison.OrdinalIgnoreCase);
            return attempt.Verified && probes.TryGetValue(key, out var current) && ReferenceEquals(current, attempt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>Use an existing provider loop for the explicit probe, with no chat history, tools or fallback.</summary>
    public Task<bool> ProbeAsync(ProviderProfile provider, IAgentLoop loop, CancellationToken cancellationToken = default,
        string? agentId = null)
    {
        ArgumentNullException.ThrowIfNull(loop);
        return ProbeAsync(provider, async (prompt, token) =>
        {
            var request = new TurnRequest(provider with { MaxTokens = Math.Clamp(provider.MaxTokens, 16, 256) },
                [prompt], [], MaxSteps: 1, AgentId: agentId);
            var text = new StringBuilder();
            string? final = null;
            await foreach (var item in loop.RunAsync(request, (_, _) =>
                throw new InvalidOperationException("The visual challenge does not permit tools."), token)
                .WithCancellation(token).ConfigureAwait(false))
            {
                if (item.ActiveProvider != null && ModelKey.Of(item.ActiveProvider) != ModelKey.Of(provider))
                    return "";
                if (item.Kind == TurnEventKind.Text)
                {
                    if (text.Length + item.Text?.Length > 256) return "";
                    text.Append(item.Text);
                }
                if (item.Message != null)
                {
                    if (item.Message is not { Role: Role.Assistant, IsError: false, IsPartial: false } ||
                        item.Message.ToolCalls is { Length: > 0 } || final != null)
                        return "";
                    final = item.Message.Text;
                }
            }
            return final ?? text.ToString();
        }, cancellationToken);
    }
}
