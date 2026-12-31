using System.Text;
using System.Text.Json;

namespace QwenPaw.PowerContext;

internal static class Installation
{
    internal static string Scope(string profileRoot, string agentId, string configuredScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileRoot);
        if (string.IsNullOrEmpty(agentId) || agentId.Length > 63 || !char.IsAsciiLetterOrDigit(agentId[0]) ||
            agentId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new ArgumentException("Invalid PowerContext agent identifier.");
        return configuredScope.Length == 0
            ? $"qwenpaw:{ReadOrCreate(Path.GetFullPath(profileRoot))}:agent:{agentId}"
            : configuredScope.Trim();
    }

    private static string ReadOrCreate(string root)
    {
        string directory = Path.Combine(root, "plugin-state", "memory-powercontext");
        string path = Path.Combine(directory, "installation-id");
        foreach (string folder in new[] { root, Path.GetDirectoryName(directory)!, directory })
        {
            RejectLink(new DirectoryInfo(folder));
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
            else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        if (ReadIdentity(path) is { } existing) return existing;

        string identity = LegacyIdentity(Path.Combine(root, "config.json")) ?? Guid.NewGuid().ToString("N");
        string temporary = Path.Combine(directory, ".installation-id-" + Guid.NewGuid().ToString("N"));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(Encoding.ASCII.GetBytes(identity));
                stream.Flush(flushToDisk: true);
            }
            // Publish a complete ID once. Concurrent agents must all use the winner.
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
            return ReadIdentity(path) ?? throw new IOException("Unable to publish PowerContext installation identity.");
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string? ReadIdentity(string path)
    {
        var file = new FileInfo(path);
        RejectLink(file);
        if (!file.Exists) return null;
        string value = file.Length <= 128 ? File.ReadAllText(path).Trim() : "";
        if (!Valid(value))
            throw new InvalidDataException("Invalid PowerContext installation identity. Check the profile before connecting.");
        return value;
    }

    private static string? LegacyIdentity(string path)
    {
        var file = new FileInfo(path);
        RejectLink(file);
        if (!file.Exists || file.Length > 1024 * 1024) return null;
        try
        {
            using var stream = file.OpenRead();
            using var json = JsonDocument.Parse(stream, new() { AllowDuplicateProperties = false });
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("powercontext_installation_id", out var item) &&
                item.ValueKind == JsonValueKind.String && item.GetString()?.Trim() is { } value && Valid(value))
                return value;
        }
        catch (JsonException) { }
        return null;
    }

    private static bool Valid(string value) =>
        value.Length == 32 && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    private static void RejectLink(FileSystemInfo item)
    {
        if (item.LinkTarget != null || item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("PowerContext profile state cannot be a symbolic link.");
    }
}
