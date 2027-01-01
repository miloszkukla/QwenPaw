using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

[assembly: InternalsVisibleTo("QwenPaw.Harness.Tests")]

namespace QwenPaw.Harness;

public enum CodexLoginStatus { Inconclusive, ChatGpt, ApiKey, SignedOut, MissingCli }

public sealed partial class CodexLoop
{
    private const int LoginOutputLimit = 4096;

    /// <summary>
    /// Runs only "codex login status" on an explicit user request. The result describes local CLI
    /// configuration. It does not establish access to a model or the validity of any credential.
    /// </summary>
    public Task<CodexLoginStatus> CheckLoginStatusAsync(CancellationToken cancellationToken = default) =>
        CheckLoginStatusAsync(TimeSpan.FromSeconds(10), cancellationToken);

    internal async Task<CodexLoginStatus> CheckLoginStatusAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CodexLoginStatus result;
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lifetime.CancelAfter(timeout);
            var directory = Directory.CreateTempSubdirectory("qwenpaw-codex-status-");
            try
            {
                result = await LoginStatusAsync(CreateStartInfo(directory), lifetime).ConfigureAwait(false);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
        catch (Exception)
        {
            // The CLI, environment lookup and filesystem can all report private account or path details.
            result = CodexLoginStatus.Inconclusive;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static async Task<CodexLoginStatus> LoginStatusAsync(ProcessStartInfo start, CancellationTokenSource lifetime)
    {
        start.ArgumentList.Add("login");
        start.ArgumentList.Add("status");
        using var process = new Process { StartInfo = start };
        lifetime.Token.ThrowIfCancellationRequested();
        try
        {
            if (!process.Start()) return CodexLoginStatus.Inconclusive;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2 || OperatingSystem.IsWindows() && ex.NativeErrorCode == 3)
        {
            return CodexLoginStatus.MissingCli;
        }

        using var registration = lifetime.Token.Register(() => Stop(process));
        var pending = new List<Task>();
        try
        {
            process.StandardInput.Close();
            pending.Add(process.WaitForExitAsync(CancellationToken.None));
            var output = ReadLoginOutputAsync(process.StandardOutput.BaseStream, lifetime.Token);
            var error = ReadLoginOutputAsync(process.StandardError.BaseStream, lifetime.Token);
            pending.Add(output);
            pending.Add(error);
            // Bound both pipes independently. Fail immediately if either exceeds its budget,
            // even if the child has stopped writing to the other pipe and is still running.
            while (pending.Count != 0)
            {
                var done = await Task.WhenAny(pending).WaitAsync(lifetime.Token).ConfigureAwait(false);
                await done.ConfigureAwait(false);
                pending.Remove(done);
            }
            lifetime.Token.ThrowIfCancellationRequested();
            return LoginStatusForExit(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task<CodexLoginStatus?> ReadLoginOutputAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[LoginOutputLimit + 1];
        try
        {
            int length = 0;
            while (length <= LoginOutputLimit)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
                if (count == 0) return RecognizeLogin(buffer.AsSpan(0, length));
                length += count;
            }
            throw new InvalidDataException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    // Codex normally writes the status to stderr. Accept stdout too, but never combine the
    // two or search untrusted prose for a valid-looking substring.
    internal static CodexLoginStatus LoginStatusForExit(int exitCode, CodexLoginStatus? output, CodexLoginStatus? error)
    {
        if (output != null && error != null) return CodexLoginStatus.Inconclusive;
        return (exitCode, output ?? error) switch
        {
            (0, CodexLoginStatus.ChatGpt) => CodexLoginStatus.ChatGpt,
            (0, CodexLoginStatus.ApiKey) => CodexLoginStatus.ApiKey,
            (1, CodexLoginStatus.SignedOut) => CodexLoginStatus.SignedOut,
            _ => CodexLoginStatus.Inconclusive
        };
    }

    internal static CodexLoginStatus? RecognizeLogin(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > LoginOutputLimit) return CodexLoginStatus.Inconclusive;
        var line = bytes.Trim(" \t\r\n"u8);
        if (line.IsEmpty) return null;
        if (line.SequenceEqual("Logged in using ChatGPT"u8)) return CodexLoginStatus.ChatGpt;
        if (line.SequenceEqual("Not logged in"u8)) return CodexLoginStatus.SignedOut;

        // Both CLI formats can contain a partially masked key. Inspect the bytes in place and
        // discard the suffix without decoding it to an immutable string.
        var current = "API key configured - "u8;
        var legacy = "Logged in using an API key - "u8;
        var notice = "\nAuthentication is checked when you send a request."u8;
        if (line.StartsWith(current))
        {
            line = line[current.Length..];
            if (line.EndsWith(notice)) line = line[..^notice.Length].TrimEnd((byte)'\r');
        }
        else if (line.StartsWith(legacy)) line = line[legacy.Length..];
        else return CodexLoginStatus.Inconclusive;
        if (line.IsEmpty || line.ContainsAnyExceptInRange((byte)'!', (byte)'~')) return CodexLoginStatus.Inconclusive;
        return CodexLoginStatus.ApiKey;
    }
}
