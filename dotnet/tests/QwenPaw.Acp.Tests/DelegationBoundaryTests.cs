using QwenPaw.Core;
using Xunit;
using static QwenPaw.Acp.Tests.RunnerFixture;

namespace QwenPaw.Acp.Tests;

public sealed class DelegationBoundaryTests
{
    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData(" x")]
    [InlineData("tool/test")]
    [InlineData("tool\nfake")]
    [InlineData("invisible\u202e")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void RunnerNamesAreUnambiguous(string name)
    {
        Assert.Throws<ArgumentException>(() => new AcpRunner(name, Launch).Validate());
    }

    [Theory]
    [InlineData("QWENPAW_VARIABLES_KEY")]
    [InlineData("qwenpaw_oauth_key")]
    [InlineData("QWENPAW_MOBILE_KEY")]
    [InlineData("QWENPAW_API_TOKEN")]
    [InlineData("KEY=private")]
    [InlineData("KEY\0other")]
    [InlineData("")]
    public async Task OwnerKeysAndInlineSecretsAreDeniedEvenByTheDirectLauncher(string variable)
    {
        var launch = Launch with { EnvironmentVariables = [variable] };
        var error = Assert.Throws<ArgumentException>(() => new AcpRunner(First, launch).Validate());
        Assert.DoesNotContain("private", error.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => AcpClient.StartAsync(launch));
    }

    [Fact]
    public void LaunchRequiresExistingAbsolutePathsAndBoundedConfiguration()
    {
        Assert.Throws<ArgumentException>(() => new AcpRunner(First, Launch with { Executable = "cmd" }).Validate());
        Assert.Throws<ArgumentException>(() => new AcpRunner(First, Launch with { WorkingDirectory = "." }).Validate());
        Assert.Throws<ArgumentException>(() => new AcpRunner(First, Launch with { Arguments = ["bad\0argument"] }).Validate());
        Assert.Throws<ArgumentException>(() => new AcpRunner(First, Launch with { Arguments = [new string('x', 8193)] }).Validate());
        Assert.Throws<ArgumentException>(() => new AcpRunner(First, Launch with { EnvironmentVariables = ["foo", "FOO"] }).Validate());
        Assert.Throws<ArgumentException>(() => new AcpRunner(First, Launch with { EnvironmentVariables = ["7"] }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AcpRunner(First, Launch, 0).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AcpRunner(First, Launch, 3601).Validate());
        Assert.Throws<ArgumentException>(() => new AcpDelegation("main", []));
        Assert.Throws<ArgumentException>(() => new AcpDelegation("main", [new("same", Launch), new("SAME", Launch)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AcpDelegation("main", [new(First, Launch)], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AcpDelegation("main", [new(First, Launch)], 33));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AcpDelegation("main", [new(First, Launch)], idleTimeout: TimeSpan.Zero));
    }

    [Fact]
    public async Task PoolSnapshotsLaunchValuesAndBlocksEchoesOfDedicatedVariables()
    {
        var variable = "ACP_TEST_" + Guid.NewGuid().ToString("N");
        string[] names = [variable];
        string[] arguments = ["separate argument"];
        var config = Launch with { Arguments = arguments, EnvironmentVariables = names };
        Environment.SetEnvironmentVariable(variable, Secret);
        try
        {
            await using var fixture = new RunnerFixture();
            await using var pool = fixture.Create(runners: [new(First, config)]);
            arguments[0] = "changed";
            names[0] = "QWENPAW_OAUTH_KEY";
            var binding = pool.Bind(Chat);
            var result = await Start(binding, "secret");
            Assert.DoesNotContain(Secret, result.ToString());
            Assert.DoesNotContain(Secret, (await Status(binding)).ToString());
            var selected = Assert.Single(fixture.Launches);
            Assert.Equal(variable, Assert.Single(selected.EnvironmentVariables!));
            Assert.Equal("separate argument", Assert.Single(selected.Arguments!));
            var request = await Run(binding, new { action = "message", runner = First, message = "credential" });
            Assert.Equal("pending cancelled", request.Text("output"));
            Assert.Equal("cancelled", Assert.Single(fixture.Decisions));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("wrong")]
    [InlineData("{}")]
    [InlineData("""{"action":"bogus"}""")]
    [InlineData("""{"action":"list","runner":"helper"}""")]
    [InlineData("""{"action":"close","runner":"other"}""")]
    [InlineData("""{"action":"cancel","runner":"helper"}""")]
    [InlineData("""{"action":"status","runner":"helper","message":"auto"}""")]
    [InlineData("""{"action":"start","runner":"helper","action":"respond"}""")]
    [InlineData("""{"action":"start","runner":"helper","runner":"second"}""")]
    [InlineData("""{"action":"start","runner":"helper","permission_id":"ok"}""")]
    [InlineData("""{"action":"start","runner":"helper","command":"sh"}""")]
    [InlineData("""{"action":"start","runner":"helper","cwd":"/tmp"}""")]
    [InlineData("""{"action":"start","runner":"helper","args":["-c"]}""")]
    [InlineData("""{"action":"start","runner":"helper","trusted":true}""")]
    [InlineData("""{"action":"start","runner":"helper","environmentVariables":["KEY"]}""")]
    [InlineData("""{"action":"start","runner":"helper","max_runtime":null}""")]
    [InlineData("""{"action":"start","runner":"helper","max_runtime":301}""")]
    [InlineData("""{"action":"start","runner":"helper","max_runtime":0}""")]
    [InlineData("""{"action":"start","runner":"helper","max_runtime":1e9999}""")]
    [InlineData("""{"action":"start","runner":"helper","message":"\ud800"}""")]
    [InlineData("""{"action":"start","runner":null}""")]
    [InlineData("""{"action":"start","runner":"HELPER"}""")]
    [InlineData("""{"action":"start"}""")]
    [InlineData("""{"action":"message","runner":"helper","message":"   "}""")]
    [InlineData("""{"action":"message","runner":"helper","message":null}""")]
    [InlineData("""{"action":"respond","runner":"helper","message":"accept"}""")]
    public async Task InvalidInputFailsClosedBeforeLaunch(string args)
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var binding = pool.Bind(Chat);
        await Reject(binding, args);
        Assert.Empty(fixture.Launches);
    }

    [Fact]
    public async Task WrongToolOrOversizePromptsAreRejected()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var binding = pool.Bind(Chat);
        await Reject(binding, new { action = "start", runner = First, message = new string('a', 32769) });
        var call = Call(new { action = "start", runner = First }) with { Name = "other" };
        Assert.True(binding.Review!(call).Blocked);
        Assert.True((await binding.Execute(call, fixture.Token)).IsError);
        Assert.Empty(fixture.Launches);
    }
}