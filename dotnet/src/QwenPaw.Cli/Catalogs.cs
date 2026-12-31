using System.Text.Json;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task ReadCatalogAsync(string[] args)
    {
        var connector = host.Connectors(agentId).SingleOrDefault(c => c.Name == args[1])
            ?? throw new ArgumentException("Unknown MCP server.");
        await host.ConnectAsync(agentId, connector, token);
        var catalog = host.Catalog(agentId, connector.Name);
        if (args[0] is "resources" or "read")
        {
            var items = await catalog.ResourcesAsync(token);
            if (args[0] == "resources") Json(items);
            else
            {
                var item = items.SingleOrDefault(r => r.Uri == args[2])
                    ?? throw new ArgumentException("Choose a resource URI returned by this server.");
                Json(await catalog.ReadAsync(item, token));
            }
        }
        else
        {
            var prompts = await catalog.PromptsAsync(token);
            if (args[0] == "prompts") Json(prompts);
            else
            {
                var prompt = prompts.SingleOrDefault(p => p.Name == args[2])
                    ?? throw new ArgumentException("Choose a prompt returned by this server.");
                JsonElement? arguments = args.Length == 5
                    ? JsonElement.Parse(args[3], new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 3 }) : null;
                Json(await catalog.PromptAsync(prompt, arguments, token));
            }
        }
    }
}
