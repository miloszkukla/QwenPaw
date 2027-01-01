using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed partial class LegacyScrollResumeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-resume-scroll-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Source => Path.Combine(_root.FullName, "upstream");
    private string Target => Path.Combine(_root.FullName, "native");
    private const string Saved = "sessions/console/local_reading.json";
    private const string Generation = "reading\u001fcontext:3";
    private const string Secret = "password=synthetic-fixture-only";

    private static readonly string Markdown = """
        ## Active Task
        Prepare the north gallery.
        Status: in_progress

        ## Current State
        - The label is ready.

        ## Constraints
        - Keep both languages.

        ## Decisions
        - Use blue paper.

        ## Open Work
        - Check the receipt.
        """.ReplaceLineEndings("\n");

    private static readonly string Banner = $"""
        <system-info>
        [context compressed] Archived turns remain in conversation_history.

        ===== Tier 0 (recently compressed) =====
          [seq 2–6]
            · seq 3  ⟦ paper | chosen ⟧
            · seq 6  ⟦ label | ready ⟧

        ═══════════════ END OF ARCHIVED INDEX ═══════════════

        [archived task state]
        Exact archived content remains in conversation_history for
        sequence range 2–6. Recall that range only when exact
        wording or evidence is needed.

        {Markdown}

        The CURRENT LIVE TURN is the message(s) that follow this one.
        </system-info>
        """.ReplaceLineEndings("\n");

    private sealed record Entry(int Seq, string Id, string Role, string Text, string? Headline = null)
    {
        public object[] Blocks => [new { type = "text", text = Text, id = Id + "-block" }];
    }

    private static readonly Entry[] Entries =
    [
        new(2, "first", "user", "Prepare the north gallery. Use blue paper. Keep both languages."),
        new(3, "paper", "assistant", "I chose blue paper.\n⟦ paper | chosen ⟧", "paper | chosen"),
        new(5, "second", "user", "Check the receipt."),
        new(6, "label", "assistant", "The label is ready.\n⟦ label | ready ⟧", "label | ready"),
        new(7, "question", "user", "What remains to do?"),
        new(8, "answer", "assistant", "I will check the receipt.\n⟦ receipt | pending ⟧", "receipt | pending")
    ];

    private static JsonObject Checkpoint(bool branch)
    {
        static object Item(string text) => new
        {
            text, sources = new[] { new { type = "seq", lo = 2, hi = 6, value = (string?)null } }
        };

        static object Live(Entry row) => new
        {
            id = row.Id, role = row.Role, name = row.Role, content = row.Blocks, metadata = new { }
        };

        var block = new
        {
            seq_lo = 2, seq_hi = 6,
            lines = new[]
            {
                new object[] { 3, 3, "paper | chosen", "paper | chosen" },
                new object[] { 6, 6, "label | ready", "label | ready" }
            }
        };
        return JsonSerializer.SerializeToNode(new
        {
            _context_generation = branch ? 3 : 0,
            agent = new
            {
                state = new
                {
                    context = new object[]
                    {
                        new
                        {
                            id = "map", name = "memory", role = "user", metadata = new { qwenpaw_tag = "scroll_memory" },
                            content = new[] { new { type = "text", text = Banner } }
                        },
                        Live(Entries[4]), Live(Entries[5])
                    }
                },
                scroll = new
                {
                    synthetic_ids = new[] { "map" },
                    persisted_ids = new[] { "answer", "question" },
                    persisted_tcids = Array.Empty<string>(),
                    seq_by_tcid = new { },
                    seq_by_id = new { question = new[] { 7, 7 }, answer = new[] { 8, 8 } },
                    model_turn_seq = new { question = 7, answer = 8 },
                    model_turn_nblk = new { question = 1, answer = 1 },
                    leaf_by_id = new { answer = new object[] { 8, "receipt | pending" } },
                    index = new
                    {
                        session_id = branch ? Generation : "reading",
                        agent_id = "solo",
                        tiers = new[] { new[] { block } }
                    },
                    summary_update_failed = false,
                    continuation_summary = new
                    {
                        version = 1,
                        covered_seq = new[] { 2, 6 },
                        active_task = "Prepare the north gallery.",
                        status = "in_progress",
                        current_state = new[] { Item("The label is ready.") },
                        constraints = new[] { Item("Keep both languages.") },
                        decisions = new[] { Item("Use blue paper.") },
                        open_work = new[] { Item("Check the receipt.") }
                    }
                }
            }
        })!.AsObject();
    }

    private void Put(string relative, string data)
    {
        string path = Path.Combine(Source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, data);
    }

    private void Sql(string file, string sql, params object?[] values)
    {
        var path = Path.Combine(Source, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (i + 1), values[i] ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private JsonObject Profile(bool branch = false)
    {
        Put("agent.json", """
            {"id":"solo","name":"Reading room","running":{"context_manager_backend":"light",
              "light_context_config":{"strategy":"scroll","scroll_config":{"history_retention_days":0}}}}
            """);
        Put("chats.json", """
            {"version":1,"chats":[{"id":"work","storage_id":"pages","session_id":"reading","name":"Notes",
              "channel":"console","user_id":"local","source":"chat"}]}
            """);
        Sql("history.db", """
            CREATE TABLE conversation_history(
                seq INTEGER PRIMARY KEY AUTOINCREMENT, session_id TEXT NOT NULL, agent_id TEXT, kind TEXT NOT NULL,
                role TEXT, name TEXT, content TEXT, tool_call_id TEXT, tool_input TEXT, tool_state TEXT, headline TEXT,
                blocks TEXT, metadata TEXT, created_at TEXT, dedup_key TEXT, UNIQUE(session_id,dedup_key));
            INSERT INTO conversation_history(seq,session_id,agent_id,kind,role,content,dedup_key) VALUES
                (1,'foreign','other','context_msg','user','Foreign prefix','previous'),
                (4,'foreign','other','context_msg','user','Foreign middle','interleaved');
            """);
        foreach (var row in Entries)
            Sql("history.db", """
                INSERT INTO conversation_history(seq,session_id,agent_id,kind,role,content,headline,blocks,created_at,dedup_key)
                VALUES ($1,$2,'solo',$3,$4,$5,$6,$7,'2026-03-04T11:00:00Z',$8)
                """, row.Seq, branch ? Generation : "reading", row.Role == "user" ? "context_msg" : "model_turn",
                row.Role, row.Text, row.Headline, JsonSerializer.Serialize(row.Blocks), row.Id);
        if (branch)
            Sql("history.db", """
                UPDATE conversation_history SET session_id='reading',agent_id='solo',content='Original branch' WHERE seq=1;
                INSERT INTO conversation_history(seq,session_id,agent_id,kind,role,content,dedup_key)
                    VALUES (9,$1,'solo','context_msg','user','Later branch','later');
                """, "reading\u001fcontext:12");
        var saved = Checkpoint(branch);
        Put(Saved, saved.ToJsonString());
        return saved;
    }

    private string[] Stamp() => Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(path =>
            $"{path}\n{File.GetLastWriteTimeUtc(path):O}\n{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}").ToArray();

    private MigrationReport ReviewAndApply(int resumed, int skipped, bool trusted = true)
    {
        var original = Stamp();
        var plan = trusted ? UpstreamMigration.Preview(Source, true, Token) : UpstreamMigration.Preview(Source, Token);
        var agent = Assert.Single(plan.Agents);
        var expected = (resumed, resumed, skipped);
        Assert.Equal(expected, (agent.ResumedScrollChats, agent.ResumedScrollSummaries, agent.SkippedScrollCheckpoints));
        Assert.Equal(expected, (plan.ResumedScrollChats, plan.ResumedScrollSummaries, plan.SkippedScrollCheckpoints));
        Assert.False(Directory.Exists(Target));
        Assert.Equal(original, Stamp());

        var report = trusted ? UpstreamMigration.Apply(Source, Target, plan.Fingerprint, true, Token) :
            UpstreamMigration.Apply(Source, Target, plan.Fingerprint, Token);
        Assert.Equal(expected, (report.ResumedScrollChats, report.ResumedScrollSummaries, report.SkippedScrollCheckpoints));
        Assert.Equal(agent.Messages, report.Messages);
        Assert.Equal(agent.SuppressedLegacyGenerations, report.SuppressedLegacyGenerations);
        Assert.Equal(plan.Warnings, report.Warnings);
        var review = JsonSerializer.Serialize(new { plan, report });
        Assert.DoesNotContain(Secret, review);
        Assert.DoesNotContain("Prepare the north gallery.", review);
        Assert.DoesNotContain("Foreign middle", review);
        Assert.Equal(original, Stamp());
        return report;
    }

    [Fact]
    public async Task DefaultMigrationKeepsHistoryWithoutReusingAnUpstreamCheckpoint()
    {
        Profile();
        var report = ReviewAndApply(0, 0, trusted: false);
        Assert.Equal(Entries.Length, report.Messages);
        await AssertAllLive(Entries.Select(r => r.Text));
    }

    [Fact]
    public void TrustedAndOrdinaryReviewsCannotAuthorizeEachOther()
    {
        Profile();
        var original = Stamp();
        var ordinary = UpstreamMigration.Preview(Source, Token);
        var trusted = UpstreamMigration.Preview(Source, true, Token);
        Assert.Equal(ordinary.Fingerprint, UpstreamMigration.Preview(Source, false, Token).Fingerprint);
        Assert.Equal(trusted.Fingerprint, UpstreamMigration.Preview(Source, true, Token).Fingerprint);
        Assert.NotEqual(ordinary.Fingerprint, trusted.Fingerprint);

        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Apply(Source, Target, ordinary.Fingerprint, true, Token));
        Assert.False(Directory.Exists(Target));
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Apply(Source, Target, trusted.Fingerprint, Token));
        Assert.False(Directory.Exists(Target));
        Assert.Empty(_root.EnumerateDirectories(".qwenpaw-transfer-*"));
        Assert.Equal(original, Stamp());
    }

    [Fact]
    public void SameLengthCheckpointChangeInvalidatesTheTrustedReview()
    {
        Profile();
        var plan = UpstreamMigration.Preview(Source, true, Token);
        var file = Path.Combine(Source, Saved);
        var time = File.GetLastWriteTimeUtc(file);
        Put(Saved, File.ReadAllText(file).Replace("north gallery", "south gallery", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(file, time);
        var changed = Stamp();
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Apply(Source, Target, plan.Fingerprint, true, Token));
        Assert.False(Directory.Exists(Target));
        Assert.Equal(changed, Stamp());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrustedCheckpointRebasesOnlyTheSelectedGenerationAndKeepsTheWholeLiveTail(bool branch)
    {
        Profile(branch);
        var report = ReviewAndApply(1, 0);
        Assert.Equal(1, report.Chats);
        Assert.Equal(Entries.Length, report.Messages);
        Assert.Equal(branch ? 2 : 0, report.SuppressedLegacyGenerations);

        using var store = new PawStore(Target);
        var chat = Assert.Single(store.Chats("solo", includeArchived: true));
        Assert.Equal("work", chat.Id);
        Assert.Equal("reading", chat.SessionId);
        var rows = store.Rows(chat.Id);
        Assert.Equal(Entries.Select(r => r.Id), rows.Select(r => r.Message.Id));
        Assert.Equal(Entries.Select(r => r.Text), rows.Select(r => r.Message.Text));
        Assert.NotEqual(Entries[3].Seq, rows[3].Seq);
        var manager = new ScrollContextManager(store, chat);
        var state = manager.State;
        Assert.Equal(4, state.EvictedRows);
        Assert.Equal(rows[3].Seq, state.Through);
        var block = Assert.Single(Assert.Single(state.Index.Tiers));
        Assert.Equal((rows[0].Seq, rows[3].Seq), (block.Lo, block.Hi));
        Assert.Equal([
            new IndexLine(rows[1].Seq, rows[1].Seq, "paper | chosen", "paper | chosen"),
            new IndexLine(rows[3].Seq, rows[3].Seq, "label | ready", "label | ready")
        ], block.Lines);
        Assert.NotNull(state.Summary);
        Assert.Equal(new ContinuationSummary(rows[0].Seq, rows[3].Seq, Markdown) { Imported = true }, state.Summary);
        Assert.Contains(" · imported", state.Summary.Describe());

        var window = await manager.PrepareAsync(Assert.Single(store.Providers()), "Offline", [], cancellationToken: Token);
        Assert.Equal(Role.System, window.Messages[0].Role);
        Assert.Equal("scroll_memory", window.Messages[1].ContextTag);
        Assert.Contains(Markdown, window.Messages[1].Text);
        Assert.DoesNotContain("Archived turns remain", window.Messages[1].Text);
        Assert.Equal(Entries.Skip(4).Select(r => r.Id), window.Messages.Skip(2).Select(m => m.Id));
        Assert.Equal(Entries.Skip(4).Select(r => r.Text), window.Messages.Skip(2).Select(m => m.Text));
        Assert.Equal(Entries.Select(r => r.Text), store.History(chat.Id).Select(m => m.Text));
    }

    private async Task AssertAllLive(IEnumerable<string> expected)
    {
        using var store = new PawStore(Target);
        var chat = Assert.Single(store.Chats("solo", includeArchived: true));
        Assert.Null(store.Setting("scroll:" + chat.Id));
        var manager = new ScrollContextManager(store, chat);
        Assert.Equal(0, manager.State.Through);
        Assert.Null(manager.State.Summary);
        Assert.Empty(manager.State.Index.Tiers);
        var history = store.History(chat.Id);
        Assert.Equal(expected, history.Select(m => m.Text));
        var window = await manager.PrepareAsync(Assert.Single(store.Providers()), "Offline", [], cancellationToken: Token);
        Assert.Equal(history.Select(m => m.Id), window.Messages.Skip(1).Select(m => m.Id));
        Assert.Equal(expected, window.Messages.Skip(1).Select(m => m.Text));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("session")]
    [InlineData("tiers")]
    [InlineData("unverified-banner")]
    [InlineData("untagged-banner")]
    [InlineData("banner-range")]
    [InlineData("banner-summary")]
    [InlineData("stale")]
    [InlineData("missing-summary")]
    [InlineData("secret")]
    [InlineData("foreign-leaf")]
    [InlineData("outside-block")]
    [InlineData("coverage")]
    [InlineData("source-range")]
    [InlineData("suffix-text")]
    [InlineData("suffix-id")]
    [InlineData("suffix-span")]
    [InlineData("missing-tail")]
    public async Task UnverifiedCheckpointNeverHidesAnImportedMessage(string damage)
    {
        var saved = Profile();
        var agent = saved["agent"]!;
        var context = agent["state"]!["context"]!.AsArray();
        var banner = context[0]!["content"]![0]!;
        var scroll = agent["scroll"]!;
        var index = scroll["index"]!;
        var block = index["tiers"]![0]![0]!;
        var summary = scroll["continuation_summary"]!;
        switch (damage)
        {
            case "owner": index.AsObject().Remove("agent_id"); break;
            case "session": index.AsObject().Remove("session_id"); break;
            case "tiers": index["tiers"] = "invalid"; break;
            case "unverified-banner": scroll["synthetic_ids"] = new JsonArray("someone-else"); break;
            case "untagged-banner": context[0]!["metadata"] = new JsonObject(); break;
            case "banner-range": banner["text"] = Banner.Replace("range 2–6", "range 2–7"); break;
            case "banner-summary": banner["text"] = Banner.Replace("Use blue paper.", "Use red paper."); break;
            case "stale": scroll["summary_update_failed"] = true; break;
            case "missing-summary": scroll["continuation_summary"] = null; break;
            case "secret":
                // Keep both copies identical so only credential validation can reject this summary.
                summary["open_work"]![0]!["text"] = Secret;
                banner["text"] = Banner.Replace("Check the receipt.", Secret);
                break;
            case "foreign-leaf":
                block["lines"]![0]![0] = 4;
                block["lines"]![0]![1] = 4;
                break;
            case "outside-block": block["seq_hi"] = 99; break;
            case "coverage": summary["covered_seq"]![1] = 7; break;
            case "source-range": summary["decisions"]![0]!["sources"]![0]!["hi"] = 7; break;
            case "suffix-text": context[1]!["content"]![0]!["text"] = "A replacement question"; break;
            case "suffix-id": context[2]!["id"] = "another-reply"; break;
            case "suffix-span": scroll["seq_by_id"]!["question"]![0] = 6; break;
            case "missing-tail": context.RemoveAt(2); break;
            default: throw new ArgumentOutOfRangeException(nameof(damage));
        }
        Put(Saved, saved.ToJsonString());
        var report = ReviewAndApply(0, 1);
        Assert.Equal(Entries.Length, report.Messages);
        await AssertAllLive(Entries.Select(r => r.Text));
    }

    [Theory]
    [InlineData("UPDATE conversation_history SET agent_id=NULL WHERE seq=3", 0)]
    [InlineData("UPDATE conversation_history SET dedup_key=NULL WHERE seq=7", 0)]
    [InlineData("DELETE FROM conversation_history WHERE seq=5", 5)]
    [InlineData("DELETE FROM conversation_history WHERE seq=6", 6)]
    [InlineData("DELETE FROM conversation_history WHERE seq=7", 7)]
    public async Task MissingHistoryEvidenceKeepsEverySurvivingRowLive(string change, int deleted)
    {
        Profile();
        Sql("history.db", change);
        var report = ReviewAndApply(0, 1);
        Assert.Equal(deleted == 0 ? Entries.Length : Entries.Length - 1, report.Messages);
        await AssertAllLive(Entries.Where(r => r.Seq != deleted).Select(r => r.Text));
    }

    [Theory]
    [InlineData("agent_id", "outsider")]
    [InlineData("session_id", "reading")]
    [InlineData("session_id", "another\u001fcontext:3")]
    public void TrustedModeNeverOverridesConflictingSavedOwnership(string field, string mismatch)
    {
        var saved = Profile(branch: true);
        saved["agent"]!["scroll"]!["index"]![field] = mismatch;
        Put(Saved, saved.ToJsonString());
        var original = Stamp();
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Preview(Source, true, Token));
        Assert.False(Directory.Exists(Target));
        Assert.Equal(original, Stamp());
    }

    [Fact]
    public async Task AbsenceOfACheckpointIsNotASkippedAttempt()
    {
        var saved = Profile();
        saved["agent"]!.AsObject().Remove("scroll");
        Put(Saved, saved.ToJsonString());
        ReviewAndApply(0, 0);
        await AssertAllLive(Entries.Select(r => r.Text));
    }

    [Fact]
    public async Task CurrentTranscriptTakesPrecedenceEvenOverAMatchingTrustedCheckpoint()
    {
        Profile();
        Sql("transcripts/pages.db", """
            PRAGMA application_id = 0x51504345;
            PRAGMA user_version = 1;
            CREATE TABLE transcript_sessions(session_id TEXT, user_id TEXT, channel TEXT, storage_id TEXT);
            INSERT INTO transcript_sessions VALUES ('reading','local','console','pages');
            CREATE TABLE transcript_turns(session_id TEXT, turn_id TEXT, turn_seq INTEGER, status TEXT,
                created_at TEXT, finished_at TEXT, replaces_turn_id TEXT);
            INSERT INTO transcript_turns VALUES ('reading','t',1,'completed','2026-03-05','2026-03-05',NULL);
            CREATE TABLE projection_turn_usage(session_id TEXT, turn_id TEXT, usage_json TEXT);
            CREATE TABLE event_log(seq INTEGER PRIMARY KEY, event_type TEXT, turn_id TEXT, payload_json TEXT, idempotency_key TEXT);
            INSERT INTO event_log VALUES (2,'turn.started','t','{}','turn:t:started');
            CREATE TABLE transcript_messages(session_id TEXT, turn_id TEXT, message_id TEXT, ordinal INTEGER,
                role TEXT, payload_json TEXT, created_at TEXT, superseded_at TEXT);
            CREATE VIEW transcript_message_payloads AS SELECT * FROM transcript_messages;
            INSERT INTO transcript_messages VALUES ('reading','t','question',0,'user',
                '{"type":"message","content":[{"type":"text","text":"Current transcript only"}]}','2026-03-05',NULL);
            """);
        var report = ReviewAndApply(0, 0);
        Assert.Equal(1, report.Messages);
        await AssertAllLive(["Current transcript only"]);
    }

    public void Dispose() => _root.Delete(true);
}
