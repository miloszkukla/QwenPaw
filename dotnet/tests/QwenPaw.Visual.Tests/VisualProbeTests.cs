using System.Runtime.CompilerServices;
using QwenPaw.Core;

namespace QwenPaw.Visual.Tests;

public sealed partial class VisualTests
{
    [Fact]
    public async Task TextOnlyProviderSkipsTheVisualChallenge()
    {
        var service = new VisualCompactService();
        var profile = Provider with { Id = "qwenpaw-local" };
        bool asked = false;
        Assert.False(await service.ProbeAsync(profile, (_, _) =>
        {
            asked = true;
            return Task.FromResult("");
        }, Token));
        Assert.False(asked);
        Assert.False(service.SupportsImages(profile));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static ProviderProfile Provider => new("local", "Test provider", ProviderKind.OpenAI, "https://local.invalid", "synthetic");
    private static Task<string> ReadImage(ChatMessage prompt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(PngFixture.ReadChallenge(prompt));
    }

    private static async Task<VisualCompactService> VerifiedAsync()
    {
        var service = new VisualCompactService();
        Assert.True(await service.ProbeAsync(Provider, ReadImage, Token));
        return service;
    }

    [Fact]
    public async Task IsolatedProbeUsesImagePixelsAndExactProviderIdentity()
    {
        var service = new VisualCompactService();
        Assert.False(service.SupportsImages(Provider));
        ChatMessage? input = null;
        bool passed = await service.ProbeAsync(Provider, (prompt, token) =>
        {
            input = prompt;
            return ReadImage(prompt, token);
        }, Token);
        Assert.True(passed);
        Assert.NotNull(input);
        Assert.Equal(Role.User, input.Role);
        Assert.Null(input.ToolCalls);
        Assert.True(service.SupportsImages(Provider));
        Assert.False(service.SupportsImages(Provider with { Id = "other" }));
        Assert.False(service.SupportsImages(Provider with { BaseUrl = "https://other.invalid" }));
        Assert.False(service.SupportsImages(Provider with { Kind = ProviderKind.Gemini }));
        Assert.False(service.SupportsImages(Provider with { Model = "other" }));
        Assert.False(service.SupportsImages(Provider with { KeyVariable = "OTHER_KEY" }));
        service.Invalidate(Provider);
        Assert.False(service.SupportsImages(Provider));
    }

    [Theory]
    [InlineData("")]
    [InlineData("I can read images")]
    [InlineData("green square")]
    [InlineData("000000")]
    public async Task IncorrectAnswersClearPreviousSupport(string answer)
    {
        var service = await VerifiedAsync();
        Assert.False(await service.ProbeAsync(Provider, (_, _) => Task.FromResult(answer), Token));
        Assert.False(service.SupportsImages(Provider));
    }

    [Fact]
    public async Task InvalidatedInFlightProbeCannotRestorePermission()
    {
        var service = new VisualCompactService();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = service.ProbeAsync(Provider, async (prompt, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return PngFixture.ReadChallenge(prompt);
        }, Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        service.Invalidate(Provider);
        release.SetResult();
        Assert.False(await pending);
        Assert.False(service.SupportsImages(Provider));
    }

    [Fact]
    public async Task FailedAndCancelledProbesNeverEnableCompression()
    {
        var service = new VisualCompactService();
        Assert.False(await service.ProbeAsync(Provider, (_, _) => throw new IOException("Synthetic failure"), Token));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var pending = service.ProbeAsync(Provider, async (_, token) =>
        {
            await cancel.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
            return "";
        }, cancel.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(service.SupportsImages(Provider));
    }

    private sealed class LocalLoop(bool switched = false) : IAgentLoop
    {
        internal TurnRequest? Request { get; private set; }

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Request = request;
            string answer = await ReadImage(Assert.Single(request.History), cancellationToken);
            var active = switched ? request.Provider with { Id = "unexpected" } : request.Provider;
            yield return new(TurnEventKind.Text, Text: answer[..2], ActiveProvider: active);
            yield return new(TurnEventKind.Text, Text: answer[2..]);
            yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, answer));
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task ProbeLoopCannotReceiveAChatToolsOrFallback()
    {
        var service = new VisualCompactService();
        var loop = new LocalLoop();
        Assert.True(await service.ProbeAsync(Provider, loop, Token));
        var request = Assert.IsType<TurnRequest>(loop.Request);
        Assert.Single(request.History);
        Assert.Empty(request.Tools);
        Assert.Null(request.Fallback);
        Assert.Null(request.RefreshContext);
        Assert.Equal(1, request.MaxSteps);
        Assert.False(await service.ProbeAsync(Provider, new LocalLoop(switched: true), Token));
        Assert.False(service.SupportsImages(Provider));
    }
}
