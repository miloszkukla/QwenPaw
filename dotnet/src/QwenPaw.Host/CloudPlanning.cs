using QwenPaw.CloudPlans;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    public CloudPlanService CloudPlans => new(Store);

    private string? PlanPermission(ChatSpec chat)
    {
        if (chat is not { UserId: "local", Channel: "console", Source: "chat", Archived: false }) return null;
        var permission = Store.Setting("cloud-tools:" + chat.Id);
        return Guid.TryParseExact(permission, "N", out _) ? permission : null;
    }

    public bool CloudPlanToolsEnabled(string chatId) =>
        Store.GetChat(chatId) is { } chat && PlanPermission(chat) != null;

    public void EnableCloudPlanTools(string chatId, bool enabled)
    {
        var chat = Store.GetChat(chatId) ?? throw new KeyNotFoundException("Chat not found.");
        var key = "cloud-tools:" + chatId;
        if (!Store.ReplaceLocalChatSetting(chat, key, Store.Setting(key), enabled ? Guid.NewGuid().ToString("N") : "off"))
            throw new InvalidOperationException("Choose an active local chat and reload its planning settings.");
    }

    private IEnumerable<ToolBinding> PlanTools(ChatSpec chat)
    {
        if (PlanPermission(chat) is not { } permission) yield break;
        var service = new CloudPlanService(Store, draftPermission: permission);
        var revision = service.Load(chat.Id).Revision;
        foreach (var tool in CloudPlanService.Tools)
            yield return new(tool, (call, ct) => service.ExecuteDraftAsync(chat.Id, revision, call, ct))
            {
                Review = _ => PlanPermission(chat) != permission || service.Load(chat.Id).Revision != revision
                    ? new(true, "The planning settings or plan changed. Reload the plan before drafting again.")
                    : new(Message: $"Edit the local plan at revision {revision} and stop for review in Apps → Cloud plans. " +
                        "This saves a draft only. It cannot grant permissions, place orders or provision resources."),
                StopToolsOnSuccess = true
            };
    }
}
