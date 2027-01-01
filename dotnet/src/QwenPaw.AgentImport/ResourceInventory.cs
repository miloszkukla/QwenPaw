using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;

namespace QwenPaw.AgentImport;

internal static partial class ResourceReader
{
    private const string InvalidConfig = "Skipped malformed resource metadata.";
    private const string UnsafePath = "Ignored an unrecognized plugin resource location.";

    private static void CodexInventory(ImportScan scan)
    {
        SortedSet<string> plugins = new(StringComparer.Ordinal);
        if (scan.Home.Text("config.toml", 4 << 20) is { } config)
        {
            try
            {
                var table = TomlSerializer.Deserialize<TomlTable>(config, new TomlSerializerOptions { MaxDepth = 16 });
                if (table != null) CodexSettings(scan, table, plugins);
            }
            catch (TomlException) { scan.Warn(InvalidConfig); }
        }

        // A remote installation marker can identify a plugin even without a config entry.
        foreach (string marketplace in scan.Home.Directories("plugins/cache"))
        {
            string market = Leaf(marketplace);
            if (!Identifier(market)) continue;
            foreach (string root in scan.Home.Directories(marketplace))
            {
                string name = Leaf(root);
                if (!Identifier(name)) continue;
                const string marker = ".codex-remote-plugin-install.json";
                if (scan.Home.Files(root, marker).Any(file => Leaf(file.Path) == marker))
                    plugins.Add($"{name}@{market}");
            }
        }

        HashSet<string> markets = new(StringComparer.Ordinal);
        foreach (string id in plugins)
        {
            scan.Token.ThrowIfCancellationRequested();
            if (!PluginId(id, out string name, out string market)) { scan.Warn(UnsafeName); continue; }
            if (markets.Add(market))
                scan.Add(new Draft(ImportKind.Marketplace, $"codex:{market}", market));

            string cache = $"plugins/cache/{market}/{name}";
            var latest = scan.Home.Files(cache, "plugin.json", 2)
                .Where(file => file.Path[(cache.Length + 1)..].Split('/') is
                    [_, ".codex-plugin" or ".claude-plugin", "plugin.json"])
                .OrderByDescending(file => file.Modified).FirstOrDefault();
            var manifest = latest == null ? default : Json(scan, latest.Path);
            string? display = Text(manifest, "displayName") ?? Text(Field(manifest, "interface"), "displayName");
            scan.Add(new Draft(ImportKind.Plugin, id, Label(display) ? display! : name));
            if (latest == null || manifest.ValueKind != JsonValueKind.Object) continue;
            string root = latest.Path[..latest.Path.LastIndexOf('/')];
            CodexPluginMcp(scan, id, root[..root.LastIndexOf('/')], manifest);
        }
    }

    private static void CodexSettings(ImportScan scan, TomlTable config, SortedSet<string> plugins)
    {
        if (config.TryGetValue("mcp_servers", out var raw) && raw is TomlTable servers)
        {
            foreach (var (name, value) in servers)
            {
                scan.Token.ThrowIfCancellationRequested();
                if (value is TomlTable server &&
                    ((server.TryGetValue("command", out var command) && command is string { Length: > 0 }) ||
                     (server.TryGetValue("url", out var url) && url is string { Length: > 0 })))
                    Server(scan, "codex:mcp", name);
            }
        }
        if (!config.TryGetValue("plugins", out var installed) || installed is not TomlTable entries) return;
        foreach (var (id, value) in entries)
        {
            scan.Token.ThrowIfCancellationRequested();
            if (value is true || value is TomlTable entry && entry.TryGetValue("enabled", out var flag) && flag is true)
                plugins.Add(id);
        }
        // Marketplace source paths, URLs and runtime configuration are deliberately unused.
    }

    private static void CodexPluginMcp(ImportScan scan, string pluginId, string root, JsonElement manifest)
    {
        string prefix = $"codex:plugin-mcp:{pluginId}";
        var declared = Field(manifest, "mcpServers");
        if (declared.ValueKind == JsonValueKind.Object)
        {
            Servers(scan, prefix, declared);
            return;
        }
        if (declared.ValueKind == JsonValueKind.Undefined)
        {
            foreach (string file in new[] { ".mcp.json", "mcp.json" })
            {
                var servers = Field(Json(scan, $"{root}/{file}"), "mcpServers");
                if (servers.ValueKind != JsonValueKind.Object) continue;
                Servers(scan, prefix, servers);
                break;
            }
            return;
        }

        string? path = Text(manifest, "mcpServers");
        if (path is null or { Length: > 512 }) { scan.Warn(InvalidConfig); return; }
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        string[] parts = path.Split('/');
        if (parts.Length > 6 || parts[^1] is not ("mcp.json" or ".mcp.json") ||
            !parts[..^1].All(Identifier))
        {
            scan.Warn(UnsafePath);
            return;
        }
        Servers(scan, prefix, Field(Json(scan, $"{root}/{path}"), "mcpServers"));
    }

    private static void QoderInventory(ImportScan scan)
    {
        Servers(scan, "qoder:mcp", Field(Json(scan, "mcp.json"), "mcpServers"));
        var plugins = Field(Json(scan, "plugins/installed_plugins_v2.json"), "plugins");
        if (plugins.ValueKind != JsonValueKind.Object) return;
        var settings = Field(Json(scan, "settings.json"), "enabledPlugins");
        HashSet<string> markets = new(StringComparer.Ordinal);
        foreach (var plugin in plugins.EnumerateObject())
        {
            scan.Token.ThrowIfCancellationRequested();
            string id = Key(plugin);
            if (!PluginId(id, out string name, out string market)) { scan.Warn(UnsafeName); continue; }
            var enabled = Field(settings, id).ValueKind;
            if (enabled == JsonValueKind.False || plugin.Value.ValueKind != JsonValueKind.Array) continue;
            var install = plugin.Value.EnumerateArray().FirstOrDefault(item =>
                item.ValueKind == JsonValueKind.Object && (enabled == JsonValueKind.True ||
                    Field(item, "enabled").ValueKind is JsonValueKind.True or JsonValueKind.Undefined));
            if (install.ValueKind != JsonValueKind.Object) continue;

            if (markets.Add(market))
                scan.Add(new Draft(ImportKind.Marketplace, $"qoder:{market}", market));
            scan.Add(new Draft(ImportKind.Plugin, id, name));
            string? root = QoderPluginRoot(scan.Home, name, market, install);
            if (root == null) { scan.Warn(UnsafePath); continue; }
            foreach (string file in new[] { ".mcp.json", "mcp.json" })
                Servers(scan, $"qoder:plugin-mcp:{id}", Field(Json(scan, $"{root}/{file}"), "mcpServers"));
        }
    }

    private static string? QoderPluginRoot(SourceTree home, string name, string market, JsonElement install)
    {
        // Construct a known cache location from validated IDs. Never open the ledger's installPath.
        string? version = Text(install, "version");
        if (version is { Length: > 0 } && !Identifier(version)) return null;
        string root = market == "local-custom" ? $"plugins/custom/{name}" : $"plugins/cache/{market}/{name}";
        if (!string.IsNullOrEmpty(version)) root += (market == "local-custom" ? "-" : "/") + version;
        if (Field(install, "installPath").ValueKind == JsonValueKind.Undefined) return root;
        string? claimed = Text(install, "installPath")?.Replace('\\', '/').TrimEnd('/');
        return claimed == root || claimed == "__QODER_HOME__/" + root || claimed == home.Root.Replace('\\', '/') + "/" + root
            ? root : null;
    }

    private static bool PluginId(string id, out string name, out string market)
    {
        int at = id.IndexOf('@');
        name = at > 0 ? id[..at] : "";
        market = at > 0 ? id[(at + 1)..] : "";
        return Identifier(name) && Identifier(market);
    }

    private static void Servers(ImportScan scan, string prefix, JsonElement servers)
    {
        if (servers.ValueKind != JsonValueKind.Object) return;
        foreach (var server in servers.EnumerateObject())
        {
            scan.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(Text(server.Value, "command")) &&
                string.IsNullOrWhiteSpace(Text(server.Value, "url")))
            {
                scan.Warn(InvalidConfig);
                continue;
            }
            Server(scan, prefix, Key(server));
        }
    }

    private static void Server(ImportScan scan, string prefix, string name)
    {
        if (!Identifier(name)) { scan.Warn(UnsafeName); return; }
        scan.Add(new Draft(ImportKind.Mcp, $"{prefix}:{name}", name));
    }

    private static JsonElement Json(ImportScan scan, string path)
    {
        if (scan.Home.Text(path, 4 << 20) is not { } text) return default;
        try
        {
            var value = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            if (value.ValueKind == JsonValueKind.Object) return value;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        scan.Warn(InvalidConfig);
        return default;
    }

    private static string Key(JsonProperty property)
    {
        try { return property.Name; }
        catch (InvalidOperationException) { return ""; }
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var item) ? item : default;

    private static string? Text(JsonElement obj, string name)
    {
        if (Field(obj, name) is not { ValueKind: JsonValueKind.String } item) return null;
        try { return item.GetString(); }
        catch (InvalidOperationException) { return null; }
    }
}
