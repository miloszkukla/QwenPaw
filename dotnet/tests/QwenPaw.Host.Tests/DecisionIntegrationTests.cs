using System.Text.Json;
using QwenPaw.Decisions;
using QwenPaw.Local;

namespace QwenPaw.Host.Tests;

public sealed class DecisionIntegrationTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-managed-");
    private readonly PawHost _host;

    public DecisionIntegrationTests() => _host = new(_root.FullName);

    [Fact]
    public async Task ModelsAreSeparateAndDecisionsNeedAnExplicitRoute()
    {
        Assert.Null(_host.OpenDecisionClient("default"));
        Assert.Null(_host.Runtime.CreateDecisionClient!(_host.CreateChat("default")));
        Assert.False(_host.Models.IsPiccoloRunning);
        Assert.Throws<ArgumentException>(() => _host.SaveDecisionModel("default", new("Flash")));
        Assert.Throws<ArgumentException>(() => _host.SaveDecisionModel("default",
            new(PiccoloServer.Model, KeyVariable: "SHOULD_NOT_BE_USED")));
        Assert.Throws<ArgumentException>(() => _host.SaveDecisionModel("default",
            new(PiccoloServer.Model, "https://example.org")));
        if (!_host.Models.IsPiccoloReady)
            Assert.Throws<InvalidOperationException>(() => _host.SaveDecisionModel("default", PawHost.ManagedDecisionDefaults));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.TestDecisionAsync("default", TestContext.Current.CancellationToken));
        await _host.Models.StopPiccoloAsync(TestContext.Current.CancellationToken);
        Assert.False(_host.Models.IsRunning);
        Assert.False(_host.Models.IsPiccoloRunning);
    }

    [Fact]
    public async Task PreviouslyConfiguredManagedRouteCanBeDisabledEvenAfterRemovingModelFiles()
    {
        var settings = PawHost.ManagedDecisionDefaults;
        Assert.False(settings.CompactionEnabled);
        Assert.False(settings.ReviewEnabled);
        Assert.Null(settings.BaseUrl);
        Assert.Null(settings.KeyVariable);
        _host.Store.SetSetting("decision-model:default", JsonSerializer.Serialize(settings, PawHost.Json));
        var chat = _host.CreateChat("default");
        using var client = _host.Runtime.CreateDecisionClient!(chat);
        Assert.Equal(settings, client?.Options);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.TestDecisionAsync("default", stopped.Token));
        Assert.False(_host.Models.IsPiccoloRunning);
        _host.SaveDecisionModel("default", null);
        Assert.Null(_host.DecisionModel("default"));
        Assert.Equal(ModelRouter.Local.Id, _host.CurrentAgent.ProviderId);
    }

    [Fact]
    public async Task ProbeUsesOnlyTheSavedAgentRouteAndDoesNotEnableReviewsOrWriteMessages()
    {
        var settings = new DecisionOptions("piccolo", "http://127.0.0.1:8001", "TEST_MISSING_" + Guid.NewGuid().ToString("N"));
        _host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        _host.SaveDecisionModel("editor", settings);
        var chat = _host.CreateChat("editor");
        Assert.Null(_host.OpenDecisionClient("default"));
        using var client = _host.OpenDecisionClient("editor");
        Assert.Equal(settings, client?.Options);
        var result = await _host.TestDecisionAsync("editor", TestContext.Current.CancellationToken);
        Assert.Equal(DecisionStatus.Unavailable, result.Status);
        Assert.True(result.RequiresApproval);
        Assert.Equal(settings, _host.DecisionModel("editor"));
        Assert.Empty(_host.Store.History(chat.Id));
        Assert.False(_host.Models.IsRunning);
        Assert.False(_host.Models.IsPiccoloRunning);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }
}
