using System.Text.Json;
using QwenPaw.Authorization;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Local;
using QwenPaw.Scroll;

namespace QwenPaw.Diagnostics.Tests;

public sealed partial class DoctorTests
{
    private static string MissingVariable() => "SYNTHETIC_PROBE_" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task StaleActiveSelectionUsesHostFallbackButDoesNotRewriteIt()
    {
        await using var host = Ready();
        host.Store.SetSetting("active-agent", Secret);
        var before = Fingerprint();

        var missing = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        var explicitSelection = await PawDoctor.InspectAsync(host, Secret, cancellationToken: Token);

        Status(missing, "agent.active", DoctorStatus.Warning);
        Status(missing, "agent.selection", DoctorStatus.Pass);
        Status(missing, "model.active", DoctorStatus.Pass);
        Status(explicitSelection, "agent.selection", DoctorStatus.Error);
        Assert.Equal(before, Fingerprint());
        Assert.Equal(Secret, host.Store.Setting("active-agent"));
        Redacted(missing);
        Redacted(explicitSelection);
    }

    [Fact]
    public async Task ChatOverrideAndFallbackUseTheEffectiveProviders()
    {
        await using var host = Ready();
        var unavailable = Provider("other") with { KeyVariable = MissingVariable() };
        host.SaveProvider(unavailable);
        host.SaveAgent(host.CurrentAgent with { FallbackProviderId = unavailable.Id });
        var chat = host.CreateChat("default", Secret, unavailable.Id);

        var normal = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        var selected = await PawDoctor.InspectAsync(host, chatId: chat.Id, cancellationToken: Token);

        Status(normal, "model.active", DoctorStatus.Pass);
        Status(normal, "model.fallback", DoctorStatus.Warning);
        Status(selected, "model.active", DoctorStatus.Warning);
        Assert.DoesNotContain(selected.Findings, f => f.Code == "model.fallback");
        Redacted(normal);
        Redacted(selected);
    }

    [Fact]
    public async Task AgentAndChatSelectionNeverReadAnotherAgentsScrollOrModel()
    {
        await using var host = Ready();
        host.SaveAgent(host.CurrentAgent with { Id = "second" }, true);
        host.SelectAgent("second");
        var chat = host.CreateChat("default", Secret);
        host.Store.SetSetting("scroll:" + chat.Id, "wrong-" + Secret);
        host.Store.SetSetting("mcp:default", "wrong-" + Secret);
        host.Store.SetSetting("scroll-options:default", "wrong-" + Secret);

        var second = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        var foreign = await PawDoctor.InspectAsync(host, chatId: chat.Id, cancellationToken: Token);
        var first = await PawDoctor.InspectAsync(host, "default", cancellationToken: Token);
        var invalid = await PawDoctor.InspectAsync(host, Secret, cancellationToken: Token);

        Assert.True(second.Healthy, second.Format());
        Status(second, "connector.config", DoctorStatus.Skipped);
        Status(foreign, "chat.scope", DoctorStatus.Error);
        Status(foreign, "scroll.options", DoctorStatus.Pass);
        Assert.DoesNotContain(foreign.Findings, f => f.Code == "scroll.history");
        Status(first, "scroll.options", DoctorStatus.Error);
        Status(first, "connector.config", DoctorStatus.Error);
        Status(invalid, "agent.selection", DoctorStatus.Error);
        Redacted(foreign);
        Redacted(first);
        Redacted(invalid);
    }

    [Theory]
    [InlineData("credentials")]
    [InlineData("query")]
    [InlineData("invalid-variable")]
    [InlineData("budget")]
    [InlineData("generation")]
    [InlineData("wrong-login")]
    public async Task InvalidProviderSettingsProduceSafeActionableErrors(string reason)
    {
        await using var host = Ready();
        var p = Provider();
        var bad = reason switch
        {
            "credentials" => p with { BaseUrl = "https://user:" + Secret + "@example.invalid" },
            "query" => p with { BaseUrl = p.BaseUrl + "?token=" + Secret },
            "invalid-variable" => p with { KeyVariable = "QWENPAW_API_TOKEN" },
            "budget" => p with { MaxTokens = p.ContextSize },
            "generation" => p with { TopP = 1.5 },
            _ => p
        };
        if (reason == "wrong-login")
        {
            var key = new OAuthKey("different", p.Id, new Uri(p.BaseUrl), OAuthPurpose.Provider);
            host.Store.SetSetting("login:default:provider:" + p.Id,
                JsonSerializer.Serialize(new { Options = new OAuthOptions(key), Encrypted = true }, PawHost.Json));
        }
        host.Store.SaveProvider(bad);
        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(report, "model.active", DoctorStatus.Error);
        Status(report, "scroll.options", DoctorStatus.Pass);
        Redacted(report);
    }

    [Fact]
    public async Task MatchingLoginDoesNotNeedAnEnvironmentCredentialOrTokenAccess()
    {
        await using var host = Ready();
        var p = Provider() with { KeyVariable = MissingVariable() };
        host.SaveProvider(p);
        var options = new OAuthOptions(new OAuthKey("default", p.Id, new Uri(p.BaseUrl), OAuthPurpose.Provider));
        host.Store.SetSetting("login:default:provider:" + p.Id,
            JsonSerializer.Serialize(new { Options = options, Encrypted = true }, PawHost.Json));
        var before = Fingerprint();

        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);

        Status(report, "model.active", DoctorStatus.Skipped);
        Assert.Equal(before, Fingerprint());
        Redacted(report);
    }

    [Fact]
    public async Task LocalModelPresenceIsCheckedWithoutLaunchingTheServer()
    {
        var local = new LocalModelFiles(Path.Combine(_temp.FullName, "server"), Path.Combine(_temp.FullName, "weights.gguf"));
        await using var host = new PawHost(Root, custom: local);
        var missing = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(missing, "model.active", DoctorStatus.Warning);
        await File.WriteAllBytesAsync(local.ServerPath, [1, 2, 3], Token);
        await File.WriteAllBytesAsync(local.ModelPath, [4, 5, 6], Token);

        var present = await PawDoctor.InspectAsync(host, cancellationToken: Token);

        Status(present, "model.active", DoctorStatus.Pass);
        Assert.False(host.Models.IsRunning);
        Assert.False(Directory.Exists(Path.Combine(Root, "workspaces")));
        Redacted(missing);
        Redacted(present);
    }

    [Fact]
    public async Task SeparateSummaryProviderIsValidatedAlongsideTheActiveModel()
    {
        await using var host = Ready();
        var p = Provider("summary") with { KeyVariable = MissingVariable() };
        host.SaveProvider(p);
        new ScrollOptions(SummaryProviderId: p.Id, AllowCrossAgentRecall: true).Save(host.Store, "default");
        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(report, "model.active", DoctorStatus.Pass);
        Status(report, "scroll.provider", DoctorStatus.Warning);
        Status(report, "scroll.scope", DoctorStatus.Warning);
        Redacted(report);

        new ScrollOptions(SummaryProviderId: Secret).Save(host.Store, "default");
        var missing = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(missing, "scroll.provider", DoctorStatus.Error);
        Redacted(missing);
    }
}
