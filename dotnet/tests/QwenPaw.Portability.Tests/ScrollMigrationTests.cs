using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed class ScrollMigrationTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("paw-scroll-import-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Source => Path.Combine(root.FullName, "upstream");
    private string Target => Path.Combine(root.FullName, "native");
    private MigrationPlan Preview() => UpstreamMigration.Preview(Source, Token);
    private MigrationReport Apply(MigrationPlan plan) => UpstreamMigration.Apply(Source, Target, plan.Fingerprint, Token);

    private string Put(string path, string content)
    {
        var file = Path.Combine(Source, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    private void Agent(string light) =>
        Put("agent.json", """{"id":"solo","running":{"light_context_config":""" + light + "}}");

    [Fact]
    public void ReviewedSettingsPreserveOldTranscriptsAndNeverBindProvidersOrPrivileges()
    {
        const string profile = """
            {
              "id": "solo", "name": "Research", "backend": "qwenpaw",
              "running": {
                "context_manager_backend": "light",
                "light_context_config": {
                  "strategy": "scroll",
                  "context_compact_config": {
                    "enabled": true, "compact_threshold_ratio": 0.73, "reserve_threshold_ratio": 0.17
                  },
                  "scroll_config": {
                    "db_filename": "../../private-value.db", "summary_timeout_seconds": 82.75,
                    "history_retention_days": 14, "repl_timeout_s": 87, "allow_unsandboxed": true,
                    "offload_dialog": true, "tool_output_token_cap": 3000,
                    "summary_provider_id": "private-value", "enable_history_queries": true,
                    "allow_cross_agent_recall": true, "command": "private-value"
                  },
                  "tool_result_pruning_config": {
                    "enabled": true, "pruning_recent_msg_max_bytes": 41327, "offload_retention_days": 99
                  },
                  "visual_compact_config": {"enabled": true},
                  "decision_compact_config": {"enabled": true}
                }
              }
            }
            """;
        var metadata = Put("agent.json", profile);
        Put("chats.json", """{"chats":[{"id":"past","session_id":"abc","name":"Earlier notes"}]}""");
        using (var sqlite = new SqliteConnection($"Data Source={Path.Combine(Source, "history.db")};Pooling=False"))
        {
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = """
                CREATE TABLE conversation_history(
                    seq INTEGER PRIMARY KEY, session_id TEXT, kind TEXT, role TEXT, content TEXT, created_at TEXT);
                INSERT INTO conversation_history VALUES
                    (1, 'abc', 'context_msg', 'user', 'Remember the owl', '2001-01-01T10:00:00Z'),
                    (2, 'abc', 'model_turn', 'assistant', 'A barn owl', '2001-01-01T10:01:00Z');
                """;
            command.ExecuteNonQuery();
        }

        var plan = Preview();
        Assert.Equal(1, plan.ScrollSettings);
        Assert.Equal(2, Assert.Single(plan.Agents).Messages);
        var expected = new MigrationScroll("agent.json", true, .73, .17, true, 82.75, 14, 41327);
        Assert.Equal(expected, plan.Agents[0].Scroll);
        Assert.Equal(plan.Fingerprint, Preview().Fingerprint);
        Assert.DoesNotContain("private-value", JsonSerializer.Serialize(plan));
        Assert.Contains(plan.Warnings, x => x.Contains("custom history path"));
        Assert.Contains(plan.Warnings, x => x.Contains("tool_output_token_cap"));
        Assert.Contains(plan.Warnings, x => x.Contains("Python"));
        Assert.False(Directory.Exists(Target));

        var report = Apply(plan);
        Assert.Equal(1, report.ScrollSettings);
        Assert.Equal(2, report.Messages);
        Assert.Equal(profile, File.ReadAllText(metadata));
        Assert.DoesNotContain("private-value", JsonSerializer.Serialize(report));
        using var store = new PawStore(Target);
        var settings = ScrollOptions.Load(store, "solo");
        settings.Validate();
        Assert.Equal(new ScrollOptions(TriggerRatio: .73, ReserveRatio: .17, SummaryTimeoutSeconds: 82.75,
            ToolPreviewBytes: 41327, HistoryRetentionDays: 14), settings);
        Assert.False(settings.AllowCrossAgentRecall);
        Assert.False(settings.EnableHistoryQueries);
        Assert.Null(settings.SummaryProviderId);
        Assert.DoesNotContain("private-value", store.Setting("scroll-options:solo")!);
        Assert.Null(store.Setting("decision-model:solo"));
        Assert.Null(store.Setting("visual:solo"));
        Assert.Equal("qwenpaw-local", Assert.Single(store.Providers()).Id);
        Assert.All(store.Agents(), x => Assert.False(x.ToolsEnabled || x.ShellEnabled));
        Assert.Equal(["Remember the owl", "A barn owl"], store.History("past").Select(x => x.Text));
    }

    [Fact]
    public void RootFallbackOnlyAppliesWhenTheAgentFileIsAbsent()
    {
        Put("config.json", """
            {
              "agents": {
                "active_agent": "separate",
                "profiles": {
                  "legacy": {"id":"legacy","workspace_dir":"workspaces/legacy"},
                  "separate": {"id":"separate","workspace_dir":"workspaces/separate"},
                  "minimal": {"id":"minimal","workspace_dir":"workspaces/minimal"}
                },
                "running": {
                  "light_context_config": {
                    "strategy":"scroll",
                    "context_compact_config":{"compact_threshold_ratio":0.65,"reserve_threshold_ratio":0.19},
                    "scroll_config":{"summary_timeout_seconds":90.5,"history_retention_days":0},
                    "tool_result_pruning_config":{"pruning_recent_msg_max_bytes":24000}
                  }
                }
              }
            }
            """);
        Put("workspaces/legacy/MEMORY.md", "Legacy profile");
        Put("workspaces/separate/agent.json", """
            {"id":"separate","running":{"light_context_config":{"scroll_config":{"history_retention_days":7}}}}
            """);
        Put("workspaces/minimal/agent.json", """{"id":"minimal","running":{"max_iters":8}}""");
        var plan = Preview();
        var agents = plan.Agents.ToDictionary(x => x.Id);
        Assert.Equal(2, plan.ScrollSettings);
        Assert.Equal(new MigrationScroll("config.json", true, .65, .19, true, 90.5, 0, 24000), agents["legacy"].Scroll);
        Assert.Equal(new MigrationScroll("agent.json", true, .8, .1, true, 300, 7, 50000), agents["separate"].Scroll);
        Assert.Null(agents["minimal"].Scroll);

        Assert.Equal(2, Apply(plan).ScrollSettings);
        using var store = new PawStore(Target);
        Assert.Equal("separate", store.Setting("active-agent"));
        Assert.Equal(0, ScrollOptions.Load(store, "legacy").HistoryRetentionDays);
        Assert.Equal(.65, ScrollOptions.Load(store, "legacy").TriggerRatio);
        Assert.Equal(new ScrollOptions(HistoryRetentionDays: 7), ScrollOptions.Load(store, "separate"));
        Assert.Null(store.Setting("scroll-options:minimal"));
    }

    [Fact]
    public void LegacySingleAgentSettingsWithoutARegistryCanBeReviewed()
    {
        Put("config.json", """{"agents":{"running":{"light_context_config":{}}}}""");
        var review = Preview();
        var agent = Assert.Single(review.Agents);
        Assert.Equal("default", agent.Id);
        Assert.Equal(new MigrationScroll("config.json", true, .8, .1, true, 300, 30, 50000), agent.Scroll);
        Apply(review);
        using var store = new PawStore(Target);
        Assert.Equal(new ScrollOptions(HistoryRetentionDays: 30), ScrollOptions.Load(store, "default"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangesToEitherReviewedSettingsFileRequireANewPreview(bool rootConfig)
    {
        var relative = rootConfig ? "config.json" : "agent.json";
        var original = rootConfig
            ? """{"agents":{"running":{"light_context_config":{"scroll_config":{"history_retention_days":11}}}}}"""
            : """{"id":"solo","running":{"light_context_config":{"scroll_config":{"history_retention_days":11}}}}""";
        var path = Put(relative, original);
        var initial = Preview();
        var time = File.GetLastWriteTimeUtc(path);
        Put(relative, original.Replace(":11", ":22", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, time);
        Assert.Throws<InvalidDataException>(() => Apply(initial));
        Assert.False(Directory.Exists(Target));
        Assert.Empty(root.EnumerateDirectories(".qwenpaw-transfer-*"));
        var next = Preview();
        Assert.NotEqual(initial.Fingerprint, next.Fingerprint);
        Assert.Equal(22, Assert.Single(next.Agents).Scroll!.HistoryRetentionDays);
        Apply(next);
        using var store = new PawStore(Target);
        Assert.Equal(22, ScrollOptions.Load(store, next.Agents[0].Id).HistoryRetentionDays);
    }

    [Theory]
    [InlineData("""{"strategy":"native"}""", false, false, 0)]
    [InlineData("""{"strategy":"native","scroll_config":{"history_retention_days":5}}""", false, false, 5)]
    [InlineData("""{"strategy":"scroll"}""", true, true, 30)]
    [InlineData("""{"strategy":"scroll","context_compact_config":{"enabled":false}}""", true, true, 30)]
    [InlineData("""{"scroll_config":{"generate_summaries":false,"history_retention_days":36500}}""", true, false, 36500)]
    public void StrategyAndExplicitOptionsArePersisted(string light, bool enabled, bool summaries, int days)
    {
        Agent(light);
        var plan = Preview();
        Assert.Equal(new MigrationScroll("agent.json", enabled, .8, .1, summaries, 300, days, 50000),
            Assert.Single(plan.Agents).Scroll);
        Apply(plan);
        using var store = new PawStore(Target);
        Assert.Equal(new ScrollOptions(Enabled: enabled, GenerateSummaries: summaries, HistoryRetentionDays: days),
            ScrollOptions.Load(store, "solo"));
    }

    [Fact]
    public void UpstreamReserveAdjustmentAndDisabledPruningAreReviewedAndPreserved()
    {
        Agent("""
            {"context_compact_config":{"compact_threshold_ratio":0.1,"reserve_threshold_ratio":0.3},
             "scroll_config":{"summary_timeout_seconds":3600},
             "tool_result_pruning_config":{"enabled":false,"pruning_recent_msg_max_bytes":4000000}}
            """);
        var plan = Preview();
        var value = Assert.Single(plan.Agents).Scroll!;
        Assert.Equal(.1 - .000001, value.ReserveRatio);
        Assert.Equal(3600, value.SummaryTimeoutSeconds);
        Assert.Equal(4_000_000, value.ToolPreviewBytes);
        Assert.False(value.PruneToolResults);
        Assert.Contains(plan.Warnings, warning => warning.Contains("overlapping"));
        Assert.Contains(plan.Warnings, warning => warning.Contains("disabled tool pruning"));
        Apply(plan);
        using var store = new PawStore(Target);
        Assert.Equal(value.ReserveRatio, ScrollOptions.Load(store, "solo").ReserveRatio);
        Assert.False(ScrollOptions.Load(store, "solo").PruneToolResults);
    }

    [Fact]
    public void ExternalBackendDoesNotActivateNativeRecallOrSummaries()
    {
        Put("agent.json", """
            {"id":"solo","backend":"external","running":{"light_context_config":{"strategy":"scroll"}}}
            """);
        var plan = Preview();
        var scroll = Assert.Single(plan.Agents).Scroll!;
        Assert.False(scroll.Enabled || scroll.GenerateSummaries);
        Assert.Equal(0, scroll.HistoryRetentionDays);
        Apply(plan);
        using var store = new PawStore(Target);
        Assert.False(ScrollOptions.Load(store, "solo").Enabled);
    }

    [Fact]
    public void CurrentCatalogAndTranscriptRemainAuthoritativeWithAnExplicitRetentionWindow()
    {
        Agent("""{"strategy":"scroll","scroll_config":{"history_retention_days":1}}""");
        Put("chats.json", """
            {"version":1,"chats":[{"id":"current","session_id":"session","user_id":"user","channel":"console"}]}
            """);
        Sqlite("transcript_catalog.db", """
            CREATE TABLE transcript_files(session_id TEXT, user_id TEXT, channel TEXT, storage_id TEXT);
            INSERT INTO transcript_files VALUES ('session','user','console','picked');
            """);
        Directory.CreateDirectory(Path.Combine(Source, "transcripts"));
        Sqlite("transcripts/picked.db", """
            PRAGMA application_id=0x51504345;
            PRAGMA user_version=1;
            CREATE TABLE transcript_sessions(session_id TEXT, user_id TEXT, channel TEXT, storage_id TEXT);
            INSERT INTO transcript_sessions VALUES ('session','user','console','picked');
            CREATE TABLE transcript_turns(session_id TEXT, turn_id TEXT, turn_seq INTEGER, status TEXT, created_at TEXT, finished_at TEXT);
            INSERT INTO transcript_turns VALUES ('session','round',1,'completed','2022-10-12T10:00:00Z','2022-10-12T10:00:30Z');
            CREATE TABLE projection_turn_usage(session_id TEXT, turn_id TEXT, usage_json TEXT);
            CREATE TABLE transcript_messages(session_id TEXT, turn_id TEXT, message_id TEXT, ordinal INTEGER, role TEXT,
                payload_json TEXT, created_at TEXT DEFAULT '2022-10-12T10:00:00Z', superseded_at TEXT);
            CREATE VIEW transcript_message_payloads AS SELECT * FROM transcript_messages;
            INSERT INTO transcript_messages(session_id,turn_id,message_id,ordinal,role,payload_json) VALUES
                ('session','round','a',1,'user','{"type":"message","content":[{"type":"text","text":"Which owl?"}]}'),
                ('session','round','b',2,'assistant','{"type":"message","content":[{"type":"text","text":"Barn owl ⟦ owl ⟧"}]}');
            """);

        var plan = Preview();
        var entry = Assert.Single(plan.Agents);
        Assert.Equal(1, entry.Scroll!.HistoryRetentionDays);
        Assert.Equal(2, entry.Messages);
        Assert.Contains("transcripts/", entry.Files);
        Assert.Contains("transcript_catalog.db", entry.Files);
        Apply(plan);
        using var store = new PawStore(Target);
        Assert.Equal("picked", Assert.Single(store.Chats("solo")).StorageId);
        Assert.Equal(["Which owl?", "Barn owl ⟦ owl ⟧"], store.History("current").Select(x => x.Text));
        Assert.Equal(1, ScrollOptions.Load(store, "solo").HistoryRetentionDays);

        void Sqlite(string path, string sql)
        {
            using var db = new SqliteConnection($"Data Source={Path.Combine(Source, path)};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    public void Dispose() => root.Delete(recursive: true);
}
