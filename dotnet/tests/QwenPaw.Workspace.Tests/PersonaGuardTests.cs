using QwenPaw.Workspace;

namespace QwenPaw.Workspace.Tests;

public sealed class PersonaGuardTests : WorkspaceFixture
{
    [Theory]
    [InlineData("")]
    [InlineData(" profile.md")]
    [InlineData("style.md ")]
    [InlineData("notes.txt")]
    [InlineData("config.json")]
    [InlineData("secrets.md")]
    [InlineData(".hidden.md")]
    [InlineData("credentials.md")]
    [InlineData("../out.md")]
    [InlineData("..\\out.md")]
    [InlineData("folder/nested.md")]
    [InlineData("/tmp/out.md")]
    [InlineData("C:\\out.md")]
    [InlineData("skills\\external.md")]
    [InlineData("prompt.md\n# arbitrary.md")]
    [InlineData("prompt.md\u2028# arbitrary.md")]
    [InlineData("BOOTSTRAP.md")]
    [InlineData("token=synthetic-secret.md")]
    [InlineData("normal\u202efile.md")]
    public void GuardRejectsUnsafeNonMarkdownOrReservedNames(string path)
    {
        Assert.ThrowsAny<ArgumentException>(() => Workspace.ValidatePersonaFiles([path]));
        Assert.ThrowsAny<ArgumentException>(() => Workspace.Persona = new([path]));
        Assert.Null(Workspace.Persona.Files);
    }

    [Fact]
    public void DuplicateAndOversizedSelectionsAreRejectedAsAUnit()
    {
        Assert.Throws<ArgumentException>(() => Workspace.Persona = new(["AGENTS.md", "agents.md"]));
        Assert.Throws<ArgumentException>(() => Workspace.Persona = new(["Café.md", "Cafe\u0301.md"]));
        Assert.Throws<ArgumentException>(() => Workspace.Persona = new([new string('x', 256) + ".md"]));
        var names = Enumerable.Range(0, WorkspaceService.MaxPersonaFiles + 1).Select(i => $"{i}.md").ToArray();
        Assert.Throws<ArgumentException>(() => Workspace.ValidatePersonaFiles(names));
        Assert.Throws<ArgumentException>(() => Workspace.Persona = new(names));
        Assert.Null(Workspace.Persona.Files);
    }

    [Fact]
    public async Task SelectionAndReloadRespectProtectedFilesAndCustomReadRules()
    {
        await Workspace.WriteTextAsync("private.md", "Private notes", Ct);
        await Workspace.WriteTextAsync("SOUL.md", "Secret instructions", Ct);
        await Workspace.WriteTextAsync("public.md", "Public notes", Ct);
        var guarded = new WorkspaceService(Workspace.Root, false, new(
            ProtectedPaths: ["PRIVATE.md"],
            DenyRules: [new WorkspaceToolRule("deny", "read_file", "file_path", "^SOUL")]));
        Assert.Throws<UnauthorizedAccessException>(() => guarded.ValidatePersonaFiles(["private.md"]));
        Assert.Throws<UnauthorizedAccessException>(() => guarded.ValidatePersonaFiles(["SOUL.md"]));
        Assert.Equal("public.md", Assert.Single(guarded.ListPersonaFiles()).Path);
        guarded.Persona = new(["private.md", "SOUL.md", "public.md"]);
        Assert.Equal("# public.md\n\nPublic notes", await guarded.BuildPersonaAsync(Ct));
        var context = await guarded.BuildContextAsync("notes", Ct);
        Assert.DoesNotContain("Private notes", context);
        Assert.DoesNotContain("Secret instructions", context);
    }

    [Fact]
    public async Task DeniedFileToolHidesThePickerAndBlocksConfiguredFiles()
    {
        await Workspace.WriteTextAsync("AGENTS.md", "Restricted", Ct);
        await Workspace.WriteMemoryAsync("Restricted memory", Ct);
        var guarded = new WorkspaceService(Workspace.Root, false, new(DeniedTools: ["read_file"]));
        Assert.Empty(guarded.ListPersonaFiles());
        Assert.Empty(await guarded.BuildPersonaAsync(Ct));
        Assert.DoesNotContain("Restricted memory", await guarded.BuildContextAsync("ignored", Ct));
        Assert.Throws<UnauthorizedAccessException>(() => guarded.ValidatePersonaFiles(["AGENTS.md"]));
    }

    [Fact]
    public async Task AReplacementLinkCannotBeFollowedAfterValidation()
    {
        if (OperatingSystem.IsWindows()) return;
        await Workspace.WriteTextAsync("notes.md", "In workspace", Ct);
        Workspace.Persona = new(Workspace.ValidatePersonaFiles(["notes.md"]));
        Assert.Contains("In workspace", await Workspace.BuildPersonaAsync(Ct));
        string external = Path.Combine(Outside, "outside.md");
        await File.WriteAllTextAsync(external, "Never reveal this", Ct);
        File.Delete(Local("notes.md"));
        File.CreateSymbolicLink(Local("notes.md"), external);
        Assert.Empty(await Workspace.BuildPersonaAsync(Ct));
        Assert.Empty(Workspace.ListPersonaFiles());
        Assert.Throws<UnauthorizedAccessException>(() => Workspace.ValidatePersonaFiles(["notes.md"]));
    }

    [Fact]
    public async Task OmitNonTextCredentialBearingAndOversizedFilesAtEachRead()
    {
        await Workspace.WriteTextAsync("safe.md", "Public", Ct);
        await File.WriteAllTextAsync(Local("unsafe.md"), "password=not-a-real-password", Ct);
        await File.WriteAllBytesAsync(Local("binary.md"), [1, 0, 3, 5], Ct);
        await File.WriteAllBytesAsync(Local("large.md"), new byte[WorkspaceService.MaxPersonaFileBytes + 1], Ct);
        Assert.Throws<UnauthorizedAccessException>(() => Workspace.ValidatePersonaFiles(["unsafe.md"]));
        Assert.Throws<InvalidDataException>(() => Workspace.ValidatePersonaFiles(["binary.md"]));
        Assert.ThrowsAny<IOException>(() => Workspace.ValidatePersonaFiles(["large.md"]));
        Assert.ThrowsAny<IOException>(() => Workspace.ValidatePersonaFiles(["missing.md"]));
        Assert.Single(Workspace.ListPersonaFiles());
        Workspace.Persona = new(["unsafe.md", "binary.md", "large.md", "safe.md"]);
        Assert.Equal("# safe.md\n\nPublic", await Workspace.BuildPersonaAsync(Ct));
        await File.WriteAllTextAsync(Local("safe.md"), "token=abc123456789", Ct);
        Assert.Empty(await Workspace.BuildPersonaAsync(Ct));
    }

    [Fact]
    public async Task PerFileAndTotalCharacterBudgetsRespectUnicodeBoundaries()
    {
        var names = new List<string>();
        for (int i = 0; i < 10; i++)
        {
            names.Add($"rules-{i}.md");
            await Workspace.WriteTextAsync(names[i], string.Concat(Enumerable.Repeat("🌱", 2_500)) + "hidden tail", Ct);
        }
        Workspace.Persona = new(names);
        string body = await Workspace.BuildPersonaAsync(Ct);
        Assert.InRange(body.Length, 15_900, WorkspaceService.MaxPersonaCharacters);
        Assert.StartsWith("# rules-0.md\n\n", body);
        Assert.Contains("# rules-3.md", body);
        Assert.DoesNotContain("rules-4", body);
        Assert.DoesNotContain("hidden tail", body);
        Assert.Contains("[truncated]", body);
        Assert.DoesNotContain('\ufffd', body);
        Assert.Equal(body, System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public async Task PickerListsRecentReadableMarkdownExcludingOnboardingFile()
    {
        await Workspace.WriteTextAsync("earlier.md", "Original", Ct);
        await Workspace.WriteTextAsync("newer.MD", "New", Ct);
        await Workspace.WriteTextAsync("archive.txt", "Other file", Ct);
        await Workspace.WriteTextAsync("subfolder/hidden.md", "Nested", Ct);
        await Workspace.WriteTextAsync("BOOTSTRAP.md", "Onboard", Ct);
        File.SetLastWriteTimeUtc(Local("earlier.md"), DateTime.UtcNow.AddDays(-1));
        Assert.Equal(["newer.MD", "earlier.md"], Workspace.ListPersonaFiles().Select(file => file.Path));
    }
}
