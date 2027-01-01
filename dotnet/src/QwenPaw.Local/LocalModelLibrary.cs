namespace QwenPaw.Local;

public sealed record LocalModelEntry(string Alias, string ModelPath, long Size, string Sha256, int GgufVersion,
    DateTimeOffset RegisteredAt, string Revision)
{
    public override string ToString() => Alias;
}

/// <summary>Owner-selected standalone GGUF references. The only network action is explicit runtime installation.</summary>
public sealed class LocalModelLibrary
{
    private readonly LocalModelInstaller _installer;
    private readonly ModelRegistry _registry;

    public LocalModelLibrary(LocalModelInstaller installer)
    {
        ArgumentNullException.ThrowIfNull(installer);
        _installer = installer;
        _registry = new(Path.TrimEndingDirectorySeparator(installer.Root));
    }

    /// <summary>Checks presence only. LocalModelServer verifies the complete runtime at launch.</summary>
    public bool IsRuntimeInstalled
    {
        get
        {
            if (!_installer.IsSupported) return false;
            try { return ModelPaths.RegularFile(_installer.Location.ServerPath).Exists; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }
    }

    public long RuntimeDownloadSize => _installer.RuntimeSize;

    public IReadOnlyList<LocalModelEntry> List() =>
        _registry.Read().OrderBy(item => item.Alias, StringComparer.Ordinal).ToArray();

    public LocalModelEntry Get(string alias)
    {
        ModelRegistry.RequireAlias(alias);
        return _registry.Read().SingleOrDefault(item => item.Alias == alias)
            ?? throw new KeyNotFoundException("Choose a registered local model.");
    }

    public async Task<LocalModelEntry> RegisterAsync(string alias, string modelPath, string? expectedSha256 = null,
        IProgress<LocalProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ModelRegistry.RequireAlias(alias);
        if (expectedSha256 != null) ModelRegistry.RequireDigest(expectedSha256);
        ModelPaths.RequireModelPath(modelPath);
        CheckLocation(modelPath);
        if (_registry.Read().Any(entry => entry.Alias == alias))
            throw new InvalidOperationException("This model alias is already registered. Forget the old reference first.");
        using var verified = await VerifiedGguf.OpenAsync(modelPath, expectedSha256, null, progress, cancellationToken)
            .ConfigureAwait(false);
        var entry = new LocalModelEntry(alias, modelPath, verified.Size, verified.Sha256, verified.Version,
            DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"));
        _registry.Add(entry, verified, cancellationToken);
        return entry;
    }

    public async Task<LocalModelEntry> ValidateAsync(string alias, IProgress<LocalProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = Get(alias);
        CheckLocation(entry.ModelPath);
        using var verified = await VerifiedGguf.OpenAsync(entry.ModelPath, entry.Sha256, entry.Size, progress,
            cancellationToken).ConfigureAwait(false);
        if (verified.Version != entry.GgufVersion || Get(alias) != entry)
            throw new InvalidDataException("The selected GGUF registration changed during validation.");
        return entry;
    }

    /// <summary>Removes metadata only, even when the original path has disappeared or been replaced.</summary>
    public bool Forget(string alias, string? expectedRevision = null) => _registry.Forget(alias, expectedRevision);

    /// <summary>Return a launch plan bound to this exact registration. Do not persist the plan or rebuild it from paths.</summary>
    public LocalModelFiles Files(string alias, string? expectedRevision = null)
    {
        var entry = Get(alias);
        ModelRegistry.RequireRevision(entry, expectedRevision);
        CheckLocation(entry.ModelPath);
        return _installer.Location with
        {
            ModelPath = entry.ModelPath, VerifyFlash = false, Registration = new(this, entry)
        };
    }

    /// <summary>Explicitly install only the pinned llama.cpp bundle after validating the selected reference.</summary>
    public async Task<LocalModelFiles> InstallRuntimeAsync(string alias, IProgress<LocalProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_installer.IsSupported)
            throw new PlatformNotSupportedException("No pinned llama.cpp bundle is available for this platform.");
        var entry = await ValidateAsync(alias, progress, cancellationToken).ConfigureAwait(false);
        await _installer.InstallRuntimeAsync(entry.ModelPath, progress, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Files(alias, entry.Revision);
    }

    private void CheckLocation(string path)
    {
        if (!_installer.IsSupported) return;
        // An installer repair may move the entire managed runtime directory. Never register files inside it.
        string runtime = Path.GetDirectoryName(_installer.Location.ServerPath)! + Path.DirectorySeparatorChar;
        if (path.StartsWith(runtime, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Store registered GGUF files outside the managed llama.cpp runtime directory.");
    }
}

internal sealed record RegisteredModel(LocalModelLibrary Library, LocalModelEntry Entry)
{
    internal void Check(LocalModelFiles files)
    {
        var current = Library.Files(Entry.Alias, Entry.Revision);
        if (current.Registration?.Entry != Entry || files.ModelPath != current.ModelPath ||
            files.ServerPath != current.ServerPath || files.Release == null || files.Release != current.Release ||
            files.Release.IsPiccolo || files.VerifyFlash)
            throw new InvalidDataException("The registered GGUF or pinned runtime changed. Select the model again.");
        ModelPaths.RegularFile(files.ServerPath);
        ModelPaths.RegularFile(files.ModelPath);
    }

    internal async Task<VerifiedGguf> OpenAsync(LocalModelFiles files, CancellationToken token)
    {
        Check(files);
        var verified = await VerifiedGguf.OpenAsync(Entry.ModelPath, Entry.Sha256, Entry.Size, null, token).ConfigureAwait(false);
        if (verified.Version == Entry.GgufVersion) return verified;
        verified.Dispose();
        throw new InvalidDataException("The registered GGUF version differs from the selected file.");
    }
}