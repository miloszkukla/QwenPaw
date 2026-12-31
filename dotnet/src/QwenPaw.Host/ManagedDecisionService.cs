using QwenPaw.Local;

namespace QwenPaw.Host;

public sealed partial class ModelRouter
{
    private readonly SemaphoreSlim _decisionSlot = new(1, 1);
    private readonly CancellationTokenSource _decisionsClosed = new();
    private readonly string? _decisionServer = Environment.GetEnvironmentVariable("QWENPAW_PICCOLO_SERVER");
    private readonly string? _decisionModel = Environment.GetEnvironmentVariable("QWENPAW_PICCOLO_GGUF");
    private volatile PiccoloServer? _piccolo;

    public PiccoloInstaller Piccolo { get; }
    public bool HasCustomPiccolo => !string.IsNullOrEmpty(_decisionServer) || !string.IsNullOrEmpty(_decisionModel);
    public bool IsPiccoloReady => HasCustomPiccolo
        ? Piccolo.IsSupported && File.Exists(_decisionServer) && File.Exists(_decisionModel)
        : Piccolo.IsInstalled;
    public bool IsPiccoloRunning => _piccolo?.IsRunning == true;

    // Share one authenticated, single-slot runtime across this profile's decision clients.
    // The slot also keeps shutdown from disposing a server during an active request.
    internal async Task<byte[]> DecideAsync(ReadOnlyMemory<byte> request, CancellationToken token)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(_decisionsClosed.Token, token);
        await _decisionSlot.WaitAsync(active.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsPiccoloRunning)
            {
                if (_piccolo != null) await _piccolo.DisposeAsync().ConfigureAwait(false);
                if (!IsPiccoloReady) throw new InvalidOperationException("Piccolo files are missing.");
                LocalModelFiles files = HasCustomPiccolo ? new(_decisionServer!, _decisionModel!) : Piccolo.Location;
                _piccolo = await PiccoloServer.StartAsync(files, _localThreads?.Invoke() ?? 0, active.Token)
                    .ConfigureAwait(false);
            }
            return await _piccolo!.SendAsync(request, active.Token).ConfigureAwait(false);
        }
        finally { _decisionSlot.Release(); }
    }

    public async Task StopPiccoloAsync(CancellationToken token = default)
    {
        await _decisionSlot.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_piccolo != null) await _piccolo.DisposeAsync().ConfigureAwait(false);
            _piccolo = null;
        }
        finally { _decisionSlot.Release(); }
    }
}
