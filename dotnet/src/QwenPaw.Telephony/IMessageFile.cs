using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace QwenPaw.Telephony;

/// <summary>Pin trusted local paths without keeping extra descriptors open on SQLite files.</summary>
internal sealed class IMessageFile
{
    private readonly record struct Identity(ulong Device, ulong Inode, ushort Mode);
    private readonly Identity _original;
    private readonly byte[]? _digest;

    internal IMessageFile(string path, bool executable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path || path.Any(char.IsControl))
            throw new ArgumentException("Supply an absolute, normalized iMessage path.", nameof(path));
        FullPath = path;
        _original = Inspect(path);
        if (executable)
        {
            var mode = (UnixFileMode)_original.Mode;
            if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0 ||
                (mode & (UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new UnauthorizedAccessException("Select a trusted, executable imsg binary.");
            _digest = Digest();
        }
    }

    internal string FullPath { get; }

    internal void Verify()
    {
        if (Inspect(FullPath) != _original || (_digest != null && !Digest().AsSpan().SequenceEqual(_digest)))
            throw new UnauthorizedAccessException("The selected iMessage file changed.");
    }

    private byte[] Digest()
    {
        using var file = File.OpenRead(FullPath);
        if (file.Length is <= 0 or > 128 * 1024 * 1024)
            throw new InvalidDataException("Invalid imsg executable size.");
        return SHA256.HashData(file);
    }

    private static Identity Inspect(string path)
    {
        for (var directory = Directory.GetParent(path); directory != null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Select an iMessage path without symbolic links.");
        }

        // Darwin arm64 uses the 64-bit inode layout by default. Intel uses its versioned symbol.
        if (OperatingSystem.IsMacOS())
        {
            DarwinStat entry;
            int result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? LStat(path, out entry)
                : LStat64(path, out entry);
            if (result == 0 && entry.Links == 1 && (entry.Mode & 0xF000) == 0x8000)
                return new Identity(entry.Device, entry.Inode, entry.Mode);
        }
        else if (OperatingSystem.IsLinux() && Statx(-100, path, 0x100, 0x7ff, out var item) == 0 &&
            item.Links == 1 && (item.Mode & 0xF000) == 0x8000)
        {
            // The Linux path is used only by the internal test seam.
            return new Identity(item.Device, item.Inode, item.Mode);
        }
        throw new UnauthorizedAccessException("Select an existing, single-link regular iMessage file.");
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct DarwinStat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(8)] public ulong Inode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public ulong Device;
    }

    [DllImport("libc", EntryPoint = "lstat")]
    private static extern int LStat(string path, out DarwinStat entry);

    [DllImport("libc", EntryPoint = "lstat$INODE64")]
    private static extern int LStat64(string path, out DarwinStat entry);

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStatx entry);
}
