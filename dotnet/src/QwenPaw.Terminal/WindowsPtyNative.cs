using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QwenPaw.Terminal;

internal static unsafe partial class WindowsPtyNative
{
    internal const uint CreateSuspended = 0x4;
    internal const uint UnicodeEnvironment = 0x400;
    internal const uint ExtendedStartup = 0x80000;
    internal const uint KillOnJobClose = 0x2000;
    internal const int ExtendedLimitInformation = 9;
    internal const nuint PseudoConsoleAttribute = 0x20016;

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Coord(short x, short y)
    {
        internal readonly short X = x;
        internal readonly short Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupInfoEx
    {
        internal uint Size;
        internal nint Reserved, Desktop, Title;
        internal uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        internal ushort Show, ReservedSize;
        internal nint ReservedPointer, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInfo
    {
        internal nint Process, Thread;
        internal int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BasicLimits
    {
        internal long ProcessTime, JobTime;
        internal uint Flags;
        internal nuint MinWorkingSet, MaxWorkingSet;
        internal uint ActiveProcesses;
        internal nuint Affinity;
        internal uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ExtendedLimits
    {
        internal BasicLimits Basic;
        internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        internal nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    internal sealed class ConsoleHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ConsoleHandle() : base(true) { }

        protected override bool ReleaseHandle()
        {
            ClosePseudoConsole(handle);
            return true;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint attributes, uint size);

    [LibraryImport("kernel32.dll")]
    internal static partial int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output,
        uint flags, out ConsoleHandle console);

    [LibraryImport("kernel32.dll")]
    internal static partial int ResizePseudoConsole(ConsoleHandle console, Coord size);

    [LibraryImport("kernel32.dll")]
    private static partial void ClosePseudoConsole(nint console);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeFileHandle CreateJobObjectW(nint attributes, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits limits, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int InitializeProcThreadAttributeList(nint list, uint count, uint flags, ref nuint bytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value,
        nuint size, nint previous, nint returnSize);

    [LibraryImport("kernel32.dll")]
    internal static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int CreateProcessW(char* application, char* commandLine, nint processAttributes,
        nint threadAttributes, int inheritHandles, uint flags, char* environment, char* directory,
        ref StartupInfoEx startup, out ProcessInfo process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint ResumeThread(SafeWaitHandle thread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int TerminateProcess(SafeProcessHandle process, uint code);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint WaitForSingleObject(SafeProcessHandle process, uint timeout);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int GetExitCodeProcess(SafeProcessHandle process, out int exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int CancelIoEx(SafeFileHandle file, nint overlapped);
}
