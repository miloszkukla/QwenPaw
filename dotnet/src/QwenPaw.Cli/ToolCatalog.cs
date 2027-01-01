namespace QwenPaw.Cli;

public sealed partial class Program
{
    private void ToolCatalog(string[] args)
    {
        token.ThrowIfCancellationRequested();
        var catalog = host.ToolCatalog(agentId);
        switch (args)
        {
            case [] or ["list"] or ["list", _]:
                break;
            case ["enable" or "disable", var id]:
                catalog = host.ChangeTools(catalog, args[0] == "enable", id);
                break;
            case ["enable-all" or "disable-all"]:
                catalog = host.ChangeTools(catalog, args[0] == "enable-all");
                break;
            default:
                throw new ArgumentException("Use tools list [query], enable <id>, disable <id>, enable-all or disable-all.");
        }

        string query = args is ["list", var term] ? term.Trim() : "";
        var tools = catalog.Tools.Where(tool => tool.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            tool.Group.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            tool.Description.Contains(query, StringComparison.OrdinalIgnoreCase));
        Json(new { catalog.AgentId, catalog.ToolsEnabled, tools });
    }
}
