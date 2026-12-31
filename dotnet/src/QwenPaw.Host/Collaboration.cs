using QwenPaw.Core;
using QwenPaw.Creator;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    public bool TeamTools(string agentId) => Store.Setting("team-tools:" + agentId) == "1";

    public void SetTeamTools(string agentId, bool enabled) =>
        Store.SetSetting("team-tools:" + Agent(agentId).Id, enabled ? "1" : null);

    private string AgentData(string agentId, string area) =>
        Path.Combine(Root, area, Path.GetFileName(Workspace(agentId).Root));

    public CreatorService Creator(string agentId, string? ffmpeg = null) =>
        new(AgentData(agentId, "creator"), Workspace(agentId), ffmpeg);

    public string? CreatorProject(ChatSpec chat) => Store.Setting($"creator-chat:{chat.AgentId}:{chat.Id}");

    public async Task LinkCreatorAsync(string chatId, string? projectId, CancellationToken token = default)
    {
        var chat = Chat(chatId);
        if (chat.Channel != "console" || chat.Archived)
            throw new InvalidOperationException("Choose an active local chat.");
        if (projectId != null) await Creator(chat.AgentId).GetAsync(projectId, token).ConfigureAwait(false);
        Store.SetSetting($"creator-chat:{chat.AgentId}:{chat.Id}", projectId);
    }

    private async Task<IReadOnlyList<ToolBinding>> CreatorToolsAsync(ChatSpec chat, CancellationToken token)
    {
        if (chat.Channel != "console" || CreatorProject(chat) is not { } id) return [];
        var creator = Creator(chat.AgentId);
        var tools = await creator.BindToolsAsync(chat, id, token).ConfigureAwait(false);
        return tools.Select(binding => new ToolBinding(binding.Definition, (call, ct) =>
        {
            if (CreatorProject(chat) != id) throw new InvalidOperationException("The selected Creator project has changed.");
            return binding.Execute(call, ct);
        })).ToArray();
    }
}
