using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using static QwenPaw.Terminal.WindowsPtyNative;

namespace QwenPaw.Terminal;

internal sealed partial class WindowsPty : ITerminalPty
{
    private readonly SafeFileHandle _job;
    private readonly ConsoleHandle _console;
    private readonly SafeFileHandle _writeHandle;
    private readonly FileStream _input;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly SemaphoreSlim _reads = new(1, 1);
    private readonly CancellationTokenSource _ended = new();
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _completion;
    private readonly Channel<byte[]> _output = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
    {
        SingleReader = true, AllowSynchronousContinuations = false
    });
    private ReadOnlyMemory<byte> _pending;
    private int _disposed;

    private WindowsPty(int id, SafeFileHandle job, SafeProcessHandle process, ConsoleHandle console,
        SafeFileHandle input, SafeFileHandle output)
    {
        ProcessId = id;
        _job = job;
        _console = console;
        _writeHandle = input;
        _input = new FileStream(input, FileAccess.Write, 1, isAsync: false);
        var source = new FileStream(output, FileAccess.Read, 1, isAsync: false);
        var drain = Task.Factory.StartNew(() => Drain(source), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var wait = Task.Factory.StartNew(() => Observe(process), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _completion = Task.WhenAll(wait, drain);
    }

    public int ProcessId { get; }
    public Task<int> ExitCode => _exit.Task;

    private void Observe(SafeProcessHandle process)
    {
        try
        {
            if (WaitForSingleObject(process, uint.MaxValue) != 0) throw new System.ComponentModel.Win32Exception();
            Check(GetExitCodeProcess(process, out int code));
            _exit.TrySetResult(code);
        }
        catch (Exception ex) { _exit.TrySetException(ex); }
        finally
        {
            process.Dispose();
            _job.Dispose();
            _ended.Cancel();
            // Older Windows versions can wait for a final frame here. Drain stays alive through close.
            _console.Dispose();
            _writes.Wait();
            try { _input.Dispose(); }
            finally { _writes.Release(); }
        }
    }

    private void Drain(FileStream source)
    {
        using (source)
        {
            try
            {
                var chunk = new byte[8192];
                int count;
                while ((count = source.Read(chunk)) > 0)
                {
                    if (Volatile.Read(ref _disposed) != 0) continue;
                    if (_output.Writer.WaitToWriteAsync().AsTask().GetAwaiter().GetResult())
                        _output.Writer.TryWrite(chunk[..count]);
                }
                _output.Writer.TryComplete();
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 109 or 232 or 233)
            {
                _output.Writer.TryComplete();
            }
            catch (Exception ex) { _output.Writer.TryComplete(ex); }
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;
        await _reads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            while (_pending.IsEmpty)
            {
                if (!await _output.Reader.WaitToReadAsync(token).ConfigureAwait(false)) return 0;
                if (_output.Reader.TryRead(out var next)) _pending = next;
            }
            int length = Math.Min(buffer.Length, _pending.Length);
            _pending[..length].CopyTo(buffer);
            _pending = _pending[length..];
            return length;
        }
        finally { _reads.Release(); }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _ended.Token);
        var ct = lifetime.Token;
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var interrupt = ct.UnsafeRegister(static handle => CancelIoEx((SafeFileHandle)handle!, 0), _writeHandle);
            await _input.WriteAsync(data, ct).ConfigureAwait(false);
        }
        catch (IOException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        finally { _writes.Release(); }
    }

    public bool Resize(int rows, int columns)
    {
        var size = Coordinates(rows, columns);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0 || _ended.IsCancellationRequested, this);
        int result = ResizePseudoConsole(_console, size);
        if (result == unchecked((int)0x80004001)) return false; // E_NOTIMPL on fixed-size hosts
        Marshal.ThrowExceptionForHR(result);
        return true;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            // Unblock a full channel first. The reader then consumes and discards residual console output.
            _output.Writer.TryComplete();
            _job.Dispose();
        }
        return new(_completion);
    }
}
