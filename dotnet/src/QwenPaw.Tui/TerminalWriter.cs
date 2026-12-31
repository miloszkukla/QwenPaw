using System.Runtime.InteropServices;
using System.Text;

namespace QwenPaw.Tui;

internal sealed class TerminalWriter : IDisposable
{
    internal const string Enter = "\x1b[?1049h\x1b[?25l\x1b[?2004h\x1b[2J\x1b[H";
    internal const string Leave = "\x1b[0m\x1b[?2004l\x1b[?25h\x1b[?1049l";
    private readonly bool _color = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
    private readonly bool _control = Console.TreatControlCAsInput;
    private readonly Encoding _encoding = Console.OutputEncoding;
    private readonly nint _handle;
    private readonly uint _mode;
    private Frame? _last;

    internal TerminalWriter()
    {
        if (OperatingSystem.IsWindows())
        {
            _handle = GetStdHandle(-11);
            if (!GetConsoleMode(_handle, out _mode) || !SetConsoleMode(_handle, _mode | 0x0004))
                throw new InvalidOperationException("Use a terminal supporting virtual terminal processing.");
        }
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.TreatControlCAsInput = true;
            Console.Write(Enter);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static string Diff(Frame? previous, Frame next, bool color)
    {
        var redraw = previous == null || previous.Theme != next.Theme || previous.Rows.Length != next.Rows.Length;
        var output = new StringBuilder("\x1b[?25l");
        if (redraw) output.Append("\x1b[2J");
        for (var index = 0; index < next.Rows.Length; index++)
        {
            var line = next.Rows[index];
            if (!redraw && previous!.Rows[index] == line) continue;
            output.Append($"\x1b[{index + 1};1H").Append(next.Theme.Style(line.Tone, color))
                .Append("\x1b[2K").Append(line.Text);
        }
        if (next.CursorX >= 0)
            output.Append($"\x1b[{next.CursorY + 1};{next.CursorX + 1}H\x1b[?25h");
        return output.ToString();
    }

    internal void Draw(Frame frame, bool resized)
    {
        Console.Write(Diff(resized ? null : _last, frame, _color));
        _last = frame;
    }

    public void Dispose()
    {
        try { Console.Write(Leave); }
        finally
        {
            Console.TreatControlCAsInput = _control;
            Console.OutputEncoding = _encoding;
            if (OperatingSystem.IsWindows()) SetConsoleMode(_handle, _mode);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll")]
    private static extern bool GetConsoleMode(nint handle, out uint mode);

    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleMode(nint handle, uint mode);
}
