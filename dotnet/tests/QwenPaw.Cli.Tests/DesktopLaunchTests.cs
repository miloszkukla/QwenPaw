using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace QwenPaw.Cli.Tests;

public sealed class DesktopLaunchTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("paw desktop test-");
    private static string Suffix => OperatingSystem.IsWindows() ? ".exe" : "";
    private static string Desktop => "QwenPaw.Desktop" + Suffix;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("chat")]
    [InlineData("tui")]
    [InlineData("chrome")]
    [InlineData("hub")]
    public void ADesktopArgumentDoesNotReplaceAnotherCommand(string command)
    {
        Assert.False(DesktopLaunch.Requested([command, "desktop"]));
    }

    [Fact]
    public void ArgumentsAreSeparatedAndTheExecutableIsAbsolute()
    {
        var app = Path.Combine(_home.FullName, Desktop);
        File.WriteAllBytes(app, [0]);
        var profile = Path.Combine(_home.FullName, "a & b", "folder with spaces");
        foreach (var args in new[] { new[] { "desktop", "--profile", profile }, ["--profile", profile, "desktop"] })
        {
            var start = DesktopLaunch.Prepare(_home.FullName, args);
            Assert.Equal(app, start.FileName);
            Assert.Equal(_home.FullName, start.WorkingDirectory);
            Assert.False(start.UseShellExecute);
            Assert.Empty(start.Arguments);
            Assert.Equal(["--profile", profile], start.ArgumentList);
        }
        Assert.Empty(DesktopLaunch.Prepare(_home.FullName, ["desktop"]).ArgumentList);
        Assert.False(Directory.Exists(profile));
    }

    [Theory]
    [InlineData("desktop", "--profile")]
    [InlineData("desktop", "--profile", " ")]
    [InlineData("desktop", "--profile", "--agent")]
    [InlineData("desktop", "--profile", "line\nbreak")]
    [InlineData("desktop", "--profile", "one", "--profile", "two")]
    [InlineData("desktop", "--agent", "a")]
    [InlineData("--agent", "a", "desktop")]
    [InlineData("--profile", "one", "desktop", "extra")]
    [InlineData("desktop", "--")]
    [InlineData("desktop", "extra")]
    public void UnexpectedArgumentsFailBeforeLookingForAnApp(params string[] args)
    {
        var error = Assert.Throws<ArgumentException>(() => DesktopLaunch.Prepare(_home.FullName, args));
        Assert.Contains("desktop [--profile", error.Message);
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task PrivatePackageStartsOnlyItsOwnDesktopAndDoesNotInitializeTheProfile()
    {
        var package = _home.CreateSubdirectory("portable package").FullName;
        var caller = _home.CreateSubdirectory("working directory").FullName;
        var cli = Path.Combine(package, "qwenpaw" + Suffix);
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "QwenPaw.*.dll"))
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(".Tests.dll", StringComparison.Ordinal)) continue;
            File.Copy(path, Path.Combine(package, name));
        }
        foreach (var name in new[] { "qwenpaw" + Suffix, "qwenpaw.dll", "qwenpaw.deps.json", "qwenpaw.runtimeconfig.json" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(package, name));

        const string relative = "new & private profile";
        var profile = Path.Combine(caller, relative);
        var impostor = InstallProbe(caller);
        var missing = await Invoke(cli, caller, 1, "desktop", "--profile", relative);
        Assert.Contains("dotnet run --project src/QwenPaw.Desktop", missing);
        Assert.False(File.Exists(impostor));
        Assert.False(Directory.Exists(profile));

        if (!OperatingSystem.IsWindows())
        {
            var link = File.CreateSymbolicLink(Path.Combine(package, Desktop), Path.Combine(caller, Desktop));
            await Invoke(cli, caller, 1, "desktop");
            Assert.False(File.Exists(impostor));
            link.Delete();
        }

        var observed = InstallProbe(package);
        await Invoke(cli, caller, 1, "desktop", "--profile", relative, "--agent", "a");
        await Invoke(cli, caller, 1, "--profile", relative, "desktop", "extra");
        await Invoke(cli, caller, 1, "--unknown", "desktop");
        Assert.False(File.Exists(observed));
        Assert.False(Directory.Exists(profile));
        await Invoke(cli, caller, 0, "desktop", "--profile", relative);
        Assert.Equal(["--profile", profile], await File.ReadAllLinesAsync(observed, Token));
        File.Delete(observed);
        await Invoke(cli, caller, 0, "--profile", profile, "desktop");
        Assert.Equal(["--profile", profile], await File.ReadAllLinesAsync(observed, Token));
        File.Delete(observed);
        await Invoke(cli, caller, 0, "desktop");
        Assert.Empty(await File.ReadAllLinesAsync(observed, Token));
        Assert.False(File.Exists(impostor));
        Assert.False(Directory.Exists(profile));
        Assert.False(Directory.Exists(Path.Combine(package, relative)));
        Assert.False(Directory.Exists(Path.Combine(_home.FullName, "default profile")));
    }

    // Pair a private copy of the test apphost with a tiny managed entry point instead of
    // the test suite or the real GUI. Its only operation is File.WriteAllLines(marker, args).
    private static string InstallProbe(string folder)
    {
        var name = typeof(DesktopLaunchTests).Assembly.GetName().Name!;
        File.Copy(Path.Combine(AppContext.BaseDirectory, name + Suffix), Path.Combine(folder, Desktop));
        File.Copy(Path.Combine(AppContext.BaseDirectory, name + ".runtimeconfig.json"),
            Path.Combine(folder, name + ".runtimeconfig.json"));
        var marker = Path.Combine(folder, "received.args");
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(name).DefineType("Probe", TypeAttributes.Public);
        var entry = type.DefineMethod("Main", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(string[])]);
        var il = entry.GetILGenerator();
        il.Emit(OpCodes.Ldstr, marker);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(File).GetMethod(nameof(File.WriteAllLines), [typeof(string), typeof(string[])])!);
        il.Emit(OpCodes.Ret);
        type.CreateType();

        var metadata = assembly.GenerateMetadata(out var code, out var fields);
        var executable = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage),
            new MetadataRootBuilder(metadata), code, fields, entryPoint: MetadataTokens.MethodDefinitionHandle(entry.MetadataToken));
        var image = new BlobBuilder();
        executable.Serialize(image);
        using var output = File.Create(Path.Combine(folder, name + ".dll"));
        image.WriteContentTo(output);
        return marker;
    }

    private async Task<string> Invoke(string cli, string caller, int exitCode, params string[] args)
    {
        var start = new ProcessStartInfo(cli)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = caller,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        foreach (var name in new[] { "HOME", "USERPROFILE", "TMP", "TEMP", "TMPDIR", "DOTNET_CLI_HOME" })
            start.Environment[name] = _home.FullName;
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath("../../..", RuntimeEnvironment.GetRuntimeDirectory());
        start.Environment["QWENPAW_DOTNET_HOME"] = Path.Combine(_home.FullName, "default profile");
        start.Environment["PATH"] = caller;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Failed to start the CLI.");
        try
        {
            child.StandardInput.Close();
            var output = child.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = child.StandardError.ReadToEndAsync(limit.Token);
            await child.WaitForExitAsync(limit.Token);
            string diagnostics = await errors;
            Assert.True(child.ExitCode == exitCode, diagnostics);
            Assert.Empty(await output);
            if (exitCode == 0) Assert.Empty(diagnostics);
            return diagnostics;
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    public void Dispose() => _home.Delete(recursive: true);
}
