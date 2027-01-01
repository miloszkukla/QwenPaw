using System.Net;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.ManagementApi.Tests;

public sealed class SettingsTests
{
    [Fact]
    public async Task ScrollToolPreviewChangesAreValidatedAndKeepTheSavedByteLimit()
    {
        await using var api = await DesktopServer.Open();
        const string path = "agents/default/config/scroll";
        var saved = await api.Send(HttpMethod.Patch, path, new { prune_tool_results = false, tool_preview_bytes = 700 });
        Assert.False(saved.GetProperty("prune_tool_results").GetBoolean());
        await api.Send(HttpMethod.Patch, path, new { prune_tool_results = true, recall_page_bytes = 511 }, HttpStatusCode.BadRequest);
        Assert.False(ScrollOptions.Load(api.Host.Store, "default").PruneToolResults);
        Assert.True(ScrollOptions.Load(api.Host.Store, "other").PruneToolResults);
        await api.Send(HttpMethod.Patch, path, new { prune_tool_results = true });
        Assert.Equal(700, ScrollOptions.Load(api.Host.Store, "default").ToolPreviewBytes);
    }

    [Fact]
    public async Task OwnerEndpointCanShortenButCannotWidenTheScrollRecallPeriod()
    {
        await using var api = await DesktopServer.Open();
        const string path = "agents/default/config/scroll";
        var changed = await api.Send(HttpMethod.Patch, path, new { history_retention_days = 30 });
        Assert.Equal(30, changed.GetProperty("history_retention_days").GetInt32());
        await api.Send(HttpMethod.Put, path, new { history_retention_days = 8 });
        foreach (var days in new[] { 0, 9 })
            await api.Send(HttpMethod.Patch, path, new { history_retention_days = days }, HttpStatusCode.Forbidden);
        foreach (var days in new[] { -1, 36501 })
            await api.Send(HttpMethod.Put, path, new { history_retention_days = days }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Patch, path, new { generate_summaries = false });
        Assert.Equal(8, ScrollOptions.Load(api.Host.Store, "default").HistoryRetentionDays);
        Assert.Equal(0, ScrollOptions.Load(api.Host.Store, "other").HistoryRetentionDays);
    }

    [Fact]
    public async Task ScrollOptionsAreAgentLocalAndCannotEscalateRecall()
    {
        await using var api = await DesktopServer.Open();
        const string path = "agents/default/config/scroll";
        var changed = await api.Send(HttpMethod.Patch, path, new
        {
            trigger_ratio = 0.7,
            reserve_ratio = 0.15,
            summary_provider_id = "fixture",
            tool_preview_bytes = 700,
            recall_page_bytes = 1800
        });
        Assert.Equal(0.7, changed.GetProperty("trigger_ratio").GetDouble());
        Assert.Equal("fixture", ScrollOptions.Load(api.Host.Store, "default").SummaryProviderId);
        Assert.Equal(0.8, (await api.Get("agents/other/config/scroll")).GetProperty("trigger_ratio").GetDouble());
        await api.Send(HttpMethod.Put, path, new { reserve_ratio = 0.9 }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Put, path, new { summary_provider_id = "missing" }, HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Put, path, new { allow_cross_agent_recall = true }, HttpStatusCode.Forbidden);
        await api.Send(HttpMethod.Put, path, """{"summary_provider_id":null}""");
        var saved = ScrollOptions.Load(api.Host.Store, "default");
        Assert.Null(saved.SummaryProviderId);
        Assert.Equal(0.15, saved.ReserveRatio);
        Assert.False(saved.AllowCrossAgentRecall);
        Assert.Empty(api.Model.Requests);
    }

    [Fact]
    public async Task ProactiveOptInRequiresAnExplicitLocalChatAndNeverTicksTheGenerator()
    {
        await using var api = await DesktopServer.Open();
        string path = $"chats/{api.Chat.Id}/proactive";
        var body = new { enabled = true, idle_minutes = 2, confirm = true };
        Assert.False((await api.Get(path)).GetProperty("enabled").GetBoolean());
        await api.Send(HttpMethod.Put, path, new { enabled = true }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Put, "agents/other/" + path, body, HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Put, path, body);
        Assert.True(api.Host.Proactive.Status("default", api.Chat.Id).Enabled);
        Assert.Equal(2, (await api.Get(path)).GetProperty("idle_minutes").GetInt32());
        var external = ChatSpec.Create("default", userId: "visitor");
        api.Host.Store.SaveChat(external);
        await api.Send(HttpMethod.Put, $"chats/{external.Id}/proactive", body, HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Post, path + "/cancel", expected: HttpStatusCode.BadRequest);
        var cancelled = await api.Post(path + "/cancel", new { confirm = true });
        Assert.False(cancelled.GetProperty("cancelled").GetBoolean());
        await api.Send(HttpMethod.Put, path, new { enabled = false });
        Assert.False(api.Host.Proactive.Status("default", api.Chat.Id).Enabled);
        Assert.Empty(api.Model.Requests);
    }

    [Fact]
    public async Task AdvisorConfigurationAndSessionsUseApprovedModelPairsAndExposeNoTranscript()
    {
        await using var api = await DesktopServer.Open();
        const string path = "advisor-mode";
        var settings = await api.Get(path);
        Assert.False(settings.GetProperty("enabled").GetBoolean());
        Assert.Equal("fixture", settings.GetProperty("main_model").GetProperty("provider_id").GetString());
        await api.Send(HttpMethod.Post, path, new { enabled = true }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, path, new
        {
            enabled = true,
            confirm = true,
            advisor_model = new { provider_id = "fixture", model = "other" }
        }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, path, new { advisor_model = new { provider_id = "fixture", model = "small", key = "raw" } },
            HttpStatusCode.BadRequest);
        var updated = await api.Post(path, new
        {
            enabled = true,
            confirm = true,
            plan_enabled = false,
            followup_enabled = false,
            advisor_model = new { provider_id = "fixture", model = "small" },
            intervention = new { max_interventions = 1 }
        });
        Assert.Equal(1, updated.GetProperty("intervention").GetProperty("max_interventions").GetInt32());
        Assert.False((await api.Get("agents/other/" + path)).GetProperty("enabled").GetBoolean());
        var selection = new { chat_id = api.Chat.Id, confirm = true };
        await api.Send(HttpMethod.Post, "agents/other/" + path + "/session/start", selection, HttpStatusCode.NotFound);
        var session = await api.Post(path + "/session/start", selection);
        Assert.True(session.GetProperty("active").GetBoolean());
        Assert.NotNull(api.Host.ActiveAdvisor(api.Chat));
        var state = await api.Get(path + "/session?chat_id=" + api.Chat.Id);
        Assert.False(state.TryGetProperty("transcript", out _));
        Assert.False(state.TryGetProperty("exchanges", out _));
        await api.Send(HttpMethod.Post, path + "/session/exit", selection, HttpStatusCode.NoContent);
        Assert.Null(api.Host.ActiveAdvisor(api.Chat));
        await api.Post(path, """{"advisor_model":null,"confirm":true}""");
        Assert.Null(api.Host.Advice("default").AdvisorProviderId);
        Assert.Empty(api.Model.Requests);
    }

    [Fact]
    public async Task ConversationTextCannotActAsAnOwnerCommand()
    {
        await using var api = await DesktopServer.Open();
        string path = $"chats/{api.Chat.Id}/runs";
        var literal = await api.Post(path, new { prompt = "/goal do something" });
        var id = literal.GetProperty("run_id").GetString()!;
        Assert.Equal(RunState.Completed, (await api.Finished(id)).State);
        Assert.Empty(api.Host.Loops.List(api.Chat.Id));
        Assert.Equal("/goal do something", Assert.Single(api.Model.Requests).History.Last(m => m.Role == Role.User).Text);
    }
}
