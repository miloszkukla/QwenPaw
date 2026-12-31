namespace QwenPaw.ComputerUse;

internal interface IHelperChild : IDisposable
{
    bool HasExited { get; }
    void Kill();
    Task WaitForExitAsync(CancellationToken ct);
}

/// <summary>Retain exclusive desktop ownership until the direct child's exit is confirmed.</summary>
internal sealed class HelperLease : IHelperLease
{
    // Keep an unconfirmed lease rooted even if startup failed before a caller could obtain it.
    private static readonly HashSet<HelperLease> Owned = [];
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _closing = new(1, 1);
    private readonly IHelperChild _child;
    private readonly IDisposable _desktop;
    private Stream? _channel;
    private bool _aborted, _disposed;

    internal HelperLease(IHelperChild child, IDisposable desktop, string capability)
    {
        _child = child;
        _desktop = desktop;
        Capability = capability;
        lock (Owned) Owned.Add(this);
    }

    public string Capability { get; private set; }

    public Stream Channel
    {
        get
        {
            lock (_gate)
                return _channel ?? throw new ComputerUseException("runtime_disconnected");
        }
    }

    internal void Attach(Stream channel)
    {
        lock (_gate)
        {
            if (_aborted || _channel != null || _child.HasExited)
            {
                channel.Dispose();
                throw new ComputerUseException("runtime_disconnected");
            }
            _channel = channel;
        }
    }

    public void Abort()
    {
        Stream? channel;
        lock (_gate)
        {
            if (_disposed) return;
            _aborted = true;
            Capability = "";
            channel = _channel;
            _channel = null;
            // Keep this cancellation path synchronous. Disposal independently verifies the exit.
            try { if (!_child.HasExited) _child.Kill(); }
            catch { }
        }
        try { channel?.Dispose(); }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            Abort();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await _child.WaitForExitAsync(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                if (!_child.HasExited) throw new ComputerUseException("helper_exit_unconfirmed");
            }
            catch
            {
                throw new ComputerUseException("helper_exit_unconfirmed");
            }

            try
            {
                lock (_gate)
                {
                    _disposed = true;
                    _child.Dispose();
                }
            }
            finally
            {
                try { _desktop.Dispose(); }
                finally { lock (Owned) Owned.Remove(this); }
            }
        }
        finally
        {
            _closing.Release();
        }
    }
}
