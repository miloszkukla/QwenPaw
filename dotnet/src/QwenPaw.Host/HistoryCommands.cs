using System.Security.Cryptography;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Workspace;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    private sealed record HistoryDump(int Version, string AgentId, string ChatId, string UserId, ChatMessage[] Messages);

    private ChatSpec LocalChat(ChatSpec requested)
    {
        var chat = Chat(requested.Id);
        if (chat.AgentId != requested.AgentId || chat.UserId != requested.UserId || chat.Channel != "console" ||
            chat.Source != "chat" || chat.Archived)
            throw new InvalidOperationException("Choose an active local conversation.");
        return chat;
    }

    public async Task<ChatSpec> NewConversationAsync(ChatSpec previous, CancellationToken token = default)
    {
        using var lease = Runtime.ReserveIdle(previous.Id);
        var chat = LocalChat(previous);
        using var workspace = WorkspaceLease.Acquire(Root, chat.AgentId);
        await Memory(chat.AgentId).CaptureAsync(chat, Store.History(chat.Id), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        EndAdvice(chat);
        return CreateChat(chat.AgentId, providerId: chat.ProviderId);
    }

    private async Task<string> HistoryCommandAsync(ChatSpec requested, string command, string? argument,
        CancellationToken token)
    {
        if (command == "/auto_memory_status")
        {
            var id = Agent(requested.AgentId).Id;
            if (RemoteMemory(id) is { } remote)
                return $"{remote.Label} · automatic recall {(remote.Options.AutoRecall ? "on" : "off")} · " +
                    $"automatic capture {(remote.Options.AutoPersist ? "on" : "off")}." +
                    (RemoteMemoryError(id) is { } message ? "\nLast request failed · " + message : "");
            if (PowerContext(id) is { } backend)
                return $"PowerContext · automatic recall {(backend.Options.AutoRecall ? "on" : "off")} · " +
                    $"automatic capture {(backend.Options.AutoPersist ? "on" : "off")}." +
                    (PowerContextError(id) is { } error ? "\nLast request failed · " + error : "");
            return "Automatic memory capture is " + (Store.Setting("memory-auto:" + id) == "1" ? "on." : "off.") +
                (Store.Setting("memory-error:" + id) is { } problem ? "\nLast capture failed · " + problem : "");
        }
        if (command == "/new")
        {
            if (argument != null) return "Use /new without arguments.";
            var fresh = await NewConversationAsync(requested, token).ConfigureAwait(false);
            return $"New chat {fresh.Id}. The previous chat is still available in history.";
        }
        var chat = LocalChat(requested);
        if (command == "/clear" && argument != "--confirm")
            return "Use /clear --confirm to permanently remove all messages in this chat without saving memory. " +
                "This also ends Advisor and clears the chat’s Scroll state, task history and app links. " +
                "Existing notes, files, usage and explicit exports stay in place.";
        using var lease = Runtime.ReserveIdle(chat.Id);
        string key = "history-dump:" + chat.Id;
        if (command == "/dump_history")
        {
            if (argument != null) throw new ArgumentException("Use /dump_history without a path.");
            var files = new WorkspaceService(Path.Combine(Root, "history-exports"));
            using var output = new MemoryStream();
            await using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                writer.WriteNumber("Version", 1);
                writer.WriteString("AgentId", chat.AgentId);
                writer.WriteString("ChatId", chat.Id);
                writer.WriteString("UserId", chat.UserId);
                writer.WriteStartArray("Messages");
                foreach (var row in Store.Scan(chat.Id))
                {
                    token.ThrowIfCancellationRequested();
                    JsonSerializer.Serialize(writer, row.Message);
                    if (writer.BytesCommitted + writer.BytesPending > WorkspaceService.MaxFileBytes - 2)
                        throw new InvalidOperationException("Chat exceeds the 32 MiB debug export limit. Use a profile export.");
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            byte[] data = output.ToArray();
            string sha = Convert.ToHexStringLower(SHA256.HashData(data));
            string name = sha + ".json";
            await files.WriteBytesAsync(name, data, token).ConfigureAwait(false);
            Store.SetSetting(key, sha);
            return "Private plaintext export with messages, attachments and tool results.\n" + Path.Combine(files.Root, name);
        }
        IReadOnlyList<ChatMessage> replacement = [];
        if (command == "/load_history")
        {
            var digest = Store.Setting(key);
            if (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit))
                throw new InvalidOperationException("Use /dump_history in this chat first.");
            var files = new WorkspaceService(Path.Combine(Root, "history-exports"));
            byte[] data = await files.ReadBytesAsync(digest + ".json", token).ConfigureAwait(false);
            if (Convert.ToHexStringLower(SHA256.HashData(data)) != digest ||
                JsonSerializer.Deserialize<HistoryDump>(data) is not { Version: 1, Messages: not null } dump ||
                dump.ChatId != chat.Id || dump.AgentId != chat.AgentId || dump.UserId != chat.UserId)
                throw new InvalidDataException("This chat’s history export is missing or has changed.");
            if (argument != "--confirm " + digest)
                return $"Replace this chat with {dump.Messages.Length} messages from the last export? " +
                    "Current messages and app links will be removed.\n/load_history --confirm " + digest;
            replacement = dump.Messages;
        }
        if (Loops.List(chat.Id).Any(s => !s.IsTerminal))
            throw new InvalidOperationException("Finish or cancel the current goal or mission before replacing chat history.");
        if (Workflows.Status(chat.Id) is { } workflow && (!workflow.IsTerminal || workflow.Pending != null))
            throw new InvalidOperationException("Finish or cancel the workflow and review any interrupted step before replacing history.");
        token.ThrowIfCancellationRequested();
        await Browser.CloseAsync(chat.AgentId, chat.Id).ConfigureAwait(false);
        await CloseExternalSessionsAsync(chat).ConfigureAwait(false);
        Proactive.Clear(chat.AgentId, chat.Id);
        ForgetAdvisor(chat);
        Store.ReplaceHistory(chat.Id, replacement);
        return command == "/clear" ? "Chat history cleared. No memory was saved." :
            $"Restored {replacement.Count} messages from the verified export.";
    }

    private string LocalCommand(ChatSpec chat, string command, string? argument)
    {
        var agent = Agent(chat.AgentId);
        var selected = Provider(chat.ProviderId ?? agent.ProviderId);
        switch (command)
        {
            case "/model":
                if (argument is "help" or "-h")
                    return "/model · /model list · /model info [provider] · /model provider[:model] · /model reset · /model reasoning [effort|reset]";
                if (argument == "list")
                    return string.Join('\n', Store.Providers().Select(p => $"{p.Id}:{p.Model} · {p.Name}"));
                if (argument == "reasoning" || argument?.StartsWith("reasoning ", StringComparison.Ordinal) == true)
                {
                    var target = LocalChat(chat);
                    var provider = Provider(target.ProviderId ?? agent.ProviderId);
                    if (argument != "reasoning")
                    {
                        var effort = argument[10..].Trim();
                        target = Runtime.SetChatReasoning(target, provider, effort == "reset" ? null : effort);
                    }
                    var preference = ConversationReasoning.Describe(target, provider);
                    var choices = preference.Options.Count == 0 ? "No selectable efforts" :
                        "Options · " + string.Join(", ", preference.Options) + ", reset";
                    return $"{provider.Id}:{provider.Model} · reasoning {preference.EffectiveEffort ?? "default"}" +
                        (preference.Effort == null ? " (inherited)" : "") + "\n" + choices;
                }
                if (argument?.StartsWith("info ", StringComparison.Ordinal) == true)
                    selected = Provider(argument[5..].Trim());
                else if (argument is not (null or "info"))
                {
                    var current = LocalChat(chat);
                    if (argument == "reset") selected = Provider(agent.ProviderId);
                    else
                    {
                        var choice = argument.Split(':', 2);
                        selected = Provider(choice[0]);
                        if (choice.Length > 1 && choice[1] != selected.Model)
                            throw new ArgumentException("Select a configured provider:model from /model list.");
                    }
                    Runtime.SetChatProvider(current, argument == "reset" ? null : selected);
                }
                return $"{selected.Id}:{selected.Model} · {selected.Kind} · {selected.ContextSize:N0} context · " +
                    $"{selected.MaxTokens:N0} output tokens";
            case "/stop":
                if (argument != null) throw new ArgumentException("Use /stop without arguments.");
                var live = Runtime.Find(LocalChat(chat).Id);
                return live != null && Runtime.Stop(chat.Id, live.Snapshot.Info.Id) ? "Stop requested." : "No live run.";
            case "/approval":
                var approval = Runtime.Find(LocalChat(chat).Id)?.Snapshot.Approval;
                if (approval == null) return "No pending approval.";
                if (argument == null)
                    return $"{approval.Call.Name} · {approval.Id}\n{approval.Warning}\n" +
                        $"Review the exact request in the chat before using /approval allow|deny {approval.Id}.";
                if (argument.Split(' ') is not ["allow" or "deny", var id] || id != approval.Id)
                    throw new ArgumentException("Supply allow or deny and the current approval ID.");
                return Tasks.Decide(approval, argument.StartsWith("allow ", StringComparison.Ordinal))
                    ? "Decision recorded." : "This request has expired.";
            case "/skills":
                var skills = Workspace(chat.AgentId).ListSkills().Where(s => s.Enabled).ToArray();
                return skills.Length == 0 ? "No skills enabled." :
                    string.Join('\n', skills.Select(s => $"/[{s.Name}] · {s.Description}")) +
                    "\nSend /[name] for details or /[name] followed by your task to run it.";
            case "/tools":
                if (!agent.ToolsEnabled) return "Agent tools are disabled.";
                IEnumerable<ToolDefinition> tools = WorkspaceTools(chat);
                if (chat is { Channel: "console", Source: "chat", UserId: "local" } &&
                    QwenPaw.Loops.LoopOptions.Load(Store, agent.Id).ToolBatches)
                    tools = tools.Append(Batch.ToolBatch.Definition);
                return "Workspace and memory tools\n" + string.Join('\n', tools
                    .Where(t => agent.DisabledTools?.Contains(t.Name) != true &&
                        (agent.ShellEnabled || t.Name != "execute_shell_command"))
                    .Select(t => t.Name + (t.RequiresApproval ? " · approval" : "")));
            case "/daemon" when argument == "version":
                return $"QwenPaw .NET · {typeof(PawHost).Assembly.GetName().Version} · .NET {Environment.Version}";
            case "/daemon" when argument is not (null or "status"):
                return "Use /daemon status or /daemon version. Service lifecycle is managed by the host.";
            default:
                return $"Agent {agent.Name} · {selected.Id}:{selected.Model} · {Runtime.Active.Count} live runs\n" +
                    $"Local engine {(Models.IsRunning ? "running" : Models.IsReady ? "ready" : "not installed")}";
        }
    }
}
