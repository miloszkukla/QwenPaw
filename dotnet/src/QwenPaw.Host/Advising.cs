using System.Collections.Concurrent;
using System.Text.Json;
using QwenPaw.Advisor;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Workspace;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    private const string AdvisorHelp = "Enable Advisor in Goals and missions, or use qwenpaw advisor on. " +
        "Use /advisor <task>, /advisor on, /advisor status or /advisor off.";
    private readonly ConcurrentDictionary<(string Agent, string Chat), AdvisorSession> _advisors = new();

    public AdvisorOptions Advice(string agentId)
    {
        if (Store.Setting("advisor:" + Agent(agentId).Id) is not { } json) return new();
        return JsonSerializer.Deserialize<AdvisorOptions>(json, Json)?.Validate()
            ?? throw new InvalidDataException("Invalid advisor settings.");
    }

    public void SaveAdvice(string agentId, AdvisorOptions settings)
    {
        settings.Validate();
        if (settings.Enabled)
        {
            if (settings.AdvisorProviderId != null) Provider(settings.AdvisorProviderId);
            if (settings.WorkerProviderId != null) Provider(settings.WorkerProviderId);
        }
        Store.SetSetting("advisor:" + Agent(agentId).Id, JsonSerializer.Serialize(settings, Json));
        foreach (var key in _advisors.Keys.Where(k => k.Agent == agentId))
            _advisors.TryRemove(key, out _);
    }

    public AdvisorSession? ActiveAdvisor(ChatSpec? chat) =>
        chat == null ? null : _advisors.GetValueOrDefault((chat.AgentId, chat.Id));

    public void EndAdvice(ChatSpec chat) => _advisors.TryRemove((chat.AgentId, chat.Id), out _);

    private void ForgetAdvisor(ChatSpec chat)
    {
        if (chat.Channel != "console" || chat.Source != "chat") return;
        var advisor = ActiveAdvisor(chat) ?? new AdvisorSession(chat.AgentId, chat.Id, Path.Combine(Root, "advisor"));
        advisor.Forget();
        EndAdvice(chat);
    }

    private AdvisorSession Activate(ChatSpec chat)
    {
        if (chat.Channel != "console" || chat.Source != "chat" || chat.Archived)
            throw new InvalidOperationException("Choose an active local chat for Advisor.");
        if (!Advice(chat.AgentId).Enabled) throw new InvalidOperationException(AdvisorHelp);
        if (!Agent(chat.AgentId).ToolsEnabled) throw new InvalidOperationException("Enable agent tools for Advisor.");
        if (Runtime.Find(chat.Id) != null) throw new ChatBusyException();
        if (Loops.List(chat.Id).Any(s => !s.IsTerminal))
            throw new InvalidOperationException("Finish or cancel the current goal or mission before using Advisor.");
        return _advisors.GetOrAdd((chat.AgentId, chat.Id), key => new(key.Agent, key.Chat, Path.Combine(Root, "advisor")));
    }

    public string? AdvisorCommand(ChatSpec chat, string? argument)
    {
        if (argument is null or "" or "help" or "-h") return AdvisorHelp;
        if (argument == "off")
        {
            if (Runtime.Find(chat.Id) != null) throw new ChatBusyException();
            EndAdvice(chat);
            return "Advisor is off for this chat.";
        }
        var config = Advice(chat.AgentId);
        if (!config.Enabled) return AdvisorHelp;
        if (argument is not ("status" or "on" or "transcript")) return null;
        if (argument == "on") Activate(Chat(chat.Id));
        var active = ActiveAdvisor(chat);
        if (argument == "transcript")
            return active == null ? "No active advisor for this chat." : JsonSerializer.Serialize(active.Transcript, Json);
        var primary = chat.ProviderId ?? Agent(chat.AgentId).ProviderId;
        return $"Advisor {(active == null ? "off" : "on")} for this chat · Advisor {config.ResolveAdvisor(primary)} " +
            $"· Worker {config.ResolveWorker(primary)} · Consultations {active?.ConsultsUsed ?? 0}/{config.MaxConsults}" +
            (active?.TranscriptWriteFailed == true ? "\nCould not save the private advisor transcript." : "");
    }

    public LiveRun StartLiteral(string chatId, string input, Attachment[]? files = null, RunOptions? options = null) =>
        StartChatTurn(chatId, input, files, options ?? new(), literal: true);

    private LiveRun StartChatTurn(string chatId, string input, Attachment[]? files, RunOptions options, bool literal = false)
    {
        var chat = Chat(chatId);
        bool requested = !literal && input.StartsWith("/advisor ", StringComparison.Ordinal);
        if (options.DirectSkillOnly && (requested || ActiveAdvisor(chat) != null))
            throw new InvalidOperationException("Turn off Advisor before using Skill only.");
        if (!literal && !requested && ResolveSkill(chat, input) is { } skill)
        {
            if (!skill.HasInput && files is not { Length: > 0 })
                throw new ArgumentException(skill.Preview);
            options = options with { RequiredSkill = new(skill.Name, Persona(chat.AgentId).Language == "zh" ? "zh" : "en") };
        }
        if (requested && files is { Length: > 0 })
            throw new ArgumentException("Turn Advisor on before attaching files.");
        if (requested && AdvisorCommand(chat, input[9..].Trim()) is { } instruction)
            throw new InvalidOperationException(instruction);
        if (requested && (!options.EnableTools || !options.IncludeWorkspace || options.AllowedTools != null))
            throw new InvalidOperationException("Choose full tools before starting Advisor.");
        var session = requested ? Activate(chat) : ActiveAdvisor(chat);
        if (session != null && Advice(chat.AgentId) is { Enabled: true } config)
        {
            if (!options.EnableTools || !options.IncludeWorkspace || options.AllowedTools != null)
                throw new InvalidOperationException("Use /advisor off before switching to a restricted chat mode.");
            var primary = chat.ProviderId ?? Agent(chat.AgentId).ProviderId;
            var worker = Provider(config.ResolveWorker(primary));
            var advisor = Provider(config.ResolveAdvisor(primary));
            options = options with { Advice = new(session, config, worker.Id, advisor.Id, ct => GroundingAsync(chat.AgentId, ct)) };
        }
        else if (session != null) EndAdvice(chat);
        return Runtime.Start(chatId, requested ? input[9..].Trim() : input, files, options);
    }

    private async Task<AdvisorGrounding> GroundingAsync(string agentId, CancellationToken token)
    {
        var files = Workspace(agentId);
        var disabled = Agent(agentId).DisabledTools ?? [];
        string? listing = null, guidance = null;
        if (!disabled.Contains("list_files") && files.Tools.Any(t => t.Name == "list_files" && !t.RequiresApproval) &&
            files.InspectTool(new("advisor-dir", "list_files", """{"path":"."}""")).Decision == WorkspaceGuardDecision.Allow)
        {
            var entries = await Task.Run(() => files.ListFiles(), token).ConfigureAwait(false);
            listing = string.Join('\n', entries.Take(100).Select(e => e.Name + (e.IsDirectory ? "/" : "")));
        }
        if (!disabled.Contains("read_file") && files.Tools.Any(t => t.Name == "read_file" && !t.RequiresApproval) &&
            files.InspectTool(new("advisor-guide", "read_file", """{"file_path":"ADVISOR.md"}""")).Decision == WorkspaceGuardDecision.Allow)
        {
            try { guidance = await files.ReadTextAsync("ADVISOR.md", token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        return new(listing, guidance);
    }
}
