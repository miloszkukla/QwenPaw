using System.Buffers.Binary;
using System.Text.Json;
using System.Threading.Channels;

namespace QwenPaw.ComputerUse.Tests;

internal sealed class NativeTestStream : Stream
{
    internal const string Session = "session-synthetic";
    internal const string Turn = "turn-synthetic";
    internal const int Deadline = 1000;
    internal const string Capability = "synthetic-handshake";
    internal const string App = "app:/Applications/Example.app";
    internal const string Location = "/Applications/Example.app";
    internal static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    private readonly CancellationTokenSource _guard = CancellationTokenSource.CreateLinkedTokenSource(
        TestContext.Current.CancellationToken);
    private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<JsonElement> _writes = Channel.CreateUnbounded<JsonElement>();
    private readonly MemoryStream _pending = new();
    private ReadOnlyMemory<byte> _part;

    internal NativeTestStream()
    {
        Guard = _guard.Token;
        _guard.CancelAfter(TimeSpan.FromSeconds(8));
        Client = new NativeProtocol(this, Session, Turn, Clock);
    }

    internal readonly NativeClock Clock = new();
    internal NativeProtocol Client { get; }
    internal CancellationToken Guard { get; }
    internal bool Closed { get; private set; }
    internal bool FailFlush { get; set; }
    internal TaskCompletionSource? DelayedHeader { get; set; }
    internal int WriteAttempts { get; private set; }
    internal bool HasWrite => _writes.Reader.TryPeek(out _);
    internal int Approvals { get; private set; }

    internal ValueTask<JsonElement> SentAsync() => _writes.Reader.ReadAsync(Guard);
    internal static string Id(JsonElement request) => request.GetProperty("request_id").GetString()!;
    internal void Push(byte[] bytes) => _replies.Writer.TryWrite(bytes);
    internal void Eof() => _replies.Writer.TryComplete();

    internal void Reply(object message) => Json(JsonSerializer.SerializeToUtf8Bytes(message));

    internal void Json(byte[] payload)
    {
        var wire = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(wire, payload.Length);
        payload.CopyTo(wire, 4);
        Push(wire);
    }

    internal Task HelloAsync()
    {
        Reply(new { request_id = "hello", ok = true, result = new { protocol_version = 2 } });
        return Client.HelloAsync(Capability, Guard);
    }

    internal async Task ReadyAsync()
    {
        await HelloAsync();
        Assert.Equal("hello", Id(await SentAsync()));
    }

    internal Task<JsonElement> CallAsync(string method = "click",
        Func<NativeApproval, CancellationToken, ValueTask<bool>>? approval = null, CancellationToken? ct = null) =>
        Client.RequestAsync(method, Empty, Deadline, approval ?? Allow, ct ?? Guard);

    private ValueTask<bool> Allow(NativeApproval request, CancellationToken ct)
    {
        Approvals++;
        return ValueTask.FromResult(true);
    }

    internal void Challenge(string id = "approval-1", string session = Session, string turn = Turn, int version = 2,
        string app = App, string path = Location, int deadline = Deadline, string display = "Example")
    {
        Reply(new
        {
            request_id = id, method = "request_app_approval", protocol_version = version,
            meta = new { session_id = session, turn_id = turn, deadline_ms = deadline },
            @params = new
            {
                canonical_app_id = app, display_name = display, identity_evidence = new { path },
                risk = "low", warning = ""
            }
        });
    }

    internal void Success(JsonElement request) =>
        Reply(new { request_id = Id(request), ok = true, result = new { changed = true } });

    internal void Failure(JsonElement request, string code) => Reply(new
    {
        request_id = Id(request), ok = false, error = new { code, message = "private helper diagnostic" }
    });

    internal async Task DecisionAsync(string expected, string id = "approval-1")
    {
        var reply = await SentAsync();
        Assert.Equal(id, Id(reply));
        Assert.Equal(2, reply.GetProperty("protocol_version").GetInt32());
        Assert.Equal(expected, reply.GetProperty("result").GetProperty("decision").GetString());
        Assert.False(reply.TryGetProperty("params", out _));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        // Deliberately ignore cancellation until Dispose to test interruption of an uncooperative read.
        if (_part.IsEmpty)
        {
            if (!await _replies.Reader.WaitToReadAsync(CancellationToken.None))
                return 0;
            _part = await _replies.Reader.ReadAsync(CancellationToken.None);
        }
        int count = Math.Min(3, Math.Min(_part.Length, buffer.Length));
        _part[..count].CopyTo(buffer);
        _part = _part[count..];
        return count;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        WriteAttempts++;
        if (DelayedHeader is { } delay)
        {
            DelayedHeader = null;
            return new ValueTask(delay.Task);
        }
        return _pending.WriteAsync(buffer, ct);
    }

    public override Task FlushAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var wire = _pending.ToArray();
        _pending.SetLength(0);
        Assert.Equal(wire.Length - 4, BinaryPrimitives.ReadInt32LittleEndian(wire));
        _writes.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(wire.AsSpan(4)));
        if (FailFlush)
            throw new IOException("private stream diagnostic");
        return Task.CompletedTask;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !Closed)
        {
            Closed = true;
            Eof();
            _writes.Writer.TryComplete();
            _pending.Dispose();
            _guard.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class NativeClock : TimeProvider
{
    private readonly List<Timer> _timers = [];
    private TimeSpan _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    internal void Advance(TimeSpan duration)
    {
        Timer[] expired;
        lock (_timers)
        {
            _now += duration;
            expired = _timers.Where(timer => timer.Expires <= _now).ToArray();
        }
        foreach (var timer in expired)
            timer.Fire();
    }

    private sealed class Timer(NativeClock clock, TimerCallback callback, object? state) : ITimer
    {
        internal TimeSpan Expires { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._timers)
            {
                Expires = clock._now + dueTime;
                clock._timers.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                    clock._timers.Add(this);
            }
            return true;
        }

        internal void Fire()
        {
            lock (clock._timers)
                if (!clock._timers.Remove(this))
                    return;
            callback(state);
        }

        public void Dispose()
        {
            lock (clock._timers)
                clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
