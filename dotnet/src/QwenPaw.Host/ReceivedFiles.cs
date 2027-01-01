using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.MediaTools;
using QwenPaw.Runtime;
using QwenPaw.Workspace;

namespace QwenPaw.Host;

public sealed record ReceivedFile(string Id, string Name, string MediaType, int SizeBytes, string Sha256, DateTimeOffset CreatedAt);

public sealed partial class PawHost
{
    private const int DeliveryCount = 64;
    private const long DeliveryBytes = 128L * 1024 * 1024;
    private const string MediaChanged = "The chat or media permissions changed. Review them before trying again.";

    public bool MediaToolsEnabled(string agentId) =>
        Guid.TryParseExact(Store.Setting("media-tools:" + Agent(agentId).Id), "N", out _);

    public void EnableMediaTools(string agentId, bool enabled)
    {
        using var lease = WorkspaceLease.Acquire(Root, agentId);
        Store.SetSetting("media-tools:" + Agent(agentId).Id, enabled ? Guid.NewGuid().ToString("N") : null);
    }

    private async Task<IReadOnlyList<ToolBinding>> MediaBindingsAsync(ChatSpec chat, CancellationToken token)
    {
        const string read = "read_file";
        string key = "media-tools:" + chat.AgentId;
        if (!SameLocalSession(chat, chat) || Store.Setting(key) is not { } grant ||
            !Guid.TryParseExact(grant, "N", out _) || Agent(chat.AgentId).DisabledTools?.Contains(read) == true)
            return [];

        var files = Workspace(chat.AgentId);
        var voice = Voice(chat.AgentId) is { Local: not null, Remote: null } local ? local : null;
        bool Current(string name)
        {
            if (Store.Setting(key) != grant || !SameLocalSession(chat, Store.GetChat(chat.Id)) ||
                name == "view_audio" && voice != null && Voice(chat.AgentId) != voice) return false;
            var agent = Agent(chat.AgentId);
            return agent.ToolsEnabled && agent.DisabledTools?.Contains(read) != true &&
                agent.DisabledTools?.Contains(name) != true && ReferenceEquals(files, Workspace(chat.AgentId));
        }
        async Task<string> Transcribe(ChatSpec chat, Attachment file, CancellationToken ct)
        {
            if (!Current("view_audio")) throw new InvalidOperationException(MediaChanged);
            return await voice!.CreateClient().TranscribeAsync(file, ct).ConfigureAwait(false);
        }

        // A remote speech endpoint needs separate consent. Only reuse a configured local Whisper backend.
        var service = new MediaToolService(files,
            (owner, file, ct) => DeliverAsync(owner, file, () => Current("send_file_to_user"), ct),
            voice == null ? null : Transcribe);
        var bindings = await service.BindToolsAsync(chat, token).ConfigureAwait(false);
        return bindings.Select(binding => binding with
        {
            Review = call => Current(call.Name) ? binding.Review!(call) : new(true, MediaChanged),
            Execute = async (call, ct) =>
            {
                if (!Current(call.Name)) return new(Role.Tool, MediaChanged, IsError: true);
                var result = await binding.Execute(call, ct).ConfigureAwait(false);
                return call.Name == "send_file_to_user" || Current(call.Name)
                    ? result : new(Role.Tool, MediaChanged, IsError: true);
            }
        }).ToArray();
    }

    private static ReceivedFile[] DecodeFiles(string? raw)
    {
        if (raw == null) return [];
        var files = JsonSerializer.Deserialize<ReceivedFile[]>(raw, Json);
        if (files == null || files.Length > DeliveryCount || files.Any(f => f == null ||
            !Guid.TryParseExact(f.Id, "N", out _) || f.SizeBytes is < 0 or > MediaToolService.MaxDeliveryBytes ||
            string.IsNullOrWhiteSpace(f.Name) || f.Name.Length > 255 || f.Name is "." or ".." ||
            f.Name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':') ||
            f.Sha256 is not { Length: 64 } || !f.Sha256.All(char.IsAsciiHexDigit) ||
            string.IsNullOrWhiteSpace(f.MediaType) || f.MediaType.Length > 128 || f.MediaType.Any(char.IsControl)) ||
            files.DistinctBy(f => f.Id).Count() != files.Length || files.Sum(f => (long)f.SizeBytes) > DeliveryBytes)
            throw new InvalidDataException("Invalid received file inventory.");
        return files;
    }

    private static string DeliveryPath(string chatId, ReceivedFile file) =>
        "received/" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(chatId))) + "/" + file.Id + ".bin";

    private async Task DeliverAsync(ChatSpec chat, Attachment file, Func<bool> current, CancellationToken token)
    {
        string key = "delivery:" + chat.Id;
        var raw = Store.Setting(key);
        var previous = DecodeFiles(raw);
        if (!current()) throw new InvalidOperationException(MediaChanged);
        var bytes = Convert.FromBase64String(file.DataBase64);
        var item = new ReceivedFile(Guid.NewGuid().ToString("N"), file.Name, file.MediaType, bytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), DateTimeOffset.UtcNow);
        string updated = JsonSerializer.Serialize(previous.Prepend(item), Json);
        _ = DecodeFiles(updated);
        var storage = new WorkspaceService(Root);
        var path = DeliveryPath(chat.Id, item);
        await storage.CreateBytesAsync(path, bytes, token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!current() || !Store.ReplaceSetting(key, raw, updated)) throw new InvalidOperationException(MediaChanged);
        }
        catch
        {
            storage.DeleteFile(path);
            throw;
        }
    }

    public IReadOnlyList<ReceivedFile> ReceivedFiles(string chatId)
    {
        if (Chat(chatId) is not { Channel: "console", Source: "chat", UserId: "local" })
            throw new InvalidOperationException("Choose a local conversation.");
        return DecodeFiles(Store.Setting("delivery:" + chatId));
    }

    private static ReceivedFile RequireFile(IReadOnlyList<ReceivedFile> files, string id) =>
        files.SingleOrDefault(f => f.Id == id) ?? throw new FileNotFoundException("File not found in this chat.");

    public async Task<byte[]> ReadReceivedAsync(string chatId, string id, CancellationToken token = default)
    {
        var file = RequireFile(ReceivedFiles(chatId), id);
        var bytes = await new WorkspaceService(Root).ReadBytesAsync(DeliveryPath(chatId, file), token).ConfigureAwait(false);
        if (bytes.Length != file.SizeBytes || Convert.ToHexStringLower(SHA256.HashData(bytes)) != file.Sha256 ||
            file != RequireFile(ReceivedFiles(chatId), id))
            throw new InvalidDataException("The contents of the stored copy changed.");
        return bytes;
    }

    public void RemoveReceived(string chatId, string id)
    {
        using var lease = Runtime.ReserveIdle(chatId);
        var items = ReceivedFiles(chatId);
        var file = RequireFile(items, id);
        DeleteCopy(new(Root), chatId, file);
        Store.SetSetting("delivery:" + chatId, items.Count == 1 ? null :
            JsonSerializer.Serialize(items.Where(f => f != file), Json));
    }

    private static void DeleteCopy(WorkspaceService storage, string chatId, ReceivedFile file)
    {
        try { storage.DeleteFile(DeliveryPath(chatId, file)); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private void DeleteReceived(string chatId)
    {
        if (Store.Setting("delivery:" + chatId) is not { } raw) return;
        DeleteReceived(chatId, DecodeFiles(raw));
    }

    private void DeleteReceived(string chatId, ReceivedFile[] files)
    {
        if (files.Length == 0) return;
        var storage = new WorkspaceService(Root);
        foreach (var file in files) DeleteCopy(storage, chatId, file);
    }
}
