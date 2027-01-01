using System.Collections;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class MessageSearchTests
{
    private static TimeSpan Deadline => TimeSpan.FromSeconds(10);

    [Fact]
    public async Task CancellingAReaderDoesNotBlockOrInterruptWritesOnTheSameStore()
    {
        Append("shared original");
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        var search = _store.SearchMessagesAsync("main", "shared", cancellationToken: cancelled.Token,
            visibleText: message =>
            {
                started.TrySetResult();
                if (!resume.Wait(Deadline, Token)) throw new TimeoutException();
                return message.Text;
            });
        try
        {
            await started.Task.WaitAsync(Deadline, Token);
            await Task.Run(() => Append("shared during search"), Token).WaitAsync(Deadline, Token);
            cancelled.Cancel();
        }
        finally { resume.Set(); }

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        Assert.Equal(cancelled.Token, error.CancellationToken);
        Append("shared after search");
        var result = await _store.SearchMessagesAsync("main", "shared", cancellationToken: Token);
        Assert.Equal(["shared after search", "shared during search", "shared original"], result.Hits.Select(h => h.Snippet));
    }

    [Fact]
    public async Task OneSearchSeesOneSnapshotEvenIfAnotherHostChangesTheArchiveState()
    {
        Append("shared earlier");
        Append("shared later");
        using var other = new PawStore(_root.FullName);
        int reads = 0;
        var page = await _store.SearchMessagesAsync("main", "shared", cancellationToken: Token,
            visibleText: message =>
            {
                if (reads++ == 0) other.SaveChat(_chat with { Archived = true });
                return message.Text;
            });

        Assert.Equal(2, page.Hits.Count);
        Assert.All(page.Hits, hit => Assert.False(hit.Chat.Archived));
        Assert.Empty((await _store.SearchMessagesAsync("main", "shared", cancellationToken: Token)).Hits);
        var archived = await _store.SearchMessagesAsync("main", "shared", archived: true, cancellationToken: Token);
        Assert.Equal(page.Hits.Select(h => h.MessageId), archived.Hits.Select(h => h.MessageId));
        Assert.Null(await _store.HistoryAroundAsync("main", _chat.Id, page.Hits[0].MessageId, cancellationToken: Token));
    }

    [Fact]
    public async Task CancellingWhileAWriteHoldsTheStoreLockDoesNotWaitForThatWrite()
    {
        Append("old");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        var next = new ChatMessage(Role.User, "replacement");
        var history = new HeldHistory(started, resume, next);
        var writer = Task.Run(() => _store.ReplaceHistory(_chat.Id, history), Token);
        try
        {
            await started.Task.WaitAsync(Deadline, Token);
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var search = _store.SearchMessagesAsync("main", "old", cancellationToken: cancelled.Token);
            var window = _store.HistoryAroundAsync("main", _chat.Id, next.Id, cancellationToken: cancelled.Token);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.WaitAsync(Deadline, Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => window.WaitAsync(Deadline, Token));
            Assert.False(writer.IsCompleted);
        }
        finally { resume.Set(); }
        await writer.WaitAsync(Deadline, Token);
        var current = await _store.HistoryAroundAsync("main", _chat.Id, next.Id, cancellationToken: Token);
        Assert.Equal(next, Assert.Single(current!.Messages).Message);
    }

    private sealed class HeldHistory(TaskCompletionSource started, ManualResetEventSlim resume, ChatMessage message)
        : IReadOnlyList<ChatMessage>
    {
        public int Count => 1;
        public ChatMessage this[int index] => index == 0 ? message : throw new ArgumentOutOfRangeException(nameof(index));
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public IEnumerator<ChatMessage> GetEnumerator()
        {
            started.TrySetResult();
            if (!resume.Wait(Deadline, Token)) throw new TimeoutException();
            yield return message;
        }
    }

    [Fact]
    public async Task PreCancelledSearchAndWindowReturnNoData()
    {
        var message = Append("private");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _store.SearchMessagesAsync("main", "private", cancellationToken: cancelled.Token,
                visibleText: _ => throw new InvalidOperationException("Projection must not run.")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _store.HistoryAroundAsync("main", _chat.Id, message.Id, cancellationToken: cancelled.Token));
    }

    [Fact]
    public async Task MissingProjectionTextIsHiddenAndProjectionFailureReleasesTheReader()
    {
        Append("private");
        var hidden = await _store.SearchMessagesAsync("main", "private", cancellationToken: Token, visibleText: _ => null!);
        Assert.Empty(hidden.Hits);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _store.SearchMessagesAsync("main", "private", cancellationToken: Token,
                visibleText: _ => throw new InvalidOperationException("Projection failed.")));

        var added = Append("new");
        var current = await _store.HistoryAroundAsync("main", _chat.Id, added.Id, cancellationToken: Token);
        Assert.Equal(added.Id, current!.Messages[current.AnchorIndex].Message.Id);
    }

    [Fact]
    public async Task DisposedStoreCannotStartNewReaders()
    {
        var message = Append("private");
        _store.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            _store.SearchMessagesAsync("main", "private", cancellationToken: Token));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            _store.HistoryAroundAsync("main", _chat.Id, message.Id, cancellationToken: Token));
    }
}
