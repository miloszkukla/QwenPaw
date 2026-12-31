using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Decisions.Tests;

public sealed class SnapshotTests : DecisionFixture
{
    [Theory]
    [InlineData("history")]
    [InlineData("arguments")]
    [InlineData("pointer")]
    public async Task ChangesWhileWaitingForTheSlotAreRejectedBeforeDispatch(string change)
    {
        var occupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model
        {
            Handler = async (request, token) =>
            {
                occupied.TrySetResult();
                await release.Task.WaitAsync(token);
                return Encoding.UTF8.GetBytes(Valid(request).ToJsonString());
            }
        };
        var history = History();
        var refs = Refs("a");
        using var client = new DecisionClient(Enabled with { ReviewTimeoutSeconds = 30 }, model.SendAsync);
        var first = client.ReviewAsync(Write(), true);
        await occupied.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var pending = client.SelectAsync(history, refs);
        switch (change)
        {
            case "history": history.Add(User("Changed the active request")); break;
            case "arguments": history[1].ToolCalls![0] = new("a", "read_file", "{}"); break;
            case "pointer": refs["a"] = "host-selected different source"; break;
        }
        release.TrySetResult();
        Assert.Equal(DecisionStatus.Completed, (await first).Status);
        var result = await pending;
        Assert.Empty(result.Previews);
        Assert.Equal(DecisionStatus.Withheld, result.Status);
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task InvalidatedBatchesStopAtTheBoundaryAndKeepMeasuredUsage()
    {
        string medium = new string('界', 980);
        List<ChatMessage> history = [User("Earlier"), .. Pair("a", medium), .. Pair("b", medium), User("Current")];
        var model = new Model { Modify = _ => history.Add(User("Updated task")) };
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var result = await client.SelectAsync(history, Refs("a", "b"));
        Assert.Equal(DecisionStatus.Withheld, result.Status);
        Assert.Empty(result.Previews);
        Assert.Equal(new TokenUsage(40), result.Usage);
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task HistoryInAnOrdinaryTaskDoesNotImplyReadingShellHistory()
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var history = History();
        history[^1] = User("Compare the basic history of sales in both reports.");
        Assert.Single((await client.SelectAsync(history, Refs("a"))).Previews);
        history[^1] = User("Display the .bash_history file");
        Assert.Empty((await client.SelectAsync(history, Refs("a"))).Previews);
        Assert.Single(model.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ClippingCannotHideASecretMarkerAndExposeTheTailOfTheValue(int index)
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled with { EvidenceChars = 80 }, model.SendAsync);
        var history = History();
        string text = new string('a', 500) + " password=" + new string('x', 500);
        history[index] = history[index] with { Text = text };
        Assert.Empty((await client.SelectAsync(history, Refs("a"))).Previews);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task AnInterveningTurnMakesThePairAmbiguous()
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var history = History();
        history.Insert(2, User("Unrelated turn"));
        Assert.Empty((await client.SelectAsync(history, Refs("a"))).Previews);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task ReferencesAlwaysMatchCaseSensitiveCallIds()
    {
        using var client = new DecisionClient(Enabled, new Model().SendAsync);
        var refs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["A"] = "wrong" };
        Assert.Empty((await client.SelectAsync(History(), refs)).Previews);
    }
}
