using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Core;
using QwenPaw.Workspace;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private void MapSkills(RouteGroupBuilder group)
    {
        var skills = group.MapGroup("/skills");
        skills.MapGet("", (HttpContext context) => Files(context).ListSkills().Select(item => SkillInfo(item)));
        skills.MapPost("/refresh", (HttpContext context) => Files(context).ListSkills().Select(item => SkillInfo(item)));
        skills.MapGet("/{name}", (HttpContext context, string name) =>
        {
            var files = Files(context);
            var skill = files.ListSkills().SingleOrDefault(item => item.Name == name)
                ?? throw new Fault(404, "Skill not found.");
            return SkillInfo(skill, files.ReadSkill(name));
        });
        skills.MapGet("/{name}/files/SKILL.md", (HttpContext context, string name) =>
            new { content = Files(context).ReadSkill(name) });
        skills.MapPost("", (HttpContext context, JsonElement body) => SaveSkill(context, body, create: true));
        skills.MapPut("/save", (HttpContext context, JsonElement body) => SaveSkill(context, body, create: false));
        skills.MapPost("/{name}/enable", (HttpContext context, string name) =>
        {
            Files(context).SetSkillEnabled(name, true);
            return new { enabled = true, name };
        });
        skills.MapPost("/{name}/disable", (HttpContext context, string name) =>
        {
            Files(context).SetSkillEnabled(name, false);
            return new { disabled = true, name };
        });
        skills.MapDelete("/{name}", (HttpContext context, string name) =>
        {
            Files(context).DeleteSkill(name);
            return new { deleted = true };
        });

        group.MapGet("/tools", (HttpContext context) =>
        {
            var agent = Agent(context);
            return _workspace(agent.Id).Tools.Select(t => ToolInfo(agent, t));
        });
        group.MapPatch("/tools/{name}/toggle", (HttpContext context, string name) =>
        {
            var agent = Agent(context);
            var tool = _workspace(agent.Id).Tools.SingleOrDefault(t => t.Name == name)
                ?? throw new Fault(404, "Tool not found.");
            var disabled = new HashSet<string>(agent.DisabledTools ?? [], StringComparer.Ordinal);
            if (!disabled.Add(name))
                disabled.Remove(name);
            var updated = agent with { DisabledTools = disabled.Order(StringComparer.Ordinal).ToArray() };
            _store.SaveAgent(updated);
            return ToolInfo(updated, tool);
        });
    }

    private static object ToolInfo(AgentProfile agent, ToolDefinition tool) => new
    {
        tool.Name,
        tool.Description,
        tool.RequiresApproval,
        enabled = agent.ToolsEnabled && agent.DisabledTools?.Contains(tool.Name) != true,
        async_execution = false
    };

    private static object SkillInfo(WorkspaceSkill item, string? content = null) => new
    {
        item.Name,
        item.Description,
        source = item.BuiltIn ? "builtin" : "customized",
        item.Enabled,
        channels = new[] { "all" },
        content
    };

    private object SaveSkill(HttpContext context, JsonElement body, bool create)
    {
        var name = Required(body, "name");
        var content = Required(body, "content", 262144);
        var files = Files(context);
        if (Field(body, "source_name") is { } source && source != name ||
            body.TryGetProperty("scripts", out var scripts) && scripts.ValueKind != JsonValueKind.Null ||
            body.TryGetProperty("references", out var references) && references.ValueKind != JsonValueKind.Null)
            throw new Fault(400, "Only a single SKILL.md under the same name is supported.");
        if (create && files.ListSkills().Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new Fault(409, "A skill with this name already exists.");
        files.SaveSkill(name, content);
        // Enabling is a separate review step and is bound to the exact saved text.
        return new { saved = true, created = create, enabled = false, name };
    }
}
