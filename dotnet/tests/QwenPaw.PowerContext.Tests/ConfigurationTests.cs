namespace QwenPaw.PowerContext.Tests;

public sealed class ConfigurationTests
{
    [Theory]
    [InlineData("")]
    [InlineData("pc.invalid")]
    [InlineData("ftp://pc.invalid")]
    [InlineData("http://pc.invalid")]
    [InlineData("http://127.0.0.1.other.invalid")]
    [InlineData("http://192.168.1.1:8000")]
    [InlineData("https://pc.invalid/?token=test")]
    [InlineData("https://pc.invalid/a#b")]
    [InlineData("https://user:test@pc.invalid")]
    [InlineData("https://pc.invalid\\test")]
    [InlineData("https://pc.invalid:0")]
    [InlineData("https://pc.invalid/\r\n")]
    public void UnsafeEndpointFailsBeforeIdentityOrTransport(string url)
    {
        using var profile = new Profile();
        Assert.Throws<ArgumentException>(() => profile.Create(new(url)));
        Assert.Empty(Directory.GetFileSystemEntries(profile.Root));
        Assert.Empty(profile.Server.Requests);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8000")]
    [InlineData("http://[::1]:8000")]
    [InlineData("http://localhost:9000")]
    [InlineData("https://pc.invalid/remote")]
    public void EndpointAndBudgetBoundaries(string url)
    {
        var options = new PowerContextOptions(url, Timeout: 1, MaxResults: 1, MaxContextBytes: 1024);
        options.Validate();
        (options with { ScopeId = new string('s', 256), Timeout = 60, MaxResults = 50, MaxContextBytes = 32768 }).Validate();
        Assert.False(options.AutoRecall);
        Assert.False(options.AutoPersist);
    }

    [Fact]
    public void RejectsInvalidConfigurationAndBearerHeader()
    {
        using var profile = new Profile();
        var options = Profile.Options;
        foreach (var invalid in new[]
        {
            options with { ScopeId = "   " }, options with { ScopeId = new string('s', 257) },
            options with { ScopeId = "scope\nother" }, options with { Timeout = 0.99 },
            options with { Timeout = double.NaN }, options with { Timeout = double.PositiveInfinity },
            options with { Timeout = 60.1 }, options with { MaxResults = 51 }, options with { MaxResults = 0 },
            options with { MaxContextBytes = 1023 }, options with { MaxContextBytes = 32769 }
        }) Assert.ThrowsAny<ArgumentException>(() => profile.Create(invalid));
        Assert.Throws<ArgumentException>(() => profile.Create(token: "sample\r\nX-Secret: sample"));
        Assert.Throws<ArgumentException>(() => profile.Create(agent: "worker:other"));
        Assert.Throws<ArgumentException>(() => profile.Create(agent: "../other"));
        Assert.Empty(Directory.GetFileSystemEntries(profile.Root));
    }

    [Fact]
    public void DefaultScopeSeparatesAgentsAndProfilesAndSurvivesRestart()
    {
        using var local = new Profile();
        using var second = new Profile();
        string first;
        using (var original = local.Create()) first = original.ScopeId;
        using var again = local.Create();
        using var other = local.Create(agent: "another");
        using var elsewhere = second.Create();
        Assert.Matches("^qwenpaw:[0-9a-f]{32}:agent:worker$", first);
        Assert.Equal(first, again.ScopeId);
        Assert.Equal(first.Replace(":worker", ":another"), other.ScopeId);
        Assert.NotEqual(first, elsewhere.ScopeId);
    }

    [Fact]
    public void ExplicitSharedScopeDoesNotCreateAnInstallation()
    {
        using var profile = new Profile();
        var options = Profile.Options with { ScopeId = "  reviewed-scope  " };
        using var one = profile.Create(options);
        using var two = profile.Create(options, agent: "other");
        Assert.Equal("reviewed-scope", one.ScopeId);
        Assert.Equal(one.ScopeId, two.ScopeId);
        Assert.Empty(Directory.GetFileSystemEntries(profile.Root));
    }

    [Fact]
    public void LegacyIdentityIsAdoptedOnceAndCorruptionFailsClosed()
    {
        using var profile = new Profile();
        string config = Path.Combine(profile.Root, "config.json");
        string path = Path.Combine(profile.Root, "plugin-state", "memory-powercontext", "installation-id");
        File.WriteAllText(config, """{"powercontext_installation_id":"af123456781234567812345678123456"}""");
        using var one = profile.Create();
        Assert.Equal("qwenpaw:af123456781234567812345678123456:agent:worker", one.ScopeId);
        File.Delete(config);
        using var two = profile.Create();
        Assert.Equal(one.ScopeId, two.ScopeId);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        File.WriteAllText(path, "corrupt");
        Assert.Throws<InvalidDataException>(() => profile.Create());
        Assert.Equal("corrupt", File.ReadAllText(path));
    }

    [Fact]
    public void RedirectedIdentityStateFailsClosed()
    {
        if (OperatingSystem.IsWindows()) return;
        using var profile = new Profile();
        using var outside = new Profile();
        string link = Path.Combine(profile.Root, "plugin-state");
        Directory.CreateSymbolicLink(link, outside.Root);
        Assert.Throws<IOException>(() => profile.Create());
        Assert.Empty(Directory.GetFileSystemEntries(outside.Root));
        Directory.Delete(link);
        using var first = profile.Create();
        string path = Path.Combine(link, "memory-powercontext", "installation-id");
        File.Delete(path);
        string redirect = Path.Combine(outside.Root, "installation-id");
        File.WriteAllText(redirect, Guid.NewGuid().ToString("N"));
        File.CreateSymbolicLink(path, redirect);
        Assert.Throws<IOException>(() => profile.Create());
    }

    [Fact]
    public async Task ConcurrentCreatorsPublishOneCompleteIdentity()
    {
        using var profile = new Profile();
        var creators = Enumerable.Range(0, 24).Select(_ => Task.Run(() =>
        {
            using var service = new PowerContextService(profile.Root, "shared", Profile.Options, null, new TestServer());
            return service.ScopeId;
        }, Profile.Token));
        string scope = Assert.Single((await Task.WhenAll(creators)).Distinct());
        string file = Assert.Single(Directory.GetFiles(Path.Combine(profile.Root, "plugin-state", "memory-powercontext")));
        Assert.Equal("installation-id", Path.GetFileName(file));
        Assert.Equal("qwenpaw:" + File.ReadAllText(file) + ":agent:shared", scope);
    }
}
