using QwenPaw.Host;

namespace QwenPaw.Tui;

public static class TerminalApp
{
    /// <summary>Run in the current terminal. Ownership of the host stays with the caller.</summary>
    public static async Task<int> RunAsync(PawHost host, string? agentId = null, string? chatId = null,
        CancellationToken cancellationToken = default, string? projectDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (Console.IsInputRedirected || Console.IsOutputRedirected ||
            Environment.GetEnvironmentVariable("TERM") == "dumb")
        {
            await Console.Error.WriteLineAsync("QwenPaw TUI needs an interactive terminal. Use chat for redirected input.");
            return 2;
        }

        await using var session = new TerminalSession(host, agentId, chatId, projectDirectory);
        using var display = new TerminalWriter();
        var input = new TerminalInput();
        var layout = new TerminalLayout();
        var width = 0;
        var height = 0;
        var second = 0L;
        var dirty = true;
        try
        {
            while (!session.Quitting)
            {
                cancellationToken.ThrowIfCancellationRequested();
                dirty |= session.Tick();
                var size = (Console.WindowWidth, Console.WindowHeight);
                var resized = size != (width, height);
                (width, height) = size;
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (dirty || resized || (session.Approval != null && now != second))
                {
                    // Input buffered before the complete request was shown must not authorize it.
                    var buffered = session.Approval != null && (resized || session.Reviewed == null) && Console.KeyAvailable;
                    display.Draw(layout.Build(session, width, height), resized);
                    if (buffered) session.Reviewed = null;
                    second = now;
                    dirty = buffered;
                }

                for (var read = 0; read < 4096 && Console.KeyAvailable && !session.Quitting; read++)
                {
                    await input.AcceptAsync(session, Console.ReadKey(intercept: true));
                    dirty = true;
                }
                dirty |= await input.FlushAsync(session, delay: true);
                if (!session.Quitting) await Task.Delay(dirty ? 10 : 33, cancellationToken);
            }
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 130;
        }
    }
}
