using System.IO.Compression;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed partial class LegacyScrollResumeTests
{
    // Use real upstream SQLite writers in addition to the hand-built
    // projections in QpceScrollFixture. See Fixtures/Qpce for provenance.
    [Theory]
    [InlineData("tiers", 31, 29, "LINDEN-EEEA8E79")]
    [InlineData("live", 12, 7, "LINDEN-C1E39755")]
    public async Task QpceWriterReopensTheSavedWindowAndKeepsReceipts(string sample, int total, int archived, string code)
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
        using (var stream = typeof(LegacyScrollResumeTests).Assembly.GetManifestResourceStream($"Qpce.{sample}.db.gz"))
        using (var compressed = new GZipStream(Assert.IsAssignableFrom<Stream>(stream), CompressionMode.Decompress))
            await compressed.CopyToAsync(file, Token);

        var report = ReviewAndApply(1, 0);
        Assert.Equal(total, report.Messages);
        using var store = new PawStore(Target);
        var chat = Assert.Single(store.Chats("solo", includeArchived: true));
        var manager = new ScrollContextManager(store, chat);
        var rows = store.Rows(chat.Id);
        Assert.Equal(total, rows.Count);
        Assert.Equal(total, rows.Select(r => r.Message.Id).Distinct().Count());
        Assert.Equal(rows, ScrollContextManager.CompleteRows(rows, Token));
        Assert.Equal(archived, manager.State.EvictedRows);
        Assert.Equal(rows[archived - 1].Seq, manager.State.Through);
        var summary = Assert.IsType<ContinuationSummary>(manager.State.Summary);
        Assert.True(summary.Imported);
        Assert.Equal((rows[0].Seq, rows[archived - 1].Seq), (summary.Lo, summary.Hi));
        Assert.Contains("Prepare the west gallery.", summary.Describe());
        var receipt = manager.Recall.Read(new("recall_tool", ToolCallId: "paper-2027", Seq: rows[3].Seq), Token);
        Assert.Contains($"Archive receipt\r\n{code}\r\n用紙", receipt.Text);
        var window = await manager.PrepareAsync(Assert.Single(store.Providers()), "Offline", [], cancellationToken: Token);
        Assert.Equal("scroll_memory", window.Messages[1].ContextTag);
        Assert.DoesNotContain(code, window.Messages[1].Text);
        Assert.Equal(rows.Skip(archived).Select(r => r.Message.Id), window.Messages.Skip(2).Select(m => m.Id));
        if (sample == "tiers")
        {
            Assert.Equal([3, 1], manager.State.Index.Tiers.Select(t => t.Count));
            var oldest = Assert.Single(manager.State.Index.Tiers[1]);
            Assert.Equal(9, oldest.Lines.Count);
            Assert.Equal((rows[0].Seq, rows[6].Seq), (oldest.Lines[0].Lo, oldest.Lines[0].Hi));
            Assert.Contains(code, manager.Recall.Read(new("expand", oldest.Lo, oldest.Hi), Token).Text);
        }
        else
        {
            var result = Assert.Single(window.Messages, m => m.Role == Role.Tool);
            Assert.Equal("review-live", result.ToolCallId);
            Assert.Equal("Display case 3\r\nItem 4\r\n日本語", result.Text);
        }
    }
}
