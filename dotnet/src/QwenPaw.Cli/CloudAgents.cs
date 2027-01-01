using System.Globalization;
using QwenPaw.CloudAgents;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task CloudAgentsAsync(string[] args)
    {
        var registry = host.CloudRegistry(agentId);
        switch (args)
        {
            case [] or ["list"]:
                Json(registry.Agents);
                return;
            case ["catalog"]:
                using (var client = new CloudAgentClient(agentId, registry.Agents))
                    Json(await client.BrowseHubAsync(token));
                return;
            case ["inspect", var alias]:
                using (var client = new CloudAgentClient(agentId, registry.Agents))
                    Json(await client.DiscoverAsync(alias, token));
                return;
            case ["register", var alias, var url, .. var flags]:
                if (registry.Agents.Any(a => a.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("That alias is already registered. Remove it before changing the destination.");
                var values = flags.ToList();
                var auth = Option(values, "--auth") switch
                {
                    null or "none" => CloudAuth.None,
                    "bearer" => CloudAuth.Bearer,
                    "api-key" => CloudAuth.ApiKey,
                    "gateway" => CloudAuth.Gateway,
                    _ => throw new ArgumentException("Choose none, bearer, api-key or gateway.")
                };
                var agent = new CloudAgent(alias, url, auth, Option(values, "--key-variable"),
                    int.Parse(Option(values, "--timeout") ?? "60", CultureInfo.InvariantCulture),
                    !Flag(values, "--no-stream")).Validate();
                if (values.Count > 0) throw new ArgumentException("Unknown cloud agent option.");
                host.SaveCloudAgents(agentId, registry.Revision, [.. registry.Agents, agent]);
                Print($"Saved {agent.Alias} · {agent.RpcUrl}. Use chat --trust-cloud {agent.Alias} to offer it in a chat.");
                return;
            case ["remove", var alias]:
                var remaining = registry.Agents.Where(a => a.Alias != alias).ToArray();
                if (remaining.Length == registry.Agents.Count) throw new ArgumentException("Unknown cloud agent alias.");
                host.SaveCloudAgents(agentId, registry.Revision, remaining);
                Print($"Removed {alias}.");
                return;
            default:
                throw new ArgumentException("Use cloud list, register, remove, catalog, inspect or plans. See qwenpaw --help.");
        }
    }
}
