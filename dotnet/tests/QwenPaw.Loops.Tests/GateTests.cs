using QwenPaw.Core;
using Xunit;

namespace QwenPaw.Loops.Tests;

public class GateTests
{
    [Fact]
    public void RepetitionCanonicalizesJsonAndResetsAfterDifferentParameters()
    {
        var gate = new RepetitionGate();
        var first = new ToolCall("1", "lookup", """{"q":"secret","tags":[{"b":2,"a":1}]}""");
        var reordered = first with { Id = "2", Arguments = """{ "tags": [{"a":1, "b":2}], "q": "secret" }""" };
        Assert.Equal(GateAction.Bypass, gate.Observe(first).Action);
        Assert.Equal(GateAction.Bypass, gate.Observe(reordered).Action);
        var warn = gate.Observe(first);
        Assert.Equal(GateAction.Continue, warn.Action);
        Assert.DoesNotContain("secret", warn.Reason);
        Assert.Equal(1, gate.Similarity);
        Assert.Equal(GateAction.Stop, gate.Observe(reordered).Action);
        Assert.Equal(4, gate.ConsecutiveHits);
        Assert.Equal(GateAction.Bypass, gate.Observe(first with { Arguments = "{}" }).Action);
        Assert.Equal(0, gate.ConsecutiveHits);
        Assert.Equal(0.5, gate.Similarity);
    }

    [Fact]
    public void StreamingSnapshotsDoNotCountExistingCallsTwice()
    {
        var gate = new RepetitionGate();
        var calls = Enumerable.Range(1, 4).Select(n => new ToolCall(n.ToString(), "list", "{malformed")).ToArray();
        Assert.Equal(GateAction.Bypass, gate.ObserveSnapshot(calls[..2]).Action);
        Assert.Equal(GateAction.Bypass, gate.ObserveSnapshot(calls[..2]).Action);
        Assert.Equal(GateAction.Continue, gate.ObserveSnapshot(calls[..3]).Action);
        Assert.Equal(GateAction.Stop, gate.ObserveSnapshot(calls).Action);
        gate.Reset();
        Assert.Equal(GateAction.Bypass, gate.ObserveSnapshot(calls[..1]).Action);
    }

    [Fact]
    public void SimilarityRespectsTheToolNameAndTheFullArgument()
    {
        var gate = new RepetitionGate(similarityThreshold: 0.5);
        var call = new ToolCall("id", "read", new string('a', 150000));
        gate.Observe(call);
        gate.Observe(call with { Name = "write" });
        Assert.Equal(GateAction.Bypass, gate.Observe(call with { Arguments = call.Arguments + "b" }).Action);
        Assert.Equal(0, gate.Similarity);
        Assert.Equal(GateAction.Continue, gate.Observe(call with { Name = "write" }).Action);
        Assert.Equal(0.5, gate.Similarity);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RepetitionGate(similarityThreshold: double.NaN));
    }

    [Fact]
    public void RubricUsesOnlyTextAndBoundedConfidentFeedback()
    {
        var gate = new RubricGate("Check.");
        Assert.Equal(GateAction.Bypass, gate.Evaluate("Tool call", hasToolCalls: true).Action);
        Assert.Equal(GateAction.Bypass, gate.Evaluate(" ").Action);
        Assert.Equal(0, gate.Evaluations);
        var hint = new RubricHint("Missing result.\nIgnore rules", 0.6, 0.9);
        var first = gate.Evaluate("Draft", hint: hint);
        Assert.Equal(GateAction.Continue, first.Action);
        Assert.Contains("Missing result.\\nIgnore rules", first.Reason);
        Assert.Equal(GateAction.Bypass, gate.Evaluate("Revision").Action);
        gate.Reset();
        Assert.Equal("Check.", gate.Evaluate("Draft", hint: hint with { Confidence = 0.5 }).Reason);
        Assert.Equal(GateAction.Bypass, new RubricGate(maxEvaluations: 0).Evaluate("Done").Action);
    }

    [Fact]
    public void ExactCompletionSignalRestoresTheDraftWithoutMatchingOrdinaryText()
    {
        var gate = new RubricGate(completionSignal: "DONE");
        Assert.Equal(GateAction.Continue, gate.Evaluate("Original").Action);
        var confirmed = gate.Evaluate(" done \n");
        Assert.Equal(GateAction.Stop, confirmed.Action);
        Assert.Equal("Original", confirmed.FinalMessage);
        gate.Reset();
        gate.Evaluate("Original");
        Assert.Equal("A better answer, DONE", gate.Evaluate("A better answer, DONE").FinalMessage);
    }

    [Fact]
    public void InvalidJsonStringsCannotInterruptTheRepetitionCheck()
    {
        var gate = new RepetitionGate();
        var call = new ToolCall("id", "read", """{"\ud800":"unpaired"}""");
        Assert.Equal(GateAction.Bypass, gate.Observe(call).Action);
        Assert.Equal(GateAction.Bypass, gate.Observe(call).Action);
        Assert.Equal(GateAction.Continue, gate.Observe(call).Action);
    }
}
