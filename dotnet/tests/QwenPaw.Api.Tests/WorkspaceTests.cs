using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Api.Tests;

public sealed class WorkspaceTests
{
    [Fact]
    public async Task Utf8ChunksPreserveScalarsAndConditionalSavesRejectAStaleRevision()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        const string url = "workspace/file-content?path=docs/note.md";
        const string original = "A猫😀B";
        using var created = await host.Http.PutAsJsonAsync(url, new { content = original }, token);
        created.EnsureSuccessStatusCode();
        var etag = created.Headers.ETag!.Tag;
        var meta = await host.Get("workspace/file-metadata?path=docs/note.md");
        Assert.Equal(etag, meta.GetProperty("etag").GetString());
        var listing = await host.Get("workspace/tree?path=docs&limit=1");
        Assert.Equal("docs/note.md", listing.GetProperty("entries")[0].GetProperty("path").GetString());

        var first = await host.Get(url + "&offset=0&limit=2");
        Assert.Equal("A猫", first.GetProperty("content").GetString());
        Assert.Equal(4, first.GetProperty("next_offset").GetInt32());
        var next = await host.Get(url + "&offset=4&limit=6");
        Assert.Equal("😀B", next.GetProperty("content").GetString());
        Assert.True(next.GetProperty("eof").GetBoolean());
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable,
            (await host.Http.GetAsync(url + "&offset=11", token)).StatusCode);

        host.Http.DefaultRequestHeaders.IfMatch.Add(created.Headers.ETag);
        using var update = await host.Http.PutAsJsonAsync(url, new { content = "new" }, token);
        Assert.True(update.IsSuccessStatusCode);
        Assert.NotEqual(etag, update.Headers.ETag!.Tag);
        using var stale = await host.Http.PutAsJsonAsync(url, new { content = "stale" }, token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var bytes = await host.Http.GetByteArrayAsync("workspace/file-download?path=docs/note.md", token);
        Assert.Equal("new", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public async Task DeniedPathsAndInvalidRootsRemainInsideTheSelectedWorkspace()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        var outside = Path.Combine(host.Profile, "workspaces", "outside.md");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        await File.WriteAllTextAsync(outside, "unrelated", token);
        foreach (var path in new[] { "../outside.md", outside, ".private/hidden", "settings.json", "sub/../../outside.md" })
        {
            var url = "workspace/file-content?path=" + Uri.EscapeDataString(path);
            using var write = await host.Http.PutAsJsonAsync(url, new { content = "bad" }, token);
            Assert.Contains(write.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.Forbidden });
            using var read = await host.Http.GetAsync(url, token);
            Assert.DoesNotContain("unrelated", await read.Content.ReadAsStringAsync(token));
            Assert.False(read.IsSuccessStatusCode);
        }
        Assert.Equal("unrelated", await File.ReadAllTextAsync(outside, token));
        var root = await host.Http.GetAsync("workspace/tree?root=another-project", token);
        Assert.Equal(HttpStatusCode.BadRequest, root.StatusCode);
        var other = await host.Http.GetAsync("agents/unknown/workspace/tree", token);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Fact]
    public async Task MarkdownMemorySkillsAndToolsRoundTripPerAgent()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        foreach (var path in new[] { "workspace/files/AGENTS.md", "workspace/memory/today.md" })
        {
            var write = await host.Http.PutAsJsonAsync(path, new { content = "orchid #plants" }, token);
            write.EnsureSuccessStatusCode();
            Assert.Equal("orchid #plants", (await host.Get(path)).GetProperty("content").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await host.Http.GetAsync("agents/other/" + path, token)).StatusCode);
        }
        var daily = await host.Get("workspace/memory?section=daily");
        Assert.Equal("memory/today.md", daily[0].GetProperty("path").GetString());
        var matches = await host.Get("workspace/memory-search?q=orchid");
        Assert.Contains(matches.EnumerateArray(), m => m.GetProperty("path").GetString() == "memory/today.md");

        var body = new { name = "plant-care", content = "# Plant care\nCheck moisture." };
        Assert.False((await host.Post("skills", body)).GetProperty("enabled").GetBoolean());
        await host.Post("skills/plant-care/enable", new { });
        var enabled = await host.Get("skills/plant-care");
        Assert.True(enabled.GetProperty("enabled").GetBoolean());
        Assert.Equal(body.content, enabled.GetProperty("content").GetString());
        var changed = await host.Http.PutAsJsonAsync("skills/save", new { body.name, content = "changed" }, token);
        changed.EnsureSuccessStatusCode();
        Assert.False((await host.Get("skills/plant-care")).GetProperty("enabled").GetBoolean());
        Assert.True((await host.Http.DeleteAsync("skills/plant-care", token)).IsSuccessStatusCode);

        var tool = (await host.Get("tools"))[0].GetProperty("name").GetString();
        using var toggle = await host.Http.PatchAsync($"tools/{tool}/toggle", null, token);
        var result = await toggle.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(result.GetProperty("enabled").GetBoolean());
        Assert.Contains(tool, host.Store.Agents().Single(a => a.Id == "default").DisabledTools!);
    }
}
