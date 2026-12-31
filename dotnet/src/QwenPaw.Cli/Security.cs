using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Host;
using QwenPaw.Workspace;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task GuardAsync(string[] args)
    {
        switch (args)
        {
            case [] or ["show"]:
                Json(host.Security(Agent.Id));
                return;
            case ["test"]:
                Json(await WorkspaceService.CheckIsolationAsync(token));
                return;
            case ["isolation", var value]:
                host.SaveSecurity(Agent.Id, host.Security(Agent.Id) with
                {
                    Isolation = On(value) ? WorkspaceIsolation.Required : WorkspaceIsolation.None
                });
                break;
            case ["apply", var file]:
                await using (var stream = File.OpenRead(file))
                {
                    if (stream.Length > 1024 * 1024) throw new ArgumentException("Security policies are limited to 1 MiB.");
                    var strict = new JsonSerializerOptions(PawHost.Json)
                    {
                        AllowDuplicateProperties = false,
                        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
                    };
                    var options = await JsonSerializer.DeserializeAsync<WorkspaceSecurityOptions>(stream, strict, token);
                    host.SaveSecurity(Agent.Id, options ?? throw new ArgumentException("Missing workspace policy."));
                }
                break;
            case ["inspect", var name, var arguments]:
                Json(host.Workspace(Agent.Id).InspectTool(new("preview", name, arguments)));
                return;
            default: throw new ArgumentException("See qwenpaw help for workspace protection commands.");
        }
        Json(host.Security(Agent.Id));
    }
}
