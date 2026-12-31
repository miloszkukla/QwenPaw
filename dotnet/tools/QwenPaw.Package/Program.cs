using System.Diagnostics;
using System.Runtime.InteropServices;
using QwenPaw.Package;

if (args is ["--help"] or ["-h"] || args.Length > 2)
{
    Console.WriteLine("Run from dotnet/ with dotnet run --project tools/QwenPaw.Package -c Release -- [rid] [output-directory]");
    Console.WriteLine("Supported targets are linux-x64, linux-arm64, win-x64, win-arm64, osx-x64 and osx-arm64.");
    return args.Length > 2 ? 2 : 0;
}

try
{
    var target = Target.From(args.FirstOrDefault() ?? RuntimeInformation.RuntimeIdentifier);
    var root = Environment.CurrentDirectory;
    if (!File.Exists(Path.Combine(root, "QwenPaw.slnx")))
        throw new ArgumentException("Run the packager from the repository's dotnet directory.");
    var output = Path.GetFullPath(args.Length == 2 ? args[1] : "artifacts");
    var scratch = Directory.CreateTempSubdirectory("QwenPaw.publish-");
    try
    {
        string work = scratch.FullName;
        string artifacts = Path.Combine(work, "build");
        string bundle = Path.Combine(work, target.Name);
        var files = new Bundle(target, bundle);
        foreach (var project in new[] { "Cli", "Desktop" })
        {
            string published = Path.Combine(work, project);
            var info = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                ArgumentList =
                {
                    "publish", $"src/QwenPaw.{project}", "-c", "Release", "-r", target.Rid,
                    "--self-contained", "true", "-p:PublishTrimmed=false", "-p:PublishSingleFile=false",
                    "--artifacts-path", artifacts, "--output", published, "--verbosity", "quiet", "-m:2", "-nr:false"
                }
            };
            Console.WriteLine($"Publishing {project} for {target.Rid}...");
            using var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start dotnet.");
            await child.WaitForExitAsync();
            if (child.ExitCode != 0) return child.ExitCode;
            files.AddPublished(published);
        }
        files.Validate();
        files.AddMetadata(root);
        Notices.Write(root, artifacts, files.BinaryDirectory, bundle);
        Console.WriteLine(files.Archive(output));
    }
    finally { scratch.Delete(recursive: true); }
    return 0;
}
catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
