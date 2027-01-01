using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QwenPaw.Harness.Tests;

public sealed class CodexExecutableTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw cli & vendor ");
    public void Dispose() => _root.Delete(true);

    private string Touch(params string[] parts)
    {
        string path = Path.Combine(_root.FullName, Path.Combine(parts));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "never execute this shim");
        return path;
    }

    private string Shim()
    {
        Touch("node_modules", "@openai", "codex", "bin", "codex.js");
        return Touch("codex.cmd");
    }

    [Theory]
    [InlineData(Architecture.X64, "x64", "x86_64", "bin")]
    [InlineData(Architecture.Arm64, "arm64", "aarch64", "bin")]
    [InlineData(Architecture.X64, "x64", "x86_64", "codex")]
    [InlineData(Architecture.Arm64, "arm64", "aarch64", "codex")]
    public void ResolvesMatchingGlobalOrNestedPackage(Architecture architecture, string suffix, string cpu, string bin)
    {
        string shim = Shim();
        string[] within = ["@openai", "codex-win32-" + suffix, "vendor", cpu + "-pc-windows-msvc", bin, "codex.exe"];
        string global = Touch(["node_modules", .. within]);
        Assert.Equal(global, CodexExecutable.Windows(null, _root.FullName, architecture));
        Assert.Equal(global, CodexExecutable.Windows(shim, null, architecture));
        Assert.Null(CodexExecutable.Windows(null, _root.FullName,
            architecture == Architecture.Arm64 ? Architecture.X64 : Architecture.Arm64));
        string nested = Touch(["node_modules", "@openai", "codex", "node_modules", .. within]);
        Assert.Equal(nested, CodexExecutable.Windows("codex", _root.FullName, architecture));
    }

    [Fact]
    public void OnlyRecognizesTheInstalledWrapperAndHonorsNativePathOrder()
    {
        string native = Touch("node_modules", "@openai", "codex", "vendor", "x86_64-pc-windows-msvc", "bin", "codex.exe");
        string second = Touch("other", "codex.exe");
        string path = $".;;invalid;\"{_root.FullName}\";{Path.GetDirectoryName(second)}";
        Assert.Equal(second, CodexExecutable.Windows(null, path, Architecture.X64));
        Touch("codex.cmd");
        Assert.Equal(second, CodexExecutable.Windows(null, path, Architecture.X64));
        string shim = Shim();
        Assert.Equal(native, CodexExecutable.Windows(null, path, Architecture.X64));
        string first = Touch("codex.exe");
        Assert.Equal(first, CodexExecutable.Windows(null, path, Architecture.X64));
        Assert.Equal(first, CodexExecutable.Windows("codex.exe", path, Architecture.X64));
        Assert.Equal(native, CodexExecutable.Windows(shim, path, Architecture.X64));
        Assert.Equal(native, CodexExecutable.Windows("codex.cmd", path, Architecture.X64));
        Assert.Equal(second, CodexExecutable.Windows(second, path, Architecture.X64));
    }

    [Fact]
    public void RejectedOverridesNeverLoadAnotherInstallation()
    {
        Touch("codex.exe");
        var shim = Shim();
        var unknown = Touch("other.cmd");
        foreach (var value in new[] { shim, unknown, "other.cmd", "codex.ps1", "codex.bat", "missing", @"..\codex.exe" })
            Assert.Null(CodexExecutable.Windows(value, _root.FullName, Architecture.X64));
        string absolute = Path.Combine(_root.FullName, "missing.exe");
        Assert.Equal(absolute, CodexExecutable.Windows(absolute, _root.FullName, Architecture.X64));
    }

    [Fact]
    public async Task ResolvedProgramLaunchesWithRedirectedPipesWithoutInterpretingTheShim()
    {
        // Use the system sorter as a local native fixture. Windows exercises the
        // actual PATH branch. Other platforms run the resolved path as an override.
        var arch = RuntimeInformation.OSArchitecture;
        if (arch is not (Architecture.X64 or Architecture.Arm64)) return;
        Shim();
        string cpu = arch == Architecture.Arm64 ? "aarch64" : "x86_64";
        string native = Touch("node_modules", "@openai", "codex", "vendor", cpu + "-pc-windows-msvc", "bin", "codex.exe");
        if (OperatingSystem.IsWindows())
            File.Copy(Path.Combine(Environment.SystemDirectory, "sort.exe"), native, true);
        else
        {
            File.WriteAllText(native, "#!/bin/sh\nexec /usr/bin/sort\n");
            File.SetUnixFileMode(native, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        var loop = new CodexLoop(name => name switch
        {
            "PATH" => _root.FullName,
            "CODEX_BINARY" when !OperatingSystem.IsWindows() => CodexExecutable.Windows(null, _root.FullName, arch),
            "SystemRoot" or "TEMP" or "TMP" => Environment.GetEnvironmentVariable(name),
            _ => null
        });
        var start = loop.CreateStartInfo(_root);
        Assert.Equal(native, start.FileName);
        Assert.False(start.UseShellExecute);
        using var child = Process.Start(start)!;
        try
        {
            await child.StandardInput.WriteLineAsync("second");
            await child.StandardInput.WriteLineAsync("first");
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, child.ExitCode);
            Assert.Equal(new[] { "first", "second" },
                (await child.StandardOutput.ReadToEndAsync()).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }
}
