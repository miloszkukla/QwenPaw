using QwenPaw.Core;
using QwenPaw.ModelChecks;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    [Fact]
    public async Task ModelCheckUsesOneSyntheticTurnWithoutChatHistoryOrFallback()
    {
        var selected = _host.Provider("codex");
        var chat = _host.CreateChat("default");
        _host.Store.Append(chat.Id, new(Role.User, "Private message"));
        var report = await _host.CheckModelAsync("default", selected, cancellationToken: Token);
        Assert.True(report.Matches(selected, "default"));
        Assert.False(report.Matches(selected, "another"));
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(ModelProbe.Text));
        Assert.DoesNotContain("Private message", Assert.Single(_loop.Input).Text);
        Assert.Null(_loop.Fallback);
        Assert.Empty(_loop.Tools);
        Assert.Single(_host.Store.Chats("default", true));
        Assert.Single(_host.Store.History(chat.Id));
        Assert.Empty(_host.Store.Runs());
    }

    [Fact]
    public async Task ModelCheckUsesOnlyTheSyntheticToolAndNeverDispatchesToTheWorkspace()
    {
        var report = await _host.CheckModelAsync("default", ModelRouter.Codex, ModelProbe.Tools,
            progress: item => { if (item.Probe == ModelProbe.Text) _loop.Call = new("probe", "qwenpaw_probe",
                """{"code":"PAW_42"}"""); }, cancellationToken: Token);
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(ModelProbe.Tools));
        Assert.Equal("qwenpaw_probe", Assert.Single(_loop.Tools).Name);
        Assert.Empty(_host.Store.Chats("default", true));
        Assert.Empty(_host.Store.Runs());
    }

    [Fact]
    public async Task ModelCheckCannotSwitchToAnUnreviewedProfile()
    {
        var selected = _host.Provider("codex") with { Model = "other" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.CheckModelAsync("default", selected,
            cancellationToken: Token));
        Assert.Empty(_loop.Input);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _host.CheckModelAsync("missing", ModelRouter.Codex,
            cancellationToken: Token));
        Assert.Empty(_loop.Input);
    }

    [Fact]
    public async Task ModelCheckHonorsCancellationBeforeMakingARequest()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.CheckModelAsync("default", ModelRouter.Codex, cancellationToken: cancel.Token));
        Assert.Empty(_loop.Input);
    }

    public static bool HasLocalTestFiles =>
        Environment.GetEnvironmentVariable("QWENPAW_TEST_LOCAL_ENGINE") is { Length: > 0 } &&
        Environment.GetEnvironmentVariable("QWENPAW_TEST_LOCAL_GGUF") is { Length: > 0 };

    [Theory(Skip = "Set QWENPAW_TEST_LOCAL_ENGINE and QWENPAW_TEST_LOCAL_GGUF to trusted local assets.",
        SkipUnless = nameof(HasLocalTestFiles))]
    [InlineData(256, 1024)]
    [InlineData(1024, 256)]
    public async Task ModelCheckAndConversationKeepSeparateBudgetsOnOneCpuServer(int first, int next)
    {
        var files = new Local.LocalModelFiles(Environment.GetEnvironmentVariable("QWENPAW_TEST_LOCAL_ENGINE")!,
            Environment.GetEnvironmentVariable("QWENPAW_TEST_LOCAL_GGUF")!);
        await using var model = new ModelRouter(_root.FullName, files, localThreads: () => 2);
        var a = await model.ResolveAsync(ModelRouter.Local with { MaxTokens = first }, Token);
        var b = await model.ResolveAsync(ModelRouter.Local with { MaxTokens = next }, Token);
        Assert.Equal(first, a.MaxTokens);
        Assert.Equal(next, b.MaxTokens);
        Assert.Equal(a.BaseUrl, b.BaseUrl);
        Assert.Equal(a.KeyVariable, b.KeyVariable);
        Assert.True(model.IsRunning);
    }
}
