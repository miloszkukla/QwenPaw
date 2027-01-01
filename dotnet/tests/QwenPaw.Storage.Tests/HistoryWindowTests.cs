using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class MessageSearchTests
{
    [Theory]
    [InlineData(0, 3, 2, 0, 2, false, true)]
    [InlineData(1, 3, 1, 0, 2, false, true)]
    [InlineData(4, 2, 1, 2, 5, true, true)]
    [InlineData(6, 2, 5, 4, 6, true, false)]
    [InlineData(2, 0, 0, 2, 2, true, true)]
    [InlineData(0, 0, 0, 0, 0, false, true)]
    [InlineData(6, 0, 0, 6, 6, true, false)]
    [InlineData(3, 100, 100, 0, 6, false, false)]
    public async Task HistoryUsesDisplayOrderAndExclusiveBoundaryFlags(int index, int before, int after,
        int first, int last, bool hasPrevious, bool hasNext)
    {
        var other = Create();
        var rows = new List<ChatMessage>();
        for (int i = 0; i < 7; i++)
        {
            rows.Add(Append($"message {i}"));
            Append($"unrelated {i}", other);
        }

        var window = await _store.HistoryAroundAsync("main", _chat.Id, rows[index].Id, before: before,
            after: after, cancellationToken: Token);

        Assert.NotNull(window);
        Assert.Equal(_chat.Id, window.Chat.Id);
        Assert.Equal(index - first, window.AnchorIndex);
        Assert.Equal(rows[index].Id, window.Messages[window.AnchorIndex].Message.Id);
        Assert.Equal(rows.Skip(first).Take(last - first + 1), window.Messages.Select(m => m.Message));
        Assert.Equal(_store.Rows(_chat.Id).Skip(first).Take(last - first + 1).Select(m => m.Seq),
            window.Messages.Select(m => m.Seq));
        Assert.Equal(hasPrevious, window.HasPrevious);
        Assert.Equal(hasNext, window.HasNext);
        var history = _store.Rows(_chat.Id);
        HistoryPointer Pointer(int i) => new(history[i].Seq, rows[i].Id);
        Assert.Equal(hasPrevious ? Pointer(first - 1) : null, window.Previous);
        Assert.Equal(hasNext ? Pointer(last + 1) : null, window.Next);
    }

    [Fact]
    public async Task IdentityIncludesChatAndAgentAndIsRecheckedAfterArchiveAndDeletion()
    {
        var second = Create();
        var foreign = Create("other");
        var first = Append("my first message");
        _store.Append(second.Id, first with { Text = "duplicate id in different chat" });
        _store.Append(foreign.Id, first with { Text = "foreign message" });
        var hit = Assert.Single((await _store.SearchMessagesAsync("main", "first message", cancellationToken: Token)).Hits);

        var window = await _store.HistoryAroundAsync("main", hit.Chat.Id, hit.MessageId, cancellationToken: Token);
        Assert.Equal(first, Assert.Single(window!.Messages).Message);
        Assert.False(window.HasPrevious);
        Assert.False(window.HasNext);
        Assert.Null(await _store.HistoryAroundAsync("main", foreign.Id, hit.MessageId, cancellationToken: Token));
        Assert.Null(await _store.HistoryAroundAsync("other", _chat.Id, hit.MessageId, cancellationToken: Token));
        Assert.Null(await _store.HistoryAroundAsync("main", _chat.Id, "missing", cancellationToken: Token));

        _store.SaveChat(_chat with { Archived = true });
        Assert.Null(await _store.HistoryAroundAsync("main", _chat.Id, hit.MessageId, cancellationToken: Token));
        var archived = await _store.HistoryAroundAsync("main", _chat.Id, hit.MessageId, archived: true, cancellationToken: Token);
        Assert.True(archived!.Chat.Archived);
        Assert.Null(await _store.HistoryAroundAsync("main", second.Id, hit.MessageId, archived: true, cancellationToken: Token));
        _store.DeleteChat(_chat.Id);
        Assert.Null(await _store.HistoryAroundAsync("main", _chat.Id, hit.MessageId, archived: true, cancellationToken: Token));
    }

    [Fact]
    public async Task AnchorKeepsTheOriginalRunCallsAndAttachments()
    {
        var run = new RunInfo("run", _chat.Id, "p", "test", RunState.Running, DateTimeOffset.UtcNow);
        _store.SaveRun(run);
        var original = new ChatMessage(Role.Assistant, "answer", [new("call", "tool", "{}")],
            Attachments: [new("file", "text/plain", "eA==")], Reasoning: "inner");
        _store.Append(_chat.Id, original, run.Id);

        var window = await _store.HistoryAroundAsync("main", _chat.Id, original.Id, cancellationToken: Token);

        var stored = Assert.Single(window!.Messages);
        Assert.Equal(run.Id, stored.RunId);
        Assert.Equal(original.Id, stored.Message.Id);
        Assert.Equal(original.Reasoning, stored.Message.Reasoning);
        Assert.Equal(original.ToolCalls, stored.Message.ToolCalls);
        Assert.Equal(original.Attachments, stored.Message.Attachments);
    }

    [Fact]
    public async Task LargeAttachmentBoundsSearchAndBothWindowSidesWithoutHoles()
    {
        var oldest = Append("needle at beginning");
        var attached = new ChatMessage(Role.User, "needle in caption",
            Attachments: [new("large", "image/png", new string('A', 8 * 1024 * 1024))]);
        _store.Append(_chat.Id, attached);
        var latest = Append("needle at end");

        var page = await _store.SearchMessagesAsync("main", "needle", cancellationToken: Token);
        Assert.Equal(latest.Id, Assert.Single(page.Hits).MessageId);
        var next = await _store.SearchMessagesAsync("main", "needle", before: page.NextBefore!.Value,
            cancellationToken: Token);
        Assert.Equal(attached.Id, Assert.Single(next.Hits).MessageId);
        var end = await _store.SearchMessagesAsync("main", "needle", before: next.NextBefore!.Value, cancellationToken: Token);
        Assert.Equal(oldest.Id, Assert.Single(end.Hits).MessageId);
        Assert.Null(end.NextBefore);

        var recent = await _store.HistoryAroundAsync("main", _chat.Id, latest.Id, cancellationToken: Token);
        Assert.Equal(latest.Id, Assert.Single(recent!.Messages).Message.Id);
        Assert.True(recent.HasPrevious);
        Assert.False(recent.HasNext);
        var middle = await _store.HistoryAroundAsync("main", _chat.Id, recent.Previous!.MessageId, cancellationToken: Token);
        Assert.Equal(recent.Previous.Seq, middle!.Messages[middle.AnchorIndex].Seq);
        Assert.Equal(attached.Attachments, Assert.Single(middle!.Messages).Message.Attachments);
        Assert.True(middle.HasPrevious);
        Assert.True(middle.HasNext);
        Assert.Equal(latest.Id, middle.Next!.MessageId);
        var original = await _store.HistoryAroundAsync("main", _chat.Id, middle.Previous!.MessageId, cancellationToken: Token);
        Assert.Equal(middle.Previous.Seq, original!.Messages[original.AnchorIndex].Seq);
        Assert.Equal(recent.Previous, original.Next);
        Assert.Equal(oldest.Id, Assert.Single(original!.Messages).Message.Id);
        Assert.False(original.HasPrevious);
        Assert.True(original.HasNext);
    }

    [Fact]
    public async Task OmittedNeighborsPageThroughInterleavedHistoryExactlyOnceInEitherDirection()
    {
        var other = Create();
        var rows = new List<string>();
        for (int i = 0; i < 17; i++)
        {
            rows.Add(Append($"message {i}").Id);
            Append($"unrelated {i}", other);
        }
        foreach (bool earlier in new[] { true, false })
        {
            var seen = new List<string>();
            var anchor = earlier ? rows[^1] : rows[0];
            long? expected = null;
            while (true)
            {
                var window = await _store.HistoryAroundAsync("main", _chat.Id, anchor, before: earlier ? 3 : 0,
                    after: earlier ? 0 : 3, cancellationToken: Token);
                Assert.NotNull(window);
                var actual = window.Messages[window.AnchorIndex];
                Assert.Equal(anchor, actual.Message.Id);
                if (expected.HasValue) Assert.Equal(expected, actual.Seq);
                var ids = window.Messages.Select(m => m.Message.Id);
                seen.AddRange(earlier ? ids.Reverse() : ids);
                Assert.True(seen.Count <= rows.Count);
                var next = earlier ? window.Previous : window.Next;
                if (next == null) break;
                anchor = next.MessageId;
                expected = next.Seq;
            }
            Assert.Equal(earlier ? rows.AsEnumerable().Reverse() : rows, seen);
        }
    }

    [Fact]
    public async Task ReusingAMessageIdAfterHistoryReplacementChangesItsNeighborSequence()
    {
        var old = Append("old");
        var newest = Append("new");
        var page = await _store.HistoryAroundAsync("main", _chat.Id, newest.Id, before: 0, cancellationToken: Token);
        var pointer = Assert.IsType<HistoryPointer>(page!.Previous);
        _store.ReplaceHistory(_chat.Id, [old, newest]);

        var rebuilt = await _store.HistoryAroundAsync("main", _chat.Id, pointer.MessageId, cancellationToken: Token);

        var actual = rebuilt!.Messages[rebuilt.AnchorIndex];
        Assert.Equal(pointer.MessageId, actual.Message.Id);
        Assert.NotEqual(pointer.Seq, actual.Seq);
    }

    [Theory]
    [InlineData(-1, 10)]
    [InlineData(0, -1)]
    [InlineData(101, 1)]
    [InlineData(1, 101)]
    public async Task InvalidWindowSizesAreRejected(int before, int after) =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _store.HistoryAroundAsync("main", _chat.Id, "id", before: before, after: after, cancellationToken: Token));
}
