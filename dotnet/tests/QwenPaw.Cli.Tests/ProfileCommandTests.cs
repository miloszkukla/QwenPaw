using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Scroll;

namespace QwenPaw.Cli.Tests;

public sealed partial class ProfileCommandTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("paw-cli-test-");
    private string Profile => Path.Combine(_home.FullName, "native");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LegacyHistoryAndScrollPolicySurviveMigrationAndIndependentLookups()
    {
        var source = _home.CreateSubdirectory("legacy").FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "agent.json"), """
            {"id":"solo","name":"Research","backend":"qwenpaw","running":{
              "context_manager_backend":"light","light_context_config":{"strategy":"scroll",
              "tool_result_pruning_config":{"enabled":false,"pruning_recent_msg_max_bytes":1300},
              "scroll_config":{"summary_timeout_seconds":82.75,"history_retention_days":0,
                "allow_cross_agent_recall":true,"enable_history_queries":true}}}}
            """, Token);
        await File.WriteAllTextAsync(Path.Combine(source, "chats.json"),
            """{"chats":[{"id":"past","session_id":"verify","name":"Earlier notes"}]}""", Token);
        var db = Path.Combine(source, "history.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE conversation_history(
                    seq INTEGER PRIMARY KEY, session_id TEXT, kind TEXT, role TEXT, content TEXT, created_at TEXT);
                INSERT INTO conversation_history VALUES
                    (1,'verify','context_msg','user','Remember the OWL-6419','2001-01-01T10:00:00Z'),
                    (2,'verify','model_turn','assistant','A barn owl','2001-01-01T10:01:00Z');
                """;
            command.ExecuteNonQuery();
        }
        byte[] before = await File.ReadAllBytesAsync(db, Token);
        var preview = await CliAsync("profile", "preview", source);
        Assert.False(Directory.Exists(Profile));
        var review = preview.GetProperty("fingerprint").GetString()!;
        var report = await CliAsync("profile", "migrate", source, Profile, review);
        Assert.Equal(2, report.GetProperty("messages").GetInt32());

        var options = await CliAsync("--agent", "solo", "scroll");
        Assert.False(options.GetProperty("prune_tool_results").GetBoolean());
        Assert.Equal(1300, options.GetProperty("tool_preview_bytes").GetInt32());
        Assert.Equal(82.75, options.GetProperty("summary_timeout_seconds").GetDouble());
        Assert.False(options.GetProperty("allow_cross_agent_recall").GetBoolean());
        Assert.False(options.GetProperty("enable_history_queries").GetBoolean());

        async Task<string> SearchAsync(string date) =>
            (await CliAsync("--agent", "solo", "history", "past", "search", "--on", date, "--kind", "context_msg",
                "--session", "verify", "--json")).GetProperty("text").GetString()!;
        var text = await SearchAsync("2001-01-01");
        Assert.Contains("OWL-6419", text);
        Assert.Contains("A barn owl", text);
        Assert.DoesNotContain("OWL-6419", await SearchAsync("2002-01-01"));
        await CliAsync("--agent", "solo", "scroll", "retention", "30");
        Assert.DoesNotContain("OWL-6419", await SearchAsync("2001-01-01"));
        await CliAsync("--agent", "solo", "scroll", "retention", "0");
        Assert.Contains("OWL-6419", await SearchAsync("2001-01-01"));
        Assert.Equal(before, await File.ReadAllBytesAsync(db, Token));
    }

    [Fact]
    public async Task ExactToolResultsPagesAndDateArithmeticAreUsableWithoutAModel()
    {
        string id;
        await using (var host = new PawHost(Profile))
        {
            new ScrollOptions(RecallPageBytes: 512).Save(host.Store, "default");
            id = host.CreateChat("default", "Tool results").Id;
            foreach (var value in new[] { "Earlier", "Later" })
            {
                host.Store.Append(id, new(Role.User, "Read notes"));
                host.Store.Append(id, new(Role.Assistant, "", [new("reused", "read_file", "{}")]));
                host.Store.Append(id, new(Role.Tool, value, ToolCallId: "reused", ToolName: "read_file"));
                host.Store.Append(id, new(Role.Assistant, "Finished"));
            }
            host.Store.Append(id, new(Role.User, "start " + new string('x', 610) + " end"));
        }

        var first = await CliAsync("history", id, "tool", "reused", "--seq", "3", "--json");
        Assert.Contains("Earlier", first.GetProperty("text").GetString());
        Assert.DoesNotContain("Later", first.GetProperty("text").GetString());
        var latest = await CliAsync("history", id, "tool", "reused", "--json");
        Assert.Contains("Later", latest.GetProperty("text").GetString());
        var page = await CliAsync("history", id, "expand", "9", "--json");
        Assert.Contains("start ", page.GetProperty("text").GetString());
        var second = await CliAsync("history", id, "expand", "9", "--cursor", page.GetProperty("next_cursor").GetString()!, "--json");
        Assert.Contains(" end", second.GetProperty("text").GetString());
        var dates = await CliAsync("history", id, "days", "2024-02-28", "2024-03-01", "--inclusive", "--json");
        Assert.EndsWith(" = 3", dates.GetProperty("text").GetString());
    }

    [Fact]
    public async Task BuiltInToolChangesPersistPerAgentWhileIndependentGatesRemainInEffect()
    {
        await using (var host = new PawHost(Profile))
        {
            host.Store.CreateAgent(host.CurrentAgent with { Id = "secondary" });
        }
        static JsonElement Item(JsonElement catalog, string id) =>
            Assert.Single(catalog.GetProperty("tools").EnumerateArray(), t => t.GetProperty("id").GetString() == id);
        var updated = await CliAsync("tools", "disable", "write_file");
        Assert.False(Item(updated, "write_file").GetProperty("enabled").GetBoolean());
        var searched = await CliAsync("tools", "list", "write_file");
        Assert.False(Item(searched, "write_file").GetProperty("enabled").GetBoolean());
        var other = await CliAsync("--agent", "secondary", "tools", "list", "write_file");
        Assert.True(Item(other, "write_file").GetProperty("enabled").GetBoolean());
        var disabled = await CliAsync("tools", "disable-all");
        Assert.All(disabled.GetProperty("tools").EnumerateArray(), tool => Assert.False(tool.GetProperty("enabled").GetBoolean()));
        var restored = await CliAsync("tools", "enable-all");
        Assert.All(restored.GetProperty("tools").EnumerateArray(), tool => Assert.True(tool.GetProperty("enabled").GetBoolean()));
        var shell = Item(restored, "execute_shell_command");
        Assert.True(shell.GetProperty("requires_approval").GetBoolean());
        Assert.Equal("shell", shell.GetProperty("availability").GetString());
    }

    [Fact]
    public async Task ReopenedChatsKeepTheCodexEffortSeparateFromTheProviderDefault()
    {
        string id;
        await using (var host = new PawHost(Profile)) id = host.CreateChat("default", providerId: "codex").Id;
        var chosen = await CliAsync("chats", "reasoning", id, "high");
        Assert.Equal("codex", chosen.GetProperty("provider_id").GetString());
        Assert.Equal("high", chosen.GetProperty("effort").GetString());
        var persisted = await CliAsync("chats", "reasoning", id);
        Assert.Equal("high", persisted.GetProperty("effective_effort").GetString());
        var reset = await CliAsync("chats", "reasoning", id, "--default");
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("effort").ValueKind);
        Assert.Equal("max", reset.GetProperty("effective_effort").GetString());
        await using var saved = new PawHost(Profile);
        Assert.Equal("codex", saved.Chat(id).ProviderId);
        Assert.Null(saved.Chat(id).ReasoningPreferences);
        Assert.Empty(saved.Store.Runs());
    }

    private Task<JsonElement> CliAsync(params string[] args) => RunCliAsync(true, args);

    private async Task<JsonElement> RunCliAsync(bool success, params string[] args)
    {
        var host = Path.GetFullPath(OperatingSystem.IsWindows() ? "../../../dotnet.exe" : "../../../dotnet",
            RuntimeEnvironment.GetRuntimeDirectory());
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false, WorkingDirectory = _home.FullName, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        foreach (var name in new[] { "HOME", "USERPROFILE", "TMP", "TEMP", "TMPDIR", "DOTNET_CLI_HOME" })
            start.Environment[name] = _home.FullName;
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["CODEX_BINARY"] = Path.Combine(_home.FullName, "missing-codex");
        string tests = typeof(ProfileCommandTests).Assembly.Location;
        foreach (var arg in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(tests, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(tests, ".deps.json"), typeof(Program).Assembly.Location, "--profile", Profile })
            start.ArgumentList.Add(arg);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Failed to start the CLI.");
        try
        {
            child.StandardInput.Close();
            var output = child.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = child.StandardError.ReadToEndAsync(limit.Token);
            await child.WaitForExitAsync(limit.Token);
            string diagnostics = await errors;
            if (!success)
            {
                Assert.Equal(1, child.ExitCode);
                Assert.NotEmpty(diagnostics);
                return JsonSerializer.SerializeToElement(diagnostics);
            }
            Assert.True(child.ExitCode == 0, diagnostics);
            return JsonElement.Parse(await output);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    public void Dispose() => _home.Delete(true);
}
