using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;
using QwenPaw.Documents;
using QwenPaw.Loops;
using QwenPaw.Modes;
using QwenPaw.Scroll;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    public static async Task<Attachment> AttachmentAsync(string name, Stream source, CancellationToken token,
        bool nativePdf = false)
    {
        var type = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp",
            ".gif" => "image/gif", ".pdf" => "application/pdf", ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav", ".flac" => "audio/flac", ".ogg" => "audio/ogg",
            ".mp4" => "video/mp4", ".webm" => "video/webm", ".json" => "application/json",
            ".md" => "text/markdown", ".csv" => "text/csv", _ => "text/plain"
        };
        bool extract = DocumentService.CanRead(name) && !(nativePdf && type == "application/pdf");
        int limit = extract ? DocumentService.MaxInputBytes : 2 * 1024 * 1024;
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (await source.ReadAsync(chunk, token).ConfigureAwait(false) is int read && read > 0)
        {
            if (buffer.Length + read > limit) throw new InvalidDataException($"Choose a file up to {limit / 1024 / 1024} MiB.");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();
        if (extract)
        {
            var document = await DocumentService.ExtractAsync(name, bytes, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(document.Text))
                throw new InvalidDataException("No readable text in this document. Scanned pages require OCR.");
            var body = document.Truncated ? document.Text + "\n[Document preview truncated]" : document.Text;
            return new(document.Name, "text/plain", Convert.ToBase64String(Encoding.UTF8.GetBytes(body)));
        }
        if (type.StartsWith("text/", StringComparison.Ordinal) || type == "application/json")
        {
            if (bytes.Contains((byte)0)) throw new InvalidDataException("Unsupported binary file.");
            new UTF8Encoding(false, true).GetCharCount(bytes);
        }
        return new(Path.GetFileName(name), type, Convert.ToBase64String(bytes));
    }

    public string ExportChat(string chatId, bool json = false)
    {
        var chat = Chat(chatId);
        var rows = Store.Rows(chatId);
        if (json) return JsonSerializer.Serialize(new { chat, rows }, Json);
        var text = new StringBuilder("# ").AppendLine(chat.Name);
        foreach (var row in rows)
        {
            var message = row.Message;
            text.AppendLine().Append("## ").Append(message.Role);
            if (message.ToolName != null) text.Append(" · ").Append(message.ToolName);
            if (message.IsPartial) text.Append(" (interrupted)");
            text.AppendLine().AppendLine().AppendLine(EvictionIndex.VisibleText(message));
            foreach (var call in message.ToolCalls ?? [])
                text.AppendLine().AppendLine(call.Name).AppendLine(call.Arguments);
            foreach (var file in message.Attachments ?? [])
                text.AppendLine().Append("Attachment · ").AppendLine(file.Name);
        }
        return text.ToString();
    }

    public async Task<string?> ChatCommandAsync(ChatSpec chat, string input, CancellationToken token = default)
    {
        if (!input.StartsWith('/')) return null;
        if (LoopCommand.Parse(input) is { } loop) return LoopControl(chat, loop);
        if (ModeCommand.Parse(input) is { } mode) return ModeControl(chat, mode);
        var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? argument = parts.ElementAtOrDefault(1);
        var scroll = new ScrollContextManager(Store, chat);
        switch (parts.FirstOrDefault())
        {
            case "/help":
                return "/context   /compact [focus]   /compact_str   /history [words]   /message <seq>   /usage\n" +
                    "/goal <objective>   /goal status   /mission <objective>   /mission list\n" +
                    "/autopilot   /ralph   /ultraqa   /ultrawork   /team  (optional workflows)\n" +
                    "/advisor <task>   /advisor on|off|status|transcript   /checkpoint\n" +
                    "/new   /clear   /dump_history   /load_history   /auto_memory_status   /proactive on|off|status|minutes\n" +
                    "/status   /model [list|reset|info|provider]   /model reasoning [effort|reset]   /skills   /tools   /approval   /stop\n" +
                    "/[skill] for details   /[skill] <task> to run   // for a literal slash";
            case "/proactive":
                return ProactiveCommand(chat, argument);
            case "/clear" or "/dump_history" or "/load_history" or "/auto_memory_status" or "/new":
                return await HistoryCommandAsync(chat, parts[0], argument, token).ConfigureAwait(false);
            case "/status" or "/daemon" or "/model" or "/skills" or "/tools" or "/approval" or "/stop":
                return LocalCommand(chat, parts[0], argument);
            case "/checkpoint":
                return await CheckpointCommandAsync(chat, argument, token).ConfigureAwait(false);
            case "/advisor":
                return AdvisorCommand(chat, argument);
            case "/context":
                var provider = Provider(chat.ProviderId ?? Agent(chat.AgentId).ProviderId);
                var estimate = await Task.Run(() => scroll.Estimate(provider, token), token).ConfigureAwait(false);
                return scroll.Describe(estimate);
            case "/compact":
                var window = await Runtime.CompactAsync(chat.Id, argument, token).ConfigureAwait(false);
                return $"Scroll archived {window.Evicted} rows. Estimated input {window.Tokens:N0} tokens.";
            case "/compact_str":
                return scroll.State.Summary?.Describe() ?? "No continuation summary yet.";
            case "/history":
                return argument == null
                    ? string.Join("\n", Store.Messages(chat.Id, limit: 50).Select(r =>
                        $"{r.Seq} · {r.Message.Role} · {TextBounds.Clip(EvictionIndex.VisibleText(r.Message), 180)}"))
                    : scroll.Recall.Read(new("search", Query: argument), token).ToString();
            case "/message":
                if (!long.TryParse(argument, out var seq) || seq < 1)
                    throw new ArgumentException("Enter a positive message sequence number.");
                return scroll.Recall.Read(new("expand", seq, seq), token).ToString();
            case "/usage":
                var usage = Store.Runs(chat.Id).Select(r => r.Usage).OfType<TokenUsage>().ToArray();
                return $"{usage.Sum(u => (long)u.InputTokens):N0} input · {usage.Sum(u => (long)u.OutputTokens):N0} output · " +
                    $"{usage.Sum(u => (long)u.CachedTokens):N0} cached tokens";
            default:
                return ResolveSkill(chat, input) is { HasInput: false } skill ? skill.Preview : null;
        }
    }
}
