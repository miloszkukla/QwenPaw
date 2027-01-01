using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static QwenPaw.Terminal.WindowsPtyNative;

namespace QwenPaw.Terminal;

internal sealed partial class WindowsPty
{
    internal static WindowsPty Start(string directory, int rows, int columns)
    {
        var size = Coordinates(rows, columns);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory) || directory[1] != ':' || !char.IsAsciiLetter(directory[0]))
            throw new ArgumentException("Expected a local drive path.", nameof(directory));
        directory = Path.GetFullPath(directory);
        if (new DriveInfo(directory[..3]).DriveType == DriveType.Network || !Directory.Exists(directory))
            throw new DirectoryNotFoundException("Choose an existing local directory.");

        var job = CreateJobObjectW(0, 0);
        if (job.IsInvalid) throw new Win32Exception();
        SafeFileHandle? consoleInput = null, consoleOutput = null, input = null, output = null;
        ConsoleHandle? console = null;
        SafeProcessHandle? process = null;
        try
        {
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = KillOnJobClose } };
            Check(SetInformationJobObject(job, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()));
            // The console receives only its two synchronous pipe ends. None of the handles are inheritable.
            Check(CreatePipe(out consoleInput, out input, 0, 0));
            Check(CreatePipe(out output, out consoleOutput, 0, 0));
            Marshal.ThrowExceptionForHR(CreatePseudoConsole(size, consoleInput, consoleOutput, 0, out console));
            var child = CreateShell(console, directory);
            process = new SafeProcessHandle(child.Process, ownsHandle: true);
            using var thread = new SafeWaitHandle(child.Thread, ownsHandle: true);
            consoleInput.Dispose();
            consoleOutput.Dispose();

            // No shell code runs until the job owns the process and every future descendant.
            Check(AssignProcessToJobObject(job, process));
            if (ResumeThread(thread) != 1) throw new Win32Exception();
            return new WindowsPty(child.ProcessId, job, process, console, input, output);
        }
        catch
        {
            // Assignment itself can fail (for example inside a restrictive parent job).
            if (process != null)
            {
                if (TerminateProcess(process, 1) != 0) WaitForSingleObject(process, 5000);
                process.Dispose();
            }
            job.Dispose();
            input?.Dispose();
            output?.Dispose();
            console?.Dispose();
            throw;
        }
        finally
        {
            consoleInput?.Dispose();
            consoleOutput?.Dispose();
        }
    }

    internal static Coord Coordinates(int rows, int columns)
    {
        if (rows is < 1 or > short.MaxValue) throw new ArgumentOutOfRangeException(nameof(rows));
        if (columns is < 1 or > short.MaxValue) throw new ArgumentOutOfRangeException(nameof(columns));
        return new((short)columns, (short)rows);
    }

    internal static string EnvironmentBlock(string system, string windows) =>
        $"ComSpec={system}\\cmd.exe\0Path={system}\0SystemRoot={windows}\0windir={windows}\0\0";

    private static unsafe ProcessInfo CreateShell(ConsoleHandle console, string directory)
    {
        // SystemDirectory is supplied by Windows, independent of PATH, ComSpec and the working directory.
        var system = Environment.SystemDirectory;
        string windows = Path.GetDirectoryName(system) ?? throw new PlatformNotSupportedException();
        var executable = Path.Combine(system, "cmd.exe");
        var command = $"\"{executable}\" /D\0".ToCharArray();
        nuint bytes = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
        if (bytes == 0) throw new Win32Exception();
        var list = (nint)NativeMemory.Alloc(bytes);
        bool initialized = false;
        try
        {
            Check(InitializeProcThreadAttributeList(list, 1, 0, ref bytes));
            initialized = true;
            Check(UpdateProcThreadAttribute(list, 0, PseudoConsoleAttribute, console.DangerousGetHandle(),
                (nuint)sizeof(nint), 0, 0));
            var startup = new StartupInfoEx { Size = (uint)sizeof(StartupInfoEx), Attributes = list };
            fixed (char* app = executable, line = command, env = EnvironmentBlock(system, windows), cwd = directory)
            {
                Check(CreateProcessW(app, line, 0, 0, 0, CreateSuspended | UnicodeEnvironment | ExtendedStartup,
                    env, cwd, ref startup, out var process));
                return process;
            }
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            NativeMemory.Free((void*)list);
            GC.KeepAlive(console);
        }
    }

    private static void Check(int result)
    {
        if (result == 0) throw new Win32Exception();
    }
}
