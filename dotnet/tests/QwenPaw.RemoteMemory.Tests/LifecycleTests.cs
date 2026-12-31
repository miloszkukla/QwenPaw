using System.Net;
using QwenPaw.Core;

namespace QwenPaw.RemoteMemory.Tests;

public sealed class LifecycleTests
{
    private static RemoteMemoryOptions Options(RemoteMemoryBackend backend) =>
        new(backend, "https://service.invalid/prefix", AutoRecall: true, AutoPersist: true);

    [Theory]
    [InlineData(RemoteMemoryBackend.Adbpg)]
    [InlineData(RemoteMemoryBackend.OpenViking)]
    public async Task SimultaneousClientsSubmitOneBatchAndPersistItsReceipt(RemoteMemoryBackend backend)
    {
        using var trial = new Trial();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool IsAppend(Request call) => call.Path.EndsWith("/add/", StringComparison.Ordinal) ||
            call.Path.EndsWith("/messages/batch", StringComparison.Ordinal);
        trial.Respond = async (call, token) =>
        {
            if (IsAppend(call))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return Trial.Default(call);
        };
        using var one = trial.Connect(Options(backend));
        using var two = trial.Connect(Options(backend));
        var first = one.PersistAsync(Trial.Turn, Trial.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Trial.Token);
        var second = two.PersistAsync(Trial.Turn, Trial.Token);
        Assert.False(second.IsCompleted);
        release.SetResult();
        Assert.True(await first);
        Assert.False(await second);
        using var restarted = trial.Connect(Options(backend));
        Assert.False(await restarted.PersistAsync(Trial.Turn, Trial.Token));
        Assert.Single(trial.Requests, IsAppend);
        string directory = Assert.Single(Directory.GetDirectories(Path.Combine(trial.Root, "plugin-state")));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        Assert.Single(Directory.GetFiles(directory, "*.json"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(directory));
            foreach (var file in Directory.GetFiles(directory))
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    [Theory]
    [InlineData(RemoteMemoryBackend.Adbpg, """{"Completed":null,"Pending":[]}""")]
    [InlineData(RemoteMemoryBackend.OpenViking, """{"Completed":null,"Pending":[]}""")]
    [InlineData(RemoteMemoryBackend.Adbpg, "malformed")]
    [InlineData(RemoteMemoryBackend.OpenViking, "malformed")]
    public async Task CorruptReceiptsDoNotTriggerUnreviewedReplay(RemoteMemoryBackend backend, string body)
    {
        using var trial = new Trial();
        using var first = trial.Connect(Options(backend));
        Assert.True(await first.PersistAsync(Trial.Turn, Trial.Token));
        string path = Assert.Single(Directory.GetFiles(trial.Root, "*.json", SearchOption.AllDirectories));
        File.WriteAllText(path, body);
        trial.Requests.Clear();
        using var second = trial.Connect(Options(backend));
        Assert.False(await second.PersistAsync(Trial.Turn, Trial.Token));
        Assert.Contains("private memory state", second.LastError);
        Assert.All(trial.Requests, call => Assert.Equal("/prefix/health", call.Path));
    }

    [Fact]
    public void IdentityCorruptionAndSymlinkedStateFailClosed()
    {
        using var trial = new Trial();
        using (var first = trial.Connect(Trial.Adbpg)) Assert.Empty(trial.Requests);
        string marker = Path.Combine(trial.Root, "plugin-state", "memory-adbpg", "installation-id");
        File.WriteAllText(marker, "corrupt");
        Assert.Throws<InvalidDataException>(() => trial.Connect(Trial.Adbpg));
        if (OperatingSystem.IsWindows()) return;
        using var other = new Trial();
        Directory.CreateSymbolicLink(Path.Combine(other.Root, "plugin-state"), trial.Root);
        Assert.Throws<IOException>(() => other.Connect(Trial.Viking));
        Assert.False(Directory.Exists(Path.Combine(trial.Root, "memory-openviking")));
    }

    [Theory]
    [InlineData(RemoteMemoryBackend.Adbpg)]
    [InlineData(RemoteMemoryBackend.OpenViking)]
    public async Task AlreadyCanceledOperationsNeverUseTransport(RemoteMemoryBackend backend)
    {
        using var trial = new Trial();
        using var service = trial.Connect(Options(backend));
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RecallAsync("query", source.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PersistAsync(Trial.Turn, source.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ProbeAsync(source.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.Tools[0].Execute(new("query", "memory_search", """{"query":"q"}"""), source.Token));
        Assert.Empty(trial.Requests);
    }

    [Theory]
    [InlineData(RemoteMemoryBackend.Adbpg, false)]
    [InlineData(RemoteMemoryBackend.Adbpg, true)]
    [InlineData(RemoteMemoryBackend.OpenViking, false)]
    [InlineData(RemoteMemoryBackend.OpenViking, true)]
    public async Task DisposalAndCancellationStopWaitingForAResponse(RemoteMemoryBackend backend, bool dispose)
    {
        using var trial = new Trial();
        using var service = trial.Connect(Options(backend));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        trial.Respond = async (call, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Trial.Default(call);
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Trial.Token);
        var pending = service.PersistAsync(Trial.Turn, stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Trial.Token);
        if (dispose) service.Dispose();
        else stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), Trial.Token));
        Assert.Null(service.LastError);
        Assert.Single(trial.Requests);
        Assert.Empty(trial.Delays);
    }

    [Fact]
    public async Task CancelDuringCommitBackoffKeepsAcknowledgedBatch()
    {
        using var trial = new Trial();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        trial.Respond = (request, _) => Task.FromResult(request.Path.EndsWith("/commit", StringComparison.Ordinal)
            ? Trial.Json("unavailable", 503) : Trial.Default(request));
        var options = Trial.Viking with { AutoPersist = true, CommitPolicy = OpenVikingCommitPolicy.EveryTurn };
        using var service = trial.Connect(options, delay: (_, token) =>
        {
            entered.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Trial.Token);
        var pending = service.PersistAsync(Trial.Turn, stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Trial.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        trial.Respond = (request, _) => Task.FromResult(Trial.Default(request));
        using var next = trial.Connect(options);
        Assert.True(await next.PersistAsync(Trial.Turn, Trial.Token));
        Assert.Single(trial.Requests, r => r.Path.EndsWith("/messages/batch", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(401, "unauthorized")]
    [InlineData(403, "denied")]
    [InlineData(200, """{"status":"error","error":{"code":"INVALID_ARGUMENT"}}""")]
    [InlineData(200, """{"status":"ok","result":false}""")]
    [InlineData(200, """{"status":"ok"}""")]
    [InlineData(200, "malformed")]
    public async Task UnconfirmedOpenVikingAppendDoesNotAdvanceReceiptOrCommit(int code, string content)
    {
        using var trial = new Trial();
        var options = Trial.Viking with { AutoPersist = true, CommitPolicy = OpenVikingCommitPolicy.EveryTurn };
        trial.Respond = (request, _) => Task.FromResult(request.Path.EndsWith("/messages/batch", StringComparison.Ordinal)
            ? Trial.Json(content, code) : Trial.Default(request));
        using var service = trial.Connect(options);
        Assert.False(await service.PersistAsync(Trial.Turn, Trial.Token));
        Assert.NotNull(service.LastError);
        Assert.Empty(trial.Delays);
        Assert.DoesNotContain(trial.Requests, r => r.Path.EndsWith("/commit", StringComparison.Ordinal));
        trial.Respond = (request, _) => Task.FromResult(Trial.Default(request));
        Assert.True(await service.PersistAsync(Trial.Turn, Trial.Token));
        Assert.Null(service.LastError);
        Assert.Single(trial.Requests, r => r.Path.EndsWith("/commit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PerRequestTimeoutAlsoBoundsTheBodyStream()
    {
        using var trial = new Trial();
        trial.Respond = (_, _) => Task.FromResult(new HttpResponseMessage { Content = new BlockedBody() });
        using var service = trial.Connect(Trial.Adbpg with { AutoRecall = true, Timeout = 1 });
        Assert.Empty(await service.RecallAsync("query", Trial.Token).WaitAsync(TimeSpan.FromSeconds(5), Trial.Token));
        Assert.Equal("ADBPG request timed out.", service.LastError);
    }

    private sealed class BlockedBody : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Expected a cancellation token.");

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) =>
            Task.Delay(Timeout.InfiniteTimeSpan, token);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
