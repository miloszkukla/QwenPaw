using System.Text.Json;

namespace QwenPaw.Advisor.Tests;

public sealed class TranscriptTests : AdvisorFixture, IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("qwenpaw_advisor_");
    private string Folder => Path.Combine(_root.FullName, "private");

    [Fact]
    public async Task PrivateTranscriptIncludesUsageAndSignalsWithoutReadingStateBack()
    {
        var session = new AdvisorSession("team", "chat", Folder);
        var model = new Model("Opening plan", "CONTINUE", "Use the date filter");
        var run = session.StartRun(Enabled with { Intervention = new(ConsecutiveFailures: 1) },
            model.Ask, "report.csv", "private-guidance");
        await run.BeforeStepAsync([User()], []);
        await run.BeforeStepAsync([User(), Failure("one")], []);
        await run.ConsultAsync(Question());
        Assert.False(session.TranscriptWriteFailed);
        var path = session.TranscriptPath!;
        Assert.True(File.Exists(path));
        var json = JsonElement.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal("team", json.GetProperty("agentId").GetString());
        Assert.Equal("chat", json.GetProperty("chatId").GetString());
        Assert.Equal("Opening plan", json.GetProperty("plan").GetString());
        Assert.Equal(1, json.GetProperty("consultsUsed").GetInt32());
        var exchanges = json.GetProperty("exchanges");
        Assert.Equal(3, exchanges.GetArrayLength());
        Assert.Equal("plan", exchanges[0].GetProperty("purpose").GetString());
        Assert.Equal("continue", exchanges[1].GetProperty("verdict").GetString());
        Assert.Equal("consecutive", exchanges[1].GetProperty("trigger").GetProperty("reason").GetString());
        Assert.Equal(10, exchanges[2].GetProperty("usage").GetProperty("inputTokens").GetInt32());
        Assert.DoesNotContain("private-guidance", json.GetRawText());
        Assert.Single(Directory.GetFiles(Folder, "*", SearchOption.AllDirectories));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Folder));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(path)!));
        }
        var fresh = new AdvisorSession("team", "chat", Folder);
        Assert.Empty(fresh.Plan);
        Assert.Equal(0, fresh.ConsultsUsed);
        Assert.Empty(fresh.Transcript.Exchanges);
        session.Reset();
        var cleared = JsonElement.Parse(await File.ReadAllTextAsync(path));
        Assert.Empty(cleared.GetProperty("plan").GetString()!);
        Assert.Equal(0, cleared.GetProperty("exchanges").GetArrayLength());
    }

    [Fact]
    public void InvalidUnicodeCannotAliasAnotherScope()
    {
        Assert.Throws<ArgumentException>(() => new AdvisorSession("team", "\uD800", Folder));
        Assert.Throws<ArgumentException>(() => new AdvisorSession("\uDC00", "chat", Folder));
        Assert.NotEqual(new AdvisorSession("team", "💡", Folder).TranscriptPath,
            new AdvisorSession("team", "\uFFFD", Folder).TranscriptPath);
    }

    [Fact]
    public async Task SimilarIdsAndRelativeSegmentsCannotCrossAgentOrChatScopes()
    {
        var sessions = new[]
        {
            new AdvisorSession("../team", "../chat", Folder), new AdvisorSession(".._team", "../chat", Folder),
            new AdvisorSession("../team", ".._chat", Folder), new AdvisorSession("../TEAM", "../chat", Folder)
        };
        for (int i = 0; i < sessions.Length; i++)
        {
            var run = sessions[i].StartRun(Enabled, new Model("plan-" + i).Ask);
            await run.BeforeStepAsync([User()], []);
            Assert.StartsWith(Folder + Path.DirectorySeparatorChar, sessions[i].TranscriptPath!);
            Assert.DoesNotContain("../", sessions[i].TranscriptPath!);
        }
        Assert.Equal(4, sessions.Select(state => state.TranscriptPath).Distinct().Count());
        sessions[1].Reset();
        foreach (var state in sessions)
        {
            var saved = JsonElement.Parse(await File.ReadAllTextAsync(state.TranscriptPath!));
            Assert.Equal(state.Plan, saved.GetProperty("plan").GetString());
            Assert.Equal(state.AgentId, saved.GetProperty("agentId").GetString());
            Assert.Equal(state.ChatId, saved.GetProperty("chatId").GetString());
        }
    }

    [Fact]
    public async Task WithoutAStorageRootOnlyMemoryChangesAndTheWindowStaysBounded()
    {
        var session = Session();
        var run = session.StartRun(Enabled with { MaxConsults = 100 }, new Model("A short answer").Ask);
        for (int i = 0; i < 80; i++)
            await run.ConsultAsync(Question("Question " + i));
        var snapshot = session.Transcript;
        Assert.Null(session.TranscriptPath);
        Assert.Empty(Directory.GetFileSystemEntries(_root.FullName));
        Assert.Equal(80, snapshot.ConsultsUsed);
        Assert.Equal(64, snapshot.Exchanges.Count);
        Assert.Equal("Question 16", snapshot.Exchanges[0].Question);
        Assert.Equal("Question 79", snapshot.Exchanges[^1].Question);
        session.Reset();
        Assert.Equal(64, snapshot.Exchanges.Count);
        Assert.Empty(session.Transcript.Exchanges);
    }

    [Fact]
    public async Task EntryAndSnapshotSizesStayBoundedEvenWithLongReplies()
    {
        var session = new AdvisorSession("agent", "long", Folder);
        var model = new Model(new string('f', 30000));
        var run = session.StartRun(Enabled, model.Ask);
        var plan = await run.BeforeStepAsync([User(new string('x', 50000))], []);
        Assert.InRange(plan!.Text.Length, 1, 8192);
        for (int i = 0; i < 24; i++)
            await run.ConsultAsync(Question(new string('y', 1500)));
        Assert.False(session.TranscriptWriteFailed);
        Assert.InRange(session.Transcript.Exchanges.Count, 1, 23);
        Assert.InRange(new FileInfo(session.TranscriptPath!).Length, 1, 1024 * 1024);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("agent")]
    [InlineData("file")]
    public async Task LinkedStorageFailsWithoutBreakingTheWorkerOrTouchingTargets(string mode)
    {
        if (OperatingSystem.IsWindows())
            return;
        var session = new AdvisorSession("agent", "chat", Folder);
        string outside = Path.Combine(_root.FullName, "other");
        Directory.CreateDirectory(outside);
        string target = Path.Combine(outside, "notes.md");
        await File.WriteAllTextAsync(target, "untouched");
        if (mode == "root")
            Directory.CreateSymbolicLink(Folder, outside);
        else
        {
            Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string subfolder = Path.GetDirectoryName(session.TranscriptPath!)!;
            if (mode == "agent")
                Directory.CreateSymbolicLink(subfolder, outside);
            else
            {
                Directory.CreateDirectory(subfolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.CreateSymbolicLink(session.TranscriptPath!, target);
            }
        }
        var decision = await session.StartRun(Enabled, new Model("Plan A").Ask).BeforeStepAsync([User()], []);
        Assert.True(decision!.Inject);
        Assert.True(session.TranscriptWriteFailed);
        session.Reset();
        Assert.Equal("untouched", await File.ReadAllTextAsync(target));
        Assert.Single(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task ReadOnlyMetadataFailureStillYieldsAdvice()
    {
        await File.WriteAllTextAsync(Folder, "existing");
        var session = new AdvisorSession("agent", "chat", Folder);
        var decision = await session.StartRun(Enabled, new Model("Plan A").Ask).BeforeStepAsync([User()], []);
        Assert.True(decision!.Inject);
        Assert.Equal("Plan A", session.Plan);
        Assert.True(session.TranscriptWriteFailed);
        Assert.Equal("existing", await File.ReadAllTextAsync(Folder));
    }

    public void Dispose() => _root.Delete(recursive: true);
}