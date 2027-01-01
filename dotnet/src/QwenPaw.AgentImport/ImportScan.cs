using System.Security.Cryptography;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.AgentImport;

internal sealed class ImportScan
{
    private readonly HashSet<(ImportKind, string)> _seen = [];
    private readonly SortedDictionary<string, string> _inputs = new(StringComparer.Ordinal);
    private long _remaining = 128L << 20;
    private int _entries = 50_000;
    private int _characters = 24 << 20;
    private int _lines = 250_000;
    private int _messages = 50_000;

    public ImportScan(AgentSource source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(source);
        if (!Enum.IsDefined(source.Provider) || source.UserData != null && source.Provider != ImportProvider.Qoder)
            throw new ArgumentException("Select Codex or Qoder. Only Qoder has a separate UserData root.");
        Provider = source.Provider;
        Token = token;
        Home = new SourceTree(this, source.Home, "h");
        if (source.UserData != null) UserData = new SourceTree(this, source.UserData, "u");
    }

    public ImportProvider Provider { get; }
    public CancellationToken Token { get; }
    public SourceTree Home { get; }
    public SourceTree? UserData { get; }
    public List<string> Warnings { get; } = [];
    public List<Conversation> Conversations { get; } = [];
    public List<Draft> Drafts { get; } = [];

    public void Warn(string message)
    {
        if (Warnings.Count >= 100 || Warnings.Contains(message)) return;
        Warnings.Add(Short(message, 256));
    }

    internal static string Short(string text, int limit)
    {
        if (text.Length <= limit) return text;
        return text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];
    }

    internal bool Admit(int bytes = 0, int entries = 0, int lines = 0)
    {
        Token.ThrowIfCancellationRequested();
        if (bytes > _remaining || entries > _entries || lines > _lines)
        {
            Warn("Reached the source scan limit. Preview a smaller export for additional items.");
            return false;
        }
        _remaining -= bytes;
        _entries -= entries;
        _lines -= lines;
        return true;
    }

    internal void Record(string path, byte[] bytes)
    {
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (_inputs.TryGetValue(path, out var previous) && previous != hash)
            throw new InvalidDataException("A source file changed during discovery.");
        _inputs[path] = hash;
    }

    internal static string Digest<T>(T value)
    {
        using var sha = SHA256.Create();
        using var output = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        JsonSerializer.Serialize(output, value);
        output.FlushFinalBlock();
        return Convert.ToHexStringLower(sha.Hash!);
    }

    internal string Scope(string agentId) => Digest(new { Provider, Home.Root, AgentId = agentId });
    internal string Fingerprint(AgentProfile agent) => Digest(new
    {
        Version = 1, Scope = Scope(agent.Id), UserData = UserData?.Root, Agent = agent, Inputs = _inputs,
        Conversations, Drafts
    });

    private static bool Label(string? value, int limit) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= limit && !value.Any(char.IsControl) && value.Trim() == value;

    private static bool Body(string text, int limit) => text.Length <= limit && !text.Any(c =>
        char.IsControl(c) && c is not ('\n' or '\r' or '\t'));

    private bool Accept(ImportKind kind, string id, string name, long size)
    {
        Token.ThrowIfCancellationRequested();
        if (!Label(id, 512) || !Label(name, 200) || size > _characters ||
            (kind == ImportKind.Conversation ? Conversations.Count >= 500 : Drafts.Count >= 1000))
        {
            Warn("Skipped an invalid or oversized item or reached the inventory limit.");
            return false;
        }
        if (!_seen.Add((kind, id)))
        {
            Warn("Ignored a repeated source identifier.");
            return false;
        }
        _characters -= (int)size;
        return true;
    }

    public void Add(Conversation item)
    {
        if (item.Messages.Length is 0 or > 20000 || item.Messages.Length > _messages ||
            item.Messages.Any(m => m.Role is not (Role.Assistant or Role.User) ||
                string.IsNullOrWhiteSpace(m.Text) || !Body(m.Text, 1 << 20)) || item.OmittedTools < 0)
        {
            Warn("Skipped an invalid or oversized conversation.");
            return;
        }
        long size = item.Messages.Sum(m => (long)m.Text.Length);
        if (size > 8 << 20) { Warn("Skipped a conversation larger than the text limit."); return; }
        if (!Accept(ImportKind.Conversation, item.SourceId, item.Title, size)) return;
        _messages -= item.Messages.Length;
        Conversations.Add(item);
    }

    public void Add(Draft item)
    {
        if (!Valid(item)) { Warn("Skipped an invalid or oversized draft."); return; }
        if (Accept(item.Kind, item.SourceId, item.Name, item.Content.Length))
            Drafts.Add(item);
    }

    internal static bool Valid(Draft item) =>
        Label(item.SourceId, 512) && Label(item.Name, 200) && item.Content != null &&
        (item.Kind switch
        {
            ImportKind.Schedule => !string.IsNullOrWhiteSpace(item.Content) && Body(item.Content, 20000)
                && (item.Schedule == null || Label(item.Schedule, 256)) && (item.TimeZone == null || Label(item.TimeZone, 100)),
            ImportKind.Skill or ImportKind.Memory => !string.IsNullOrWhiteSpace(item.Content) &&
                Body(item.Content, 524288) && item.Schedule == null && item.TimeZone == null,
            ImportKind.Plugin or ImportKind.Mcp or ImportKind.Marketplace =>
                item.Content.Length == 0 && item.Schedule == null && item.TimeZone == null,
            _ => false
        });
}
