using System.Net;
using System.Net.Http.Headers;

namespace QwenPaw.Local;

/// <summary>Downloads only on an explicit install. The caller owns an HTTPS client that follows download redirects.</summary>
public sealed class LocalModelInstaller
{
    private readonly string _root;
    private readonly HttpClient _http;
    private readonly RuntimeRelease? _release;

    public LocalModelInstaller(string root, HttpClient http)
        : this(root, http, RuntimeRelease.Current) { }

    internal LocalModelInstaller(string root, HttpClient http, RuntimeRelease? release)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root);
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _release = release;
    }

    private RuntimeRelease Release => _release ?? throw new PlatformNotSupportedException(
        "No pinned llama.cpp bundle is available for this platform. Choose a trusted local server and GGUF instead.");

    public static string FlashSha256 => RuntimeRelease.Flash.Sha256;
    public bool IsSupported => _release is not null;
    public string? Platform => _release?.Platform;
    public long DownloadSize => Release.Size + Release.Model.Size;
    public LocalModelFiles Location => new(Path.Combine(RuntimePath, Release.Executable),
        Path.Combine(_root, Release.Model.FileName)) { Release = Release, VerifyFlash = !Release.IsPiccolo };

    internal string Root => _root;
    internal long RuntimeSize => Release.Size;
    private string RuntimePath => Path.Combine(_root, $"llama-{Release.Tag}-{Release.Platform}");

    /// <summary>A quick presence check. Install and launch independently check file integrity.</summary>
    public bool IsInstalled => IsSupported && File.Exists(Location.ServerPath)
        && new FileInfo(Location.ModelPath) is { Exists: true, LinkTarget: null } model
        && model.Length == Release.Model.Size;

    public async Task<LocalModelFiles> InstallAsync(IProgress<LocalProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var files = Location;
        using var lease = BeginInstall();
        await EnsureServerAsync(progress, cancellationToken).ConfigureAwait(false);
        var model = Release.Model;
        var label = Release.IsPiccolo ? "Piccolo-4B" : "QwenPaw-Flash";
        progress?.Report(new($"Checking {label}", 0, model.Size));
        if (!await IsVerifiedAsync(files.ModelPath, model, cancellationToken).ConfigureAwait(false))
        {
            var partial = await DownloadAsync(model, label, progress, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partial, files.ModelPath, true);
        }
        progress?.Report(new("Ready", DownloadSize, DownloadSize));
        return files;
    }

    /// <summary>Install just the pinned runtime when the user has supplied a local model.</summary>
    public async Task<LocalModelFiles> InstallRuntimeAsync(string modelPath, IProgress<LocalProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var files = Location with { ModelPath = Path.GetFullPath(modelPath), VerifyFlash = false };
        if (!File.Exists(files.ModelPath))
            throw new FileNotFoundException("Choose an existing GGUF model.", files.ModelPath);
        if (Release.DecisionModel is { } model)
        {
            progress?.Report(new("Checking Piccolo-4B", 0, model.Size));
            if (!await IsVerifiedAsync(files.ModelPath, model, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("Choose the pinned Piccolo-4B Q4_K_M model.");
        }
        using var lease = BeginInstall();
        await EnsureServerAsync(progress, cancellationToken).ConfigureAwait(false);
        progress?.Report(new("Ready", Release.Size, Release.Size));
        return files;
    }

    private FileStream BeginInstall()
    {
        var folder = Directory.CreateDirectory(_root);
        if (folder.LinkTarget != null)
            throw new IOException("The model installation directory cannot be a symbolic link.");
        var path = Path.Combine(_root, ".install.lock");
        RejectLink(path);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new IOException("Cannot lock the model directory. Check for an installation already in progress.");
        }
    }

    private async Task EnsureServerAsync(IProgress<LocalProgress>? progress, CancellationToken token)
    {
        progress?.Report(new("Checking llama.cpp", 0, Release.Size));
        if (await RuntimeArchive.VerifyAsync(Release, RuntimePath, token).ConfigureAwait(false))
            return;

        var archive = await DownloadAsync(Release.Bundle, "llama.cpp", progress, token).ConfigureAwait(false);
        var stage = RuntimePath + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            progress?.Report(new("Extracting llama.cpp", Release.Size, Release.Size));
            await RuntimeArchive.ExtractAsync(Release, archive, stage, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            string? old = null;
            if (Directory.Exists(RuntimePath))
            {
                if (new DirectoryInfo(RuntimePath).LinkTarget != null)
                    throw new IOException("The runtime directory cannot be a symbolic link.");
                old = RuntimePath + ".replaced-" + Guid.NewGuid().ToString("N");
                Directory.Move(RuntimePath, old);
            }
            try
            {
                Directory.Move(stage, RuntimePath);
            }
            catch
            {
                if (old is not null)
                    Directory.Move(old, RuntimePath);
                throw;
            }
            File.Delete(archive);
        }
        finally
        {
            if (Directory.Exists(stage))
                Directory.Delete(stage, recursive: true);
        }
    }

    internal static async Task<bool> IsVerifiedAsync(string path, Artifact artifact, CancellationToken token)
    {
        RejectLink(path);
        var file = new FileInfo(path);
        return file.Exists && file.Length == artifact.Size
            && await RuntimeArchive.HashAsync(path, token).ConfigureAwait(false) == artifact.Sha256;
    }

    private static void RejectLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException("Refusing to install through a symbolic link.");
    }

    internal async Task<string> DownloadAsync(Artifact artifact, string label,
        IProgress<LocalProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.Combine(_root, artifact.FileName + ".partial");
        RejectLink(path);
        if (await IsVerifiedAsync(path, artifact, token).ConfigureAwait(false))
            return path;

        var previous = new FileInfo(path);
        if (previous.Exists && previous.Length >= artifact.Size)
            File.Delete(path);
        var offset = File.Exists(path) ? new FileInfo(path).Length : 0;
        var defaults = _http.DefaultRequestHeaders;
        if (defaults.Authorization != null || defaults.Contains("x-api-key") || defaults.Contains("x-goog-api-key")
            || defaults.Contains("Cookie"))
            throw new InvalidOperationException("Use an unauthenticated download client for public model downloads.");

        using var request = new HttpRequestMessage(HttpMethod.Get, artifact.Source);
        if (offset > 0)
            request.Headers.Range = new RangeHeaderValue(offset, null);
        progress?.Report(new($"Downloading {label}", offset, artifact.Size));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            var idle = TimeSpan.FromMinutes(2);
            timeout.CancelAfter(idle);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { Scheme: not "https" })
                throw new InvalidDataException("A model download redirected to an insecure endpoint.");
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = response.Content.Headers.ContentRange;
                if (range == null || range.From != offset || range.Length != artifact.Size
                    || range.To != artifact.Size - 1 || range.Unit != "bytes")
                    throw new InvalidDataException("The server returned a mismatched download range.");
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                offset = 0;
                File.Delete(path);
            }
            else
                throw new IOException($"Could not download {label} (HTTP {(int)response.StatusCode}).");

            if (response.Content.Headers.ContentLength is long length && length != artifact.Size - offset)
                throw new InvalidDataException($"The {label} download size differs from the release manifest.");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using var output = new FileStream(path, offset == 0 ? FileMode.CreateNew : FileMode.Append,
                FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (output.Length != offset)
                throw new IOException("The partial download changed while the installation was starting.");
            var buffer = new byte[128 * 1024];
            var last = offset;
            while (await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false) is int read && read > 0)
            {
                timeout.CancelAfter(idle);
                if (read > artifact.Size - offset)
                    throw new InvalidDataException("Download exceeds the pinned size.");
                await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                offset += read;
                if (offset - last >= 1024 * 1024 || offset == artifact.Size)
                {
                    progress?.Report(new($"Downloading {label}", offset, artifact.Size));
                    last = offset;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"The {label} download stalled. Try again to resume it.");
        }
        catch (HttpRequestException)
        {
            throw new IOException($"Could not download {label}. Check your network and try again.");
        }

        if (offset < artifact.Size)
            throw new IOException($"The {label} download was interrupted. Try again to resume it.");
        progress?.Report(new($"Verifying {label}", artifact.Size, artifact.Size));
        if (await IsVerifiedAsync(path, artifact, token).ConfigureAwait(false))
            return path;
        File.Delete(path);
        throw new InvalidDataException($"The {label} download failed SHA-256 verification.");
    }
}
