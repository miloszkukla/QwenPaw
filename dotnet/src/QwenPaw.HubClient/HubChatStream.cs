using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace QwenPaw.HubClient;

internal sealed partial class HubChat
{
    private const int EventLimit = 2 << 20;
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 48 };

    public async Task<string> SendAsync(string agentId, string? chatId, string prompt, Func<ChatPulse, Task> receive,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(receive);
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > LineLimit)
            throw new HubClientException("Enter a nonempty message within the Hub length limit.");

        object input = chatId == null
            ? new { session_id = Guid.NewGuid().ToString("N"), prompt }
            : new { expected_chat_id = RouteId(chatId), prompt };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, connection.Lifetime);
        lifetime.CancelAfter(TimeSpan.FromMinutes(30));
        var token = lifetime.Token;
        try
        {
            using var response = await connection.StreamAsync("/api/console/chat?agent_id=" + Query(agentId), input, token);
            string chat = Header(response, "X-QwenPaw-Chat-Id");
            string run = Header(response, "X-QwenPaw-Run-Id");
            if (chatId != null && chat != chatId) throw Invalid();
            token.ThrowIfCancellationRequested();
            await receive(new(chat, run, null)).WaitAsync(token);

            // The console can send a replacement, a saved message, and the same final output again.
            Dictionary<string, string> current = new(StringComparer.Ordinal);
            int remaining = 128 << 20;
            async Task Publish(ChatLine line, bool append)
            {
                if (line.Role != "assistant") return;
                current.TryGetValue(line.Id, out string? previous);
                int length = line.Text.Length + (append ? previous?.Length ?? 0 : 0);
                if (length > LineLimit || length > remaining || previous == null && current.Count >= 2048)
                    throw Limit();
                if (append && previous != null) line = line with { Text = previous + line.Text };
                if (line.Text == previous) return;
                // Bound cumulative full-line copies as well as wire bytes.
                remaining -= length;
                current[line.Id] = line.Text;
                token.ThrowIfCancellationRequested();
                await receive(new(chat, run, line)).WaitAsync(token);
            }

            async Task Saved(JsonElement item)
            {
                if (Text(item, "role") != "assistant") return;
                var position = Field(Field(item, "metadata"), "qwenpaw_transcript_position");
                if (Text(position, "turn_id") is { } turn && turn != run) throw Invalid();
                if (Visible(item) is { } line) await Publish(line, false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            await foreach (var item in Events(stream, token))
            {
                token.ThrowIfCancellationRequested();
                var kind = Text(item, "object");
                if (kind == null && Text(item, "type") == "approval_required")
                    return "waiting_for_approval";
                switch (kind)
                {
                    case "content" when Text(item, "type") == "text" && Text(item, "role") is null or "assistant":
                        var line = new ChatLine(Id(Text(item, "msg_id")), "assistant", Text(item, "text") ?? throw Invalid());
                        await Publish(line, Flag(item, "delta"));
                        break;
                    case "message":
                        await Saved(item);
                        break;
                    case "response":
                        if (Text(item, "id") != run || Text(item, "status") is not { } status ||
                            status is not ("completed" or "failed" or "cancelled" or "interrupted")) throw Invalid();
                        foreach (var final in ArrayItems(Field(item, "output"), 1))
                            await Saved(final);
                        return status;
                }
            }
            throw new HubClientException("The Hub stream ended early. Refresh to check the run.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !connection.Lifetime.IsCancellationRequested)
        {
            throw new HubClientException("The Hub stream timed out. Refresh to check the run.");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
        {
            ct.ThrowIfCancellationRequested();
            throw new HubClientException("The Hub stream disconnected. Refresh to check the run.");
        }
    }

    private static string Header(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues(name, out var values)) throw Invalid();
        using var entries = values.GetEnumerator();
        if (!entries.MoveNext()) throw Invalid();
        string encoded = entries.Current;
        if (encoded.Length > 6144 || entries.MoveNext()) throw Invalid();
        string id = RouteId(Uri.UnescapeDataString(encoded));
        return Segment(id) == encoded ? id : throw Invalid();
    }

    private static async IAsyncEnumerable<JsonElement> Events(Stream stream, [EnumeratorCancellation] CancellationToken ct)
    {
        // ReadLineAsync would allocate an arbitrarily large string before we could check its length.
        byte[] chunk = new byte[8192], line = new byte[EventLimit];
        using var data = new MemoryStream();
        int remaining = 32 << 20, count = 0, length = 0;
        bool carriage = false;
        while (true)
        {
            int read = await stream.ReadAsync(chunk.AsMemory(), ct);
            if (read == 0) yield break;
            if ((remaining -= read) < 0) throw Limit();
            for (int i = 0; i < read; i++)
            {
                byte c = chunk[i];
                bool skip = carriage && c == '\n';
                carriage = c == '\r';
                if (skip) continue;
                if (c is not (10 or 13))
                {
                    if (length == line.Length) throw Limit();
                    line[length++] = c;
                    continue;
                }
                if (length == 0 && data.Length != 0)
                {
                    if (++count > 16_384) throw Limit();
                    var item = Parse(data.GetBuffer().AsSpan(0, (int)data.Length));
                    data.SetLength(0);
                    yield return item;
                }
                else if (line.AsSpan(0, length).StartsWith("data:"u8))
                {
                    int start = length > 5 && line[5] == ' ' ? 6 : 5;
                    if (data.Length + length - start + 1 > EventLimit) throw Limit();
                    data.Write(line, start, length - start);
                    data.WriteByte((byte)'\n');
                }
                length = 0;
            }
        }
    }

    private static JsonElement Parse(ReadOnlySpan<byte> data)
    {
        try
        {
            var item = JsonElement.Parse(data, Strict);
            if (item.ValueKind != JsonValueKind.Object) throw Invalid();
            return item;
        }
        catch (JsonException) { throw Invalid(); }
    }
}
