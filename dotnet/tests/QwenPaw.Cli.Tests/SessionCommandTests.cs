using QwenPaw.Host;

namespace QwenPaw.Cli.Tests;

public sealed partial class ProfileCommandTests
{
    [Fact]
    public async Task SessionCleanupUsesFreshExplicitPairsAcrossProcessesAndChecksTheWholeListBeforeDeletion()
    {
        string first;
        string second;
        string keep;
        await using (var app = new PawHost(Profile))
        {
            first = app.CreateChat("default", "Meeting notes").Id;
            second = app.CreateChat("default", "Weekly meeting").Id;
            keep = app.CreateChat("default", "Keep this one").Id;
        }
        var list = await CliAsync("sessions", "list", "--name", "MEET", "--channel", "console", "--user", "LOCAL",
            "--created", "--ascending");
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        var tokens = list.GetProperty("rows").EnumerateArray().ToDictionary(
            item => item.GetProperty("chat").GetProperty("id").GetString()!,
            item => item.GetProperty("revision").GetString()!);
        Assert.Equal(2, tokens.Count);
        Assert.DoesNotContain(keep, tokens.Keys);

        var missing = await RunCliAsync(false, "sessions", "delete", first, tokens[first]);
        Assert.Contains("--confirm", missing.GetString());
        var duplicate = await RunCliAsync(false, "sessions", "delete", first, tokens[first], first, tokens[first], "--confirm");
        Assert.Contains("only once", duplicate.GetString());
        await using (var app = new PawHost(Profile))
            app.Store.UpdateChatDetails(app.Chat(second), name: "Meeting rescheduled");
        var stale = await RunCliAsync(false, "sessions", "delete", first, tokens[first], second, tokens[second], "--confirm");
        Assert.Contains("changed", stale.GetString());

        var again = await CliAsync("sessions", "list", "--name", "rescheduled", "--limit", "1");
        var fresh = again.GetProperty("rows")[0].GetProperty("revision").GetString()!;
        Assert.NotEqual(tokens[second], fresh);
        var deleted = await CliAsync("sessions", "delete", first, tokens[first], second, fresh, "--confirm");
        Assert.Equal(2, deleted.GetArrayLength());
        Assert.All(deleted.EnumerateArray(), entry => Assert.True(entry.GetProperty("deleted").GetBoolean()));
        await using var saved = new PawHost(Profile);
        Assert.Equal(keep, Assert.Single(saved.Store.Chats("default", true)).Id);
    }
}
