using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.Advisor;

internal static class TranscriptStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal static string PathFor(string root, string agentId, string chatId)
    {
        static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(root);
            string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (directory == Path.GetPathRoot(directory) || new Uri(directory).IsUnc)
                throw new ArgumentException();
            return Path.Combine(directory, "agent-" + Hash(agentId), "chat-" + Hash(chatId) + ".json");
        }
        catch (Exception)
        {
            throw new ArgumentException("Choose a dedicated local directory for Advisor transcripts.");
        }
    }

    internal static bool TryWrite(string path, AdvisorTranscript transcript)
    {
        try
        {
            string folder = Path.GetDirectoryName(path)!;
            Check(folder, allowMissing: true);
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(folder);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(folder)!, mode | UnixFileMode.UserExecute);
                Directory.CreateDirectory(folder, mode | UnixFileMode.UserExecute);
            }
            Check(folder, allowMissing: false);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(transcript, Json);
            if (bytes.Length > 1024 * 1024)
                return false;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = mode;
            string temporary = Path.Combine(folder, Path.GetRandomFileName());
            var output = new FileStream(temporary, options);
            try
            {
                using (output)
                {
                    output.Write(bytes);
                    output.Flush(flushToDisk: true);
                }
                Check(folder, allowMissing: false);
                if (Attributes(path) is { } attributes &&
                    (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new IOException();
                File.Move(temporary, path, overwrite: true);
                return true;
            }
            catch
            {
                File.Delete(temporary);
                throw;
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static void Delete(string path)
    {
        string folder = Path.GetDirectoryName(path)!;
        Check(folder, allowMissing: true);
        if (Attributes(path) is not { } attributes) return;
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("Cannot remove the Advisor transcript from this path.");
        File.Delete(path);
    }

    private static void Check(string directory, bool allowMissing)
    {
        int depth = 0;
        for (var item = new DirectoryInfo(directory); item != null; item = item.Parent, depth++)
        {
            var attributes = Attributes(item.FullName);
            if (attributes == null && allowMissing)
                continue;
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                depth < 2 && !OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(item.FullName) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new IOException();
        }
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
