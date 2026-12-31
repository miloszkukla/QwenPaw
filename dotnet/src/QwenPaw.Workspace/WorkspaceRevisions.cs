using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Workspace;

public sealed partial class WorkspaceService
{
    /// <summary>Check for common credential assignments before sending a note to an optional model.</summary>
    public static bool ContainsCredentials(string text) => WorkspaceText.ContainsCredentials(text);

    /// <summary>Optimistic text edit. A null expected value requires an absent file.</summary>
    public Task<bool> WriteIfUnchangedAsync(string path, string content, string? expectedContent,
        CancellationToken cancellationToken = default) =>
        CompareExchangeAsync(path, content, expectedContent, null, cancellationToken);

    /// <summary>Compare the exact original bytes, including any preamble, before replacing text.</summary>
    public async Task WriteTextIfUnchangedAsync(string path, string content, byte[] expectedBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedBytes);
        if (!await CompareExchangeAsync(path, content, null, expectedBytes, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The file changed. Reload it before saving.");
    }

    private Task<bool> CompareExchangeAsync(string path, string content, string? expectedContent, byte[]? expectedBytes,
        CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            // Multiple CLI and desktop hosts may consolidate the same day's memory.
            // A named mutex keeps their compare-and-write operations indivisible.
            string identity = OperatingSystem.IsWindows() ? Root.ToUpperInvariant() : Root;
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            using var guard = new Mutex(false, $"QwenPaw.Workspace.{key}", Core.ProfileSynchronization.Scope);
            try
            {
                if (!guard.WaitOne(TimeSpan.FromSeconds(10)))
                    throw new IOException("Workspace is busy. Retry the edit.");
            }
            catch (AbandonedMutexException)
            {
                // A former writer exited. Its atomic move either completed or did not.
            }
            try
            {
                lock (Writer)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WorkspaceText document;
                    try
                    {
                        var current = ReadFile(path, MaxTextBytes, cancellationToken);
                        if (expectedBytes != null && !current.AsSpan().SequenceEqual(expectedBytes))
                            return false;
                        document = WorkspaceText.Decode(current);
                        if (expectedBytes == null && document.Content != expectedContent)
                            return false;
                    }
                    catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        if (expectedContent != null || expectedBytes != null)
                            return false;
                        document = WorkspaceText.New(path);
                    }

                    var bytes = document.Encode(content);
                    if (bytes.Length > MaxTextBytes)
                        throw new IOException("The edited text file would exceed 8 MiB.");
                    WriteFile(path, bytes, cancellationToken);
                    return true;
                }
            }
            finally
            {
                guard.ReleaseMutex();
            }
        }, cancellationToken);
}
