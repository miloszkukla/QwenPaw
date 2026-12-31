using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace QwenPaw.ComputerUse;

internal static class HelperProcess
{
    private const string Binary = "qwenpaw-computer-use-helper";
    private const string CapabilityVariable = "QWENPAW_CU_CAPABILITY";

    internal static async Task<IHelperLease> StartAsync(string executable, string sha256, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            throw new ComputerUseException("runtime_unavailable");

        HelperDesktop? desktop = null;
        HelperLease? lease = null;
        try
        {
            ValidatePath(executable, sha256, OperatingSystem.IsWindows());
            using var image = await PinAsync(executable, sha256, ct);
            desktop = HelperDesktop.Acquire();
            var options = StartInfo(executable, desktop.Endpoint, OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.Windows) : null);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            deadline.Token.ThrowIfCancellationRequested();
            var child = Process.Start(options) ?? throw new ComputerUseException("runtime_unavailable");
            var owned = new Child(child);
            lease = new HelperLease(owned, desktop, options.Environment[CapabilityVariable]!);
            options.Environment.Clear();
            desktop = null; // Ownership transfers to the lease, including failed-start cleanup.
            using (deadline.Token.Register(lease.Abort))
            {
                if (OperatingSystem.IsWindows()) owned.Job = HelperDesktop.BindJob(child);
                child.StandardInput.Close();
                _ = DrainAsync(child.StandardError.BaseStream);
                await ReadyAsync(child.StandardOutput.BaseStream, deadline.Token);
                _ = DrainAsync(child.StandardOutput.BaseStream);
                if (child.HasExited) throw new ComputerUseException("helper_not_ready");
                lease.Attach(await HelperDesktop.ConnectAsync(child, options.ArgumentList[2], deadline.Token));
            }
            deadline.Token.ThrowIfCancellationRequested();
            return lease;
        }
        catch (Exception ex)
        {
            if (lease != null) await lease.DisposeAsync();
            else desktop?.Dispose();
            ct.ThrowIfCancellationRequested();
            if (ex is ComputerUseException) throw;
            throw new ComputerUseException(ex is OperationCanceledException ? "helper_not_ready" : "runtime_unavailable");
        }
    }

    internal static void ValidatePath(string executable, string sha256, bool windows)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) ||
            executable.Any(char.IsControl) || executable != Path.GetFullPath(executable) ||
            Path.GetFileName(executable) != (windows ? Binary + ".exe" : Binary) ||
            windows && (executable.StartsWith(@"\\", StringComparison.Ordinal) || executable.AsSpan(2).Contains(':')) ||
            sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit))
            throw new ComputerUseException("helper_invalid");
    }

    private static async Task<FileStream> PinAsync(string path, string digest, CancellationToken ct)
    {
        for (FileSystemInfo? item = new FileInfo(path); item != null;
             item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent)
        {
            if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ComputerUseException("helper_invalid");
            if (OperatingSystem.IsMacOS()) HelperDesktop.CheckMacPath(item.FullName, item is DirectoryInfo);
        }
        var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await VerifyImageAsync(image, digest, OperatingSystem.IsWindows(), ct);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    internal static async Task VerifyImageAsync(Stream image, string digest, bool windows, CancellationToken ct)
    {
        // Do not allow shell scripts or an interpreter fallback, even when a digest matches.
        byte[] header = new byte[64];
        if (image.Length < header.Length)
            throw new ComputerUseException("helper_invalid");
        await image.ReadExactlyAsync(header, ct);
        if (windows)
        {
            int offset = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(60));
            if (!header.AsSpan().StartsWith("MZ"u8) || offset < 64 || offset > image.Length - 4)
                throw new ComputerUseException("helper_invalid");
            image.Position = offset;
            await image.ReadExactlyAsync(header.AsMemory(0, 4), ct);
            if (!header.AsSpan().StartsWith("PE\0\0"u8)) throw new ComputerUseException("helper_invalid");
        }
        else if (BinaryPrimitives.ReadUInt32BigEndian(header) is not
            (0xcffaedfe or 0xfeedfacf or 0xcafebabe or 0xcafebabf))
            throw new ComputerUseException("helper_invalid");

        image.Position = 0;
        byte[] hash = await SHA256.HashDataAsync(image, ct);
        if (!CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(digest)))
            throw new ComputerUseException("helper_pin_mismatch");
    }

    internal static ProcessStartInfo StartInfo(string executable, string endpoint, string? windowsRoot)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("serve");
        info.ArgumentList.Add("--pipe");
        info.ArgumentList.Add(endpoint);
        info.Environment.Clear();
        if (windowsRoot != null)
            info.Environment["SystemRoot"] = windowsRoot;
        else
            info.Environment["QWENPAW_CU_HOST_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        info.Environment[CapabilityVariable] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return info;
    }

    internal static async Task ReadyAsync(Stream output, CancellationToken ct)
    {
        byte[] buffer = new byte[4096];
        int offset = 0;
        while (offset < buffer.Length)
        {
            ct.ThrowIfCancellationRequested();
            int count = await output.ReadAsync(buffer.AsMemory(offset), ct).AsTask().WaitAsync(ct);
            if (count == 0) break;
            int end = Array.IndexOf(buffer, (byte)'\n', offset, count);
            if (end < 0)
            {
                offset += count;
                continue;
            }

            var prefix = "QWENPAW_COMPUTER_USE_READY "u8;
            if (!buffer.AsSpan(0, end).StartsWith(prefix)) break;
            try
            {
                using var ready = JsonDocument.Parse(buffer.AsMemory(prefix.Length, end - prefix.Length),
                    new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 4 });
                if (ready.RootElement.ValueKind != JsonValueKind.Object ||
                    !ready.RootElement.TryGetProperty("protocol_version", out var version) ||
                    version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int protocol)) break;
                if (protocol != 2) throw new ComputerUseException("protocol_mismatch");
                return;
            }
            catch (JsonException) { break; }
        }
        throw new ComputerUseException("helper_not_ready");
    }

    private static async Task DrainAsync(Stream output)
    {
        // Never forward helper output, which can include private diagnostics.
        try { await output.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private sealed class Child(Process process) : IHelperChild
    {
        internal IDisposable? Job { get; set; }
        public bool HasExited => process.HasExited;
        public void Kill() => process.Kill(entireProcessTree: false);
        public Task WaitForExitAsync(CancellationToken ct) => process.WaitForExitAsync(ct);

        public void Dispose()
        {
            try { process.Dispose(); }
            finally { Job?.Dispose(); }
        }
    }
}
