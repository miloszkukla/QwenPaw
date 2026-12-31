using System.Net;
using System.Net.Http.Headers;
using QwenPaw.Core;
using static QwenPaw.Providers.Tests.ProtocolFixture;

namespace QwenPaw.Providers.Tests;

public sealed class LoopTests
{
    private static readonly ProviderProfile Fallback = Qwen with
    {
        Id = "fallback", Name = "Alternate", Model = "other", BaseUrl = "https://alternative.test/v1"
    };

    [Fact]
    public async Task ScrollRefreshesBeforeEveryModelStepAndRetriesWithReducedHistory()
    {
        var handler = new ScriptedHandler(
            Json("""{"error":{"code":"context_length_exceeded","message":"secret"}}""", 400),
            RequestFile(), Answer());
        using var client = new HttpClient(handler);
        var persisted = new List<ChatMessage> { new(Role.User, "Read notes.") };
        var refreshes = new List<bool>();
        Task<IReadOnlyList<ChatMessage>> Refresh(bool recover, CancellationToken token)
        {
            refreshes.Add(recover);
            if (refreshes.Count == 1)
                return Task.FromResult<IReadOnlyList<ChatMessage>>([new(Role.System, "Oversized context"), .. persisted]);
            return Task.FromResult<IReadOnlyList<ChatMessage>>(persisted);
        }

        var request = new TurnRequest(Qwen, [new(Role.User, "stale")], [Read], RefreshContext: Refresh);
        var events = new List<TurnEvent>();
        await foreach (var item in new AgentLoop(client).RunAsync(request, Result))
        {
            if (item.Message is { } message)
                persisted.Add(message);
            events.Add(item);
        }

        Assert.Equal([false, true, false], refreshes);
        Assert.Contains("shorter context", Assert.Single(events, e => e.Kind == TurnEventKind.Status).Text);
        var first = handler.Requests[0].Body.GetProperty("messages");
        var second = handler.Requests[1].Body.GetProperty("messages");
        var third = handler.Requests[2].Body.GetProperty("messages");
        Assert.Equal("Oversized context", first[0].GetProperty("content").GetString());
        Assert.Equal(1, second.GetArrayLength());
        Assert.Equal("Read notes.", second[0].GetProperty("content").GetString());
        Assert.Equal(3, third.GetArrayLength());
        Assert.Equal("File result.", third[2].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task OverflowRecoveryRunsAtMostOnceAndOnlySendsSmallerRequests(bool shrink, int calls)
    {
        var handler = new ScriptedHandler((_, _) =>
            Task.FromResult(Json("""{"error":{"message":"prompt is too long"}}""", 400)));
        using var client = new HttpClient(handler);
        var refreshes = new List<bool>();
        Task<IReadOnlyList<ChatMessage>> Refresh(bool recover, CancellationToken token)
        {
            refreshes.Add(recover);
            return Task.FromResult<IReadOnlyList<ChatMessage>>([new(Role.User, recover && shrink ? "short" : "very long")]);
        }
        var error = await Assert.ThrowsAsync<ProviderException>(() =>
            Collect(new(client), Turn() with { RefreshContext = Refresh }));
        Assert.Equal([false, true], refreshes);
        Assert.Equal(calls, handler.Requests.Count);
        Assert.Contains("context window", error.Message);
    }

    [Fact]
    public async Task InlineOverflowErrorAlsoTriggersScroll()
    {
        var handler = new ScriptedHandler(
            Sse("""{"type":"error","error":{"type":"invalid_request_error","message":"Maximum context length exceeded"}}"""),
            Answer());
        using var client = new HttpClient(handler);
        var request = Turn() with
        {
            RefreshContext = (recover, _) => Task.FromResult<IReadOnlyList<ChatMessage>>(
                [new(Role.User, recover ? "short" : "long history")])
        };
        var events = await Collect(new(client), request);
        Assert.Equal("All done.", events[^1].Message!.Text);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task FallbackSelectsAnIndependentHttpClientForEachProvider()
    {
        var primary = new ScriptedHandler((_, _) =>
        {
            var response = Json("{}", 429);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(response);
        });
        var backup = new ScriptedHandler(Answer());
        using var first = new HttpClient(primary);
        using var second = new HttpClient(backup);
        var model = new AgentLoop(first, profile => profile == Fallback ? second : first);
        await Collect(model, Turn() with { Fallback = Fallback });
        Assert.Equal(3, primary.Requests.Count);
        Assert.All(primary.Requests, r => Assert.Equal(new Uri(Qwen.BaseUrl).Host, r.Uri.Host));
        Assert.Equal(new Uri(Fallback.BaseUrl).Host, Assert.Single(backup.Requests).Uri.Host);
    }

    [Fact]
    public async Task FallbackRefreshesTheNativeWindowAfterAnnouncingItsModel()
    {
        var handler = new ScriptedHandler((index, _) =>
        {
            if (index >= 3) return Task.FromResult(Answer());
            var failure = Json("{}", 429);
            failure.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(failure);
        });
        using var client = new HttpClient(handler);
        var model = Qwen;
        var request = Turn() with
        {
            Fallback = Fallback,
            RefreshContext = (_, _) => Task.FromResult<IReadOnlyList<ChatMessage>>(
                [new(Role.User, model == Qwen ? "specialized window" : "native window")])
        };
        await foreach (var item in new AgentLoop(client).RunAsync(request, Result))
            if (item.ActiveProvider != null) model = item.ActiveProvider;
        Assert.All(handler.Requests.Take(3), r => Assert.Contains("specialized window", r.Body.GetRawText()));
        var last = handler.Requests[3].Body.GetRawText();
        Assert.Contains("native window", last);
        Assert.DoesNotContain("specialized window", last);
    }

    [Fact]
    public async Task RetriesAreBoundedAndFallbackUsageFollowsActualModel()
    {
        var handler = new ScriptedHandler((index, _) =>
        {
            if (index >= 3)
                return Task.FromResult(Answer());
            var failed = Json("""{"error":{"message":"rate limited"}}""", 429);
            failed.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(failed);
        });
        using var client = new HttpClient(handler);
        var events = await Collect(new(client), Turn() with { Fallback = Fallback });
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal("alternative.test", handler.Requests[3].Uri.Host);
        Assert.Equal("other", handler.Requests[3].Body.GetProperty("model").GetString());
        Assert.Equal(3, events.Count(e => e.Kind == TurnEventKind.Status));
        Assert.Equal(Fallback, Assert.Single(events, e => e.Kind == TurnEventKind.Status && e.ActiveProvider != null).ActiveProvider);
        Assert.Equal(Fallback, Assert.Single(events, e => e.Kind == TurnEventKind.Usage).ActiveProvider);
    }

    [Fact]
    public async Task NeverRetriesOrSwitchesProviderAfterVisibleDeltas()
    {
        var handler = new ScriptedHandler(Sse("""{"choices":[{"delta":{"content":"partial"}}]}"""));
        using var client = new HttpClient(handler);
        var events = new List<TurnEvent>();
        var error = await Assert.ThrowsAsync<ProviderException>(async () =>
        {
            await foreach (var item in new AgentLoop(client).RunAsync(Turn() with { Fallback = Fallback }, Result))
                events.Add(item);
        });
        Assert.Contains("before completion", error.Message);
        Assert.Equal("partial", Assert.Single(events).Text);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task NoFallbackOnAuthenticationOrUntrustedBody()
    {
        var handler = new ScriptedHandler(Json("""{"error":{"message":"model not found. Bearer fake-secret"}}""", 403));
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<ProviderException>(() => Collect(new(client), Turn() with { Fallback = Fallback }));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.DoesNotContain("fake-secret", error.ToString());
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("""{"choices":[{"delta":{"tool_calls":[{"id":"a","function":{"name":"read_file","arguments":"{"}}]},"finish_reason":"tool_calls"}]}""")]
    [InlineData("""{"choices":[{"delta":{"tool_calls":[{"id":"a","function":{"name":"read_file","arguments":"{\"x\":1,\"x\":2}"}}]},"finish_reason":"tool_calls"}]}""")]
    [InlineData("""{"choices":[{"delta":{"tool_calls":[{"id":"a","function":{"name":"read_file","arguments":"{}"}},{"id":"a","function":{"name":"read_file","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""")]
    [InlineData("""{"choices":[{"delta":{"tool_calls":[{"id":"a","function":{"name":"read_file","arguments":"{}"}}]},"finish_reason":"length"}]}""")]
    [InlineData("""{"choices":[{"delta":{"tool_calls":[{"id":"a","function":{"name":"read_file","arguments":"{}"}}]}}]}""")]
    public async Task CorruptOrUnfinishedToolBatchesNeverExecute(string frame)
    {
        var handler = new ScriptedHandler(Sse(frame));
        using var client = new HttpClient(handler);
        var invoked = false;
        await Assert.ThrowsAsync<ProviderException>(() => Collect(new(client), execute: (call, token) =>
        {
            invoked = true;
            return Result(call, token);
        }));
        Assert.False(invoked);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UnadvertisedToolHasAnExplicitErrorAndNeverReachesCallback()
    {
        var handler = new ScriptedHandler(RequestFile(), Answer());
        using var client = new HttpClient(handler);
        var events = await Collect(new(client), Turn() with { Tools = [] }, (_, _) => throw new InvalidOperationException());
        Assert.True(Assert.Single(events, e => e.Message?.Role == Role.Tool).Message!.IsError);
        Assert.False(handler.Requests[0].Body.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task StepBudgetStopsBeforeAnotherEffect()
    {
        var handler = new ScriptedHandler(RequestFile());
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<ProviderException>(() =>
            Collect(new(client), Turn() with { MaxSteps = 1 }, (_, _) => throw new InvalidOperationException()));
        Assert.Contains("step limit", error.Message);
    }

    [Fact]
    public async Task CancellationAtTheApprovalBoundarySuppressesToolExecution()
    {
        var handler = new ScriptedHandler(RequestFile());
        using var client = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource();
        var loop = new AgentLoop(client);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var item in loop.RunAsync(Turn(), (_, _) => throw new InvalidOperationException(), cancellation.Token))
                if (item.Message?.ToolCalls is { Length: > 0 })
                    cancellation.Cancel();
        });
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task CancellationDuringProviderRequestIsNotRetried()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new ScriptedHandler(async (_, token) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return Answer();
        });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Collect(new(client), Turn() with { Fallback = Fallback }, token: cancellation.Token));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RehydratingInterruptedToolCallsNeverExecutesThem()
    {
        var handler = new ScriptedHandler(Answer());
        using var client = new HttpClient(handler);
        var request = Turn() with
        {
            History = [
                new(Role.Assistant, "", [new("stale", Read.Name, "{}")]),
                new(Role.User, "Resume")
            ]
        };
        await Collect(new(client), request, (_, _) => throw new InvalidOperationException());
        var messages = handler.Requests[0].Body.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        Assert.Equal("stale", messages[1].GetProperty("tool_call_id").GetString());
        Assert.Contains("Interrupted", messages[1].GetProperty("content").GetString());
        Assert.Equal(2, request.History.Count);
    }

    [Theory]
    [InlineData(ProviderKind.OpenAI)]
    [InlineData(ProviderKind.Responses)]
    [InlineData(ProviderKind.Gemini)]
    public async Task TokenLimitKeepsFinalTextAndUsageWithoutCommittingOrExecuting(ProviderKind kind)
    {
        var response = kind switch
        {
            ProviderKind.OpenAI => Sse(
                """{"choices":[{"delta":{"content":"partial","tool_calls":[{"id":"one","function":{"name":"read_file","arguments":"{}"}}]},"finish_reason":"length"}]}""",
                """{"choices":[],"usage":{"prompt_tokens":50,"completion_tokens":12}}""", "[DONE]"),
            ProviderKind.Gemini => Sse(
                """{"candidates":[{"content":{"parts":[{"text":"partial"}]},"finishReason":"MAX_TOKENS"}],"usageMetadata":{"promptTokenCount":50,"totalTokenCount":62}}"""),
            _ => Sse(
                """{"type":"response.incomplete","response":{"status":"incomplete","output":[{"type":"message","content":[{"type":"output_text","text":"partial"}]}],"usage":{"input_tokens":50,"output_tokens":12}}}""")
        };
        var handler = new ScriptedHandler(response);
        using var client = new HttpClient(handler);
        var events = new List<TurnEvent>();
        var request = Turn(Qwen with { Kind = kind }) with { Fallback = Fallback };
        await Assert.ThrowsAsync<ProviderException>(async () =>
        {
            await foreach (var e in new AgentLoop(client).RunAsync(request, (_, _) => throw new InvalidOperationException()))
                events.Add(e);
        });
        Assert.Equal("partial", Assert.Single(events, e => e.Kind == TurnEventKind.Text).Text);
        Assert.Equal(new TokenUsage(50, 12), Assert.Single(events, e => e.Kind == TurnEventKind.Usage).Usage);
        Assert.DoesNotContain(events, e => e.Kind == TurnEventKind.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void CpuPrefillBudgetAppliesOnlyToTheManagedLocalSession()
    {
        using var session = new LoopbackCredential(45678, "test-secret");
        var local = Qwen with { BaseUrl = "http://127.0.0.1:45678/v1", KeyVariable = session.Name };
        var endpoint = Endpoint.For(local);
        Assert.Equal(Timeout.InfiniteTimeSpan, LoopbackCredential.Resolve(endpoint).Timeout);
        Assert.Equal(TimeSpan.FromMinutes(5), endpoint.HeaderTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), Endpoint.For(local with { KeyVariable = null }).HeaderTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), Endpoint.For(Qwen).HeaderTimeout);
        Assert.Throws<ProviderException>(() => LoopbackCredential.Resolve(Endpoint.For(local with { BaseUrl = Qwen.BaseUrl })));
    }
}
