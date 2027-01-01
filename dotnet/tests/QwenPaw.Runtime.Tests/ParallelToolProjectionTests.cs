using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    // One QPCE assistant message can persist as four public messages. The
    // presentation order of receipts is independent of the order of the calls.
    private static ChatMessage[] ParallelBatch(bool reversed = false)
    {
        var group = Guid.NewGuid();
        ChatMessage[] rows =
        [
            new(Role.Assistant, "", [new("a", "inspect", """{"file":"notes"}""")]),
            new(Role.Assistant, "", [new("b", "search", """{"q":"用紙"}""")]),
            new(Role.Tool, "First receipt\r\n用紙", ToolCallId: "a", ToolName: "inspect"),
            new(Role.Tool, "Second receipt failed", ToolCallId: "b", ToolName: "search", IsError: true)
        ];
        if (reversed) (rows[2], rows[3]) = (rows[3], rows[2]);
        for (int i = 0; i < rows.Length; i++)
            rows[i] = rows[i] with { TranscriptGroup = new(group, 2, i) };
        return rows;
    }

    private async Task CheckProjections(PawStore store, ChatSpec chat, Action<ChatMessage[]> check)
    {
        var full = ConversationContext.Build(store.History(chat.Id), "system", "");
        var recent = ConversationContext.Recent(store.Scan(chat.Id, newestFirst: true), "system", "", 96_000, Token);
        var scroll = new ScrollContextManager(store, chat, counter: new CharacterCounter());
        var live = await scroll.PrepareAsync(_provider with { ContextSize = 32_000 }, "system", [], cancellationToken: Token);
        foreach (var view in new[] { full, recent, live.Messages })
        {
            Assert.Equal(Role.System, view[0].Role);
            Assert.All(view, m => Assert.Null(m.TranscriptGroup));
            check(view.Skip(1).ToArray());
        }
    }

    private static void AssertExchange(ChatMessage[] batch, ChatMessage[] projected)
    {
        Assert.Equal([Role.Assistant, Role.Tool, Role.Tool], projected.Select(m => m.Role));
        Assert.Equal("", projected[0].Text);
        Assert.Equal(batch.Take(2).SelectMany(m => m.ToolCalls!), projected[0].ToolCalls!);
        Assert.Equal(batch[2] with { TranscriptGroup = null }, projected[1]);
        Assert.Equal(batch[3] with { TranscriptGroup = null }, projected[2]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParallelToolProjectionReplaysOnlyOneInvocationAndTheOriginalReceipts(bool reversed)
    {
        var batch = ParallelBatch(reversed);
        var other = ChatSpec.Create(_chat.AgentId);
        _store.SaveChat(other);
        Add(new(Role.User, "Read notes"));
        Add(new(Role.Assistant, "Checking"));
        foreach (var message in batch)
        {
            Add(message);
            _store.Append(other.Id, new(Role.User, "unrelated"));
        }
        Add(new(Role.Assistant, "Done"));
        Add(new(Role.User, "Continue"));

        void Check(ChatMessage[] messages)
        {
            Assert.Equal(["Read notes", "Checking", "", batch[2].Text, batch[3].Text, "Done", "Continue"],
                messages.Select(m => m.Text));
            AssertExchange(batch, messages[2..5]);
        }

        await CheckProjections(_store, _chat, Check);
        _store.Dispose();
        using var reopened = new PawStore(_root.FullName);
        await CheckProjections(reopened, _chat, Check);
        var originals = reopened.History(_chat.Id).Skip(2).Take(4).ToArray();
        Assert.Equal(batch.Select(m => m.Id), originals.Select(m => m.Id));
        Assert.Equal(batch.Select(m => m.TranscriptGroup), originals.Select(m => m.TranscriptGroup));
        Assert.All(originals.Take(2), m => Assert.Single(m.ToolCalls!));
    }

    [Fact]
    public async Task ParallelToolProjectionNeverJoinsUnmarkedCallsOrSuppliesTheMissingReceipt()
    {
        var batch = ParallelBatch().Select(m => m with { TranscriptGroup = null }).ToArray();
        Add(new(Role.User, "Start"));
        Add(batch[0]);
        Add(batch[1]);
        Add(batch[3]);
        Add(batch[2]); // Late orphan. Only the standalone second call was completed.
        Add(new(Role.User, "Next"));
        Add(new(Role.Assistant, "", [new("x", "one", "{}"), new("y", "two", "{}")]));
        Add(new(Role.Tool, "Only one", ToolCallId: "x", ToolName: "one"));

        await CheckProjections(_store, _chat, messages =>
        {
            Assert.Equal(["Start", "", batch[3].Text, "Next"], messages.Select(m => m.Text));
            Assert.Equal(batch[1].ToolCalls, messages[1].ToolCalls);
            Assert.Equal(batch[3], messages[2]);
        });
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("oversized")]
    [InlineData("incomplete")]
    public void ParallelToolProjectionNeverPairsUnmarkedRowsAcrossARejectedGroup(string damage)
    {
        var batch = ParallelBatch();
        if (damage == "partial") batch[2] = batch[2] with { IsPartial = true };
        if (damage == "oversized") batch[2] = batch[2] with { Text = new string('x', TranscriptToolGroup.MaxBytes + 1) };
        if (damage == "incomplete") batch = batch[..3];
        ChatMessage[] history =
        [
            new(Role.User, "Read notes"),
            new(Role.Assistant, "", [new("earlier", "inspect", "{}")]),
            .. batch,
            new(Role.Tool, "Unrelated receipt", ToolCallId: "earlier", ToolName: "inspect"),
            new(Role.Assistant, "Next answer")
        ];
        var rows = history.Select((message, index) => new HistoryRow(index + 1, message)).ToArray();
        var plain = ConversationContext.Build(history, "", "", int.MaxValue);
        var recent = ConversationContext.Recent(rows.Reverse(), "", "", int.MaxValue, Token);
        var scroll = ScrollContextManager.CompleteRows(rows, Token).Select(row => row.Message);
        foreach (var view in new[] { plain, recent, scroll })
            Assert.Equal(["Read notes", "Next answer"], view.Select(m => m.Text));
    }

    [Theory]
    [InlineData("missing-first-call")]
    [InlineData("missing-last-receipt")]
    [InlineData("missing-first-receipt")]
    [InlineData("duplicate-call")]
    [InlineData("duplicate-receipt")]
    [InlineData("extra-receipt")]
    [InlineData("extra-partial-receipt")]
    [InlineData("wrong-id")]
    [InlineData("wrong-name")]
    [InlineData("missing-name")]
    [InlineData("blank-id")]
    [InlineData("partial-call")]
    [InlineData("partial-receipt")]
    [InlineData("wrong-group")]
    [InlineData("wrong-count")]
    [InlineData("wrong-index")]
    [InlineData("empty-guid")]
    [InlineData("missing-marker")]
    [InlineData("call-with-text")]
    [InlineData("receipt-with-call")]
    public async Task ParallelToolProjectionNeverReplaysASubsetOfAnInvalidGroup(string damage)
    {
        var batch = ParallelBatch();
        var group = batch[0].TranscriptGroup!;
        switch (damage)
        {
            case "missing-first-call": batch = batch[1..]; break;
            case "missing-last-receipt": batch = batch[..^1]; break;
            case "missing-first-receipt": batch = [batch[0], batch[1], batch[3]]; break;
            case "duplicate-call": batch[1] = batch[1] with { ToolCalls = batch[0].ToolCalls }; break;
            case "duplicate-receipt": batch[3] = batch[3] with { ToolCallId = "a", ToolName = "inspect" }; break;
            case "extra-receipt":
            case "extra-partial-receipt":
                var duplicate = batch[2] with { Id = "extra", IsPartial = damage == "extra-partial-receipt" };
                batch = [batch[0], batch[1], duplicate, batch[2], batch[3]];
                break;
            case "wrong-id": batch[2] = batch[2] with { ToolCallId = "A" }; break;
            case "wrong-name": batch[2] = batch[2] with { ToolName = "INSPECT" }; break;
            case "missing-name": batch[2] = batch[2] with { ToolName = null }; break;
            case "blank-id": batch[0] = batch[0] with { ToolCalls = [new(" ", "inspect", "{}")] }; break;
            case "partial-call": batch[0] = batch[0] with { IsPartial = true }; break;
            case "partial-receipt": batch[3] = batch[3] with { IsPartial = true }; break;
            case "wrong-group": batch[2] = batch[2] with { TranscriptGroup = new(Guid.NewGuid(), 2, 2) }; break;
            case "wrong-count": batch[1] = batch[1] with { TranscriptGroup = new(group.Id, 3, 1) }; break;
            case "wrong-index": batch[3] = batch[3] with { TranscriptGroup = new(group.Id, 2, 2) }; break;
            case "empty-guid":
                batch = batch.Select((m, i) => m with { TranscriptGroup = new(Guid.Empty, 2, i) }).ToArray();
                break;
            case "missing-marker": batch[1] = batch[1] with { TranscriptGroup = null }; break;
            case "call-with-text": batch[0] = batch[0] with { Text = "not a split call" }; break;
            case "receipt-with-call": batch[3] = batch[3] with { ToolCalls = batch[1].ToolCalls }; break;
            default: throw new ArgumentOutOfRangeException(nameof(damage));
        }

        Add(new(Role.User, "Read notes"));
        foreach (var message in batch) Add(message);
        Add(new(Role.Assistant, "Keep this answer"));
        Add(new(Role.User, "Continue"));
        await CheckProjections(_store, _chat, messages =>
        {
            Assert.Equal(["Read notes", "Keep this answer", "Continue"], messages.Select(m => m.Text));
            Assert.All(messages, m => Assert.Null(m.ToolCalls));
        });
        Assert.Equal(batch.Select(m => m.Id), _store.History(_chat.Id).Skip(1).Take(batch.Length).Select(m => m.Id));
    }

    [Fact]
    public async Task ParallelToolProjectionStopsAtAUserBoundaryAndAcceptsAFreshGroupWithReusedIds()
    {
        var interrupted = ParallelBatch();
        Add(new(Role.User, "First"));
        Add(interrupted[0]);
        Add(interrupted[1]);
        Add(new(Role.User, "Second"));
        Add(interrupted[2]);
        Add(interrupted[3]);
        var next = ParallelBatch(reversed: true);
        foreach (var row in next) Add(row);

        await CheckProjections(_store, _chat, messages =>
        {
            Assert.Equal(["First", "Second"], messages.Take(2).Select(m => m.Text));
            AssertExchange(next, messages[2..]);
        });
    }

    [Fact]
    public async Task ParallelToolProjectionRechecksTheEntireBatchAfterLateFinalization()
    {
        var batch = ParallelBatch();
        Add(new(Role.User, "Current"));
        foreach (var row in batch[..3]) Add(row);
        Add(batch[3] with { IsPartial = true });
        var receipts = _store.Rows(_chat.Id).TakeLast(2).Select(r => r.Seq).ToArray();
        await CheckProjections(_store, _chat, messages => Assert.Equal("Current", Assert.Single(messages).Text));
        var manager = Manager();
        await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        manager.Acknowledge("before", "before");
        Assert.Empty(manager.State.Acknowledged!);

        Add(batch[3]);
        await CheckProjections(_store, _chat, messages => AssertExchange(batch, messages[1..]));
        await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        manager.Acknowledge("after", "after");
        Assert.Equal(receipts, manager.State.Acknowledged!.Order());
    }

    [Fact]
    public async Task ParallelToolProjectionForkUsesOnlyItsOwnDurableReceiptPointers()
    {
        var batch = ParallelBatch(reversed: true);
        for (int i = 2; i < batch.Length; i++)
            batch[i] = batch[i] with { Text = new string('x', 800) + $" receipt marker {i}" };
        Add(new(Role.User, "Read notes"));
        foreach (var row in batch) Add(row);
        Assert.Throws<InvalidOperationException>(() => _store.Fork(_chat.Id, batch[2].Id, "Too early"));
        var child = _store.Fork(_chat.Id, batch[3].Id, "Complete");
        Add(new(Role.User, "Parent only"));
        _store.Append(child.Id, new(Role.User, "Child only"));
        _store.Dispose();

        using var store = new PawStore(_root.FullName);
        var parent = store.Rows(_chat.Id);
        var copy = store.Rows(child.Id);
        Assert.True(copy[0].Seq > parent[4].Seq);
        Assert.Equal(parent.Take(5).Select(r => r.Message.Id), copy.Take(5).Select(r => r.Message.Id));
        foreach (var chat in new[] { _chat, child })
        {
            await CheckProjections(store, chat, messages =>
            {
                Assert.Equal("Read notes", messages[0].Text);
                AssertExchange(batch, messages[1..^1]);
                Assert.Equal(chat.Id == child.Id ? "Child only" : "Parent only", messages[^1].Text);
            });

            var manager = new ScrollContextManager(store, chat, new(ToolPreviewBytes: 512), new CharacterCounter());
            var view = await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
            var rows = store.Rows(chat.Id).Where(r => r.Message.Role == Role.Tool).ToArray();
            Assert.Equal(2, rows.Length);
            foreach (var (seq, result) in rows)
            {
                var preview = Assert.Single(view.Messages, m => m.Id == result.Id);
                Assert.Contains($"seq={seq})", preview.Text);
                var recall = manager.Recall.Read(new("recall_tool", ToolCallId: result.ToolCallId, Seq: seq), Token);
                Assert.Contains(result.Text, recall.Text);
            }
            manager.Acknowledge("answer", "answer");
            Assert.Equal(rows.Select(r => r.Seq), manager.State.Acknowledged!.Order());
        }
    }

    [Fact]
    public async Task ParallelToolProjectionEvictionCountsPublicRowsAndRetainsReceiptSequencesAfterReopen()
    {
        var other = ChatSpec.Create(_chat.AgentId);
        _store.SaveChat(other);
        Add(new(Role.User, "Archive this request"));
        var batch = ParallelBatch();
        foreach (var row in batch)
        {
            _store.Append(other.Id, new(Role.User, "Foreign"));
            Add(row);
        }
        Add(new(Role.User, "Current"));
        var rows = _store.Rows(_chat.Id);
        var receipts = rows.Where(r => r.Message.Role == Role.Tool).ToArray();
        var projected = ScrollContextManager.CompleteRows(rows, Token).ToArray();
        Assert.Equal(receipts.Select(r => r.Seq), projected.Where(r => r.Message.Role == Role.Tool).Select(r => r.Seq));
        var manager = Manager();
        var window = await manager.PrepareAsync(_provider, "", [], force: true, cancellationToken: Token);
        Assert.Equal(5, window.Evicted); // One request, two calls, two receipts.
        Assert.Equal(5, manager.State.EvictedRows);
        Assert.Equal(receipts[^1].Seq, manager.State.Through);
        _store.Dispose();

        using var store = new PawStore(_root.FullName);
        var reopened = new ScrollContextManager(store, _chat, counter: new CharacterCounter());
        var replay = await reopened.PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Equal(0, replay.Evicted);
        Assert.Equal(5, reopened.State.EvictedRows);
        Assert.Equal(receipts[^1].Seq, reopened.State.Through);
        Assert.Equal("Current", Assert.Single(replay.Messages, m => m.IsRequest).Text);
        Assert.DoesNotContain(replay.Messages, m => m.ToolCalls != null || m.Role == Role.Tool);
        foreach (var (seq, result) in receipts)
        {
            var recall = reopened.Recall.Read(new("recall_tool", ToolCallId: result.ToolCallId, Seq: seq), Token);
            Assert.Contains(result.Text.Replace("\r\n", "\n"), recall.Text.Replace("\r\n", "\n"));
        }
    }

    [Fact]
    public void ParallelToolProjectionRecentKeepsTheWholeLatestExchangeUnderPressure()
    {
        var batch = ParallelBatch(reversed: true);
        Add(new(Role.User, "Older"));
        Add(new(Role.Assistant, "Done"));
        Add(new(Role.User, "Latest"));
        foreach (var row in batch) Add(row);

        var recent = ConversationContext.Recent(_store.Scan(_chat.Id, newestFirst: true), "", "", 10, Token);
        Assert.Equal("Latest", recent[0].Text);
        AssertExchange(batch, recent.Skip(1).ToArray());

        Add(new(Role.User, "New"));
        var clipped = ConversationContext.Recent(_store.Scan(_chat.Id, newestFirst: true), "", "", 48, Token);
        Assert.Equal("New", Assert.Single(clipped).Text);
    }

    [Fact]
    public async Task ParallelToolProjectionUnmarkedReceiptsMayOmitTheToolNameButCannotContradictIt()
    {
        Add(new(Role.User, "Read notes"));
        Add(new(Role.Assistant, "", [new("same", "read_file", "{}")]));
        Add(new(Role.Tool, "Wrong tool", ToolCallId: "same", ToolName: "search"));
        Add(new(Role.Assistant, "", [new("legacy", "inspect", "{}")]));
        var receipt = new ChatMessage(Role.Tool, "Legacy result", ToolCallId: "legacy");
        Add(receipt);

        await CheckProjections(_store, _chat, messages =>
        {
            Assert.Equal(["Read notes", "", "Legacy result"], messages.Select(m => m.Text));
            Assert.Equal(new ToolCall("legacy", "inspect", "{}"), Assert.Single(messages[1].ToolCalls!));
            Assert.Equal(receipt, messages[2]);
        });
    }
}
