using System.Text.Json;
using Xunit;
using static QwenPaw.CloudAgents.Tests.CloudFixture;

namespace QwenPaw.CloudAgents.Tests;

public sealed class CardTests
{
    [Fact]
    public void EmptyRegistrationSetIsPassiveAndToolsAreAbsent()
    {
        using var client = new CloudAgentClient("main", []);
        Assert.Empty(client.List());
        Assert.Empty(client.BindTools(Chat));
    }

    [Fact]
    public void RegistrationIsImmutableAndListIsSorted()
    {
        var agents = new[] { Gateway with { Alias = "z" }, new CloudAgent("a", Other) };
        using var f = new CloudFixture(agents);
        agents[1] = Gateway with { Alias = "changed" };
        Assert.Equal(["a", "z"], f.Client.List().Select(x => x.Alias));
        Assert.All(f.Client.List(), x => Assert.Equal("not_connected", x.Status));
        Assert.Empty(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
    }

    [Theory]
    [InlineData("http://agents.example.org")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://[::1]")]
    [InlineData("https://localhost")]
    [InlineData("https://127.1")]
    [InlineData("https://2130706433")]
    [InlineData("https://foo.local")]
    [InlineData("https://root:pass@example.org")]
    [InlineData("https://agents.example.org@evil.example.com")]
    [InlineData("https://agents.example.org.")]
    [InlineData("https://agents.example.org:443")]
    [InlineData("https://agents.example.org:8443")]
    [InlineData("https://agents.example.org?token=bogus")]
    [InlineData("https://agents.example.org#fragment")]
    [InlineData("https://agents.example.org/./rpc")]
    [InlineData("https://agents.example.org/api/../rpc")]
    [InlineData("https://agents.example.org//new")]
    [InlineData("https://agents.example.org/path%2Fmore")]
    [InlineData("https://agents.example.org\\new")]
    [InlineData(" https://agents.example.org")]
    [InlineData("https://agent.example.org\n")]
    [InlineData("file:///tmp/fixture")]
    public void RejectsUntrustedOrAmbiguousEndpoints(string url) =>
        Assert.Throws<ArgumentException>(() => new CloudAgent(Alias, url).Validate());

    [Theory]
    [InlineData(Other)]
    [InlineData("https://aliyuncs.com")]
    [InlineData("https://notaliyuncs.com")]
    [InlineData("https://agenthub.aliyuncs.com.example.org")]
    [InlineData(Url + "/rpc/rpc")]
    public void GatewayHasStrictSuffix(string url) =>
        Assert.Throws<ArgumentException>(() => (Gateway with { Url = url }).Validate());

    [Theory]
    [InlineData("")]
    [InlineData("-blue")]
    [InlineData("blue red")]
    [InlineData("alias/../b")]
    [InlineData("a\u202eb")]
    public void RejectsInvalidAliases(string alias) =>
        Assert.Throws<ArgumentException>(() => (Gateway with { Alias = alias }).Validate());

    [Fact]
    public void NormalizesGatewayPathOnceAndHonoursOtherProtocols()
    {
        var gateway = (Gateway with { Alias = "数据分析", Url = Url.ToUpperInvariant().Replace("/AGENTS/BLUE", "/agents/blue/rpc/") }).Validate();
        Assert.Equal(Url, gateway.Url);
        Assert.Equal(Url + "/rpc", gateway.RpcUrl);
        Assert.Equal(Other, new CloudAgent("a", Other + "/").Validate().RpcUrl);
        Assert.DoesNotContain("RpcUrl", JsonSerializer.Serialize(gateway));
    }

    [Fact]
    public void ScopeAndRegistrationLimitsAreEnforced()
    {
        Assert.Throws<ArgumentException>(() => new CloudAgentClient("main", [Gateway, Gateway with { Alias = "BLUE" }]));
        Assert.Throws<ArgumentException>(() => new CloudAgentClient("main", [Gateway,
            new("second", Other, CloudAuth.Bearer, KeyName.ToLowerInvariant())]));
        Assert.Throws<ArgumentException>(() => new CloudAgentClient("main",
            Enumerable.Range(1, 33).Select(i => new CloudAgent($"a{i}", Other)).ToList()));
        Assert.Throws<ArgumentException>(() => new CloudAgent(new string('x', 65), Other).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Gateway with { Auth = (CloudAuth)100 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Gateway with { TimeoutSeconds = 301 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Gateway with { TimeoutSeconds = 0 }).Validate());
        Assert.Throws<ArgumentException>(() => (Gateway with { Auth = CloudAuth.None }).Validate());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("token\rname")]
    [InlineData("3TOKEN")]
    [InlineData("PATH")]
    [InlineData("QWENPAW_API_TOKEN")]
    [InlineData("qwenpaw_oauth_key")]
    [InlineData("QWENPAW_VARIABLES_KEY")]
    [InlineData("ALIBABA_CLOUD_ACCESS_KEY_ID")]
    [InlineData("ALIBABA_CLOUD_ACCESS_KEY_SECRET")]
    [InlineData("ALIBABA_CLOUD_SECURITY_TOKEN")]
    [InlineData("ALICLOUD_SECURITY_TOKEN")]
    [InlineData("AWS_SECRET_ACCESS_KEY")]
    [InlineData("Bearer raw-bearer")]
    public void RejectsRawOrReservedCredentialVariables(string? name) =>
        Assert.Throws<ArgumentException>(() => (Gateway with { KeyVariable = name }).Validate());

    [Fact]
    public async Task DiscoveryIsAlwaysAnonymousBoundedAndPinned()
    {
        using var f = new CloudFixture(Gateway with { Url = Url + "/rpc/" });
        f.Public.Reply = (_, _) => Ready(new
        {
            name = "  Data\n Analyst ", description = "  some\tinfo ", version = "1.1",
            url = Url + "/rpc",
            capabilities = new { streaming = true, pushNotificationConfig = new { } },
            skills = new[] { new { name = " query ", description = " look up " } },
            supportedInterfaces = new[] { new { url = Url, protocolBinding = "JSONRPC", protocolVersion = "1.0" },
                new { url = Other, protocolBinding = "JSONRPC", protocolVersion = "1.0" } }
        });
        var card = await f.Client.DiscoverAsync(Alias);
        var request = Assert.Single(f.Public.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(Url + "/.well-known/agent-card.json", request.Url);
        Assert.Equal("1.0.0", request.Version);
        Assert.Null(request.Authorization);
        Assert.Equal("connected", card.Status);
        Assert.Equal("Data Analyst", card.Name);
        Assert.Equal("some info", card.Description);
        Assert.Equal("1.1", card.Version);
        Assert.Equal(new CloudSkill("query", "look up"), Assert.Single(card.Skills));
        Assert.Equal(new CloudInterface(Url, "JSONRPC", "1.0"), Assert.Single(card.Interfaces));
        Assert.Equal(new CloudCapabilities(true, true), card.Capabilities);
        Assert.Equal(card, Assert.Single(f.Client.List()));
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
    }

    [Fact]
    public async Task ExplicitRefreshBypassesCacheAndExpiredCardsAreNeverUsed()
    {
        using var f = new CloudFixture();
        await f.Client.DiscoverAsync(Alias);
        await f.Invoke();
        Assert.Single(f.Public.Requests);
        await f.Client.DiscoverAsync(Alias);
        Assert.Equal(2, f.Public.Requests.Count);
        f.Time.Current = f.Time.Current.AddHours(1);
        Assert.Equal("not_connected", Assert.Single(f.Client.List()).Status);
        f.Public.Reply = (_, _) => Ready(new { name = "Unsafe card", url = Other });
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        Assert.Equal(3, f.Public.Requests.Count);
        Assert.Equal("error", Assert.Single(f.Client.List()).Status);
        Assert.Single(f.Private.Requests);
        Assert.Single(f.Reads);
        f.Time.Current = f.Time.Current.AddMinutes(1);
        Assert.Equal("not_connected", Assert.Single(f.Client.List()).Status);
    }

    [Theory]
    [InlineData(Other)]
    [InlineData(Url + "/sibling")]
    [InlineData("https://agenthub.cn-beijing.aliyuncs.com/agents/red")]
    [InlineData("https://localhost/agents/blue")]
    [InlineData(Url + "?rpc")]
    public async Task AdvertisedDestinationsCannotOverrideTheRegistration(string unapproved)
    {
        using var f = new CloudFixture();
        f.Public.Reply = (_, _) => Ready(new { name = "redirect", url = unapproved });
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        f.Public.Reply = (_, _) => Ready(new { name = "redirect", supportedInterfaces = new[] { new { url = unapproved } } });
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        f.Public.Reply = (_, _) => Ready(new { name = "redirect", additionalInterfaces = new[] { new { url = unapproved } } });
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
        Assert.All(f.Public.Requests, r => Assert.Null(r.Authorization));
    }

    [Fact]
    public async Task InvalidOrExcessiveCardDataFailsBeforeCredentialResolution()
    {
        using var f = new CloudFixture();
        object[] bad =
        [
            new { }, new { name = "  " }, new { name = 4 }, new { name = new string('x', 257) },
            new { name = "A", description = new string('x', 2049) },
            new { name = "B", skills = Enumerable.Repeat(new { }, 65) },
            new { name = "C", supportedInterfaces = "bad" },
            new { name = "D", unused = new string('x', CloudWire.DiscoveryBytes) }
        ];
        foreach (var sample in bad)
        {
            f.Public.Reply = (_, _) => Ready(sample);
            await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        }
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
    }

    [Fact]
    public async Task CatalogueIsAnonymousAndPaginatesCandidatesWithoutRegisteringOrFetchingThem()
    {
        using var f = new CloudFixture();
        const string next = "p+2&lang=zh/#";
        const string second = "https://agenthub.cn-beijing.aliyuncs.com/agents/second";
        object Item(string name, string url) => new { name, supportedInterfaces = new[] { new { url } } };
        f.Public.Reply = (r, _) => r.Url == Hub
            ? Ready(new { results = new[] { Item("Blue", Url), Item("Blue", Url + "/rpc"), Item("fake", Other) }, nextToken = next })
            : Ready(new { results = new[] { Item(" 数据 分析 !", second), new { name = "no_url" } } });
        var candidates = await f.Client.BrowseHubAsync();
        Assert.Equal(["blue-2", "数据-分析"], candidates.Select(a => a.Alias));
        Assert.Equal([Url, second], candidates.Select(a => a.Url));
        Assert.All(candidates, x => Assert.Equal("candidate", x.Status));
        Assert.Equal([Hub, Hub + "&nextToken=" + Uri.EscapeDataString(next)], f.Public.Requests.Select(r => r.Url));
        Assert.All(f.Public.Requests, r =>
        {
            Assert.Null(r.Version);
            Assert.Null(r.Authorization);
            Assert.Equal(HttpMethod.Get, r.Method);
        });
        Assert.Equal(Alias, Assert.Single(f.Client.List()).Alias);
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(alias: candidates[0].Alias));
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
    }

    [Fact]
    public async Task MalformedCandidateCannotReserveAnAliasOrBlockTheValidCard()
    {
        using var f = new CloudFixture();
        f.Public.Reply = (_, _) => Ready(new
        {
            results = new object[]
            {
                new { name = "missing", supportedInterfaces = 42 },
                new { name = "new", supportedInterfaces = new[] { new { url = Url } }, skills = false },
                new { name = "new", supportedInterfaces = new[] { new { url = Url } } }
            }
        });
        var result = Assert.Single(await f.Client.BrowseHubAsync());
        Assert.Equal("new", result.Alias);
        Assert.Equal(Url, result.Url);
        Assert.Single(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
    }

    [Fact]
    public async Task InvalidCatalogueAndPaginationLoopsAreBounded()
    {
        using var f = new CloudFixture();
        f.Public.Reply = (_, _) => Ready(new { results = Array.Empty<object>(), nextToken = "p" });
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Client.BrowseHubAsync());
        Assert.Equal(2, f.Public.Requests.Count);
        f.Public.Requests.Clear();
        f.Public.Reply = (_, _) => Ready(new { results = Array.Empty<object>(), nextToken = $"p{f.Public.Requests.Count}" });
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Client.BrowseHubAsync());
        Assert.Equal(32, f.Public.Requests.Count);
        f.Public.Reply = (_, _) => Ready(new { results = Enumerable.Repeat(new { }, 11) });
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Client.BrowseHubAsync());
        f.Public.Reply = (_, _) => Ready(new { wrong = Array.Empty<object>() });
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Client.BrowseHubAsync());
    }
}