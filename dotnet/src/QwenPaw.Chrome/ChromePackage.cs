using System.Text.Json;

namespace QwenPaw.Chrome;

public sealed record ChromeInstallation(string ExtensionDirectory, string ManifestPath);

/// <summary>Export the fixed companion and one exact Native Messaging manifest. No browser settings are changed.</summary>
public static class ChromePackage
{
    public const string HostName = "com.qwenpaw.visible";
    public const string ExtensionId = "npejjopeglmnjlelheimgckbdajfphog";
    public const string ExtensionOrigin = "chrome-extension://" + ExtensionId + "/";

    public static ChromeInstallation Export(string directory, string absoluteExecutable)
    {
        if (!Path.IsPathFullyQualified(absoluteExecutable) || !File.Exists(absoluteExecutable) ||
            absoluteExecutable.Any(char.IsControl))
            throw new ArgumentException("Choose the absolute path of a trusted QwenPaw native host executable.");
        if (!Path.IsPathFullyQualified(directory) || directory.Any(char.IsControl))
            throw new ArgumentException("Choose a new absolute directory for the extension.");
        string root = Path.GetFullPath(directory);
        if (Path.Exists(root) || new DirectoryInfo(root).LinkTarget != null)
            throw new IOException("Choose a new directory. Existing files are never replaced.");
        CreatePrivate(root);
        string extension = Path.Combine(root, "visible-tab");
        CreatePrivate(extension);
        foreach (var file in new[] { "manifest.json", "popup.html", "popup.css", "popup.js" })
        {
            using var source = typeof(ChromePackage).Assembly.GetManifestResourceStream("QwenPaw.Chrome.Extension." + file)
                ?? throw new InvalidOperationException("The Chrome companion is missing from this build.");
            using var output = File.Open(Path.Combine(extension, file), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(output);
        }

        string manifest = Path.Combine(root, HostName + ".json");
        using var target = File.Open(manifest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(target, new
        {
            name = HostName,
            description = "QwenPaw visible tab bridge",
            path = Path.GetFullPath(absoluteExecutable),
            type = "stdio",
            allowed_origins = new[] { ExtensionOrigin }
        });
        return new(extension, manifest);
    }

    private static void CreatePrivate(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Choose a private directory without symbolic links.");
    }
}