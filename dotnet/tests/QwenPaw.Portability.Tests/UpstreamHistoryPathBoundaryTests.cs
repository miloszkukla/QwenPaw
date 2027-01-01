using System.Runtime.InteropServices;
using System.Text.Json;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed partial class UpstreamHistoryPathTests
{
    [Theory]
    [InlineData("../canary.db")]
    [InlineData("state/../canary.db")]
    [InlineData(@"state\..\canary.db")]
    [InlineData("/absolute/canary.db")]
    [InlineData(@"C:\canary.db")]
    [InlineData(@"D:canary.db")]
    [InlineData(@"\\host\share\canary.db")]
    [InlineData("//host/share/canary.db")]
    [InlineData("~/canary.db")]
    [InlineData("~someone/canary.db")]
    [InlineData("$HOME/canary.db")]
    [InlineData("%USERPROFILE%/canary.db")]
    [InlineData("file:canary.db")]
    [InlineData("state/canary.db:alternate.db")]
    [InlineData("canary.db?immutable=1")]
    [InlineData("state/canary.db-wal")]
    [InlineData("canary.db/")]
    [InlineData("canary.db/.")]
    [InlineData("canary.db.db")]
    [InlineData("canary.json")]
    [InlineData("canary.md")]
    [InlineData("canary/COM1.db")]
    [InlineData("canary/con.sqlite")]
    [InlineData("CANARY./file.db")]
    [InlineData("state./canary.db")]
    [InlineData("state /canary.db")]
    [InlineData("canary/evt .db")]
    [InlineData("canary/\0file.db")]
    [InlineData("canary/\u202Efile.db")]
    [InlineData("canary/．hidden.db")]
    [InlineData("canary/../history.db")]
    [InlineData(".qwenpaw/canary.db")]
    [InlineData(".env/canary.db")]
    [InlineData("workspaces/canary/events.sqlite")]
    [InlineData("transcripts/canary.db")]
    [InlineData("sessions/canary.db")]
    [InlineData("canary/transcript_catalog.db")]
    [InlineData("canary/inbox.db")]
    [InlineData("canary/qwenpaw.db")]
    [InlineData("skills/canary.db")]
    [InlineData("plugins/canary.db")]
    [InlineData("passwords/canary.db")]
    [InlineData("canary.api-key.db")]
    [InlineData("canary-secret.sqlite3")]
    [InlineData("canary_auth.db")]
    [InlineData("accessToken/canary.db")]
    [InlineData("clientSecret/canary.db")]
    [InlineData("canary-bearer.db")]
    [InlineData("credentials/canary.db")]
    [InlineData("canary/keys.sqlite3")]
    [InlineData("cookie/canary.sqlite3")]
    [InlineData("canary/ghp_00000000000000000000000000.db")]
    [InlineData("sk-canary000000000000000000000000.db")]
    public void RejectedSettingsAreRedactedAndRetainTheSafeStandardFallback(string bad)
    {
        Agent(bad);
        Database("history.db", "safe default");
        var before = Stamp();
        var plan = Preview();
        Assert.Contains("history.db", Assert.Single(plan.Agents).Files);
        Assert.Contains(plan.Warnings, x => x.Contains("custom history path") && x.Contains("db_filename") &&
            x.Contains("writer") && x.Contains("agent.json") && x.Contains("history.db"));
        Assert.DoesNotContain("canary", JsonSerializer.Serialize(plan), StringComparison.OrdinalIgnoreCase);
        var report = Apply(plan);
        Assert.DoesNotContain("canary", JsonSerializer.Serialize(report), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, Stamp());
        using var store = new PawStore(Target);
        Assert.Equal(["safe default"], Messages(store));
    }

    [Fact]
    public void NonStringOrEmptySettingsReportTheExpectedFieldAndSkipExternalData()
    {
        foreach (object? value in new object?[] { null, false, 1, new { data = "canary" }, "", "   ", "." })
        {
            Agent(value);
            var plan = Preview();
            Assert.Contains(plan.Warnings, x => x.Contains("db_filename") && x.Contains("history.db"));
            Assert.DoesNotContain("canary", JsonSerializer.Serialize(plan));
            Assert.Equal(0, Assert.Single(plan.Agents).Messages);
            NoPublication();
        }
    }

    [Fact]
    public void AnExistingAbsoluteDatabaseAndAnExistingParentDatabaseAreNeverSelected()
    {
        var external = Path.Combine(_root.FullName, "outside.db");
        using (var db = Open(external))
        {
            Execute(db, Schema);
            Add(db, "other owner");
        }
        byte[] expected = File.ReadAllBytes(external);
        foreach (string value in new[] { external, "../outside.db" })
        {
            Agent(value);
            var plan = Preview();
            Assert.Equal(0, Assert.Single(plan.Agents).Messages);
            Assert.DoesNotContain("outside.db", JsonSerializer.Serialize(plan));
            Assert.Equal(expected, File.ReadAllBytes(external));
        }
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("leaf")]
    [InlineData("dangling")]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public void LinkSubstitutionAfterReviewAbortsWithoutPublishing(string kind)
    {
        if (OperatingSystem.IsWindows()) return;
        Agent("state/events.db");
        string path = Database("state/events.db", "data");
        var review = Preview();
        var outside = Path.Combine(_root.FullName, "outside");
        if (kind == "parent")
        {
            var folder = Path.GetDirectoryName(path)!;
            Directory.Move(folder, outside);
            Directory.CreateSymbolicLink(folder, outside);
        }
        else
        {
            if (kind is "leaf" or "dangling")
            {
                File.Move(path, outside);
                File.CreateSymbolicLink(path, kind == "leaf" ? outside : outside + ".missing");
            }
            else
            {
                File.WriteAllText(outside, "unrelated");
                File.CreateSymbolicLink(path + kind, outside);
            }
        }
        Assert.Throws<InvalidDataException>(() => Apply(review));
        var error = Assert.Throws<InvalidDataException>(Preview);
        Assert.Contains("writer", error.Message);
        Assert.Contains("linked", error.Message);
        NoPublication();
    }

    [Theory]
    [InlineData("State/events.db")]
    [InlineData("state/EVENTS.DB")]
    [InlineData("state/ｅvents.db")]
    [InlineData("ｓtate/events.db")]
    [InlineData("state/events.db ")]
    [InlineData("state/events.db-WAL")]
    public void CaseUnicodeAndTrailingSpaceAliasesAreAmbiguousOnPortableProfiles(string second)
    {
        if (!OperatingSystem.IsLinux()) return;
        Agent("state/events.db");
        Database("state/events.db", "data");
        Put(second, "alternate");
        var error = Assert.Throws<InvalidDataException>(Preview);
        Assert.Contains("ambiguous", error.Message);
        NoPublication();
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int HardLink(string existing, string target);

    [Fact]
    public void SeparateWorkspaceNamesCannotShareALinuxDatabaseByHardLink()
    {
        if (!OperatingSystem.IsLinux()) return;
        Put("config.json", JsonSerializer.Serialize(new { agents = new { running = Running("events.db") } }));
        string path = Database("workspaces/first/events.db", "not shared");
        var second = Directory.CreateDirectory(Path.Combine(Source, "workspaces", "second"));
        Assert.Equal(0, HardLink(path, Path.Combine(second.FullName, "events.db")));
        Assert.Throws<InvalidDataException>(Preview);
        NoPublication();
    }

    [Fact]
    public void DirectoryInPlaceOfAFileIdentifiesTheAffectedAgent()
    {
        Agent("state/events.db");
        Directory.CreateDirectory(Path.Combine(Source, "state", "events.db"));
        var error = Assert.Throws<InvalidDataException>(Preview);
        Assert.Contains("writer", error.Message);
        Assert.Contains("regular", error.Message);
        NoPublication();
    }

    [Fact]
    public void RepeatedWorkspaceRegistrationsCannotGiveTwoAgentsTheSameHistory()
    {
        Put("config.json", JsonSerializer.Serialize(new
        {
            agents = new
            {
                running = Running("state/events.sqlite"),
                profiles = new
                {
                    left = new { workspace_dir = "workspaces/one" },
                    right = new { workspace_dir = "workspaces/one" }
                }
            }
        }));
        Database("workspaces/one/state/events.sqlite", "one owner");
        Assert.Throws<InvalidDataException>(Preview);
        NoPublication();
    }

    [Fact]
    public void FailureOfTheSelectedCustomDatabaseDoesNotSilentlyImportTheStandardFile()
    {
        Agent("state/events.sqlite");
        Database("history.db", "other data");
        Put("state/events.sqlite", "not a database");
        var before = Stamp();
        var error = Assert.Throws<InvalidDataException>(Preview);
        Assert.Contains("writer", error.Message);
        Assert.Contains("state/events.sqlite", error.Message);
        Assert.Equal(before, Stamp());
        NoPublication();
    }
}
