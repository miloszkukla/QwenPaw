using System.Text.Json;
using QwenPaw.Core;
using Xunit;
using static QwenPaw.ModelChecks.Tests.ProbeFixture;

namespace QwenPaw.ModelChecks.Tests;

public sealed class AnswerTests
{
    private static ProbeFixture WithReply(ModelProbe target, params TurnEvent[] events) => new()
    {
        Reply = (probe, _, _) => Task.FromResult(probe == target ? events : Success(probe))
    };

    [Theory]
    [InlineData("red", true)]
    [InlineData(" RED.\n", true)]
    [InlineData("红", true)]
    [InlineData("红色。", true)]
    [InlineData("紅色", true)]
    [InlineData("scarlet", true)]
    [InlineData("crimson", true)]
    [InlineData("vermilion", true)]
    [InlineData("maroon", true)]
    [InlineData("blue", false)]
    [InlineData("", false)]
    [InlineData("not red", false)]
    [InlineData("red or green", false)]
    [InlineData("credit", false)]
    [InlineData("I cannot see images", false)]
    public async Task ImageCheckRecognizesOnlyUnambiguousColorAnswers(string response, bool valid)
    {
        var fixture = WithReply(ModelProbe.Image,
            new(TurnEventKind.Reasoning, "red"), new(TurnEventKind.Status, "red"), Answer(response));
        var report = await fixture.Check(ModelProbe.Image);
        Assert.Equal(valid ? CapabilityStatus.Supported : CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Image));
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Null(report.Results[1].Usage);
    }

    [Theory]
    [InlineData(StructuredAnswer, true)]
    [InlineData(" { \"code\" : \"PAW_42\", \"count\" : 2 }\n", true)]
    [InlineData("""{"code":"PAW_42","count":"2"}""", false)]
    [InlineData("""{"code":"PAW_42","count":2.0}""", false)]
    [InlineData("""{"code":"PAW_42","count":3}""", false)]
    [InlineData("""{"code":"PAW_42","count":1,"count":2}""", false)]
    [InlineData("""{"code":"PAW_42","count":2,"extra":null}""", false)]
    [InlineData("""{"code":"PAW_42","count":2,}""", false)]
    [InlineData("""{"code":{"value":"PAW_42"},"count":2}""", false)]
    [InlineData("""{"code":"wrong","count":2}""", false)]
    [InlineData("""{"code":"PAW_42"}""", false)]
    [InlineData("{}", false)]
    [InlineData("[]", false)]
    [InlineData("null", false)]
    [InlineData("[1]", false)]
    [InlineData("Here is JSON\n" + StructuredAnswer, false)]
    [InlineData("~~~json\n" + StructuredAnswer + "\n~~~", false)]
    public async Task StructuredCheckValidatesExactSchemaValuesAndCompleteFraming(string response, bool valid)
    {
        var report = await WithReply(ModelProbe.Structured, Answer(response)).Check(ModelProbe.Structured);
        Assert.Equal(valid ? CapabilityStatus.Supported : CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Structured));
    }

    [Fact]
    public async Task FragmentedTextIsJoinedOnceAndFinalMessageIsAuthoritative()
    {
        var first = new TurnEvent(TurnEventKind.Text, StructuredAnswer[..9]);
        var last = new TurnEvent(TurnEventKind.Text, StructuredAnswer[9..]);
        foreach (var value in new[] { new[] { first, last }, [first, last, Answer(StructuredAnswer)] })
        {
            var report = await WithReply(ModelProbe.Structured, value).Check(ModelProbe.Structured);
            Assert.Equal(CapabilityStatus.Supported, report.StatusOf(ModelProbe.Structured));
            Assert.Equal(10, report.Results[1].FirstOutputMilliseconds);
        }
        var invalidated = await WithReply(ModelProbe.Structured, first, last, Answer("invalid")).Check(ModelProbe.Structured);
        Assert.Equal(CapabilityStatus.Unknown, invalidated.StatusOf(ModelProbe.Structured));
    }

    [Fact]
    public async Task EmptyPartialOrNonAssistantOutputsCannotEstablishAvailability()
    {
        TurnEvent[][] samples =
        [
            [], [Count()], [Answer("")], [Answer("   ")],
            [new(TurnEventKind.Status, "OK"), new(TurnEventKind.Reasoning, "OK")],
            [new(TurnEventKind.Message, Message: new(Role.User, "OK"))],
            [new(TurnEventKind.Message, Message: new(Role.System, "OK"))],
            [new(TurnEventKind.Message, Message: new(Role.Tool, "OK"))],
            [new(TurnEventKind.Text, "OK"), new(TurnEventKind.Message, Message: new(Role.Assistant, "OK", IsPartial: true))],
            [new(TurnEventKind.Message, Message: new(Role.Assistant, "OK", IsError: true))],
            [Answer("OK"), Answer("extra")], [Answer("OK", [ExpectedCall])]
        ];
        foreach (var sample in samples)
        {
            var fixture = WithReply(ModelProbe.Text, sample);
            var report = await fixture.Check();
            Assert.Equal(AvailabilityStatus.Unverified, report.Availability.Status);
            Assert.Single(fixture.Requests);
            Assert.All(report.Results, result => Assert.Equal(CapabilityStatus.Unknown, result.Status));
        }
    }

    [Fact]
    public async Task OnlyOneExactToolNameAndArgumentObjectCanSatisfyTheCheck()
    {
        ToolCall[][] samples =
        [
            [], [ExpectedCall, ExpectedCall], [ExpectedCall with { Id = "" }], [ExpectedCall with { Id = " " }],
            [ExpectedCall with { Name = "write_file" }], [ExpectedCall with { Name = "QWENPAW_PROBE" }],
            [ExpectedCall with { Arguments = "[]" }], [ExpectedCall with { Arguments = "{}" }],
            [ExpectedCall with { Arguments = """{"code":"PAW_42","code":"PAW_42"}""" }],
            [ExpectedCall with { Arguments = """{"code":"PAW_42","extra":false}""" }],
            [ExpectedCall with { Arguments = """{"code":"paw_42"}""" }],
            [ExpectedCall with { Arguments = """{"code":["PAW_42"]}""" }],
            [ExpectedCall with { Arguments = """{"code":42}""" }],
            [ExpectedCall with { Arguments = Sensitive + new string('x', 2000) }]
        ];
        foreach (var calls in samples)
        {
            var report = await WithReply(ModelProbe.Tools, Answer(ExpectedCall.Arguments, calls)).Check(ModelProbe.Tools);
            Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Tools));
            Assert.DoesNotContain(Sensitive, JsonSerializer.Serialize(report));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallbackFirstTransportsReceiveOnlyAnInMemoryTestReceipt(bool valid)
    {
        ChatMessage? receipt = null;
        var fixture = new ProbeFixture
        {
            Reply = async (probe, execute, token) =>
            {
                if (probe != ModelProbe.Tools) return Success(probe);
                var call = valid ? ExpectedCall : ExpectedCall with { Name = "delete_files", Arguments = Sensitive };
                receipt = await execute(call, token);
                return [Count(), new(TurnEventKind.Message, Message: receipt)];
            }
        };
        var report = await fixture.Check(ModelProbe.Tools);
        Assert.Equal(valid ? CapabilityStatus.Supported : CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Tools));
        Assert.NotNull(receipt);
        Assert.Equal(!valid, receipt.IsError);
        Assert.Equal(Role.Tool, receipt.Role);
        Assert.Equal(ExpectedCall.Id, receipt.ToolCallId);
        Assert.Equal(ExpectedCall.Name, receipt.ToolName);
        Assert.Equal(valid ? """{"received":true,"code":"PAW_42"}""" : """{"received":false}""", receipt.Text);
        Assert.DoesNotContain(Sensitive, JsonSerializer.Serialize(report));
    }

    [Fact]
    public async Task MultipleCallbacksOrConflictingRequestsCannotPassByCallingOnceCorrectly()
    {
        foreach (bool secondCall in new[] { true, false })
        {
            var fixture = new ProbeFixture
            {
                Reply = async (kind, execute, token) =>
                {
                    if (kind != ModelProbe.Tools) return Success(kind);
                    await execute(ExpectedCall, token);
                    if (secondCall) await execute(ExpectedCall, token);
                    return [Answer("", [secondCall ? ExpectedCall : ExpectedCall with { Id = "different" }])];
                }
            };
            var report = await fixture.Check(ModelProbe.Tools);
            Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Tools));
        }
    }

    [Fact]
    public async Task UnexpectedCallbackOnTextProbeCannotDispatchOrMakeTextAvailable()
    {
        ChatMessage? receipt = null;
        var fixture = new ProbeFixture
        {
            Reply = async (_, execute, token) =>
            {
                receipt = await execute(ExpectedCall, token);
                return [Answer("OK")];
            }
        };
        var report = await fixture.Check();
        Assert.True(receipt!.IsError);
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Text));
        Assert.Single(fixture.Requests);
    }
}