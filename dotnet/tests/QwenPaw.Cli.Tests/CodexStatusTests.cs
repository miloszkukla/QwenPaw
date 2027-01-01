using System.Text.Json;
using QwenPaw.Host;

namespace QwenPaw.Cli.Tests;

public sealed partial class ProfileCommandTests
{
    [Fact]
    public async Task CodexLoginStatusUsesTheCliWithoutSigningInOrCreatingConversationState()
    {
        var result = await CliAsync("auth", "model", "codex", "status");
        Assert.Equal("codex", result.GetProperty("provider_id").GetString());
        Assert.Equal("codex_cli", result.GetProperty("source").GetString());
        Assert.Equal("missing_cli", result.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("method").ValueKind);
        Assert.DoesNotContain(_home.FullName, result.GetRawText());
        foreach (var action in new[] { "login", "logout" })
        {
            var failure = await RunCliAsync(false, "auth", "model", "codex", action);
            Assert.Contains("Codex CLI", failure.GetString());
        }
        await using var saved = new PawHost(Profile);
        Assert.Null(saved.Accounts.Selected("default", "codex"));
        Assert.Empty(saved.Store.Runs());
        Assert.Empty(saved.Store.Chats("default", includeArchived: true));
    }
}
