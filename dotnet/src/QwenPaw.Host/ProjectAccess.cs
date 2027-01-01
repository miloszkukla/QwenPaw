using System.Text.Json;
using QwenPaw.Coding;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Workspace;

namespace QwenPaw.Host;

/// <summary>A trusted local caller's explicit choice. Never serialize this or reconstruct it from a chat.</summary>
public sealed class ProjectAccess : IDisposable
{
    private readonly Func<bool> _selected;
    private readonly WorkspaceService _policy;
    private readonly GitProject _project;
    private int _closed;
    internal PawHost Owner { get; }
    internal string AgentId { get; }
    public string Directory => _project.Root;

    internal ProjectAccess(PawHost owner, string agentId, string directory, Func<bool>? stillSelected)
    {
        Owner = owner;
        AgentId = agentId;
        string? policy = owner.Store.Setting("security:" + agentId);
        _policy = owner.Workspace(agentId);
        _selected = () => (stillSelected == null || stillSelected()) &&
            policy == owner.Store.Setting("security:" + agentId);
        _project = new ProjectSelection(_policy.Root).OpenForTurn(Path.GetFullPath(directory), owner.Root,
            _policy.IsProtected, Current);
        try
        {
            if (!Current()) throw new InvalidOperationException("The selected project or protection settings changed.");
        }
        catch { _project.Dispose(); throw; }
    }

    private bool Current() => Volatile.Read(ref _closed) == 0 && _selected();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) _project.Dispose();
    }

    internal IReadOnlyList<ToolBinding> Start(ChatSpec chat)
    {
        if (chat.AgentId != AgentId || chat is not { Channel: "console", Source: "chat", UserId: "local", Archived: false } ||
            !Current() || Owner.ActiveAdvisor(chat) != null)
            throw new InvalidOperationException("Choose the current project in a local chat with Advisor off.");

        bool Available() => Current() && Owner.Store.GetChat(chat.Id) is
            { Channel: "console", Source: "chat", UserId: "local", Archived: false } saved &&
            saved.AgentId == AgentId && saved.StorageId == chat.StorageId && saved.SessionId == chat.SessionId;
        bool Enabled(AgentProfile agent, string name, string mapped) => agent.ToolsEnabled &&
            agent.DisabledTools?.Contains(name) != true && agent.DisabledTools?.Contains(mapped) != true &&
            _policy.Tools.Any(t => t.Name == mapped);

        var agent = Owner.Agent(AgentId);
        var tools = new List<ToolBinding>();
        foreach (var binding in new ProjectFileTools(_project, Available).Bindings)
        {
            string name = binding.Definition.Name;
            string mapped = name switch
            {
                "project_list" => "list_files",
                "project_read" => "read_file",
                "project_replace" => "edit_file",
                "project_create" => "write_file",
                _ => throw new InvalidOperationException("Unknown project operation.")
            };
            if (!Enabled(agent, name, mapped)) continue;
            ToolReview Review(ToolCall call)
            {
                if (call.Name != name || !Available() || !Enabled(Owner.Agent(AgentId), name, mapped))
                    return new(true, "Project access changed. Review the project and tool settings.");
                var result = binding.Review!(call);
                if (result.Blocked) return result;
                return AllowedByFilePolicy(call, mapped) ? result : new(true, "This operation is blocked by a file rule.");
            }
            tools.Add(binding with
            {
                Review = Review,
                Execute = (call, token) => Review(call) is { Blocked: true } denied
                    ? Task.FromResult(new ChatMessage(Role.Tool, denied.Message ?? "Project access denied.",
                        ToolCallId: call.Id, ToolName: call.Name, IsError: true))
                    : binding.Execute(call, token)
            });
        }
        if (tools.Count == 0) throw new InvalidOperationException("Enable file tools for this agent before using a project.");
        return tools;
    }

    // Reuse the corresponding workspace argument rules. Project paths are resolved only
    // by the protected editor, never relative to the agent's private workspace.
    private bool AllowedByFilePolicy(ToolCall call, string mapped)
    {
        using var args = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var equivalent = new Dictionary<string, object>();
        foreach (var item in args.RootElement.EnumerateObject())
        {
            if (item.Name == "snapshot") continue;
            string key = item.Name switch
            {
                "path" when mapped != "list_files" => "file_path",
                "text" => "content",
                _ => item.Name
            };
            equivalent.Add(key, item.Value);
        }
        var alias = call with { Name = mapped, Arguments = JsonSerializer.Serialize(equivalent) };
        return _policy.InspectFilePolicy(alias).Decision != WorkspaceGuardDecision.Deny;
    }
}

public sealed partial class PawHost
{
    public ProjectAccess OpenProject(string agentId, string directory, Func<bool>? stillSelected = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Agent(agentId).ToolsEnabled) throw new InvalidOperationException("Enable tools before using a project.");
        return new(this, agentId, directory, stillSelected);
    }

    /// <summary>Starts a literal message. Command handling belongs to the interactive surface.</summary>
    public LiveRun StartProjectTurn(ProjectAccess project, string chatId, string prompt, Attachment[]? files = null)
    {
        if (!ReferenceEquals(project.Owner, this)) throw new InvalidOperationException("Use the profile that opened the project.");
        var chat = Chat(chatId);
        return Runtime.StartProject(chat, prompt, files, project.Start(chat));
    }
}
