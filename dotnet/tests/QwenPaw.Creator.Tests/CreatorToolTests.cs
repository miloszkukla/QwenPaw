using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Creator.Tests;

public sealed partial class CreatorTests
{
    private static Task<ChatMessage> InvokeAsync(ToolBinding tool, object command) =>
        tool.Execute(new ToolCall("creator-call", tool.Definition.Name, JsonSerializer.Serialize(command)), Token);

    [Fact]
    public async Task BoundToolsRequireApprovalAndCannotPublishOrRollback()
    {
        var p = await WithImageAsync();
        var tools = await creator.BindToolsAsync(ChatSpec.Create("desk"), p.Id, Token);
        Assert.Equal(new[] { "creator_project", "creator_asset", "creator_propose" }, tools.Select(t => t.Definition.Name));
        Assert.All(tools, t => Assert.True(t.Definition.RequiresApproval));
        var project = await InvokeAsync(tools[0], new { project_id = p.Id });
        Assert.False(project.IsError, project.Text);
        Assert.Contains(p.Assets[0].Id, project.Text);
        Assert.DoesNotContain(StoreRoot, project.Text);
        var preview = await InvokeAsync(tools[1], new { project_id = p.Id, version = p.Version, asset_id = p.Assets[0].Id });
        Assert.False(preview.IsError, preview.Text);
        Assert.Equal(Pixel, Convert.FromBase64String(Assert.Single(preview.Attachments!).DataBase64));
        var draft = await InvokeAsync(tools[2], new
        {
            project_id = p.Id,
            version = p.Version,
            summary = "New opening",
            edit = new { script = "Draft", timeline = new[] { new { asset_id = p.Assets[0].Id, duration_ms = 900 } } }
        });
        Assert.False(draft.IsError, draft.Text);
        Assert.Equal("creator-call", draft.ToolCallId);
        Assert.Equal("creator_propose", draft.ToolName);
        var saved = await creator.GetAsync(p.Id, Token);
        Assert.Empty(saved.Timeline);
        Assert.Empty(saved.Script);
        Assert.Equal(CreatorDecision.Pending, Assert.Single(saved.Proposals).Status);
        var approval = await tools[2].Execute(new ToolCall("wrong", "creator_review", "{}"), Token);
        Assert.True(approval.IsError);
    }

    [Fact]
    public async Task UnselectedSourcesAndOtherProjectsAreNotExposedToTheModel()
    {
        var p = await WithImageAsync();
        var doc = await creator.AddAssetAsync(p.Id, "reference.md", "Synthetic notes"u8.ToArray(), Token);
        var selected = await creator.SelectAsync(p.Id, [doc.Assets[1].Id], Token);
        var other = await CreateAsync();
        var tools = await creator.BindToolsAsync(ChatSpec.Create("desk"), p.Id, Token);
        var info = await InvokeAsync(tools[0], new { project_id = p.Id });
        Assert.DoesNotContain(p.Assets[0].Id, info.Text);
        var denied = await InvokeAsync(tools[1], new { project_id = p.Id, version = selected.Version, asset_id = p.Assets[0].Id });
        Assert.True(denied.IsError);
        var text = await InvokeAsync(tools[1], new { project_id = p.Id, version = selected.Version, asset_id = doc.Assets[1].Id });
        Assert.Contains("Synthetic notes", text.Text);
        Assert.True((await InvokeAsync(tools[0], new { project_id = other.Id })).IsError);
        Assert.True((await InvokeAsync(tools[1], new { project_id = p.Id, version = p.Version, asset_id = doc.Assets[1].Id })).IsError);
        var injection = await InvokeAsync(tools[2], new
        {
            project_id = p.Id, version = selected.Version, summary = "Try", edit = new { script = "Not accepted" }, keep = true
        });
        Assert.True(injection.IsError);
        Assert.Empty((await creator.GetAsync(p.Id, Token)).Proposals);
    }

    [Fact]
    public async Task ToolSchemaRequiresProjectAndStrictFields()
    {
        var p = await CreateAsync();
        var bindings = await creator.BindToolsAsync(ChatSpec.Create("desk"), p.Id, Token);
        foreach (var binding in bindings)
        {
            var definition = binding.Definition;
            var schema = JsonSerializer.Deserialize<JsonElement>(definition.Schema);
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            Assert.Equal(p.Id, schema.GetProperty("properties").GetProperty("project_id").GetProperty("enum")[0].GetString());
            var invalid = await binding.Execute(new ToolCall("bad", definition.Name, "{}"), Token);
            Assert.True(invalid.IsError);
            Assert.Equal(Role.Tool, invalid.Role);
            using var cancel = new CancellationTokenSource();
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                binding.Execute(new ToolCall("cancel", definition.Name, "{}"), cancel.Token));
        }
    }
}
