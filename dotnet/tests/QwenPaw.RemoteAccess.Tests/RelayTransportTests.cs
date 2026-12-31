using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace QwenPaw.RemoteAccess.Tests;

public sealed class RelayTransportTests
{
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Bytes(params byte[][] data)
    {
        await Task.CompletedTask;
        foreach (var chunk in data)
            yield return chunk;
    }

    private static ValueTask<RemoteChatResponse?> Result(IAsyncEnumerable<ReadOnlyMemory<byte>> data,
        string contentType = "application/octet-stream", string? runId = null, int status = 200) =>
        ValueTask.FromResult<RemoteChatResponse?>(new RemoteChatResponse(status, contentType, data, runId));

    [Fact]
    public async Task FragmentsPreserveRawInputAndOnlyTheRunHeaderIsReported()
    {
        await using var peer = new RelayPeer();
        var input = new byte[] { 0, 255, 12, 17 };
        await peer.StartAsync((id, bytes, _) =>
        {
            Assert.Equal("req", id);
            Assert.Equal(input, bytes.ToArray());
            return Result(Bytes("result"u8.ToArray()), "text/plain", "run-42", 201);
        });
        peer.Frame(new { v = 1, type = "hello", metadata = new { finished = new[] { "other" } } });
        peer.Ping();
        await peer.ExpectAsync("pong");
        peer.Open("stream", "req");
        peer.Push("data", "stream", input[..2]);
        peer.Push("data", "stream", input[2..]);
        peer.Push("end", "stream");
        var metadata = await peer.ExpectAsync("result_meta", "stream");
        Assert.Equal("req", metadata.Header.GetProperty("request_id").GetString());
        Assert.Equal(201, metadata.Metadata.GetProperty("status").GetInt32());
        Assert.Equal("text/plain", metadata.Metadata.GetProperty("content_type").GetString());
        var header = Assert.Single(metadata.Metadata.GetProperty("headers").EnumerateObject());
        Assert.Equal("x-qwenpaw-run-id", header.Name);
        Assert.Equal("run-42", header.Value.GetString());
        Assert.Equal("result"u8.ToArray(), (await peer.ExpectAsync("data", "stream")).Payload);
        await peer.ExpectAsync("end", "stream");
        await peer.FinishAsync();
    }

    [Fact]
    public async Task HeartbeatNeverInventsRuns()
    {
        await using var peer = new RelayPeer();
        await peer.StartAsync(limits: new RelayLimits(HelloMs: 30));
        var heartbeat = await peer.ExpectAsync("hello");
        Assert.Equal(0, heartbeat.Metadata.GetProperty("runs").GetArrayLength());
        Assert.Equal(0, heartbeat.Metadata.GetProperty("finished").GetArrayLength());
        await peer.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => peer.Running);
    }

    [Fact]
    public async Task MalformedBinaryHeadersAndTextAreRejectedBeforeDispatch()
    {
        static async Task RejectAsync(Action<RelayPeer> invalid)
        {
            await using var connection = new RelayPeer();
            int calls = 0;
            await connection.StartAsync((_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Result(Bytes());
            });
            connection.Open("s");
            connection.Push("data", "s", [12]);
            invalid(connection);
            connection.Push("end", "s");
            await connection.ErrorAsync("connection", "INVALID_FRAME");
            await connection.FinishAsync();
            Assert.Equal(0, calls);
        }

        await using var peer = new RelayPeer();
        await peer.StartAsync();
        peer.Raw("text"u8.ToArray(), WebSocketMessageType.Text);
        await peer.ErrorAsync("connection", "BINARY_REQUIRED");
        foreach (byte[] bytes in new byte[][]
        {
            [0, 1], [0, 0, 0, 0], [0, 1, 0, 1], [0, 0, 0, 10, 123], [0, 0, 0, 1, 255]
        })
        {
            await RejectAsync(p => p.Raw(bytes));
        }
        foreach (var header in new[]
        {
            "[]", "{}", """{"type":"ping","v":1,"v":1}""",
            """{"type":"ping","v":"1"}""", """{"type":"ping","v":2}""",
            """{"type":"data","v":1}""", """{"type":"unknown","v":1}""",
            """{"type":"open","v":1,"stream_id":"x","request_id":"r","metadata":[]}""",
            """{"type":"end","v":1,"stream_id":"x","sequence":-1}"""
        })
        {
            var json = Encoding.UTF8.GetBytes(header);
            var wire = new byte[4 + json.Length];
            BinaryPrimitives.WriteInt32BigEndian(wire, json.Length);
            json.CopyTo(wire, 4);
            await RejectAsync(p => p.Raw(wire));
        }
        await RejectAsync(p => p.Frame(new { type = "ping", v = 1 }, [1]));
        await RejectAsync(p => p.Push("data", "s", new byte[65537]));
        peer.Raw(new byte[4 + 65536 + 65537]);
        await peer.ErrorAsync("connection", "FRAME_TOO_LARGE");
        await peer.FinishAsync();
    }

    [Fact]
    public async Task UnsupportedSchemasAndDispatchErrorsStayScopedAndRedacted()
    {
        await using var peer = new RelayPeer();
        var requests = new List<string>();
        await peer.StartAsync((id, _, _) =>
        {
            requests.Add(id);
            return id switch
            {
                "unsupported" => ValueTask.FromResult<RemoteChatResponse?>(null),
                "bad-header" => Result(Bytes(), runId: "forbidden\r\nheader"),
                _ => throw new InvalidOperationException("private host detail")
            };
        });
        peer.Open("other", operation: "proxy.request");
        await peer.ErrorAsync("other", "UNSUPPORTED_OPERATION");
        peer.Open("schema", schema: 2);
        await peer.ErrorAsync("schema", "UNSUPPORTED_OPERATION");
        peer.Request("unsupported");
        await peer.ErrorAsync("unsupported", "UNSUPPORTED_OPERATION");
        peer.Request("bad-header");
        await peer.ErrorAsync("bad-header", "OPERATION_FAILED");
        peer.Request("failure");
        await peer.ErrorAsync("failure", "OPERATION_FAILED");
        await peer.FinishAsync();
        Assert.Equal(["unsupported", "bad-header", "failure"], requests);
    }

    [Fact]
    public async Task RejectsDuplicatesBeforeAndAfterCompletion()
    {
        await using var peer = new RelayPeer();
        int calls = 0;
        await peer.StartAsync((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Result(Bytes());
        });
        peer.Open("a", "once");
        peer.Open("a", "other");
        await peer.ErrorAsync("a", "STREAM_LIMIT");
        peer.Open("b", "once");
        await peer.ErrorAsync("b", "STREAM_LIMIT");
        peer.Push("end", "a");
        await peer.ExpectAsync("result_meta", "a");
        await peer.ExpectAsync("end", "a");
        peer.Open("c", "once");
        await peer.ErrorAsync("c", "STREAM_LIMIT");
        peer.Open("a", "new");
        await peer.ErrorAsync("a", "STREAM_LIMIT");
        peer.Push("end", "c");
        await peer.ErrorAsync("c", "UNKNOWN_STREAM");
        await peer.FinishAsync();
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AggregateBytesStreamCountAndOutputAreBounded()
    {
        await using var peer = new RelayPeer();
        await peer.StartAsync((_, input, _) =>
        {
            Assert.Equal(new byte[] { 1, 2, 3 }, input.ToArray());
            return Result(Bytes([1, 2], [3, 4]));
        }, new RelayLimits(InputBytes: 4, OutputBytes: 3, Streams: 2));
        peer.Open("a");
        peer.Open("b");
        peer.Open("c");
        await peer.ErrorAsync("c", "STREAM_LIMIT");
        peer.Push("data", "a", [1, 2, 3]);
        peer.Push("data", "b", [4, 5]);
        await peer.ErrorAsync("b", "BODY_TOO_LARGE");
        peer.Push("end", "b");
        await peer.ErrorAsync("b", "UNKNOWN_STREAM");
        peer.Push("end", "a");
        await peer.ExpectAsync("result_meta", "a");
        await peer.ExpectAsync("data", "a");
        await peer.ErrorAsync("a", "RESPONSE_TOO_LARGE");
        await peer.FinishAsync();
    }

    [Fact]
    public async Task ExactlyEightCreditsThenOtherStreamsAndPingsStillProgress()
    {
        await using var peer = new RelayPeer();
        await peer.StartAsync((id, _, _) =>
            Result(Bytes(id == "big" ? new byte[9 * 65536 + 3] : "ok"u8.ToArray())));
        peer.Open("big");
        for (int i = 0; i < 10; i++)
            peer.Push("window_update", "big");
        peer.Push("end", "big");
        var metadata = await peer.ExpectAsync("result_meta", "big");
        Assert.Empty(metadata.Metadata.GetProperty("headers").EnumerateObject());
        for (int i = 0; i < 8; i++)
            Assert.Equal(65536, (await peer.ExpectAsync("data", "big")).Payload.Length);
        peer.Request("other");
        await peer.ExpectAsync("result_meta", "other");
        Assert.Equal("ok"u8.ToArray(), (await peer.ExpectAsync("data", "other")).Payload);
        await peer.ExpectAsync("end", "other");
        peer.Push("window_update", "big");
        Assert.Equal(65536, (await peer.ExpectAsync("data", "big")).Payload.Length);
        peer.Ping();
        await peer.ExpectAsync("pong");
        peer.Push("window_update", "big");
        Assert.Equal(3, (await peer.ExpectAsync("data", "big")).Payload.Length);
        await peer.ExpectAsync("end", "big");
        await peer.FinishAsync();
    }

    [Fact]
    public async Task ConcurrentOperationsKeepWritesSerializedAndOrderedPerStream()
    {
        await using var peer = new RelayPeer();
        int entered = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await peer.StartAsync(async (id, _, ct) =>
        {
            if (Interlocked.Increment(ref entered) == 2)
                both.SetResult();
            await both.Task.WaitAsync(ct);
            return await Result(Bytes(Encoding.UTF8.GetBytes(id), Encoding.UTF8.GetBytes(id)));
        });
        peer.Request("one");
        peer.Request("two");
        var replies = new List<RelayReply>();
        for (int i = 0; i < 8; i++)
            replies.Add(await peer.NextAsync());
        foreach (var id in new[] { "one", "two" })
        {
            var stream = replies.Where(item => item.Stream == id).ToList();
            Assert.Equal(["result_meta", "data", "data", "end"], stream.Select(item => item.Type));
            Assert.Equal(id, Encoding.UTF8.GetString(stream[1].Payload));
            Assert.Equal(id, Encoding.UTF8.GetString(stream[2].Payload));
        }
        await peer.FinishAsync();
    }

    [Fact]
    public async Task MismatchedRequestIdOrCanceledUploadCannotFinish()
    {
        await using var peer = new RelayPeer();
        int calls = 0;
        await peer.StartAsync((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Result(Bytes());
        }, new RelayLimits(Admissions: 2));
        peer.Open("one");
        peer.Push("cancel", "one");
        peer.Push("end", "one");
        await peer.ErrorAsync("one", "UNKNOWN_STREAM");
        peer.Open("two");
        peer.Frame(new { v = 1, type = "data", stream_id = "two", request_id = "other" }, [1]);
        await peer.ErrorAsync("two", "UNKNOWN_STREAM");
        peer.Push("end", "two");
        await peer.ErrorAsync("two", "UNKNOWN_STREAM");
        peer.Open("three");
        await peer.ErrorAsync("three", "STREAM_LIMIT");
        await peer.FinishAsync();
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task SseBatchingPreservesBytesAndLimitsFragments()
    {
        await using var peer = new RelayPeer();
        var body = Enumerable.Range(0, 9000).Select(index => (byte)(index % 251)).ToArray();
        await peer.StartAsync((_, _, _) =>
            Result(Bytes(body[..17], body[17..20], body[20..22], body[22..]), "text/event-stream"));
        peer.Request("sse");
        await peer.ExpectAsync("result_meta", "sse");
        var first = await peer.ExpectAsync("data", "sse");
        Assert.Equal(body[..17], first.Payload);
        var actual = new List<byte>(first.Payload);
        while (actual.Count < body.Length)
        {
            var next = await peer.ExpectAsync("data", "sse");
            Assert.InRange(next.Payload.Length, 1, 4096);
            actual.AddRange(next.Payload);
        }
        Assert.Equal(body, actual);
        await peer.ExpectAsync("end", "sse");
        await peer.FinishAsync();
    }

    [Fact]
    public async Task SseFirstChunkIsImmediateAndCancelDisposesTheProducer()
    {
        await using var peer = new RelayPeer();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await peer.StartAsync((_, _, _) => Result(Waiting(released), "text/event-stream; charset=utf-8"));
        peer.Request("events");
        await peer.ExpectAsync("result_meta", "events");
        Assert.Equal("first"u8.ToArray(), (await peer.ExpectAsync("data", "events")).Payload);
        peer.Push("cancel", "events");
        await released.Task.WaitAsync(peer.Token);
        peer.Ping();
        await peer.ExpectAsync("pong");
        await peer.FinishAsync();
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Waiting(TaskCompletionSource released,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        try
        {
            yield return "first"u8.ToArray();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        finally
        {
            released.TrySetResult();
        }
    }

    [Fact]
    public async Task CloseCancelsExecutingAndCreditBlockedStreams()
    {
        await using var peer = new RelayPeer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await peer.StartAsync(async (id, _, ct) =>
        {
            if (id == "waiting")
            {
                entered.SetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { released.SetResult(); }
            }
            return await Result(Bytes(new byte[9 * 65536]));
        });
        peer.Request("waiting");
        await entered.Task.WaitAsync(peer.Token);
        peer.Request("blocked");
        await peer.ExpectAsync("result_meta", "blocked");
        for (int i = 0; i < 8; i++)
            await peer.ExpectAsync("data", "blocked");
        await peer.FinishAsync();
        Assert.True(released.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task LifetimeStartsOnOpenAndAlsoBoundsAnUnfinishedResponse()
    {
        await using var peer = new RelayPeer();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await peer.StartAsync((_, _, _) => Result(Waiting(released)), new RelayLimits(LifetimeMs: 300));
        peer.Open("unfinished");
        await peer.ErrorAsync("unfinished", "STREAM_TIMEOUT");
        peer.Request("streaming");
        await peer.ExpectAsync("result_meta", "streaming");
        await peer.ExpectAsync("data", "streaming");
        await peer.ErrorAsync("streaming", "STREAM_TIMEOUT");
        Assert.True(released.Task.IsCompletedSuccessfully);
        await peer.FinishAsync();
    }

    [Fact]
    public async Task WriteDeadlineEndsTheConnectionWithoutRetriedFrames()
    {
        await using var peer = new RelayPeer();
        await peer.StartAsync(limits: new RelayLimits(WriteMs: 200));
        peer.Stall = true;
        peer.Ping();
        await Assert.ThrowsAsync<IOException>(() => peer.Running.WaitAsync(peer.Token));
    }
}
