using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
using QwenPaw.Api;
using QwenPaw.Core;
using QwenPaw.Host;

namespace QwenPaw.ManagementApi;

/// <summary>Optional local owner management routes. The limited Hub continues to use PawApi directly.</summary>
public sealed partial class DesktopApi
{
    private readonly PawHost _host;

    private DesktopApi(PawHost host) => _host = host;

    public static WebApplication Build(PawHost host, string token, int port = 8088)
    {
        ArgumentNullException.ThrowIfNull(host);
        var app = PawApi.Build(host.Store, host.Runtime, host.Workspace, token, port, host.Tasks,
            (id, text, files) => host.StartLiteral(id, text, files),
            host.DeleteConversationAsync, host.DeleteAgentAsync, host.ArchiveConversationAsync);
        var api = new DesktopApi(host);
        var profile = app.MapGroup("/api");
        object Clock() => new { timezone = host.TimeZone.Id, system = host.UsesSystemTimeZone };
        api.Map(profile, "GET", "/config/user-timezone", _ => Clock());
        api.Map(profile, "PUT", "/config/user-timezone", call =>
        {
            if (call.Context.Request.Headers.ContainsKey("X-Agent-Id") || call.Query("agent_id") != null)
                throw new Rejected(400, "The time zone applies to the whole profile. Omit agent selectors.");
            call.Body.Only("timezone", "system");
            if (call.Body.Has("system") && (call.Body.Flag("system") != true || call.Body.Has("timezone")))
                throw new Rejected(400, "Supply one time zone or set system to true.");
            host.SetTimeZone(call.Body.Has("system") ? null : call.Body.Need("timezone", 128));
            return Clock();
        });
        foreach (var group in new[] { app.MapGroup("/api"), app.MapGroup("/api/agents/{agentId}") })
        {
            api.Schedules(group);
            api.Checkpoints(group);
            api.Settings(group);
            api.Workflows(group);
            api.ToolCalls(group);
        }
        return app;
    }

    private sealed class Rejected(int status, string message) : Exception(message)
    {
        internal int Status { get; } = status;
    }

    private sealed record Call(HttpContext Context, AgentProfile Agent, Payload Body)
    {
        internal string AgentId => Agent.Id;
        internal CancellationToken Token => Context.RequestAborted;
        internal string Route(string name) => Context.Request.RouteValues[name]?.ToString()
            ?? throw new KeyNotFoundException();
        internal string? Query(string key) => Single(Context.Request.Query[key]);

        internal void Confirm()
        {
            if (Body.Flag("confirm") != true) throw new Rejected(400, "Explicit confirmation is required.");
        }
    }

    private static string? Single(StringValues values) => values.Count switch
    {
        0 => null,
        1 when !string.IsNullOrWhiteSpace(values[0]) => values[0],
        _ => throw new Rejected(400, "Supply one nonempty value per selector.")
    };

    private AgentProfile Agent(HttpContext context)
    {
        string? route = context.Request.RouteValues["agentId"]?.ToString();
        string? query = Single(context.Request.Query["agent_id"]);
        string? header = Single(context.Request.Headers["X-Agent-Id"]);
        var selected = new[] { route, query, header }.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (selected.Length > 1) throw new Rejected(400, "Agent selectors must agree.");
        return selected.Length == 0 ? _host.CurrentAgent : _host.Agent(selected[0]);
    }

    private ChatSpec Chat(Call call, string id, bool importedMission = false)
    {
        var chat = _host.Store.GetChat(id);
        if (chat == null || chat.AgentId != call.AgentId || chat.Channel != "console" || chat.UserId != "local" ||
            chat.Source != "chat" && !(importedMission && chat.Source == "mission-import"))
            throw new KeyNotFoundException();
        return chat;
    }

    private void Map(RouteGroupBuilder group, string method, string path, Func<Call, object?> action) =>
        MapAsync(group, method, path, call => Task.FromResult(action(call)));

    private void MapAsync(RouteGroupBuilder group, string method, string path, Func<Call, Task<object?>> action)
    {
        group.MapMethods(path, [method], (RequestDelegate)(async context =>
        {
            try
            {
                var agent = Agent(context);
                var body = method == "GET" ? Payload.Empty : await Payload.ReadAsync(context);
                var result = await action(new Call(context, agent, body));
                if (result == null) context.Response.StatusCode = StatusCodes.Status204NoContent;
                else await context.Response.WriteAsJsonAsync(result, context.RequestAborted);
            }
            catch (Rejected error)
            {
                context.Response.StatusCode = error.Status;
                await context.Response.WriteAsJsonAsync(new { detail = error.Message }, context.RequestAborted);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or OverflowException)
            {
                throw new ArgumentException("Invalid time zone or numeric limit.");
            }
        }));
    }
}
