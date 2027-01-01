using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("QwenPaw.ScreenCapture.Tests")]
[assembly: InternalsVisibleTo("QwenPaw.Desktop.Tests")]

namespace QwenPaw.ScreenCapture;

public enum ScreenCaptureScope { Unavailable, VirtualDesktop, MainDisplay, X11Screen }

/// <summary>
/// A single in-memory desktop capture requested by the local owner. No model binding, automatic
/// capture, picker, clipboard, persistence or delivery is part of this service.
/// </summary>
public sealed class ScreenCaptureService
{
    public const int MaximumWidth = 1920;
    public const int MaximumHeight = 1200;
    public const int MaximumBytes = 2 * 1024 * 1024;
    private static readonly SemaphoreSlim Slot = new(1, 1);
    private readonly ScreenSource source;
    private readonly TimeSpan timeout;

    /// <summary>Checks only OS and session type at construction. No display is opened.</summary>
    public ScreenCaptureService() : this(ScreenSource.ForSession(), TimeSpan.FromSeconds(10)) { }

    internal ScreenCaptureService(ScreenSource source, TimeSpan timeout)
    {
        this.source = source;
        this.timeout = timeout;
    }

    /// <summary>Indicates backend availability. Permissions and display access are checked at capture.</summary>
    public bool IsSupported => source.Read is not null;
    public string? UnavailableReason => source.UnavailableReason;
    public ScreenCaptureScope Scope => source.Scope;

    /// <summary>
    /// Call once for a fresh local user gesture. Never bind this flag to untrusted input.
    /// The caller owns the preview and separately decides whether to offer manual attachment.
    /// </summary>
    public async Task<CapturedScreen> CaptureAsync(bool userInitiated, CancellationToken cancellationToken = default)
    {
        if (!userInitiated)
            throw new UnauthorizedAccessException("Screen capture requires a new request from the local user.");
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Read is null)
            throw new PlatformNotSupportedException(source.UnavailableReason);
        if (!Slot.Wait(0, cancellationToken))
            throw new InvalidOperationException("Another screen capture is still in progress.");

        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        var worker = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                using var pixels = source.Read(token);
                token.ThrowIfCancellationRequested();
                return PngPreview.Create(pixels, token);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                throw new PlatformNotSupportedException("The native desktop capture API is unavailable.");
            }
            finally
            {
                Slot.Release();
            }
        }, CancellationToken.None);

        var discard = false;
        try
        {
            var preview = await worker.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return preview;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Some synchronous OS calls cannot be interrupted. Keep the slot occupied until
            // the native call returns and dispose its result without exposing late pixels.
            discard = true;
            _ = DiscardAsync(worker, deadline);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Screen capture timed out. No image was attached.");
        }
        finally
        {
            if (!discard)
                deadline.Dispose();
        }
    }

    private static async Task DiscardAsync(Task<CapturedScreen> worker, CancellationTokenSource deadline)
    {
        try
        {
            (await worker.ConfigureAwait(false)).Dispose();
        }
        catch (Exception)
        {
            // The caller has already received cancellation or a timeout. Observe the worker.
        }
        finally
        {
            deadline.Dispose();
        }
    }
}

internal sealed record ScreenSource(
    ScreenCaptureScope Scope, Func<CancellationToken, ScreenPixels>? Read, string? UnavailableReason = null)
{
    internal static ScreenSource ForSession()
    {
        if (OperatingSystem.IsWindows())
            return new(ScreenCaptureScope.VirtualDesktop, WindowsCapture.Read);
        if (OperatingSystem.IsMacOS())
            return new(ScreenCaptureScope.MainDisplay, MacCapture.Read);
        if (OperatingSystem.IsLinux())
            return X11Capture.ForSession(Environment.GetEnvironmentVariable("DISPLAY"),
                Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"), Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"));
        return Unsupported("Screen capture is unavailable on this operating system.");
    }

    internal static ScreenSource Unsupported(string reason) => new(ScreenCaptureScope.Unavailable, null, reason);
}
