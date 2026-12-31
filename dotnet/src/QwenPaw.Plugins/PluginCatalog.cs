using System.Security.Cryptography;
using System.Text.Json;

namespace QwenPaw.Plugins;

public sealed partial class PluginCatalog
{
    private static readonly Lock Gate = new();
    private readonly PluginSecretReader? readSecret;
    public string PluginsDirectory { get; }
    public string StateDirectory { get; }
    public const string Protocol = "qwenpaw-tools-v1";

    public PluginCatalog(string pluginsDirectory, string stateDirectory, PluginSecretReader? readSecret = null)
    {
        PluginsDirectory = PluginFiles.Root(pluginsDirectory);
        StateDirectory = PluginFiles.Root(stateDirectory);
        this.readSecret = readSecret;
        string relative = Path.GetRelativePath(PluginsDirectory, StateDirectory);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            throw new ArgumentException("Store private plugin settings outside the package directory.", nameof(stateDirectory));
    }

    public PluginDiscovery Discover(string agentId)
    {
        ValidateId(agentId);
        PluginFiles.Root(PluginsDirectory);
        if (!Directory.Exists(PluginsDirectory))
            return new([], []);
        var issues = new List<PluginIssue>();
        var candidates = new List<PluginInfo>();
        var directories = new DirectoryInfo(PluginsDirectory).EnumerateDirectories().Take(257).ToArray();
        if (directories.Length > 256)
            return new([], [new(PluginsDirectory, "Too many plugin directories. The limit is 256.")]);

        foreach (var source in directories.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            if (source.Name.StartsWith('.') || source.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                PluginFiles.Check(source);
                string manifest = Path.Combine(source.FullName, "plugin.json");
                if (!File.Exists(manifest) || Prepared(source.FullName))
                    continue;
                var plugin = InspectManifest(source.FullName, PluginFiles.Read(manifest, PluginFiles.MaxManifest));
                if (!Uninstalled(plugin.Id))
                    candidates.Add(plugin);
            }
            catch (Exception ex) when (IsIssue(ex))
            {
                issues.Add(new(source.FullName, Issue(ex)));
            }
        }

        var plugins = new List<PluginInfo>();
        foreach (var group in candidates.GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() != 1)
            {
                issues.AddRange(group.Select(x => new PluginIssue(x.SourcePath, "Duplicate plugin ID. No copy can run.")));
                continue;
            }
            var plugin = group.Single();
            try
            {
                var state = Load(agentId, plugin.Id);
                if (state != null && plugin.Runnable && state.Revision == plugin.Revision && state.Source == plugin.SourcePath)
                {
                    plugin = plugin with
                    {
                        Trusted = true,
                        Enabled = state.Enabled,
                        Grant = state.Grant,
                        Configured = state.Config != "{}",
                        Tools = plugin.Tools.Select(x => x with { Enabled = state.Tools.Contains(x.Name) }).ToArray()
                    };
                }
                plugins.Add(plugin);
            }
            catch (Exception ex) when (IsIssue(ex))
            {
                issues.Add(new(plugin.SourcePath, "The agent's plugin settings are unavailable. Access denied."));
            }
        }
        return new(plugins.AsReadOnly(), issues.AsReadOnly());
    }

    public PluginInfo Inspect(string agentId, string pluginId)
    {
        ValidateId(pluginId);
        return Discover(agentId).Plugins.SingleOrDefault(x => x.Id == pluginId) ??
            throw new InvalidOperationException("The selected plugin is unavailable. Check discovery diagnostics.");
    }

    private static bool IsIssue(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or FormatException;

    private static string Issue(Exception ex) => ex switch
    {
        InvalidDataException => ex.Message,
        JsonException => "Invalid or duplicate JSON fields in a plugin file.",
        _ => "The plugin source is missing, linked, private or unreadable."
    };

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !PluginJson.IsId(id))
            throw new ArgumentException("Choose a stable identifier with letters, digits, underscores or hyphens.");
    }

    private static bool Prepared(string directory)
    {
        string path = Path.Combine(directory, ".qwenpaw-pawport.json");
        PluginFiles.Check(new FileInfo(path));
        if (Directory.Exists(path))
            throw new InvalidDataException("A directory blocks plugin lifecycle metadata.");
        if (!File.Exists(path))
            return false;
        using var json = JsonDocument.Parse(PluginFiles.Read(path, 8192), PluginJson.Options);
        return json.RootElement.Optional("state") == "prepared";
    }

    private bool Uninstalled(string id)
    {
        string folder = PluginFiles.Root(Path.Combine(PluginsDirectory, ".plugin-intents"));
        string path = Path.Combine(folder, $"{id}.json");
        PluginFiles.Check(new FileInfo(path));
        if (Directory.Exists(path))
            throw new InvalidDataException("A directory blocks plugin lifecycle metadata.");
        if (!File.Exists(path))
            return false;
        using var json = JsonDocument.Parse(PluginFiles.Read(path, 8192), PluginJson.Options);
        var row = json.RootElement;
        row.Exact("schema", "intent");
        if (row.Field("schema").ValueKind != JsonValueKind.Number || !row.Field("schema").TryGetInt32(out int schema) ||
            schema != 1 || row.Optional("intent") != "uninstalled")
            throw new InvalidDataException("Invalid plugin uninstall record.");
        return true;
    }

    private static PluginInfo InspectManifest(string source, byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, PluginJson.Options);
        var root = document.RootElement;
        string id = root.Required("id", 96);
        ValidateId(id);
        var entry = root.Field("entry");
        var meta = root.Field("meta");
        var sdk = root.Field("sdk");
        string? backend = entry.Optional("backend");
        if (backend != null)
            PluginFiles.Relative(backend);
        foreach (string key in new[] { "frontend", "descriptor" })
            if (entry.Optional(key) is { } path)
                PluginFiles.Relative(path);
        string? sdkVersion = sdk.Optional("version");
        var capabilities = sdk.Names("capabilities");
        var secrets = sdk.Names("secrets");
        if (secrets.Any(s => !PluginJson.IsId(s) || s.Equals("enabled", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Secret names must be simple configuration keys.");
        string type = root.Optional("type") ?? InferType(entry, meta, capabilities);
        string? reason = null;
        if (meta.Optional("execution") != Protocol)
            reason = "Inspection only. This package has no native tool worker declaration.";
        else if (backend == null || Path.GetExtension(backend).ToLowerInvariant() is not (".dll" or ".exe" or ""))
            reason = "A native worker needs a relative executable or .NET DLL entry.";
        else if (!Version.TryParse(sdkVersion, out var version) || version.Major != 1 || version > new Version(1, 4, 0, 0))
            reason = "The native tool worker requires QwenPaw SDK 1.0 through 1.4.";
        else if (!capabilities.Contains("tools") || capabilities.Any(x => x is not ("tools" or "config" or "logging")))
            reason = "The tool worker requires unsupported SDK capabilities.";
        else if (secrets.Length != 0 && !capabilities.Contains("config"))
            reason = "Declared secrets require the config capability.";
        else if (type is not ("tool" or "general"))
            reason = "Only tool workers can be enabled by this host.";

        var tools = ReadTools(id, meta.Field("tools"), reason == null);
        string revision = reason == null ? PluginFiles.Digest(source, backend!, bytes) :
            Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new(id, Display(root.Field("name"), id), root.Required("version", 96), Display(root.Field("description"), ""),
            type, source, revision, false, false, reason == null, tools, capabilities, backend, sdkVersion, reason,
            secrets, Display(root.Field("author"), ""), false);
    }

    private static string InferType(JsonElement entry, JsonElement meta, string[] capabilities)
    {
        if (meta.Field("tools").ValueKind == JsonValueKind.Array || capabilities.Contains("tools"))
            return "tool";
        if (meta.Field("provider_id").ValueKind == JsonValueKind.String)
            return "provider";
        if (meta.Field("hook_type").ValueKind == JsonValueKind.String)
            return "hook";
        if (entry.Optional("frontend") != null && entry.Optional("backend") == null)
            return "frontend";
        return "general";
    }

    private static string Display(JsonElement element, string fallback)
    {
        string? text = element.ValueKind == JsonValueKind.String ? element.GetString() :
            new[] { "en-US", "en", "zh-CN", "zh" }.Select(key => element.Field(key))
                .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).FirstOrDefault();
        return string.IsNullOrWhiteSpace(text) ? fallback : text.Length > 4096 ? text[..4096] : text;
    }

    private static IReadOnlyList<PluginTool> ReadTools(string id, JsonElement tools, bool runnable)
    {
        if (tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() is 0 or > 64)
        {
            if (runnable)
                throw new InvalidDataException("Declare one to 64 tool specifications in meta.tools.");
            return [];
        }
        var result = new List<PluginTool>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in tools.EnumerateArray())
        {
            if (runnable && tool.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("A native tool needs a full tool specification.");
            string? name = tool.ValueKind == JsonValueKind.String ? tool.GetString() : tool.Optional("name");
            if (name == null || !PluginJson.IsId(name) || !names.Add(name))
            {
                if (runnable)
                    throw new InvalidDataException("Invalid or duplicate plugin tool name.");
                continue;
            }
            string qualified = $"plugin_{id.Length}_{id}_{name}";
            if (qualified.Length > 64)
                qualified = qualified[..47] + "_" + PluginFiles.Key(qualified)[..16];
            if (!runnable)
            {
                result.Add(new(name, qualified, Display(tool.Field("description"), ""), "{}", "", 0));
                continue;
            }
            string method = tool.Optional("method") ?? $"tool.{name}";
            if (method.Length is 0 or > 128 || method.StartsWith("execution.", StringComparison.Ordinal) ||
                method.StartsWith("rpc.", StringComparison.Ordinal) || !method.Split('.').All(PluginJson.IsId))
                throw new InvalidDataException("Invalid or reserved plugin RPC method.");
            int seconds = 30;
            if (tool.TryGetProperty("timeout", out var timeout) &&
                (timeout.ValueKind != JsonValueKind.Number || !timeout.TryGetInt32(out seconds) || seconds is < 1 or > 120))
                throw new InvalidDataException("Tool timeouts must be between 1 and 120 seconds.");
            var schema = tool.Field("input_schema");
            PluginSchema.Check(schema);
            result.Add(new(name, qualified, tool.Required("description", 2048), schema.GetRawText(), method, seconds));
        }
        return result.AsReadOnly();
    }
}
