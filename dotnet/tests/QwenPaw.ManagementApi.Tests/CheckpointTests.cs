using System.Net;
using QwenPaw.Core;

namespace QwenPaw.ManagementApi.Tests;

public sealed class CheckpointTests
{
    private const string Root = "workspace/checkpoints";

    [Fact]
    public async Task RestorationRequiresAPreviewMatchingBothTheWorkspaceAndTheSelectedAgent()
    {
        await using var api = await DesktopServer.Open();
        var documents = api.Host.Workspace("default");
        const string file = "docs/report.md";
        await documents.WriteTextAsync(file, "original", DesktopServer.Stop);
        await api.Send(HttpMethod.Post, Root + "/snapshot", new { name = "Foreign", chat_id = api.Other.Id },
            HttpStatusCode.NotFound);
        var saved = await api.Post(Root + "/snapshot", new { name = "Saved" });
        var commit = saved.GetProperty("commit").GetString()!;
        Assert.True((await api.Get(Root + "/status")).GetProperty("has_checkpoints").GetBoolean());
        Assert.False((await api.Get("agents/other/" + Root + "/status")).GetProperty("has_checkpoints").GetBoolean());
        await api.Send(HttpMethod.Post, "agents/other/" + Root + "/restore/preview", new { commit }, HttpStatusCode.NotFound);

        await documents.WriteTextAsync(file, "changed", DesktopServer.Stop);
        await documents.WriteTextAsync("readme.md", "unselected", DesktopServer.Stop);
        var preview = await api.Post(Root + "/restore/preview", new { commit });
        var token = preview.GetProperty("preview_token").GetString();
        Assert.Equal(2, preview.GetProperty("files").GetArrayLength());
        await api.Send(HttpMethod.Post, Root + "/restore", new { commit, preview_token = token, files = new[] { file } },
            HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, Root + "/restore", new
        {
            commit,
            confirm = true,
            preview_token = token,
            files = new[] { "../other/private.md" }
        }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, Root + "/restore", new
        {
            commit,
            confirm = true,
            preview_token = token,
            files = new[] { "readme.md" }
        }, HttpStatusCode.Conflict);

        var request = new { commit, confirm = true, preview_token = token, files = new[] { file } };
        await documents.WriteTextAsync(file, "changed again", DesktopServer.Stop);
        await api.Send(HttpMethod.Post, Root + "/restore", request, HttpStatusCode.Conflict);
        Assert.Equal("changed again", await documents.ReadTextAsync(file, DesktopServer.Stop));
        var refreshed = await api.Post(Root + "/restore/preview", new { commit });
        var result = await api.Post(Root + "/restore",
            request with { preview_token = refreshed.GetProperty("preview_token").GetString() });
        Assert.Equal(1, result.GetProperty("restored").GetInt32());
        Assert.NotEqual(commit, result.GetProperty("pre_restore_commit").GetString());
        Assert.Equal("original", await documents.ReadTextAsync(file, DesktopServer.Stop));
        Assert.Equal("unselected", await documents.ReadTextAsync("readme.md", DesktopServer.Stop));
        var latest = await api.Post(Root + "/restore/preview", new { commit });
        await api.Post(Root + "/restore", new
        {
            commit,
            confirm = true,
            preview_token = latest.GetProperty("preview_token").GetString(),
            files = new[] { "readme.md" },
            allow_deletes = true
        });
        Assert.False(File.Exists(Path.Combine(documents.Root, "readme.md")));
        Assert.Empty(api.Model.Requests);
    }

    [Fact]
    public async Task ConversationAnchorsCanReopenOnlyTheirOwnLocalChat()
    {
        await using var api = await DesktopServer.Open();
        api.Host.Store.Append(api.Chat.Id, new ChatMessage(Role.User, "A remembered turn"));
        var saved = await api.Post(Root + "/snapshot", new { name = "Before", session_id = api.Chat.SessionId });
        var commit = saved.GetProperty("commit").GetString();
        var node = (await api.Get(Root + "/graph")).GetProperty("nodes")[0];
        Assert.Equal(api.Chat.Id, node.GetProperty("chat_id").GetString());
        Assert.Equal("snap", node.GetProperty("kind").GetString());
        await api.Send(HttpMethod.Post, Root + "/reopen", new { commit }, HttpStatusCode.BadRequest);
        var copy = await api.Post(Root + "/reopen", new { commit, confirm = true });
        var id = copy.GetProperty("chat_id").GetString()!;
        Assert.NotEqual(api.Chat.Id, id);
        Assert.Equal(api.Chat.Id, copy.GetProperty("parent_chat_id").GetString());
        Assert.Equal("A remembered turn", Assert.Single(api.Host.Store.History(id)).Text);
    }

    [Fact]
    public async Task CheckpointAutomationAndCleanupRequireExplicitOwnerDecisions()
    {
        await using var api = await DesktopServer.Open();
        await api.Send(HttpMethod.Patch, Root + "/auto", new { enabled = true }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Patch, Root + "/auto", new { enabled = true, confirm = true, debounce_seconds = 3 });
        Assert.True((await api.Get(Root + "/status")).GetProperty("auto_enabled").GetBoolean());
        var settings = await api.Send(HttpMethod.Patch, Root + "/gc/settings", new
        {
            gc_keep_count = 3,
            gc_keep_days = 7,
            pre_restore_retention_days = 30,
            confirm = true
        });
        Assert.Equal(3, settings.GetProperty("gc_keep_count").GetInt32());
        await api.Send(HttpMethod.Patch, Root + "/gc/settings", new { gc_keep_count = -1, confirm = true },
            HttpStatusCode.BadRequest);
        await api.Post(Root + "/snapshot", new { name = "First" });
        var plan = await api.Post(Root + "/gc/preview", new { compact = true });
        await api.Send(HttpMethod.Post, Root + "/gc", new { preview_token = plan.GetProperty("preview_token").GetString() },
            HttpStatusCode.BadRequest);
        var applied = await api.Post(Root + "/gc", new
        {
            confirm = true,
            compact = true,
            preview_token = plan.GetProperty("preview_token").GetString()
        });
        Assert.Equal(0, applied.GetProperty("removed").GetInt32());
        var reset = await api.Post(Root + "/reset/preview");
        var token = reset.GetProperty("preview_token").GetString();
        await api.Send(HttpMethod.Delete, Root, new { preview_token = token }, HttpStatusCode.BadRequest);
        await api.Post(Root + "/snapshot", new { name = "Second" });
        await api.Send(HttpMethod.Delete, Root, new { preview_token = token, confirm = true }, HttpStatusCode.Conflict);
        reset = await api.Post(Root + "/reset/preview");
        var result = await api.Send(HttpMethod.Delete, Root,
            new { confirm = true, preview_token = reset.GetProperty("preview_token").GetString() });
        Assert.Equal(2, result.GetProperty("removed").GetInt32());
        Assert.False((await api.Get(Root + "/status")).GetProperty("has_checkpoints").GetBoolean());
    }
}
