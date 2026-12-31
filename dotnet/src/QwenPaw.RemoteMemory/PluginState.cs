using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.RemoteMemory;

internal sealed class PluginState
{
    private readonly string _directory;
    private readonly string _agentId;
    private readonly string _chatId;
    private readonly RemoteMemoryOptions _options;

    internal PluginState(string profileRoot, string agentId, string chatId, RemoteMemoryOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileRoot);
        if (string.IsNullOrEmpty(agentId) || agentId.Length > 63 || !char.IsAsciiLetterOrDigit(agentId[0]) ||
            agentId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new ArgumentException("Invalid remote memory agent identifier.");
        if (string.IsNullOrWhiteSpace(chatId) || chatId.Length > 256 || chatId.Any(char.IsControl))
            throw new ArgumentException("A stable chat identifier is required for remote memory.");
        _agentId = agentId;
        _chatId = chatId;
        _options = options;
        string root = Path.GetFullPath(profileRoot);
        _directory = Path.Combine(root, "plugin-state", "memory-" + options.Label.ToLowerInvariant());
        foreach (string folder in new[] { root, Path.GetDirectoryName(_directory)!, _directory })
        {
            RejectLink(new DirectoryInfo(folder));
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
            else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        string path = FilePath("installation-id");
        if (!File.Exists(path))
            Publish(path, Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N")), replace: false);
        string installation = ReadString(path);
        if (installation.Length != 32 || installation.Any(c => !char.IsAsciiHexDigitLower(c)))
            throw new InvalidDataException("Invalid remote memory installation identity.");
        Installation = installation;
    }

    private string Installation { get; }
    internal string Agent => _options.MemoryIsolation ? _agentId : "shared";
    internal string User => _options.MemoryIsolation ? "qwenpaw-" + Hash(Installation)[..32] : "shared";

    internal static string Hash(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', values))));

    internal string Session(string identity) =>
        "qwenpaw-" + Hash(identity, Installation, _agentId, _chatId)[..40];

    internal string ReceiptKey(string session) => Hash(_options.Endpoint.AbsoluteUri, session);

    internal async Task BindNamespaceAsync(string identity, CancellationToken token)
    {
        // OpenViking list search spans the authenticated namespace, even with separate sessions.
        string key = "owner-" + Hash(_options.Endpoint.GetLeftPart(UriPartial.Authority), identity);
        using var guard = await LockAsync(key, token).ConfigureAwait(false);
        string path = FilePath(key);
        string owner = Hash(Installation, _agentId);
        string desired = _options.MemoryIsolation ? owner : "shared";
        if (File.Exists(path))
        {
            string existing = ReadString(path);
            if (existing == desired) return;
            if (existing != owner || _options.MemoryIsolation)
                throw new RemoteError("This OpenViking namespace is already bound. Use a separate account or user.");
        }
        Publish(path, Encoding.ASCII.GetBytes(desired));
    }

    internal async Task<FileStream> LockAsync(string key, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string path = FilePath(key + ".lock");
            try { return new FileStream(path, CreateOptions(FileMode.OpenOrCreate)); }
            catch (IOException) when (clock.Elapsed.TotalSeconds < _options.Timeout)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
            }
        }
    }

    internal Receipt Read(string key)
    {
        string path = FilePath(key + ".json");
        if (!File.Exists(path)) return new([], []);
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException();
        using var stream = File.OpenRead(path);
        Receipt? receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<Receipt>(stream, new JsonSerializerOptions
            {
                AllowDuplicateProperties = false,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                MaxDepth = 3
            });
        }
        catch (JsonException) { throw new InvalidDataException("Invalid remote memory receipt."); }
        if (receipt?.Completed is not { Length: <= 10000 } || receipt.Pending is not { Length: <= 64 } ||
            receipt.Completed.Concat(receipt.Pending).Any(id => id is not { Length: 64 } ||
                id.Any(c => !char.IsAsciiHexDigitLower(c)))) throw new InvalidDataException();
        return receipt;
    }

    internal void Save(string key, Receipt receipt) =>
        Publish(FilePath(key + ".json"), JsonSerializer.SerializeToUtf8Bytes(receipt));

    private string FilePath(string name)
    {
        RejectLink(new DirectoryInfo(Path.GetDirectoryName(_directory)!));
        RejectLink(new DirectoryInfo(_directory));
        string path = Path.Combine(_directory, name);
        RejectLink(new FileInfo(path));
        return path;
    }

    private static FileStreamOptions CreateOptions(FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    private static void Publish(string path, byte[] bytes, bool replace = true)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, CreateOptions(FileMode.CreateNew)))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, path, overwrite: replace); }
            catch (IOException) when (!replace && File.Exists(path)) { }
        }
        finally { File.Delete(temporary); }
    }

    private static string ReadString(string path)
    {
        var file = new FileInfo(path);
        RejectLink(file);
        if (file.Length > 128) throw new InvalidDataException("Invalid remote memory identity.");
        return File.ReadAllText(path).Trim();
    }

    private static void RejectLink(FileSystemInfo item)
    {
        if (item.LinkTarget != null || item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Remote memory state cannot be a symbolic link.");
    }
}

internal sealed record Receipt(string[] Completed, string[] Pending)
{
    internal Receipt Acknowledge(IEnumerable<string> ids) => new(Completed.Concat(ids).TakeLast(10000).ToArray(), []);
}
