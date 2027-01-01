using System.Security.Cryptography;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime;

// This is an in-memory admission receipt, never a copy of a prompt, provider, agent or tool grant.
internal sealed class FollowUp(object owner, bool scroll, bool interactiveAnswers, bool queued, string configuration,
    string scrollSettings, string? summaryProfile, int runCount)
{
    internal object Owner => owner;
    internal bool UsesScroll => scroll;
    internal bool Queued => queued;
    private string Configuration => configuration;
    private int _closed;
    private string? _reply;
    private string? _tail;

    internal bool Available => Volatile.Read(ref _closed) == 0;
    internal bool Ready => Available && Volatile.Read(ref _tail) != null;
    internal void Close() => Interlocked.Exchange(ref _closed, 1);

    internal RunOptions NextOptions()
    {
        var mode = scroll ? RunOptions.ScrollOnly() :
            new RunOptions(AllowDelegation: false, EnableTools: false, IncludeWorkspace: false);
        return mode with { InteractiveAnswers = interactiveAnswers };
    }

    internal static string Digest<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void CheckProvider(ProviderProfile active, ProviderProfile primary, ProviderProfile? fallback)
    {
        if (!Available || ReferenceEquals(active, primary) || ReferenceEquals(active, fallback)) return;
        var actual = Digest(active);
        if (actual != Digest(primary) && (fallback == null || actual != Digest(fallback))) Close();
    }

    internal void Observe(ChatMessage message)
    {
        if (!Available) return;
        if (message.IsError || message.IsPartial) Close();
        _reply = message is { Role: Role.Assistant, IsError: false, IsPartial: false } &&
            message.ToolCalls is not { Length: > 0 } && !string.IsNullOrWhiteSpace(message.Text)
            ? Digest(message) : null;
    }

    internal void Seal(IPawStore store, RunInfo info)
    {
        if (!Available) return;
        try
        {
            if (info.State == RunState.Completed && _reply != null &&
                store.Scan(info.ChatId, newestFirst: true).FirstOrDefault() is { } last && Digest(last.Message) == _reply)
            {
                Volatile.Write(ref _tail, Digest(last));
                return;
            }
        }
        catch (Exception) { /* A missing checkpoint must not turn a saved answer into a failed run. */ }
        Close();
    }

    // Called with this runtime's admission lock and the cross-process chat lease, before recovery or writes.
    internal void Consume(FollowUp? next, IPawStore store, RunInfo previous, IReadOnlyList<RunInfo> runs)
    {
        if (!Ready || Interlocked.Exchange(ref _closed, 1) != 0 || next == null ||
            !ReferenceEquals(owner, next.Owner) || next.Configuration != configuration || next.UsesScroll != scroll ||
            previous.State != RunState.Completed || runs.Count != runCount || runs.FirstOrDefault() != previous ||
            runs.Any(r => r.State is RunState.Running or RunState.WaitingForApproval) ||
            store.Scan(previous.ChatId, newestFirst: true).FirstOrDefault() is not { } last || Digest(last) != _tail)
            throw Changed();
    }

    internal void CheckSettings(ScrollOptions settings)
    {
        if (Digest(settings) == scrollSettings) return;
        Close();
        if (queued) throw Changed();
    }

    internal void CheckSummary(ProviderProfile summary)
    {
        if (summaryProfile == null || Digest(summary) == summaryProfile) return;
        Close();
        if (queued) throw Changed();
    }

    internal static InvalidOperationException Changed() =>
        new("The preceding run, conversation or settings changed. Review the chat before sending another message.");
}

public sealed partial class PawRuntime
{
    private readonly object _followUpOwner = new();

    /// <summary>Admit one literal follow-up under the original chat lease, at most once per completed predecessor.</summary>
    public LiveRun StartFollowUp(LiveRun previous, string text)
    {
        ArgumentNullException.ThrowIfNull(previous);
        if (string.IsNullOrWhiteSpace(text) || text.Length > 16384 || text.AsSpan().TrimStart().StartsWith("/"))
            throw new ArgumentException("Enter a text follow-up of up to 16384 characters without slash commands.");
        if (previous.FollowUp is not { } receipt || !ReferenceEquals(receipt.Owner, _followUpOwner) ||
            !previous.CanContinueQueue) throw FollowUp.Changed();
        return StartCore(previous.Snapshot.Info.ChatId, text, null, receipt.NextOptions(), null, previous: previous);
    }

    private FollowUp? CaptureFollowUp(ChatSpec chat, AgentProfile agent, ProviderProfile provider,
        ProviderProfile? fallback, IReadOnlyList<ProviderProfile> providers, RunOptions options, string prompt,
        bool queued, int runCount)
    {
        if (chat is not { Channel: "console", Source: "chat", UserId: "local", Archived: false } ||
            !options.Interactive || options.Project != null || options.DirectSkillOnly || options.SelectedToolsOnly ||
            options.Advice != null || options.RequiredSkill != null || options.OnlyShellCommand != null ||
            options.MaxToolCalls != null || options.ScopedTools.Count != 0 || prompt.AsSpan().TrimStart().StartsWith("/"))
            return null;
        bool full = options is { AllowDelegation: true, IncludeWorkspace: true, IncludeWorkspaceContext: true,
            EnableTools: true, AllowedTools: null };
        bool chatOnly = options is { AllowDelegation: false, IncludeWorkspace: false, EnableTools: false,
            AllowedTools: null, VisualEffort: null };
        bool recallOnly = options is { AllowDelegation: false, IncludeWorkspace: false, IncludeWorkspaceContext: true,
            EnableTools: true, VisualEffort: null, AllowedTools: [var tool] } && tool == RecallHistory.Definition.Name;
        if (!full && !chatOnly && !recallOnly) return null;

        var settings = ScrollOptions.Load(_store, chat.AgentId);
        bool scroll = !chatOnly && settings.Enabled && agent.ToolsEnabled &&
            agent.DisabledTools?.Contains(RecallHistory.Definition.Name) != true;
        var summary = settings.SummaryProviderId is { } id ? providers.FirstOrDefault(p => p.Id == id) : null;
        if (settings.SummaryProviderId != null && summary == null) return null;

        // Renaming, pinning the chat in the sidebar and automatic timestamps are presentation changes.
        // Include both configured and effective models, even when a chat-specific effort masks a default.
        var signature = FollowUp.Digest(new
        {
            chat.Id, chat.StorageId, chat.AgentId, chat.SessionId, chat.UserId, chat.Channel, chat.Source,
            chat.CreatedAt, chat.ParentChatId, chat.GroupId, chat.ProviderId, chat.ReasoningPreferences,
            agent, provider, fallback, settings, summary,
            PrimaryProfile = providers.FirstOrDefault(p => p.Id == provider.Id),
            FallbackProfile = fallback == null ? null : providers.FirstOrDefault(p => p.Id == fallback.Id)
        });
        return new(_followUpOwner, scroll, options.InteractiveAnswers, queued, signature, FollowUp.Digest(settings),
            summary == null ? null : FollowUp.Digest(SummaryProvider(settings with { SummaryProviderId = null }, summary)), runCount);
    }

    private ScrollOptions SettingsForRun(LiveRun run, string agentId)
    {
        var settings = ScrollOptions.Load(_store, agentId);
        run.FollowUp?.CheckSettings(settings);
        return run.FollowUp is { Queued: true } ? settings with { AllowCrossAgentRecall = false } : settings;
    }

    private ProviderProfile SummaryForRun(LiveRun run, ScrollOptions settings, ProviderProfile active)
    {
        var summary = SummaryProvider(settings, active);
        run.FollowUp?.CheckSummary(summary);
        return summary;
    }

    private static async Task<ChatMessage> InvokeForegroundAsync(IToolOffload offloads, LiveRun run, ChatSpec chat,
        RunInfo info, ToolBinding binding, ToolCall call, CancellationToken token)
    {
        // A foreground completion returns the original tool message. A detached operation returns a
        // separate receipt, even if the actual work finishes immediately after the handoff.
        Task<ChatMessage>? work = null;
        var tracked = run.FollowUp is { Available: true }
            ? binding with { Execute = (request, ct) => work = binding.Execute(request, ct) } : binding;
        var result = await offloads.InvokeAsync(chat, info, tracked, call,
            pending => run.Update(s => s with { Foreground = pending }), token).ConfigureAwait(false);
        if (work is not { IsCompletedSuccessfully: true } || !ReferenceEquals(await work.ConfigureAwait(false), result))
            run.FollowUp?.Close();
        return result;
    }
}
