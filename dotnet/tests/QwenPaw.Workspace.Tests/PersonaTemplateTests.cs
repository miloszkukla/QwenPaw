using QwenPaw.Workspace;

namespace QwenPaw.Workspace.Tests;

public sealed class PersonaTemplateTests : WorkspaceFixture
{
    [Theory]
    [InlineData("en", "## Identity", "## The Conversation", "Setup is optional.")]
    [InlineData("zh", "## 身份", "## 对话", "引导设置为可选。")]
    [InlineData("ru", "## Личность", "## Разговор", "Настройку можно пропустить.")]
    [InlineData("zh-CN", "## 身份", "## 对话", "引导设置为可选。")]
    [InlineData("ru_RU", "## Личность", "## Разговор", "Настройку можно пропустить.")]
    [InlineData("unsupported", "## Identity", "## The Conversation", "Setup is optional.")]
    public async Task LocalizedSetupIsIdempotentAndOnboardingIsExplicit(string language, string identity,
        string conversation, string guidance)
    {
        Workspace.InitializeAgentFiles(language);
        Assert.True(Directory.Exists(Local("memory")));
        Assert.True(Directory.Exists(Local("digest")));
        Assert.False(File.Exists(Local("BOOTSTRAP.md")));
        foreach (var name in new[] { "AGENTS.md", "SOUL.md", "PROFILE.md", "MEMORY.md", "HEARTBEAT.md", "CONTACTS.md", "MAIL_TRIAGE.md" })
            Assert.True(File.Exists(Local(name)), name);
        Assert.Empty(Workspace.ApplyAgentTemplates(language));
        Workspace.Persona = new(Language: language);
        string regular = await Workspace.BuildPersonaAsync(Ct);
        Assert.Contains(identity, regular);
        Assert.DoesNotContain("summary:", regular);
        Assert.DoesNotContain("<!-- heartbeat:", regular);
        Assert.DoesNotContain("Heartbeats", regular);
        Assert.DoesNotContain(conversation, regular);
        Assert.Equal(["BOOTSTRAP.md"], Workspace.ApplyAgentTemplates(language, includeOnboarding: true));
        Assert.Equal(regular, await Workspace.BuildPersonaAsync(Ct));
        string original = await Workspace.ReadTextAsync("BOOTSTRAP.md", Ct);
        Workspace.Persona = Workspace.Persona with { Onboarding = true };
        string setup = await Workspace.BuildPersonaAsync(Ct);
        Assert.StartsWith("# BOOTSTRAP.md", setup);
        Assert.Contains(guidance, setup);
        Assert.Contains(conversation, setup);
        Assert.DoesNotContain("delete this file", setup);
        Assert.DoesNotContain("删除这个文件", setup);
        Assert.DoesNotContain("удалите этот файл", setup);
        Workspace.Persona = Workspace.Persona with { Onboarding = false };
        Assert.Equal(regular, await Workspace.BuildPersonaAsync(Ct));
        Assert.Equal(original, await Workspace.ReadTextAsync("BOOTSTRAP.md", Ct));
        Workspace.Persona = Workspace.Persona with { HeartbeatEnabled = true };
        string withHeartbeat = await Workspace.BuildPersonaAsync(Ct);
        Assert.Contains("Heartbeats", withHeartbeat);
        Assert.DoesNotContain("<!-- heartbeat:", withHeartbeat);
    }

    [Fact]
    public async Task LanguageSwitchReplacesBundledCopiesOnlyWhenRequested()
    {
        Workspace.InitializeAgentFiles("en", true);
        string previous = await Workspace.ReadTextAsync("PROFILE.md", Ct);
        await Workspace.WriteTextAsync("AGENTS.md", "Team policy", Ct);
        await Workspace.WriteTextAsync("MEMORY.md", "Preference", Ct);
        await Workspace.WriteTextAsync("BOOTSTRAP.md", "My own setup", Ct);
        Workspace.InitializeAgentFiles("zh", true);
        Assert.Equal(previous, await Workspace.ReadTextAsync("PROFILE.md", Ct));
        var updated = Workspace.ApplyAgentTemplates("zh", includeOnboarding: true, replaceUnmodified: true);
        Assert.Contains("PROFILE.md", updated);
        Assert.DoesNotContain("MEMORY.md", updated);
        Assert.DoesNotContain("AGENTS.md", updated);
        Assert.DoesNotContain("BOOTSTRAP.md", updated);
        Assert.Contains("## 身份", await Workspace.ReadTextAsync("PROFILE.md", Ct));
        Assert.Equal("Team policy", await Workspace.ReadTextAsync("AGENTS.md", Ct));
        Assert.Equal("Preference", await Workspace.ReadTextAsync("MEMORY.md", Ct));
        Assert.Equal("My own setup", await Workspace.ReadTextAsync("BOOTSTRAP.md", Ct));
        Assert.Empty(Workspace.ApplyAgentTemplates("zh", true, true));
    }

    [Fact]
    public async Task OnboardingNeverReadsMissingOrProtectedBootstrap()
    {
        Workspace.Persona = new([], Onboarding: true);
        Assert.Empty(await Workspace.BuildPersonaAsync(Ct));
        await Workspace.WriteTextAsync("BOOTSTRAP.md", "Private setup", Ct);
        var guarded = new WorkspaceService(Workspace.Root, false, new(ProtectedPaths:
            ["BOOTSTRAP.md", "SOUL.md", "memory/", "CONTACTS.md"]));
        guarded.Persona = new([], Onboarding: true);
        guarded.InitializeAgentFiles("ru", true);
        Assert.Empty(await guarded.BuildPersonaAsync(Ct));
        Assert.Equal("Private setup", await Workspace.ReadTextAsync("BOOTSTRAP.md", Ct));
        Assert.False(File.Exists(Local("SOUL.md")));
        Assert.False(File.Exists(Local("CONTACTS.md")));
        Assert.False(Directory.Exists(Local("memory")));
        Assert.True(Directory.Exists(Local("digest")));
    }

    [Fact]
    public async Task LanguageSetupDoesNotFollowLinksToUserDocuments()
    {
        if (OperatingSystem.IsWindows()) return;
        var external = Path.Combine(Outside, "profile.md");
        await File.WriteAllTextAsync(external, "Never replace", Ct);
        File.CreateSymbolicLink(Local("PROFILE.md"), external);
        Directory.CreateSymbolicLink(Local("memory"), Outside);
        Workspace.ApplyAgentTemplates("zh", true, true);
        Assert.Equal("Never replace", await File.ReadAllTextAsync(external, Ct));
        Assert.DoesNotContain("Never replace", await Workspace.BuildPersonaAsync(Ct));
        Assert.True(File.Exists(Local("SOUL.md")));
    }
}
