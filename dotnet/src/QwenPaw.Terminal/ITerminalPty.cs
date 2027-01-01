namespace QwenPaw.Terminal;

/// <summary>One private PTY. The reader and writer may run concurrently with teardown.</summary>
internal interface ITerminalPty : IAsyncDisposable
{
    int ProcessId { get; }
    Task<int> ExitCode { get; }
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token);
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token);
    /// <returns>False only when this host cannot resize the PTY.</returns>
    bool Resize(int rows, int columns);
}
