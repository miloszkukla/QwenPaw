using QwenPaw.Chrome;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private static int ExportChrome(string[] args)
    {
        if (args is not ["export", var directory])
            throw new ArgumentException("Use chrome export <new-directory> from the installed QwenPaw CLI.");
        var host = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "qwenpaw.exe" : "qwenpaw");
        if (!File.Exists(host) || !OperatingSystem.IsWindows() &&
            (File.GetUnixFileMode(host) & UnixFileMode.UserExecute) == 0)
            throw new InvalidOperationException("Run the installed native QwenPaw CLI to export its Chrome host manifest.");
        var files = ChromePackage.Export(Path.GetFullPath(directory), host);
        Print("Register the native messaging manifest for this user only:");
        Print(files.ManifestPath);
        Print("Load the unpacked extension from:");
        Print(files.ExtensionDirectory);
        Print($"Check the ID {ChromePackage.ExtensionId} and the three permissions activeTab, scripting and nativeMessaging.");
        Print("Keep the files in place. No browser settings have been changed.");
        return 0;
    }
}
