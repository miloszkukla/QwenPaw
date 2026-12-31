using System.Text;

namespace QwenPaw.Variables.Tests;

public sealed class VariableBoundaryTests : VariableFixture
{
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("1NAME")]
    [InlineData("N-AMe")]
    [InlineData("KEY=")]
    [InlineData("NA\nME")]
    [InlineData("na me")]
    [InlineData("foo/bar")]
    [InlineData("ONE\0TWO")]
    [InlineData("İD")]
    [InlineData("ＰＡＴＨ")]
    [InlineData("Path")]
    [InlineData("Home")]
    [InlineData("PSModulePath")]
    [InlineData("SystemRoot")]
    [InlineData("Temp")]
    [InlineData("PWD")]
    [InlineData("IFS")]
    [InlineData("CDPATH")]
    [InlineData("LD_LIBRARY_PATH")]
    [InlineData("dyld_insert_libraries")]
    [InlineData("BASH_ENV")]
    [InlineData("SHELLOPTS")]
    [InlineData("PYTHONPATH")]
    [InlineData("QWENPAW_RUNTIME_INTERNAL_TOKEN")]
    [InlineData("QWENPAW_WORKING_DIR")]
    [InlineData("DOTNET_STARTUP_HOOKS")]
    [InlineData("COMPlus_EnableDiagnostics")]
    [InlineData("CORECLR_PROFILER")]
    [InlineData("NODE_OPTIONS")]
    [InlineData("SSL_CERT_FILE")]
    [InlineData("AWS_CONFIG_FILE")]
    [InlineData("GIT_CONFIG_COUNT")]
    [InlineData("HTTPS_PROXY")]
    [InlineData("RUBYOPT")]
    [InlineData("PERL5OPT")]
    [InlineData("PIP_CONFIG_FILE")]
    [InlineData("JAVA_TOOL_OPTIONS")]
    [InlineData("BASH_XTRACEFD")]
    [InlineData("GLIBC_TUNABLES")]
    [InlineData("GDK_PIXBUF_MODULE_FILE")]
    [InlineData("QT_PLUGIN_PATH")]
    [InlineData("MALLOC_TRACE")]
    public async Task NamesCannotRedirectTheChildRuntimeOrEscapeTheCatalog(string name)
    {
        Assert.False(VariableStore.IsNameAllowed(name));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SetAsync(name, Value, true, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.ReadAsync(name, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.DeleteAsync(name, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SelectShellAsync([name], cancellationToken: Ct));
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Theory]
    [InlineData("_TOKEN")]
    [InlineData("sample_Example2")]
    [InlineData("TAVILY_API_KEY")]
    [InlineData("GITHUB_TOKEN")]
    [InlineData("AWS_ACCESS_KEY_ID")]
    [InlineData("OPENAI_API_KEY")]
    public void OrdinaryToolVariableNamesAreSupported(string name) =>
        Assert.True(VariableStore.IsNameAllowed(name));

    [Fact]
    public async Task ValueAndNameBoundsUseStrictUtf8AndDoNotEchoRejectedValues()
    {
        Assert.False(VariableStore.IsNameAllowed(null));
        Assert.False(VariableStore.IsNameAllowed(new string('P', 129)));
        foreach (string value in new[] { "", Value + "\r", Value + "\n", Value + "\0", Value + "\u2029",
                     Value + "\ud800", new string('é', 4097), new string('x', 8193) })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => Store.SetAsync(Name, value, cancellationToken: Ct));
            Assert.DoesNotContain(Value, error.ToString());
        }
        Assert.Empty(Directory.GetFiles(Folder, "*.qpv"));
        string maximum = new('é', 4096);
        await Store.SetAsync(new string('P', 128), maximum, cancellationToken: Ct);
        Assert.Equal(maximum, await Store.ReadAsync(new string('P', 128), Ct));
    }

    [Fact]
    public async Task CatalogAndShellLimitsAreEnforcedBeforeReplacingTheOldFile()
    {
        var entries = Enumerable.Range(1, 128).ToDictionary(i => $"KEY_{i}", i => $"entry {i}");
        var snapshot = await Store.UpdateAsync(entries, cancellationToken: Ct);
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SetAsync("KEY_129", Value, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SelectShellAsync(entries.Keys.Take(33), cancellationToken: Ct));
        await Store.SelectShellAsync(entries.Keys.Take(32), cancellationToken: Ct);
        byte[] before = await File.ReadAllBytesAsync(StorePath, Ct);
        var oversized = entries.ToDictionary(p => p.Key, _ => new string('x', 8192));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.UpdateAsync(oversized, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Store.UpdateAsync(oversized.Take(3).ToDictionary(), cancellationToken: Ct));
        Assert.Equal(before, await File.ReadAllBytesAsync(StorePath, Ct));
        Assert.Equal(snapshot.Revision + 1, (await Store.ListAsync(Ct)).Revision);
        using var shell = await Store.ShellAsync(Ct);
        Assert.Equal(32, shell.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../agent")]
    [InlineData("agent\\second")]
    [InlineData("agent ")]
    [InlineData("agent\nsecond")]
    public void RejectsNonCanonicalAgentIdentity(string agent)
    {
        Assert.ThrowsAny<ArgumentException>(() => new VariableStore(Folder, agent, Key));
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Fact]
    public void RequiresPrivateLocalDirectoryAndFullExternalKey()
    {
        Assert.Throws<ArgumentException>(() => new VariableStore(Folder, Agent, new byte[31]));
        Assert.Throws<ArgumentException>(() => new VariableStore(Folder, Agent, new byte[33]));
        Assert.Throws<ArgumentException>(() => new VariableStore(Path.GetPathRoot(Folder)!, Agent, Key));
    }

    [Fact]
    public async Task BytesOnDiskRevealNeitherNamesValuesAgentNorKey()
    {
        await Store.SetAsync(Name, Value, true, cancellationToken: Ct);
        var files = Directory.GetFiles(Folder);
        Assert.Equal(2, files.Length);
        Assert.Single(files, f => f.EndsWith(".lock", StringComparison.Ordinal));
        foreach (var file in files)
        {
            Assert.DoesNotContain(Agent, Path.GetFileName(file));
            byte[] data = await File.ReadAllBytesAsync(file, Ct);
            foreach (string forbidden in new[] { Name, Value, Agent, Convert.ToBase64String(Encoding.UTF8.GetBytes(Value)) })
                Assert.Equal(-1, data.AsSpan().IndexOf(Encoding.UTF8.GetBytes(forbidden)));
            Assert.Equal(-1, data.AsSpan().IndexOf(Key));
        }
        byte[] saved = await File.ReadAllBytesAsync(StorePath, Ct);
        string second = Path.Combine(Root.FullName, "second");
        using var other = new VariableStore(second, Agent, Key);
        await other.SetAsync(Name, Value, true, cancellationToken: Ct);
        byte[] distinct = await File.ReadAllBytesAsync(Directory.GetFiles(second, "*.qpv").Single(), Ct);
        Assert.NotEqual(saved, distinct);
    }

    [Fact]
    public async Task IncorrectKeyOrTamperingCannotSilentlyResetAnExistingCatalog()
    {
        await Store.SetAsync(Name, Value, cancellationToken: Ct);
        var path = StorePath;
        byte[] bytes = await File.ReadAllBytesAsync(path, Ct);
        using var wrong = new VariableStore(Folder, Agent, Key.Reverse().ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => wrong.ListAsync(Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => wrong.SetAsync(Name, "replacement", cancellationToken: Ct));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, Ct));
        foreach (int i in new[] { 0, 4, 16, 32, bytes.Length - 1 })
        {
            byte[] altered = bytes.ToArray();
            altered[i] ^= 0x40;
            await File.WriteAllBytesAsync(path, altered, Ct);
            await Assert.ThrowsAsync<InvalidDataException>(() => Store.ReadAsync(Name, Ct));
            await Assert.ThrowsAsync<InvalidDataException>(() => Store.DeleteAsync(Name, cancellationToken: Ct));
            Assert.Equal(altered, await File.ReadAllBytesAsync(path, Ct));
        }
        await File.WriteAllBytesAsync(path, [1, 2, 3], Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.ListAsync(Ct));
        await File.WriteAllBytesAsync(path, new byte[300000], Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.ListAsync(Ct));
    }

    [Fact]
    public async Task AnAuthenticatedFileFromAnotherAgentIsRejectedEvenWithTheSameExternalKey()
    {
        await Store.SetAsync(Name, Value, cancellationToken: Ct);
        string first = StorePath;
        using var other = new VariableStore(Folder, "other-agent", Key);
        await other.SetAsync(Name, "different sample", cancellationToken: Ct);
        string second = Directory.GetFiles(Folder, "*.qpv").Single(p => p != first);
        await File.WriteAllBytesAsync(second, await File.ReadAllBytesAsync(first, Ct), Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => other.ReadAsync(Name, Ct));
    }

    [Fact]
    public async Task UnixPermissionsArePrivateFromCreationAndInsecureChangesAreRejected()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await Store.SetAsync(Name, Value, cancellationToken: Ct);
        Assert.Equal(fileMode | UnixFileMode.UserExecute, File.GetUnixFileMode(Folder));
        foreach (string file in Directory.GetFiles(Folder))
            Assert.Equal(fileMode, File.GetUnixFileMode(file));
        File.SetUnixFileMode(StorePath, fileMode | UnixFileMode.OtherRead);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Store.ListAsync(Ct));
        File.SetUnixFileMode(StorePath, fileMode);
        File.SetUnixFileMode(Folder, fileMode | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Store.ListAsync(Ct));
        Assert.Throws<UnauthorizedAccessException>(() => new VariableStore(Folder, Agent, Key));
    }

    [Fact]
    public async Task SymlinkDirectoriesAndFilesAreRejectedWithoutOverwritingTargets()
    {
        if (OperatingSystem.IsWindows()) return;
        string link = Path.Combine(Root.FullName, "linked");
        Directory.CreateSymbolicLink(link, Folder);
        Assert.Throws<UnauthorizedAccessException>(() => new VariableStore(link, Agent, Key));
        Assert.Throws<UnauthorizedAccessException>(() => new VariableStore(Path.Combine(link, "child"), Agent, Key));
        Assert.False(Directory.Exists(Path.Combine(Folder, "child")));
        await Store.SetAsync(Name, Value, cancellationToken: Ct);
        string path = StorePath;
        string original = Path.Combine(Root.FullName, "original.bin");
        File.Move(path, original);
        byte[] bytes = await File.ReadAllBytesAsync(original, Ct);
        File.CreateSymbolicLink(path, original);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Store.ReadAsync(Name, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Store.SetAsync(Name, "update", cancellationToken: Ct));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(original, Ct));
    }
}
