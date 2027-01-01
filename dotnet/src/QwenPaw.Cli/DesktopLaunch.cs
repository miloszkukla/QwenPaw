using System.Diagnostics;

namespace QwenPaw.Cli;

internal static class DesktopLaunch
{
    private const string Usage = "Use qwenpaw desktop [--profile <directory>].";

    // Also catch malformed leading options before they can initialize a profile.
    internal static bool Requested(List<string> remaining) => remaining is ["desktop", ..] ||
        remaining is [var first, ..] && first.StartsWith('-') && remaining.Contains("desktop");

    internal static int Run(string[] args)
    {
        using var child = Process.Start(Prepare(AppContext.BaseDirectory, args))
            ?? throw new InvalidOperationException("Could not start QwenPaw.Desktop.");
        return 0;
    }

    internal static ProcessStartInfo Prepare(string package, string[] args)
    {
        var profile = args switch
        {
            ["desktop"] => null,
            ["desktop", "--profile", var path] => path,
            ["--profile", var path, "desktop"] => path,
            _ => throw new ArgumentException(Usage)
        };
        if (profile != null && (string.IsNullOrWhiteSpace(profile) || profile.StartsWith('-') || profile.Any(char.IsControl)))
            throw new ArgumentException(Usage);

        var name = OperatingSystem.IsWindows() ? "QwenPaw.Desktop.exe" : "QwenPaw.Desktop";
        var app = new FileInfo(Path.Combine(package, name));
        if (!app.Exists || app.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new FileNotFoundException($"Expected {name} beside qwenpaw. Extract the complete portable package. " +
                "From the source tree's dotnet directory, run dotnet run --project src/QwenPaw.Desktop -c Release.");

        var start = new ProcessStartInfo(app.FullName) { UseShellExecute = false, WorkingDirectory = app.DirectoryName! };
        if (profile != null)
        {
            start.ArgumentList.Add("--profile");
            start.ArgumentList.Add(Path.GetFullPath(profile));
        }
        else if (Environment.GetEnvironmentVariable("QWENPAW_DOTNET_HOME") is { Length: > 0 } home && !Path.IsPathFullyQualified(home))
            start.Environment["QWENPAW_DOTNET_HOME"] = Path.GetFullPath(home);
        return start;
    }
}
