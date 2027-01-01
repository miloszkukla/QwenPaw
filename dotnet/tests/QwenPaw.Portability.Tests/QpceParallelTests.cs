using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed partial class LegacyScrollResumeTests
{
    // Upstream emits a text envelope, two separate calls and two receipts.
    // The catalog text repeats, so both public IDs and call IDs matter.
    private const string Card = "West card 51.\r\n見出し";
    private const string ArchivedReceipt = "Archive receipt\r\nLINDEN-1EF7DA33\r\n用紙";
    private const string LiveReceipt = "Display case 3\r\nItem 4\r\n日本語";
    private static readonly (string Id, Role Role, string Text)[] ParallelRows =
    [
        ("c56294e3b4c149ca9dac95f1d8941588", Role.User, "Check the blue paper receipt and keep the label bilingual."),
        ("f17b7cb21dff4994af5fa158ddd2bbdd", Role.Assistant, "calling two tools"),
        ("f006b3ce4a724b708feab0ec62e2d8f4", Role.Assistant, ""),
        ("387f9bf837c74378b9cf1069d786ccf4", Role.Assistant, ""),
        ("dddb97d733ca4a7ab82bb3561d06d088", Role.Tool, ArchivedReceipt),
        ("16d8380a87854d549ef750772ba4d08e", Role.Tool, Card),
        ("86f316c0fd0046c8993da2c3c5460c1b", Role.Assistant, "Blue paper is confirmed."),
        ("36875a5ffe994c26be84b14c438f81c5", Role.User, "Review the display label."),
        ("6c760e395b0749048f1b6dd70c03b3d8", Role.Assistant, "The display label is approved."),
        ("f93bf9568b974aaf89f90fbd141a8f92", Role.User, "Keep working on the gallery."),
        ("565129cf8a8b47659554a04170e1884e", Role.Assistant, "calling two tools"),
        ("e4ccbb47047c4be49110287b9293b51e", Role.Assistant, ""),
        ("820c2d40d896493793464fd264f86b03", Role.Assistant, ""),
        ("af0fd13b929247b783165635266457d4", Role.Tool, LiveReceipt),
        ("656643e6858542148d243e492aab879d", Role.Tool, Card),
        ("820c2d13e581419d955ec083677e803f", Role.Assistant, "I am ready for your next instruction.")
    ];

    private static ToolCall ParallelCall(int row) => row switch
    {
        2 => new("paper-2027", "grep", "{}"),
        3 => new("paper-2027-index", "catalog", """{"key": "receipt"}"""),
        11 => new("review-live", "grep", "{}"),
        12 => new("review-live-index", "catalog", """{"key": "receipt"}"""),
        _ => throw new ArgumentOutOfRangeException(nameof(row))
    };

    private async Task CreateParallelSource()
    {
        Put("agent.json", """
            {"id":"solo","name":"Reading room",
             "running":{"context_manager_backend":"light","light_context_config":{"strategy":"scroll"}}}
            """);
        Put("chats.json", """
            {"version":1,"chats":[{"id":"reading","storage_id":"reading","session_id":"reading",
              "channel":"console","user_id":"local","name":"The west gallery","source":"chat"}]}
            """);
        var folder = Directory.CreateDirectory(Path.Combine(Source, "transcripts"));
        using (var file = File.Create(Path.Combine(folder.FullName, "reading.db")))
        using (var stream = typeof(LegacyScrollResumeTests).Assembly.GetManifestResourceStream("Qpce.parallel.db.gz"))
        using (var compressed = new GZipStream(Assert.IsAssignableFrom<Stream>(stream), CompressionMode.Decompress))
        {
            await compressed.CopyToAsync(file, Token);
            file.Position = 0;
            Assert.Equal("bd1533d3e4de07dd445916984589fbce27710ff8bf9afae5098fef43792b7480",
                Convert.ToHexStringLower(await SHA256.HashDataAsync(file, Token)));
        }
    }

    private async Task ImportParallel(bool trusted)
    {
        await CreateParallelSource();
        var report = ReviewAndApply(trusted ? 1 : 0, 0, trusted);
        Assert.Equal(1, report.Chats);
        Assert.Equal(16, report.Messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QpceParallelWriterPreservesBothExchangesAcrossReopen(bool trusted)
    {
        await ImportParallel(trusted);
        using (var store = new PawStore(Target))
        {
            if (!trusted) Assert.Null(store.Setting("scroll:reading"));
            await AssertParallelView(store, "reading", trusted);
        }
        using var reopened = new PawStore(Target);
        await AssertParallelView(reopened, "reading", trusted);
    }

    [Fact]
    public async Task QpceParallelRetryKeepsNinePublicRowsAndReplaysBothReceipts()
    {
        await ImportParallel(true);
        RetryDraft draft;
        using (var store = new PawStore(Target))
        {
            var chat = Assert.IsType<ChatSpec>(store.GetChat("reading"));
            var review = store.ReviewRetry(chat, Token);
            Assert.Equal(9, review.PrefixCount);
            Assert.Equal(ParallelRows[9].Id, review.Request.Id);
            draft = store.BranchRetry(review, cancellationToken: Token);
            Assert.Equal(ParallelRows[9].Text, draft.Text);
            Assert.Null(draft.Attachments);
            Assert.Equal(chat.Id, draft.Chat.ParentChatId);
        }
        using var reopened = new PawStore(Target);
        Assert.Null(reopened.Setting("scroll:" + draft.Chat.Id));
        Assert.Empty(reopened.Runs(draft.Chat.Id));
        Assert.All(reopened.Messages(draft.Chat.Id), row => Assert.Null(row.RunId));
        await AssertParallelView(reopened, draft.Chat.Id, trusted: false, prefixOnly: true);
        await AssertParallelView(reopened, "reading", trusted: true);
    }

    [Fact]
    public async Task QpceParallelRetryRejectsAReceiptMovedToAnotherRun()
    {
        await ImportParallel(false);
        RetrySnapshot review;
        using (var store = new PawStore(Target))
            review = store.ReviewRetry(Assert.IsType<ChatSpec>(store.GetChat("reading")), Token);

        // Only change the run of one archived receipt. The request being
        // retried and all public message payloads still match the review.
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Target, "qwenpaw.db"), Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                UPDATE messages SET run_id = (SELECT run_id FROM messages WHERE chat_id='reading' AND message_id=$1)
                WHERE chat_id='reading' AND message_id=$2
                """;
            command.Parameters.AddWithValue("$1", ParallelRows[7].Id);
            command.Parameters.AddWithValue("$2", ParallelRows[4].Id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        using var reopened = new PawStore(Target);
        Assert.Throws<InvalidOperationException>(() => reopened.ReviewRetry(review.Chat, Token));
        Assert.ThrowsAny<InvalidOperationException>(() => reopened.BranchRetry(review, cancellationToken: Token));
        Assert.Equal("reading", Assert.Single(reopened.Chats("solo", includeArchived: true)).Id);
        Assert.Equal(ParallelRows.Select(r => r.Id), reopened.History("reading").Select(m => m.Id));
    }

    private static async Task AssertParallelView(PawStore store, string chatId, bool trusted, bool prefixOnly = false)
    {
        var chat = Assert.IsType<ChatSpec>(store.GetChat(chatId));
        var manager = new ScrollContextManager(store, chat);
        var rows = store.Rows(chatId).ToArray();
        int count = prefixOnly ? 9 : 16;
        Assert.Equal(ParallelRows.Take(count), rows.Select(r => (r.Message.Id, r.Message.Role, r.Message.Text)));
        var groups = new HashSet<Guid>();
        for (int i = 0; i < count; i++)
        {
            var message = rows[i].Message;
            Assert.False(message.IsPartial);
            Assert.False(message.IsError);
            int start = i < 9 ? 2 : 11;
            if (i - start is >= 0 and < 4)
            {
                var group = Assert.IsType<TranscriptToolGroup>(message.TranscriptGroup);
                Assert.NotEqual(Guid.Empty, group.Id);
                Assert.Equal((2, i - start), (group.Calls, group.Index));
                Assert.Equal(rows[start].Message.TranscriptGroup!.Id, group.Id);
                if (i == start) Assert.True(groups.Add(group.Id));
            }
            else Assert.Null(message.TranscriptGroup);

            if (i is 2 or 3 or 11 or 12)
            {
                var call = ParallelCall(i);
                Assert.Equal(call, Assert.Single(message.ToolCalls!));
                AssertExactParallelRecall(manager, chat, rows[i], rows[i + 2], call);
            }
            else Assert.Empty(message.ToolCalls ?? []);
            if (message.Role == Role.Tool) AssertParallelResult(message, i);
        }

        if (trusted)
        {
            var state = manager.State;
            Assert.Equal(9, state.EvictedRows);
            Assert.Equal(rows[8].Seq, state.Through);
            var summary = Assert.IsType<ContinuationSummary>(state.Summary);
            Assert.True(summary.Imported);
            Assert.Equal((rows[0].Seq, rows[8].Seq), (summary.Lo, summary.Hi));
            var block = Assert.Single(Assert.Single(state.Index.Tiers));
            Assert.Equal((summary.Lo, summary.Hi), (block.Lo, block.Hi));
            Assert.Equal([
                new IndexLine(rows[6].Seq, rows[6].Seq, "paper | receipt", "paper | receipt"),
                new IndexLine(rows[8].Seq, rows[8].Seq, "label | approved", "label | approved")
            ], block.Lines);
            var range = manager.Recall.Read(new("expand", block.Lo, block.Hi), Token);
            Assert.Contains(ArchivedReceipt, range.Text);
            Assert.Contains(Card, range.Text);
            Assert.DoesNotContain("review-live", range.Text);
            Assert.DoesNotContain(LiveReceipt, range.Text);
        }
        else
        {
            Assert.Equal(0, manager.State.EvictedRows);
            Assert.Equal(0, manager.State.Through);
            Assert.Null(manager.State.Summary);
            Assert.Empty(manager.State.Index.Tiers);
        }

        var window = await manager.PrepareAsync(Assert.Single(store.Providers()), "Offline", [], cancellationToken: Token);
        Assert.Equal(Role.System, window.Messages[0].Role);
        Assert.All(window.Messages, message => Assert.Null(message.TranscriptGroup));
        if (trusted)
        {
            var memory = window.Messages[1];
            Assert.Equal((Role.User, "scroll_memory"), (memory.Role, memory.ContextTag));
            Assert.Contains("Prepare the west gallery.", memory.Text);
            Assert.DoesNotContain("LINDEN-1EF7DA33", memory.Text);
            Assert.DoesNotContain(Card, memory.Text);
            Assert.DoesNotContain(LiveReceipt, memory.Text);
        }

        // Only the two call rows are joined. Text and both distinct result
        // messages keep their own IDs and positions in the model's view.
        var body = window.Messages.Skip(trusted ? 2 : 1).ToArray();
        var indices = Enumerable.Range(0, count).Skip(trusted ? 9 : 0).Where(i => i is not (3 or 12)).ToArray();
        Assert.Equal(indices.Select(i => (ParallelRows[i].Role, ParallelRows[i].Text)), body.Select(m => (m.Role, m.Text)));
        for (int n = 0; n < indices.Length; n++)
        {
            int i = indices[n];
            if (i is 2 or 11)
                Assert.Equal([ParallelCall(i), ParallelCall(i + 1)], body[n].ToolCalls ?? []);
            else
            {
                Assert.Equal(ParallelRows[i].Id, body[n].Id);
                Assert.Empty(body[n].ToolCalls ?? []);
                if (body[n].Role == Role.Tool) AssertParallelResult(body[n], i);
            }
        }
        Assert.Equal(ParallelRows.Take(count).Select(r => r.Id), store.History(chatId).Select(m => m.Id));
    }

    private static void AssertParallelResult(ChatMessage message, int index)
    {
        var call = ParallelCall(index - 2);
        Assert.False(message.IsError);
        Assert.Equal((call.Id, call.Name, ParallelRows[index].Text), (message.ToolCallId, message.ToolName, message.Text));
    }

    private static void AssertExactParallelRecall(ScrollContextManager manager, ChatSpec chat, HistoryRow input,
        HistoryRow result, ToolCall call)
    {
        string Header(HistoryRow row) =>
            $"[seq {row.Seq} · {row.Message.CreatedAt:O} · agent_id=solo session_id={chat.SessionId} · {row.Message.Role}]\n";
        string tool = $"{call.Name} tool_call_id={call.Id}";
        var page = manager.Recall.Read(new("recall_tool", ToolCallId: call.Id, Seq: result.Seq), Token);
        Assert.Equal(Header(input) + $"\n{tool} {call.Arguments}\n" + Header(result) + $"{tool}\n{result.Message.Text}\n",
            page.Text);
    }
}
