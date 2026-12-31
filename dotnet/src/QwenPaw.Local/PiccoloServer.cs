namespace QwenPaw.Local;

/// <summary>A private, authenticated SystemOne service. Starting it never initiates a download.</summary>
public sealed class PiccoloServer : IAsyncDisposable
{
    public const string Model = "agentscope-ai/Piccolo-4B-Q4_K_M";
    private readonly LocalModelServer _server;

    private PiccoloServer(LocalModelServer server) => _server = server;

    public bool IsRunning => _server.IsRunning;
    public int ProcessId => _server.ProcessId;
    public int Threads => _server.Threads;

    /// <summary>Always verify this platform's complete runtime and model, including user-selected paths.</summary>
    public static Task<PiccoloServer> StartAsync(LocalModelFiles files, int threads = 0,
        CancellationToken cancellationToken = default, int contextSize = 2048) =>
        StartVerifiedAsync(files, PiccoloRelease.Current, threads, cancellationToken, contextSize);

    internal static async Task<PiccoloServer> StartVerifiedAsync(LocalModelFiles files, RuntimeRelease? release,
        int threads = 0, CancellationToken cancellationToken = default, int contextSize = 2048)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(files);
        if (release?.IsPiccolo != true)
            throw new PlatformNotSupportedException("No pinned Piccolo CPU or Metal runtime is available for this platform.");
        if (contextSize is < 512 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(contextSize), "Use a Piccolo context of 512 through 8192 tokens.");
        if (threads is < 0 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(threads));
        var options = new LocalModelOptions(Model, contextSize, 1, threads);
        var server = await LocalModelServer.StartCoreAsync(files with { Release = release, VerifyFlash = false },
            options, cancellationToken).ConfigureAwait(false);
        return new(server);
    }

    /// <summary>Pass this method directly as the decision client's transport callback.</summary>
    public Task<byte[]> SendAsync(ReadOnlyMemory<byte> request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(!IsRunning, this);
        return _server.Decision.SendAsync(request, cancellationToken);
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
