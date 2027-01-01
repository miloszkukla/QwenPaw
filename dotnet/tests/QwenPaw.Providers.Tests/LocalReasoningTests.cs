using System.Text.Json;
using QwenPaw.Core;
using static QwenPaw.Providers.Tests.ProtocolFixture;

namespace QwenPaw.Providers.Tests;

public sealed class LocalReasoningTests
{
    private const string Answer = "The label is bilingual.";
    private const string Echo = Answer + "\n</think>\n\n" + Answer;

    [Fact]
    public void BudgetAppliesOnlyToTheBoundLiveSession()
    {
        using var session = new LoopbackCredential(45678, "fixture", budgetedReasoning: true);
        using var plain = new LoopbackCredential(45679, "fixture");
        var local = Qwen with { BaseUrl = "http://127.0.0.1:45678/v1", KeyVariable = session.Name };
        var endpoint = Endpoint.For(local);
        Assert.True(LoopbackCredential.HasReasoningBudget(endpoint));
        Assert.False(LoopbackCredential.HasReasoningBudget(Endpoint.For(local with { BaseUrl = Qwen.BaseUrl })));
        Assert.False(LoopbackCredential.HasReasoningBudget(Endpoint.For(local with { Kind = ProviderKind.Responses })));
        Assert.False(LoopbackCredential.HasReasoningBudget(Endpoint.For(local with { KeyVariable = null })));
        Assert.False(LoopbackCredential.HasReasoningBudget(Endpoint.For(local with
        {
            BaseUrl = "http://127.0.0.1:45679/v1", KeyVariable = plain.Name
        })));
        session.Dispose();
        Assert.False(LoopbackCredential.HasReasoningBudget(endpoint));
    }

    [Theory]
    [InlineData(Answer, "\n")]
    [InlineData("東京", "\r\n")]
    [InlineData("a", "\r\n")]
    public async Task EverySseBoundaryProducesOneAnswer(string answer, string newline)
    {
        var reply = $"{answer}{newline}</think>{newline}{newline}{answer}";
        for (var split = 0; split <= reply.Length; split++)
            await Verify(Sse(Thought, Chunk(reply[..split]), Chunk(reply[split..]), "[DONE]"), answer, prefix: answer + newline + "</think>" + newline + newline);
        await Verify(Fragmented(reply), answer, prefix: answer + newline + "</think>" + newline + newline);
    }

    [Theory]
    [InlineData("3 51", "\n")]
    [InlineData("東京", "\r\n")]
    public async Task IdenticalSecondBoundaryKeepsTheEntireOriginalReply(string line, string newline)
    {
        var prefix = $"{line}{newline}</think>{newline}{newline}";
        var wire = prefix + prefix + Answer;
        for (var split = 0; split <= wire.Length; split++)
            await Verify(Sse(Thought, Chunk(wire[..split]), Chunk(wire[split..]), "[DONE]"), Answer, prefix: prefix + prefix);
        await Verify(Fragmented(wire), Answer, prefix: prefix + prefix);
        var json = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { reasoning_content = "separate", content = wire } } }
        });
        var saved = (await Verify(Json(json), Answer, prefix: prefix + prefix)).BuildMessage();
        var restored = JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(saved))!;
        Assert.Equal(wire, restored.LocalAnswerPrefix + restored.Text);
        await Verify(Fragmented(wire), wire, budgeted: false);
        await Verify(Sse(Chunk(wire), "[DONE]"), wire, reasoning: null);
    }

    [Theory]
    [InlineData("3 52\n</think>\n\nanswer")]
    [InlineData("3 51\r\n</think>\r\n\r\nanswer")]
    [InlineData("3 51\n</think>\n\n answer")]
    [InlineData("3 51\n</think>\n\n")]
    [InlineData("3 51\n</thi")]
    [InlineData("3 51")]
    public async Task AnUnconfirmedSecondBoundaryRemainsPartOfTheAnswer(string answer)
    {
        const string prefix = "3 51\n</think>\n\n";
        await Verify(Fragmented(prefix + answer), answer, prefix: prefix);
        await Verify(Sse(Thought, Chunk(prefix + answer), "[DONE]"), answer, prefix: prefix);
    }

    [Fact]
    public async Task OnlyOneExactRepeatIsRecognizedEvenAcrossContentBlocks()
    {
        const string prefix = "same\n</think>\n\n";
        var packet = JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { content = new[]
            {
                new { text = prefix + "sa" }, new { text = "me\n</think>\n\n" }, new { text = prefix + Answer }
            } } } }
        });
        await Verify(Sse(Thought, packet, "[DONE]"), prefix + Answer, prefix: prefix + prefix);
        await Verify(Fragmented(prefix + prefix + prefix + Answer), prefix + Answer, prefix: prefix + prefix);
    }

    [Fact]
    public async Task ToolCallsNeitherConfirmNorConsumeAPartialRepeat()
    {
        const string prefix = "3 51\n</think>\n\n";
        const string tool = """
            {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"read","function":{"name":"catalog","arguments":"{}"}}]}}]}
            """;
        var pending = Sse(Thought, Chunk(prefix + "3"), tool, Chunk(" 51"), "[DONE]");
        var response = await Verify(pending, "3 51", prefix: prefix);
        Assert.Equal("catalog", Assert.Single(response.BuildMessage().ToolCalls!).Name);
        var confirmed = Sse(Thought, Chunk(prefix + prefix), tool, Chunk(Answer), "[DONE]");
        response = await Verify(confirmed, Answer, prefix: prefix + prefix);
        Assert.Equal("read", Assert.Single(response.BuildMessage().ToolCalls!).Id);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task AmbiguousLiteralIsRecoverableByteForByte(string newline)
    {
        var prefix = $"alpha{newline}</think>{newline}{newline}";
        var answer = "omega";
        var wire = prefix + answer;
        for (int i = 0; i <= wire.Length; i++)
        {
            var response = await Verify(Sse(Thought, Chunk(wire[..i]), Chunk(wire[i..]), "[DONE]"), answer, prefix: prefix);
            var saved = response.BuildMessage();
            Assert.Equal(wire, saved.LocalAnswerPrefix + saved.Text);
        }
        var whole = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { reasoning_content = "separate", content = wire } } }
        });
        var completed = (await Verify(Json(whole), answer, prefix: prefix)).BuildMessage();
        var restored = JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(completed))!;
        Assert.Equal(wire, restored.LocalAnswerPrefix + restored.Text);
        Assert.Equal("separate", restored.Reasoning);
        Assert.Null(restored.ToolCalls);
    }

    [Fact]
    public async Task OnlyTheAnswerIsStreamedAfterTheBoundary()
    {
        using var client = new HttpClient(new ScriptedHandler(Fragmented(Echo)));
        var response = new ModelResponse(ProviderKind.OpenAI, true);
        await using var reader = response.StreamAsync(client, Endpoint.For(Qwen), "{}", default).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(TurnEventKind.Reasoning, reader.Current.Kind);
        foreach (var character in Answer)
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal(TurnEventKind.Text, reader.Current.Kind);
            Assert.Equal(character.ToString(), reader.Current.Text);
        }
        Assert.False(await reader.MoveNextAsync());
        Assert.Equal(Answer, response.BuildMessage().Text);
    }

    [Fact]
    public async Task WholeResponseKeepsUsageAndRealToolCalls()
    {
        var message = new
        {
            reasoning_content = "separate", content = Echo,
            tool_calls = new[] { new { id = "tool-1", function = new { name = "read_file", arguments = "{}" } } }
        };
        var json = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message, finish_reason = "tool_calls" } },
            usage = new { prompt_tokens = 13, completion_tokens = 7 }
        });
        var response = await Verify(Json(json), Answer, prefix: Answer + "\n</think>\n\n");
        var call = Assert.Single(response.BuildMessage().ToolCalls!);
        Assert.Equal("tool-1", call.Id);
        Assert.Equal(new TokenUsage(13, 7), response.Usage);
    }

    [Fact]
    public async Task UnmanagedProvidersAndUnbudgetedSessionsKeepAllText()
    {
        await Verify(Fragmented(Echo), Echo, budgeted: false);
        await Verify(Sse(Chunk(Echo), "[DONE]"), Echo, reasoning: null);
        var profile = Qwen with { Id = "qwenpaw-local", BaseUrl = "http://127.0.0.1:45678/v1" };
        using var client = new HttpClient(new ScriptedHandler(Fragmented(Echo)));
        var events = await Collect(new AgentLoop(client), Turn(profile));
        Assert.Equal(Echo, Assert.Single(events, e => e.Message != null).Message!.Text);
    }

    [Theory]
    [InlineData("one", "two")]
    [InlineData("one", "on")]
    [InlineData("one", "one more")]
    [InlineData("one", "one\n\nnext")]
    [InlineData("Based on the saved state, the label needs **2** languages.", "2")]
    public async Task BudgetedModelCanFinishItsThoughtBeforeADifferentAnswer(string prefix, string answer)
    {
        var reply = prefix + "\n</think>\n\n" + answer;
        await Verify(Fragmented(reply), answer, prefix: prefix + "\n</think>\n\n");
        await Verify(Sse(Thought, Chunk(reply), "[DONE]"), answer, prefix: prefix + "\n</think>\n\n");
    }

    [Theory]
    [InlineData("one\n</think>")]
    [InlineData("one\n</think>\n")]
    [InlineData("one\n</think>\n\n")]
    [InlineData("one\nTwo lines\n</think>\n\none")]
    [InlineData("</think>")]
    [InlineData("\n</think>\n\n")]
    [InlineData("x </think> x")]
    [InlineData("~~~\n</think>\n\n~~~")]
    [InlineData("```\n</think>\n\n```")]
    [InlineData("  ```\n</think>\n\n  ```")]
    [InlineData("<think>\n</think>\n\n<think>")]
    [InlineData("a\r\n</think>\r\n\r\n ")]
    [InlineData("a\r\n</think>\r\n\r")]
    [InlineData("x\r")]
    [InlineData("<tool_call>read_file</tool_call>")]
    [InlineData("\r\n")]
    public async Task DifferentPartialOrLiteralContentIsLossless(string reply)
    {
        var response = await Verify(Fragmented(reply), reply);
        Assert.Null(response.BuildMessage().ToolCalls);
        await Verify(Sse(Thought, Chunk(reply), "[DONE]"), reply);
    }

    [Theory]
    [InlineData(256, true)]
    [InlineData(257, false)]
    public async Task DetectionHasABoundedFirstLine(int length, bool matches)
    {
        var answer = new string('x', length);
        var reply = answer + "\n</think>\n\n" + answer;
        await Verify(Fragmented(reply), matches ? answer : reply, prefix: matches ? answer + "\n</think>\n\n" : null);
    }

    [Theory]
    [InlineData(256, true)]
    [InlineData(257, false)]
    public async Task ARepeatedLineCannotExtendTheLookaheadLimit(int length, bool matches)
    {
        var prefix = new string('x', length) + "\r\n</think>\r\n\r\n";
        var reply = prefix + prefix + Answer;
        await Verify(Fragmented(reply), matches ? Answer : reply, prefix: matches ? prefix + prefix : null);
        await Verify(Sse(Thought, Chunk(reply), "[DONE]"), matches ? Answer : reply, prefix: matches ? prefix + prefix : null);
    }

    [Fact]
    public async Task ContentArraysCanSpanTheEchoAndEndWithUsage()
    {
        var frames = Sse(Thought, Chunk(Answer), """
            {"choices":[{"delta":{"content":[{"text":"\n</th"},{"text":"ink>\n\nThe label is bilingual."}]},"finish_reason":"stop"}]}
            """, """{"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":9}}""");
        var response = await Verify(frames, Answer, prefix: Answer + "\n</think>\n\n");
        Assert.Equal(new TokenUsage(12, 9), response.Usage);
    }

    [Theory]
    [InlineData("")]
    [InlineData(Answer + "\n</think>\n\n")]
    public async Task ATransportCutStillFailsWithoutAnotherAttempt(string prefix)
    {
        var handler = new ScriptedHandler(Sse(Thought, Chunk(prefix + Answer), Chunk("\n</thi")));
        using var client = new HttpClient(handler);
        var response = new ModelResponse(ProviderKind.OpenAI, true);
        var events = new List<TurnEvent>();
        await Assert.ThrowsAsync<ProviderException>(async () =>
        {
            await foreach (var delta in response.StreamAsync(client, Endpoint.For(Qwen), "{}", default))
                events.Add(delta);
        });
        Assert.True(response.Started);
        Assert.DoesNotContain(events, e => e.Kind == TurnEventKind.Text);
        Assert.Single(handler.Requests);
    }

    private const string Thought = """{"choices":[{"delta":{"reasoning_content":"separate"}}]}""";

    private static string Chunk(string content) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } });

    private static HttpResponseMessage Fragmented(string text) =>
        Sse([Thought, .. text.Select(c => Chunk(c.ToString())), "[DONE]"]);

    private static async Task<ModelResponse> Verify(HttpResponseMessage wire, string answer,
        bool budgeted = true, string? reasoning = "separate", string? prefix = null)
    {
        using var client = new HttpClient(new ScriptedHandler(wire));
        var response = new ModelResponse(ProviderKind.OpenAI, budgeted);
        var events = new List<TurnEvent>();
        await foreach (var delta in response.StreamAsync(client, Endpoint.For(Qwen), "{}", default))
            events.Add(delta);
        Assert.Equal(answer, string.Concat(events.Where(e => e.Kind == TurnEventKind.Text).Select(e => e.Text)));
        Assert.Equal(reasoning ?? "", string.Concat(events.Where(e => e.Kind == TurnEventKind.Reasoning).Select(e => e.Text)));
        var saved = response.BuildMessage();
        Assert.Equal(answer, saved.Text);
        Assert.Equal(reasoning, saved.Reasoning);
        Assert.Equal(prefix, saved.LocalAnswerPrefix);
        return response;
    }
}
