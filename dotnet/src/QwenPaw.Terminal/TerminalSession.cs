using System.Text;
using System.Threading.Channels;

namespace QwenPaw.Terminal;

internal readonly record struct TerminalSize(int Rows, int Columns);
internal readonly record struct TerminalResult(int? Code, bool Stopped, string? Error);

/// <summary>One shell, one serial input queue, one independently drained screen.</summary>
internal sealed class TerminalSession
{
    private readonly record struct Input(string? Text, TerminalSize Size);
    private readonly Channel<Input> _input = Channel.CreateBounded<Input>(new BoundedChannelOptions(256)
    {
        SingleReader = true, AllowSynchronousContinuations = false
    });
    private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private readonly TerminalScreen _screen;
    private TerminalSize? _fixedSize;
    private volatile bool _started;
    private bool _changed;
    private int _queued;

    internal TerminalSession(TerminalSize size, Func<ITerminalPty> start)
    {
        _screen = new(size.Rows, size.Columns);
        Completion = Task.Run(() => RunAsync(start));
        AppDomain.CurrentDomain.ProcessExit += OnExit;
        _ = Completion.ContinueWith(_ => AppDomain.CurrentDomain.ProcessExit -= OnExit,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal Task<TerminalResult> Completion { get; }
    internal bool Running => _started && !_stop.Task.IsCompleted && !Completion.IsCompleted;
    internal void Stop() => _stop.TrySetResult();

    private void OnExit(object? sender, EventArgs e)
    {
        Stop();
        Completion.Wait(TimeSpan.FromSeconds(3));
    }

    internal bool TryWrite(string text)
    {
        if (!Running || text.Length is 0 or > 32768) return false;
        if (Interlocked.Add(ref _queued, text.Length) <= 32768 && _input.Writer.TryWrite(new(text, default)))
            return true;
        Interlocked.Add(ref _queued, -text.Length);
        return false;
    }

    internal TerminalSize? FixedSize { get { lock (_gate) return _fixedSize; } }
    internal bool TryResize(TerminalSize size) => Running && FixedSize == null && _input.Writer.TryWrite(new(null, size));

    internal ScreenFrame? TakeFrame()
    {
        lock (_gate)
        {
            if (!_changed) return null;
            _changed = false;
            return _screen.Snapshot();
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _screen.Clear();
            _changed = true;
        }
    }

    private async Task<TerminalResult> RunAsync(Func<ITerminalPty> start)
    {
        try
        {
            if (_stop.Task.IsCompleted) return new(null, true, null);
            var pty = start();
            using var lifetime = new CancellationTokenSource();
            var token = lifetime.Token;
            var reader = Task.Run(() => ReadAsync(pty, token));
            var writer = Task.Run(() => WriteAsync(pty, token));
            try
            {
                _started = true;
                var first = await Task.WhenAny(reader, writer, pty.ExitCode, _stop.Task);
                if (_stop.Task.IsCompleted) return new(null, true, null);
                await first;
                // EOF and exit status can arrive in either order. Give trailing output a bounded drain.
                var drain = Task.WhenAll(reader, pty.ExitCode);
                if (await Task.WhenAny(drain, _stop.Task, Task.Delay(500)) == drain) await drain;
                return new(pty.ExitCode.IsCompletedSuccessfully ? pty.ExitCode.Result : null, _stop.Task.IsCompleted, null);
            }
            finally
            {
                _started = false;
                _input.Writer.TryComplete();
                await lifetime.CancelAsync();
                // Native shutdown must be able to interrupt a blocked write or read.
                try { await pty.DisposeAsync(); }
                finally
                {
                    try { await Task.WhenAll(reader, writer); }
                    catch (Exception) when (token.IsCancellationRequested) { }
                }
            }
        }
        catch (Exception ex)
        {
            return new(null, false, ex is PlatformNotSupportedException or EntryPointNotFoundException or DllNotFoundException
                ? "This system lacks the required terminal support."
                : "The shell could not start or lost its connection. Check the directory and system requirements.");
        }
    }

    private async Task ReadAsync(ITerminalPty pty, CancellationToken token)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[4096];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = await pty.ReadAsync(bytes, token);
            int length = decoder.GetChars(bytes, 0, read, chars, 0, flush: read == 0);
            if (length != 0)
            {
                lock (_gate)
                {
                    _screen.Feed(new string(chars, 0, length));
                    _changed = true;
                }
            }
            if (read == 0) break;
        }
    }

    private async Task WriteAsync(ITerminalPty pty, CancellationToken token)
    {
        await foreach (var item in _input.Reader.ReadAllAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if (item.Text is { } text)
            {
                await pty.WriteAsync(Encoding.UTF8.GetBytes(text), token);
                Interlocked.Add(ref _queued, -text.Length);
            }
            else if (FixedSize == null)
            {
                bool resized = pty.Resize(item.Size.Rows, item.Size.Columns);
                lock (_gate)
                {
                    if (!resized)
                    {
                        _fixedSize = _screen.Size;
                        continue;
                    }
                    _screen.Resize(item.Size.Rows, item.Size.Columns);
                    _changed = true;
                }
            }
        }
    }
}
