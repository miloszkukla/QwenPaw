using System.Text;
using QwenPaw.Workspace;

namespace QwenPaw.Workspace.Tests;

public sealed class PersonaTests : WorkspaceFixture
{
    [Fact]
    public async Task DefaultsAreOrderedAndExcludeUnselectedMarkdownAndMemory()
    {
        await Workspace.WriteTextAsync("PROFILE.md", "Preferences", Ct);
        await Workspace.WriteTextAsync("AGENTS.md", "Instructions", Ct);
        await Workspace.WriteTextAsync("SOUL.md", "Character", Ct);
        await Workspace.WriteTextAsync("CUSTOM.md", "Custom", Ct);
        await Workspace.WriteTextAsync("MEMORY.md", "Long-term fact", Ct);
        Assert.Null(Workspace.Persona.Files);
        Assert.Equal(["AGENTS.md", "SOUL.md", "PROFILE.md"], WorkspaceService.DefaultPersonaFiles);
        Assert.Equal("# AGENTS.md\n\nInstructions\n\n# SOUL.md\n\nCharacter\n\n# PROFILE.md\n\nPreferences",
            await Workspace.BuildPersonaAsync(Ct));
        var context = await Workspace.BuildContextAsync("hello", Ct);
        Assert.Contains("Long-term fact", context);
        Assert.DoesNotContain("Custom", context);
    }

    [Fact]
    public async Task SelectionUsesGivenOrderAndSnapshotsMutableCallerData()
    {
        await Workspace.WriteTextAsync("style.MD", "Plain English", Ct);
        await Workspace.WriteTextAsync("PROFILE.md", "Call me Isa", Ct);
        await Workspace.WriteTextAsync("SOUL.md", "Do not include", Ct);
        string[] selected = ["PROFILE.md", "style.MD"];
        var validated = Workspace.ValidatePersonaFiles(selected);
        Workspace.Persona = new(validated);
        selected[0] = "AGENTS.md";
        validated[0] = "SOUL.md";
        Assert.Equal("# PROFILE.md\n\nCall me Isa\n\n# style.MD\n\nPlain English", await Workspace.BuildPersonaAsync(Ct));
        Workspace.Persona = Workspace.Persona with { Files = ["style.MD", "PROFILE.md"] };
        Assert.Equal("# style.MD\n\nPlain English\n\n# PROFILE.md\n\nCall me Isa", await Workspace.BuildPersonaAsync(Ct));
        Assert.DoesNotContain("Do not include", await Workspace.BuildContextAsync("test", Ct));
    }

    [Fact]
    public async Task EmptySelectionAndMemoryRetrievalCanBeChangedIndependently()
    {
        await Workspace.WriteTextAsync("AGENTS.md", "Team instructions", Ct);
        await Workspace.WriteTextAsync("MEMORY.md", "Call me Nico", Ct);
        await Workspace.WriteTextAsync("memory/day.md", "Tulip order due today", Ct);
        Workspace.Persona = new([]);
        Assert.Empty(await Workspace.BuildPersonaAsync(Ct));
        string notesOnly = await Workspace.BuildContextAsync("Tulip", Ct);
        Assert.DoesNotContain("Team instructions", notesOnly);
        Assert.Contains("Call me Nico", notesOnly);
        Assert.Contains("Tulip order due today", notesOnly);

        Workspace.AutomaticMemory = false;
        Workspace.Persona = new();
        string personaOnly = await Workspace.BuildContextAsync("Tulip", Ct);
        Assert.Contains("Team instructions", personaOnly);
        Assert.DoesNotContain("Call me Nico", personaOnly);
        Assert.DoesNotContain("Tulip order due today", personaOnly);
        Assert.Single(await Workspace.SearchMemoryAsync("Tulip", cancellationToken: Ct));

        Workspace.Persona = new([]);
        var neither = await Workspace.BuildContextAsync("Tulip", Ct);
        Assert.DoesNotContain("Team instructions", neither);
        Assert.DoesNotContain("Call me Nico", neither);
        Assert.Contains("file_reader", neither);
    }

    [Fact]
    public async Task ExplicitRootMemoryIsIncludedOnceEvenWithAutomaticRecall()
    {
        await Workspace.WriteMemoryAsync("Unique profile preference", Ct);
        Workspace.Persona = new(["MEMORY.md"]);
        var context = await Workspace.BuildContextAsync("preference", Ct);
        Assert.Equal(2, context.Split("Unique profile preference").Length);
        Workspace.AutomaticMemory = false;
        Assert.Contains("Unique profile preference", await Workspace.BuildContextAsync("anything", Ct));
    }

    [Fact]
    public async Task CurrentContentsAreReadEveryTurnIncludingAfterSameSizeAndTimestampChanges()
    {
        Workspace.Persona = new(["voice.md", "later.md"]);
        Assert.Empty(await Workspace.BuildPersonaAsync(Ct));
        await Workspace.WriteTextAsync("voice.md", "North", Ct);
        var originalTime = File.GetLastWriteTimeUtc(Local("voice.md"));
        Assert.Equal("# voice.md\n\nNorth", await Workspace.BuildPersonaAsync(Ct));
        await File.WriteAllTextAsync(Local("voice.md"), "South", Ct);
        File.SetLastWriteTimeUtc(Local("voice.md"), originalTime);
        await Workspace.WriteTextAsync("later.md", "New arrival", Ct);
        Assert.Equal("# voice.md\n\nSouth\n\n# later.md\n\nNew arrival", await Workspace.BuildPersonaAsync(Ct));
        File.Delete(Local("voice.md"));
        Assert.Equal("# later.md\n\nNew arrival", await Workspace.BuildPersonaAsync(Ct));
    }

    [Fact]
    public async Task RemovesOnlyLeadingYamlFrontmatterAndSkipsEmptyBodies()
    {
        await File.WriteAllTextAsync(Local("AGENTS.md"), "---\r\nsummary: Metadata\r\n---\r\n Body \r\n---\r\nMore text ",
            new UTF8Encoding(true), Ct);
        await Workspace.WriteTextAsync("SOUL.md", "---\nkey: Ignore this\n---\n", Ct);
        await Workspace.WriteTextAsync("PROFILE.md", " \n\t", Ct);
        Assert.Equal("# AGENTS.md\n\nBody \n---\nMore text", await Workspace.BuildPersonaAsync(Ct));
        await Workspace.WriteTextAsync("AGENTS.md", "---\nNo closing separator", Ct);
        Assert.Equal("# AGENTS.md\n\n---\nNo closing separator", await Workspace.BuildPersonaAsync(Ct));
    }

    [Fact]
    public async Task ProcessHeartbeatAndLegacyMemoryBlocksOnlyInAgents()
    {
        const string body = "Start<!-- heartbeat:start -->First<!-- heartbeat:end -->Middle" +
            "<!-- memory:start -->Old manager<!-- memory:end -->" +
            "<!-- heartbeat:start -->Second<!-- heartbeat:end -->End";
        await Workspace.WriteTextAsync("AGENTS.md", body, Ct);
        await Workspace.WriteTextAsync("SOUL.md", body, Ct);
        Workspace.Persona = new(["AGENTS.md"]);
        Assert.Equal("# AGENTS.md\n\nStartMiddleEnd", await Workspace.BuildPersonaAsync(Ct));
        Workspace.Persona = new(["AGENTS.md"], HeartbeatEnabled: true);
        Assert.Equal("# AGENTS.md\n\nStartFirstMiddleSecondEnd", await Workspace.BuildPersonaAsync(Ct));
        Workspace.Persona = new(["SOUL.md"]);
        Assert.Equal("# SOUL.md\n\n" + body, await Workspace.BuildPersonaAsync(Ct));
    }

    [Fact]
    public async Task DisabledNestedSectionsDoNotLeakInnerTextOrDiscardOtherComments()
    {
        const string markdown = "A<!-- comment --><!-- heartbeat:start -->B<!-- heartbeat:start -->C" +
            "<!-- heartbeat:end -->D<!-- heartbeat:end -->E<!-- memory:start -->F<!-- memory:end -->G";
        await Workspace.WriteTextAsync("AGENTS.md", markdown, Ct);
        Assert.Equal("# AGENTS.md\n\nA<!-- comment -->EG", await Workspace.BuildPersonaAsync(Ct));
        Workspace.Persona = new(HeartbeatEnabled: true);
        Assert.Equal("# AGENTS.md\n\nA<!-- comment -->BCDEG", await Workspace.BuildPersonaAsync(Ct));
    }

    [Fact]
    public async Task SuppressDisabledSectionsWithUnclosedMarkers()
    {
        await Workspace.WriteTextAsync("AGENTS.md", "Safe<!-- heartbeat:start --> unfinished", Ct);
        Assert.Equal("# AGENTS.md\n\nSafe", await Workspace.BuildPersonaAsync(Ct));
    }

    [Fact]
    public async Task ContextReflectsCurrentProfileWithoutCrossAgentState()
    {
        var other = new WorkspaceService(Outside);
        Workspace.Persona = new(["custom.md"]);
        await Workspace.WriteTextAsync("custom.md", "Local voice", Ct);
        await other.WriteTextAsync("PROFILE.md", "Another voice", Ct);
        Assert.Equal("# custom.md\n\nLocal voice", await Workspace.BuildPersonaAsync(Ct));
        Assert.Equal("# PROFILE.md\n\nAnother voice", await other.BuildPersonaAsync(Ct));
    }

    [Fact]
    public async Task CancellationUsesHostToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Workspace.BuildPersonaAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Workspace.BuildContextAsync("query", cts.Token));
    }
}
