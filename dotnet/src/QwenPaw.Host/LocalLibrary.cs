using QwenPaw.Core;
using QwenPaw.Local;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    public async Task<ProviderProfile> RegisterGgufAsync(string alias, string path, string? sha256 = null,
        IProgress<LocalProgress>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var change = WorkspaceLease.Acquire(Root, "gguf:" + alias, exclusive: true);
        string id = "gguf-" + alias;
        var prior = Store.Providers().FirstOrDefault(p => p.Id == id);
        if (prior != null && (!prior.RegisteredGguf || prior.Model != alias))
            throw new InvalidOperationException("This provider ID is in use. Choose another alias.");

        var entry = await Models.Library.RegisterAsync(alias, path, sha256, progress, token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            // The profile can be restored without any file references. Never attach a
            // different model to an existing chat by quietly reusing that alias.
            if (prior != null && !prior.BaseUrl.StartsWith($"local://gguf/{entry.Sha256}/", StringComparison.Ordinal))
                throw new InvalidOperationException("This alias belongs to a different file. Choose a new alias.");
            var provider = ModelRouter.GgufProfile(entry);
            Store.SaveProvider(provider);
            return provider;
        }
        catch
        {
            Models.Library.Forget(alias, entry.Revision);
            throw;
        }
    }

    public async Task ForgetGgufAsync(string alias, string expectedRevision, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var change = WorkspaceLease.Acquire(Root, "gguf:" + alias, exclusive: true);
        var entry = Models.Library.Get(alias);
        if (entry.Revision != expectedRevision) throw new InvalidOperationException("Review the current registration first.");
        var provider = ModelRouter.GgufProfile(entry);
        var stored = Store.Providers().FirstOrDefault(p => p.Id == provider.Id);
        if (stored != null && stored != provider)
            throw new InvalidOperationException("This provider no longer matches the registered file.");
        await Models.StopRegistrationAsync(provider, token).ConfigureAwait(false);
        if (stored != null) Store.DeleteProvider(provider.Id);
        try
        {
            if (!Models.Library.Forget(alias, entry.Revision))
                throw new InvalidOperationException("The selected registration is missing.");
        }
        catch
        {
            if (stored != null) Store.SaveProvider(stored);
            throw;
        }
    }
}

public sealed partial class ModelRouter
{
    private readonly string _profileRoot;
    private string? _runningKey;
    private int _localUsers;
    public LocalModelLibrary Library { get; }

    public static ProviderProfile GgufProfile(LocalModelEntry entry) => new(
        "gguf-" + entry.Alias, entry.Alias + " · GGUF", ProviderKind.OpenAI,
        $"local://gguf/{entry.Sha256}/{entry.Revision}", entry.Alias,
        MaxTokens: Local.MaxTokens, ContextSize: Local.ContextSize);

    private LocalModelEntry RegisteredFile(ProviderProfile profile)
    {
        var entry = Library.Get(profile.Model);
        var current = GgufProfile(entry);
        if (profile.Id != current.Id || profile.BaseUrl != current.BaseUrl ||
            profile.Kind != current.Kind || profile.KeyVariable != null)
            throw new InvalidOperationException("The selected local model changed. Review the current registration first.");
        return entry;
    }

    public bool IsReadyFor(ProviderProfile profile)
    {
        if (!profile.RegisteredGguf) return profile.Id != Local.Id || IsReady;
        try
        {
            if (!Library.IsRuntimeInstalled) return false;
            var entry = RegisteredFile(profile);
            return new FileInfo(entry.ModelPath) is { Exists: true, LinkTarget: null } file && file.Length == entry.Size;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException or
            InvalidOperationException or ArgumentException or InvalidDataException) { return false; }
    }

    internal async Task StopRegistrationAsync(ProviderProfile provider, CancellationToken token)
    {
        await _start.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_runningKey != provider.BaseUrl || _server == null) return;
            if (Volatile.Read(ref _localUsers) != 0) throw new InvalidOperationException("Finish the local request first.");
            await _server.DisposeAsync().ConfigureAwait(false);
            _server = null;
            _runningKey = null;
        }
        finally { _start.Release(); }
    }

    // One resident CPU model per host. A tool call or a streaming response can keep
    // using the server between model steps. Switching must never stop its process.
    private sealed class LocalUse(ModelRouter owner, ProviderProfile profile, FileStream? lease) : IDisposable
    {
        public ProviderProfile Profile => profile;
        public void Dispose()
        {
            Interlocked.Decrement(ref owner._localUsers);
            lease?.Dispose();
        }
    }

    private async Task<LocalUse?> UseLocalAsync(ProviderProfile? profile, CancellationToken token)
    {
        if (profile?.ManagedLocal != true) return null;
        if (!IsReadyFor(profile)) throw new InvalidOperationException(profile.RegisteredGguf
            ? "Check the selected GGUF reference and install the local runtime in Models."
            : "Install QwenPaw-Flash in Models or choose a configured provider before sending.");
        await _start.WaitAsync(token).ConfigureAwait(false);
        FileStream? lease = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (profile.RegisteredGguf)
                lease = WorkspaceLease.Acquire(_profileRoot, "gguf:" + profile.Model);
            var entry = profile.RegisteredGguf ? RegisteredFile(profile) : null;
            var selected = entry == null ? Local : GgufProfile(entry);
            if (!IsRunning || _runningKey != selected.BaseUrl)
            {
                if (Volatile.Read(ref _localUsers) != 0)
                    throw new InvalidOperationException("Finish the active local request before switching models.");
                if (_server != null) await _server.DisposeAsync().ConfigureAwait(false);
                _server = null;
                _runningKey = null;
                var files = entry == null ? _custom ?? Installer.Location : Library.Files(entry.Alias, entry.Revision);
                // Flash needs a small reasoning budget so the wire format separates its thought tags.
                bool flash = entry == null || entry.Sha256 == LocalModelInstaller.FlashSha256;
                _server = await LocalModelServer.StartAsync(files, new(selected.Model, selected.ContextSize,
                    selected.MaxTokens, Threads: _localThreads?.Invoke() ?? 0, Thinking: flash,
                    ReasoningBudget: flash ? 64 : null), token).ConfigureAwait(false);
                _runningKey = selected.BaseUrl;
            }
            // Short probes and summaries change only this request's output limit.
            var resolved = _server!.Profile with { Temperature = profile.Temperature ?? 0, MaxTokens = profile.MaxTokens };
            Interlocked.Increment(ref _localUsers);
            return new(this, resolved, lease);
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
        finally { _start.Release(); }
    }
}
