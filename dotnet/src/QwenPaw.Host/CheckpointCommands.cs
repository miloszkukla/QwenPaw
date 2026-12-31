using System.Globalization;
using QwenPaw.Checkpoints;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    private readonly HashSet<Task> _captures = [];
    private readonly CancellationTokenSource _captureStop = new();

    private const string CheckpointHelp = """
        /checkpoint auto [on|off]
        /checkpoint snapshot [name]
        /checkpoint timeline [--limit=N]
        /checkpoint restore <target> [--confirm]
        /checkpoint gc [--compact] [--confirm <preview-token>]
        /checkpoint reset [--confirm <preview-token>]
        Use an ID, a unique prefix of seven or more characters, a name or #index.
        Restoring a chat creates an independent branch. For files use Workspace → Checkpoints.
        """;

    public string? CheckpointError(string agentId) => Store.Setting("checkpoint-error:" + Agent(agentId).Id);

    private void QueueCheckpoint(ChatSpec chat, RunInfo completed)
    {
        if (!Directory.Exists(Path.Combine(Root, "checkpoints"))) return;
        var service = Checkpoints(chat.AgentId);
        if (!service.HasSettings) return;
        lock (_captures)
        {
            _captures.RemoveWhere(t => t.IsCompleted);
            _captures.Add(Task.Run(async () =>
            {
                string key = "checkpoint-error:" + chat.AgentId;
                try
                {
                    if (Store.GetChat(chat.Id) is not { Archived: false }) return;
                    var row = Store.Messages(chat.Id, limit: 1).SingleOrDefault();
                    if (row?.RunId != completed.Id || row.Message is not { Role: Role.Assistant, IsPartial: false }) return;
                    var point = await service.TryAutoSnapshotAfterTurnAsync(null, new(chat.Id, row.Message.Id),
                        _captureStop.Token).ConfigureAwait(false);
                    if (point != null) Store.SetSetting(key, null);
                }
                catch (OperationCanceledException) when (_captureStop.IsCancellationRequested) { }
                catch (Exception ex) { Store.SetSetting(key, ex.Message); }
            }));
        }
    }

    public Task FlushCheckpointsAsync()
    {
        lock (_captures) return Task.WhenAll(_captures);
    }

    private async Task FinishCheckpointsAsync()
    {
        _captureStop.CancelAfter(TimeSpan.FromSeconds(5));
        try { await FlushCheckpointsAsync().ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Could not save final checkpoint: {0}", ex.Message); }
        finally { _captureStop.Dispose(); }
    }

    public Task<CheckpointInfo> SnapshotAsync(string agentId, string name, string? chatId = null,
        CancellationToken token = default)
    {
        ConversationAnchor? anchor = null;
        if (chatId != null)
        {
            var chat = Chat(chatId);
            if (chat.AgentId != agentId || chat.Channel != "console" || chat.Source != "chat")
                throw new InvalidOperationException("Choose a local conversation belonging to this agent.");
            if (Runtime.Find(chat.Id) != null || Store.Runs(chatId).Any(r =>
                r.State is RunState.Running or RunState.WaitingForApproval)) throw new ChatBusyException();
            var row = Store.Messages(chatId, limit: 1).SingleOrDefault();
            if (row?.Message is { IsPartial: false } message) anchor = new(chatId, message.Id);
        }
        return Checkpoints(agentId).SnapshotConversationAsync(name, anchor, token);
    }

    public async Task<ChatSpec> ReopenCheckpointAsync(string agentId, string target, string? userId = null,
        CancellationToken token = default)
    {
        var item = await Checkpoints(agentId).ResolveTargetAsync(target, token).ConfigureAwait(false);
        if (item.Conversation is not { } anchor)
            throw new InvalidOperationException("This snapshot contains workspace files only.");
        var chat = Store.GetChat(anchor.ChatId);
        if (chat == null || chat.AgentId != agentId || chat.Source != "chat" || chat.Channel != "console" ||
            (userId != null && userId != chat.UserId) || Store.GetMessage(chat.Id, anchor.MessageId) == null)
            throw new InvalidOperationException("The saved conversation is unavailable in this profile.");
        token.ThrowIfCancellationRequested();
        return Store.Fork(chat.Id, anchor.MessageId, "Restored · " + chat.Name);
    }

    private async Task<string> CheckpointCommandAsync(ChatSpec chat, string? argument, CancellationToken token)
    {
        if (chat is not { Channel: "console", Source: "chat" })
            throw new InvalidOperationException("Choose a local chat for workspace checkpoints.");
        var service = Checkpoints(chat.AgentId);
        var parts = (argument ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        switch (parts)
        {
            case [] or ["help"]:
                return CheckpointHelp;
            case ["auto"] or ["auto", "on" or "off"]:
                var config = await service.GetOptionsAsync(token).ConfigureAwait(false);
                if (parts.Length == 2)
                    config = await service.SetOptionsAsync(config with { Automatic = parts[1] == "on" }, token)
                        .ConfigureAwait(false);
                return $"Automatic checkpoints {(config.Automatic ? "on" : "off")} · keep {config.KeepCount} recent " +
                    $"or {config.KeepDays} days · maximum {config.MaxAutomatic}" +
                    (CheckpointError(chat.AgentId) is { } error ? "\nLast capture failed · " + error : "");
            case ["snapshot", .. var words]:
                var title = words.Length == 0 ? $"Workspace · {DateTime.Now:g}" : string.Join(' ', words);
                var point = await SnapshotAsync(chat.AgentId, title, chat.Id, token).ConfigureAwait(false);
                return $"Saved {point.Name} · {point.FileCount} files · {point.Id}";
            case ["timeline", .. var switches] when switches.Length <= 1:
                int limit = switches switch
                {
                    [] => 20, ["--all"] => 200,
                    [var flag] when flag.StartsWith("--limit=", StringComparison.Ordinal) =>
                        int.Parse(flag[8..], CultureInfo.InvariantCulture),
                    _ => throw new ArgumentException(CheckpointHelp)
                };
                if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit), "Use a limit from 1 to 200.");
                var entries = await service.TimelineAsync(limit, token).ConfigureAwait(false);
                return entries.Count == 0 ? "No checkpoints yet." : string.Join('\n', entries.Select(e =>
                    $"#{e.Index} · {e.Id[..12]} · {e.CreatedUtc.LocalDateTime:g} · {e.Name}" +
                    (e.Conversation == null ? "" : " · Chat") + (e.IsHead ? " · HEAD" : "")));
            case ["restore", .. var choice] when choice.Length != 0:
                bool confirm = choice[^1] == "--confirm";
                string target = string.Join(' ', confirm ? choice[..^1] : choice);
                var preview = await service.PreviewRestoreAsync(target, token).ConfigureAwait(false);
                if (confirm)
                {
                    var fork = await ReopenCheckpointAsync(chat.AgentId, preview.Target.Id, chat.UserId, token)
                        .ConfigureAwait(false);
                    return $"Reopened {fork.Name} in chat {fork.Id}. Workspace files are unchanged.";
                }
                return $"{preview.Target.Name} · {preview.Changes.Count} workspace changes\n" +
                    (preview.Target.Conversation == null ? "This snapshot contains files only." :
                        $"Reopen as a new chat with /checkpoint restore {preview.Target.Id} --confirm") +
                    "\nReview individual files in Workspace → Checkpoints.";
            case ["gc" or "reset", .. var flags]:
                bool reset = parts[0] == "reset";
                bool compact = !reset && flags is ["--compact", ..];
                if (compact) flags = flags[1..];
                if (flags is ["--confirm", var key])
                {
                    int removed = reset ? await service.ResetAsync(key, token).ConfigureAwait(false)
                        : await service.ApplyCleanupAsync(key, compact, token).ConfigureAwait(false);
                    return $"Removed {removed} checkpoints. Workspace files and conversations are unchanged.";
                }
                if (flags.Length != 0) return CheckpointHelp;
                var plan = reset ? await service.PreviewResetAsync(token).ConfigureAwait(false)
                    : await service.PreviewCleanupAsync(compact, token).ConfigureAwait(false);
                return $"Remove {plan.Remove.Count} checkpoints ({plan.Bytes:N0} bytes) · keep {plan.Kept}\n" +
                    (reset ? "Reset also disables automatic capture.\n" : "") +
                    $"/checkpoint {parts[0]}{(compact ? " --compact" : "")} --confirm {plan.Token}";
            default:
                return CheckpointHelp;
        }
    }
}
