using System.Text.Json;
using QwenPaw.Loops;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    [Fact]
    public void IntegrationCatalogIncludesNativeNamesAndTheirApprovalRequirements()
    {
        var tools = _host.ToolCatalog(_host.CurrentAgent.Id).Tools.ToDictionary(item => item.Id, StringComparer.Ordinal);
        string[] approved =
        [
            "set_user_timezone", "create_goal", "schedule_task", "web_search", "web_fetch", "browser", "computer_use",
            "read_document", "create_document", "view_image", "view_audio", "view_video", "send_file_to_user",
            "delegate_external_agent", "a2a_discover", "a2a_call", "chat_with_agent", "submit_to_agent",
            "spawn_subagent", "cancel_agent_task", "proposal_choice", "manage_prd", "creator_project",
            "creator_asset", "creator_propose", "data_list", "data_schema", "data_query", "data_history",
            "data_result", "data_chart", "data_export", "check_auth", "list_folders", "list_messages", "get_message",
            "get_attachment", "search_messages", "create_mailbox", "list_threads", "search_threads", "get_thread",
            "get_mailbox_stats", "send_message", "reply_message", "forward_message", "mark_messages", "move_message",
            "create_folder", "update_thread", "delete_message", "delete_thread"
        ];
        string[] noHostPrompt =
        [
            "list_schedules", "chrome_tab", "a2a_list", "check_agent_task", "list_agent_tasks", "wait_agent_tasks"
        ];
        Assert.All(approved, name => Assert.True(tools[name].RequiresApproval));
        Assert.All(noHostPrompt, name => Assert.False(tools[name].RequiresApproval));
        Assert.Contains("approval in Chrome", tools["chrome_tab"].Description, StringComparison.OrdinalIgnoreCase);
        Assert.All(approved.Concat(noHostPrompt), name =>
        {
            Assert.True(tools[name].Enabled);
            Assert.False(string.IsNullOrWhiteSpace(tools[name].Description));
        });
        Assert.Equal(ToolAvailability.LoopOff, tools["create_goal"].Availability);
        foreach (var id in new[] { "browser", "delegate_external_agent", "a2a_list", "a2a_discover", "a2a_call" })
            Assert.Equal(ToolAvailability.IntegrationOff, tools[id].Availability);
        foreach (var id in new[] { "chrome_tab", "computer_use", "set_user_timezone", "creator_project",
                     "data_list", "manage_prd" })
            Assert.Equal(ToolAvailability.Conditional, tools[id].Availability);
    }

    [Fact]
    public void IntegrationCatalogReadsOnlySavedSwitchesWithoutConnectingOrCreatingAnAgentWorkspace()
    {
        const string id = "catalog-fixture";
        _host.Store.CreateAgent(_host.CurrentAgent with
        {
            Id = id, Name = "Fixture", DisabledTools = ["extension_not_a_native_tool", "web_fetch", "computer_use"]
        });
        string directory = Path.Combine(_root.FullName, "workspaces");
        string[] Entries() => Directory.Exists(directory) ? Directory.GetFileSystemEntries(directory).Order().ToArray() : [];
        var before = Entries();
        // These would fail validation if listing attempted to connect or resolve a destination.
        _host.Store.SetSetting("mcp:" + id, "invalid-connector-fixture");
        _host.Store.SetSetting("acp:" + id, "invalid-runner-fixture");
        _host.Store.SetSetting("cloud-agents:" + id, "invalid-registry-fixture");
        var initial = _host.ToolCatalog(id).Tools.ToDictionary(t => t.Id);
        Assert.DoesNotContain("extension_not_a_native_tool", initial.Keys);
        Assert.False(initial["web_fetch"].Enabled);
        Assert.False(initial["computer_use"].Enabled);
        foreach (var name in new[] { "web_search", "web_fetch", "list_schedules", "schedule_task", "view_audio",
                     "send_message", "check_auth", "read_document", "create_document", "spawn_subagent" })
            Assert.Equal(ToolAvailability.IntegrationOff, initial[name].Availability);

        _host.SaveWebOptions(id, new(SearchEnabled: true, FetchEnabled: true));
        new LoopOptions(CreateGoal: true).Save(_host.Store, id);
        _host.Store.SetSetting("scheduling-tools:" + id, "1");
        _host.Store.SetSetting("team-tools:" + id, "1");
        _host.Store.SetSetting("mail:" + id,
            """{"enable_tools":true,"address":"synthetic@example.invalid","credential_variable":"FIXTURE_VARIABLE"}""");
        var catalog = _host.ToolCatalog(id);
        var tools = catalog.Tools.ToDictionary(t => t.Id);
        Assert.Equal(ToolAvailability.Ready, tools["web_search"].Availability);
        Assert.Equal(ToolAvailability.Ready, tools["web_fetch"].Availability);
        Assert.False(tools["web_fetch"].Enabled);
        Assert.Equal(ToolAvailability.Ready, tools["schedule_task"].Availability);
        Assert.Equal(ToolAvailability.Conditional, tools["create_goal"].Availability);
        Assert.Equal(ToolAvailability.Conditional, tools["spawn_subagent"].Availability);
        Assert.Equal(ToolAvailability.Conditional, tools["send_message"].Availability);
        Assert.Equal(ToolAvailability.IntegrationOff, _host.ToolCatalog("default").Tools.Single(t => t.Id == "web_fetch").Availability);
        string serialized = JsonSerializer.Serialize(catalog.Tools);
        Assert.DoesNotContain("FIXTURE_VARIABLE", serialized);
        Assert.DoesNotContain("synthetic@example.invalid", serialized);
        Assert.Equal(before, Entries());
    }

    [Fact]
    public void MediaAndDocumentGatesFollowTheNativeFileDependencies()
    {
        var agent = _host.CurrentAgent;
        var store = _host.Store;
        store.SetSetting("document-tools:" + agent.Id, "1");
        store.SetSetting("media-tools:" + agent.Id, Guid.NewGuid().ToString("N"));
        var media = new[] { "view_image", "view_audio", "view_video", "send_file_to_user" };
        Dictionary<string, ToolAvailability> Gates() =>
            _host.ToolCatalog(agent.Id).Tools.ToDictionary(t => t.Id, t => t.Availability);
        var enabled = Gates();
        Assert.Equal(ToolAvailability.Ready, enabled["read_document"]);
        Assert.Equal(ToolAvailability.Ready, enabled["create_document"]);
        Assert.All(media, id => Assert.Equal(ToolAvailability.Conditional, enabled[id]));

        store.SaveAgent(agent with { DisabledTools = ["read_file", "write_file"] });
        var individual = Gates();
        Assert.All(media, id => Assert.Equal(ToolAvailability.FileAccess, individual[id]));
        Assert.Equal(ToolAvailability.Ready, individual["read_document"]);
        Assert.Equal(ToolAvailability.Ready, individual["create_document"]);

        store.SetSetting("security:" + agent.Id, """{"denied_tools":["read_file"]}""");
        var deniedRead = Gates();
        Assert.All(media, id => Assert.Equal(ToolAvailability.Security, deniedRead[id]));
        Assert.Equal(ToolAvailability.Security, deniedRead["read_document"]);
        Assert.Equal(ToolAvailability.Ready, deniedRead["create_document"]);

        store.SetSetting("security:" + agent.Id, """{"denied_tools":["write_file"]}""");
        var deniedWrite = Gates();
        Assert.Equal(ToolAvailability.Ready, deniedWrite["read_document"]);
        Assert.Equal(ToolAvailability.Security, deniedWrite["create_document"]);
        store.SetSetting("media-tools:" + agent.Id, "not-a-grant");
        Assert.Equal(ToolAvailability.IntegrationOff, Gates()["view_audio"]);
    }
}
