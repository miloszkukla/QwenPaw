using System.Text;
using System.Text.Json;

namespace QwenPaw.Plugins;

public sealed partial class PluginCatalog
{
    private sealed record Settings(string Revision, string Source, bool Enabled, string[] Tools, string Config, string Grant);
    private static readonly Dictionary<string, HashSet<CancellationTokenSource>> Active = new(StringComparer.Ordinal);

    private string SettingsPath(string agentId, string pluginId)
    {
        ValidateId(agentId);
        ValidateId(pluginId);
        string directory = PluginFiles.Root(Path.Combine(StateDirectory, PluginFiles.Key(agentId)));
        string path = Path.Combine(directory, PluginFiles.Key(pluginId) + ".json");
        PluginFiles.Check(new FileInfo(path));
        if (Directory.Exists(path))
            throw new InvalidDataException("A directory blocks plugin settings.");
        return path;
    }

    private Settings? Load(string agentId, string pluginId)
    {
        string path = SettingsPath(agentId, pluginId);
        if (!File.Exists(path))
            return null;
        var state = JsonSerializer.Deserialize<Settings>(PluginFiles.Read(path, 256 * 1024),
            new JsonSerializerOptions { AllowDuplicateProperties = false });
        if (state is not { Revision.Length: 64, Source.Length: > 0, Config.Length: > 0, Grant.Length: 32, Tools.Length: <= 64 } ||
            PluginJson.Parse(state.Config).ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid plugin settings.");
        return state;
    }

    private void Save(string agentId, string pluginId, Settings state)
    {
        string path = SettingsPath(agentId, pluginId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state with { Grant = Guid.NewGuid().ToString("N") });
        if (bytes.Length > 256 * 1024)
            throw new InvalidDataException("Plugin settings exceed 256 KiB.");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            CancelActive(path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void CancelActive(string path)
    {
        if (Active.Remove(path, out var runs))
            foreach (var run in runs)
                run.Cancel();
    }

    public void Trust(string agentId, string pluginId, string reviewedRevision)
    {
        lock (Gate)
        {
            var plugin = Inspect(agentId, pluginId);
            if (!plugin.Runnable)
                throw new InvalidOperationException(plugin.Reason);
            if (plugin.Revision != reviewedRevision)
                throw new InvalidOperationException("The selected package changed. Review the current files first.");
            if (!plugin.Trusted)
                Save(agentId, pluginId, new(plugin.Revision, plugin.SourcePath, false, [], "{}", ""));
        }
    }

    public void RevokeTrust(string agentId, string pluginId)
    {
        lock (Gate)
        {
            string path = SettingsPath(agentId, pluginId);
            if (File.Exists(path))
                File.Delete(path);
            CancelActive(path);
        }
    }

    /// <summary>Clear this agent's grants, including workers that are no longer installed.</summary>
    public void RevokeAllTrust(string agentId)
    {
        ValidateId(agentId);
        lock (Gate)
        {
            var folder = new DirectoryInfo(PluginFiles.Root(Path.Combine(StateDirectory, PluginFiles.Key(agentId))));
            if (!folder.Exists) return;
            foreach (var file in folder.EnumerateFiles("*.json"))
            {
                string key = Path.GetFileNameWithoutExtension(file.Name);
                if (key.Length != 64 || !key.All(char.IsAsciiHexDigit)) continue;
                PluginFiles.Check(file);
                file.Delete();
                CancelActive(file.FullName);
            }
        }
    }

    private (PluginInfo Info, Settings State) Trusted(string agentId, string pluginId)
    {
        var info = Inspect(agentId, pluginId);
        var state = Load(agentId, pluginId);
        if (!info.Trusted || state == null || state.Grant != info.Grant)
            throw new UnauthorizedAccessException("Review this plugin revision and grant trust explicitly.");
        CheckSettings(PluginJson.Parse(state.Config), info.Secrets);
        if (!info.Capabilities.Contains("config") && state.Config != "{}")
            throw new UnauthorizedAccessException("Unexpected configuration for this plugin.");
        return (info, state);
    }

    public void SetEnabled(string agentId, string pluginId, bool enabled)
    {
        lock (Gate)
        {
            var (_, state) = Trusted(agentId, pluginId);
            if (state.Enabled != enabled)
                Save(agentId, pluginId, state with { Enabled = enabled });
        }
    }

    public void SetToolEnabled(string agentId, string pluginId, string toolName, bool enabled)
    {
        lock (Gate)
        {
            var (info, state) = Trusted(agentId, pluginId);
            if (!info.Tools.Any(t => t.Name == toolName))
                throw new ArgumentException("Select a tool declared by this plugin.", nameof(toolName));
            var selected = state.Tools.ToHashSet(StringComparer.Ordinal);
            if (enabled ? selected.Add(toolName) : selected.Remove(toolName))
                Save(agentId, pluginId, state with { Tools = selected.Order(StringComparer.Ordinal).ToArray() });
        }
    }

    /// <summary>Replace ordinary per-agent settings. Secret values come only from the host callback.</summary>
    public void Configure(string agentId, string pluginId, string configJson)
    {
        if (Encoding.UTF8.GetByteCount(configJson) > 64 * 1024)
            throw new InvalidDataException("Configuration exceeds 64 KiB.");
        var config = PluginJson.Parse(configJson);
        if (config.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Plugin configuration must be a JSON object.");
        lock (Gate)
        {
            var (info, state) = Trusted(agentId, pluginId);
            if (!info.Capabilities.Contains("config"))
                throw new InvalidOperationException("This plugin does not declare the config capability.");
            CheckSettings(config, info.Secrets);
            string value = JsonSerializer.Serialize(config);
            if (state.Config != value)
                Save(agentId, pluginId, state with { Config = value });
        }
    }

    public string GetConfiguration(string agentId, string pluginId)
    {
        lock (Gate)
            return Trusted(agentId, pluginId).State.Config;
    }

    private static void CheckSettings(JsonElement config, IReadOnlyList<string> declaredSecrets)
    {
        if (config.ValueKind == JsonValueKind.Array)
        {
            foreach (var member in config.EnumerateArray())
                CheckSettings(member, declaredSecrets);
        }
        if (config.ValueKind != JsonValueKind.Object)
            return;
        foreach (var member in config.EnumerateObject())
        {
            string key = member.Name.Replace("_", "").Replace("-", "").ToLowerInvariant();
            if (key is "enabled" or "grant" or "privateenv" or "sourcerevision" or "pluginid" or "revision")
                throw new InvalidDataException("Framework settings cannot be passed as plugin configuration.");
            if (declaredSecrets.Contains(member.Name, StringComparer.OrdinalIgnoreCase) ||
                key.EndsWith("password") || key.EndsWith("token") || key.EndsWith("apikey") || key.EndsWith("secret"))
                throw new InvalidDataException("Supply secrets through the scoped secret callback.");
            CheckSettings(member.Value, declaredSecrets);
        }
    }
}
