namespace QwenPaw.Diagnostics;

internal static class LocalFiles
{
    internal static void RequireLocal(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
            path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException();
    }

    internal static void RequireUnlinkedDirectory(string path)
    {
        RequireLocal(path);
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new InvalidDataException();
        var ancestors = new Stack<string>();
        for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
        {
            // Match the native workspace's accepted system aliases on macOS.
            if (OperatingSystem.IsMacOS() && directory.FullName is "/tmp" or "/var") continue;
            ancestors.Push(directory.FullName);
        }
        foreach (var directory in ancestors) RequireDirectory(directory);
    }

    private static FileAttributes? Attributes(string path)
    {
        RequireLocal(path);
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException();
            return attributes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static bool DirectoryExists(string path) => Attributes(path) switch
    {
        null => false,
        var flags when (flags & FileAttributes.Directory) != 0 => true,
        _ => throw new InvalidDataException()
    };

    internal static void RequireDirectory(string path)
    {
        if (!DirectoryExists(path)) throw new DirectoryNotFoundException();
    }

    internal static FileInfo? FileAt(string path) => Attributes(path) switch
    {
        null => null,
        var flags when (flags & FileAttributes.Directory) == 0 => new(path),
        _ => throw new InvalidDataException()
    };

    internal static FileStream Open(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static byte[] Read(FileInfo file, int maximum)
    {
        if (file.Length <= 0 || file.Length > maximum) throw new InvalidDataException();
        using var stream = Open(file.FullName);
        var bytes = new byte[file.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException();
        return bytes;
    }

    internal static bool Executable(string path)
    {
        if (FileAt(path) is not { Length: > 0 }) return false;
        return OperatingSystem.IsWindows() ||
            (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
    }
}

internal sealed partial class Inspection
{
    private void CheckPermissions(string path, string code, string area)
    {
        if (OperatingSystem.IsWindows())
        {
            Pass(code, area, "The local directory is accessible.");
            return;
        }

        var mode = File.GetUnixFileMode(path);
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if ((mode & owner) != owner)
            Warn(code, area, "The owner lacks full directory permissions.", "Review ownership and allow the owner to read and write.");
        else if (area == "Profile" && (mode & others) != 0)
            Warn(code, area, "The directory grants access beyond its owner.", "Review permissions and restrict access to the profile owner.");
        else
            Pass(code, area, "The owner has full directory permissions.");
    }

    private void CheckDisk(string root)
    {
        try
        {
            var disk = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(root)! : root);
            if (disk.AvailableFreeSpace < 512L * 1024 * 1024)
                Warn("profile.disk", "Profile", "The volume has less than 512 MiB free.", "Free space before saving more history.");
            else
                Pass("profile.disk", "Profile", "The volume has at least 512 MiB free.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Skip("profile.disk", "Profile", "The volume’s free space could not be measured.");
        }
    }
}
