using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed partial class LegacyScrollResumeTests
{
    private static readonly int[] PublicOrder = [1, 2, 3, 4, 5, 6, 7, 8, 9];

    private static void AssertPublicRows(PawStore store, int[] order, string? changed = null)
    {
        string[] visible =
        [
            Entries[0].Text, Lookup, "", Receipt, changed ?? "I chose blue paper.",
            Entries[2].Text, "The label is ready.", Entries[4].Text, "I will check the receipt."
        ];
        var history = store.History("work");
        Assert.Equal(order.Select(i => $"public-{i}"), history.Select(m => m.Id));
        Assert.Equal(order.Select(i => visible[i - 1]), history.Select(m => m.Text));
        Assert.Equal(order.Select(i => visible[i - 1]), history.Select(EvictionIndex.VisibleText));
        Assert.DoesNotContain("synthetic-fixture-only", JsonSerializer.Serialize(history));
        Assert.DoesNotContain(history, m => m.ContextTag == "scroll_memory" || m.IsPartial);
        var request = Assert.Single(history, m => m.Id == "public-3");
        Assert.Equal(Role.Assistant, request.Role);
        var call = Assert.Single(request.ToolCalls!);
        Assert.Equal((Call, "grep", "{}"), (call.Id, call.Name, call.Arguments));
        var result = Assert.Single(history, m => m.Id == "public-4");
        Assert.Equal((Role.Tool, Call, "grep", Receipt), (result.Role, result.ToolCallId, result.ToolName, result.Text));
        Assert.False(result.IsError);
        Assert.Null(store.Setting("scroll:before"));
        Assert.Equal(["other-1", "other-2"], store.History("before").Select(m => m.Id));
    }

    private void AssertPublicOnly(int skipped = 1, bool trusted = true, int[]? order = null, string? changed = null,
        int replaced = 0)
    {
        order ??= PublicOrder;
        var report = ReviewAndApply(0, skipped, trusted);
        Assert.Equal(2, report.Chats);
        Assert.Equal(order.Length + 2, report.Messages);
        Assert.Equal(replaced, report.ReplacedMessages);
        using var store = new PawStore(Target);
        AssertPublicRows(store, order, changed);
        Assert.Null(store.Setting("scroll:work"));
        var chat = Assert.IsType<ChatSpec>(store.GetChat("work"));
        var state = new ScrollContextManager(store, chat).State;
        Assert.Equal(0, state.Through);
        Assert.Null(state.Summary);
        Assert.Empty(state.Index.Tiers);
    }

    [Fact]
    public void QpceDefaultImportUsesOnlyPublicMessages()
    {
        CurrentProfile();
        AssertPublicOnly(0, trusted: false);
    }

    [Fact]
    public void QpceRuntimeChangeRequiresANewTrustedReview()
    {
        CurrentProfile();
        var original = UpstreamMigration.Preview(Source, true, Token);
        Assert.Equal(1, original.ResumedScrollSummaries);
        var file = Path.Combine(Source, Transcript);
        var modified = File.GetLastWriteTimeUtc(file);
        long length = new FileInfo(file).Length;
        Sql(Transcript, """
            UPDATE session_runtime SET state_json=replace(state_json,'Keep both languages.','Keep both languages!')
            """);
        File.SetLastWriteTimeUtc(file, modified);
        Assert.Equal(length, new FileInfo(file).Length);
        var changed = Stamp();
        var replacement = UpstreamMigration.Preview(Source, true, Token);
        Assert.Equal(1, replacement.ResumedScrollSummaries);
        Assert.NotEqual(original.Fingerprint, replacement.Fingerprint);
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Apply(Source, Target, original.Fingerprint, true, Token));
        Assert.False(Directory.Exists(Target));
        Assert.Empty(_root.EnumerateDirectories(".qwenpaw-transfer-*"));
        Assert.Equal(changed, Stamp());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QpceTrustedCheckpointRetainsPublicIdsAndRebasesTheSplitToolTurn(bool turnCommit)
    {
        CurrentProfile(turnCommit: turnCommit);
        var report = ReviewAndApply(1, 0);
        Assert.Equal(2, report.Chats);
        Assert.Equal(11, report.Messages);
        using var store = new PawStore(Target);
        AssertPublicRows(store, PublicOrder);
        var chat = Assert.IsType<ChatSpec>(store.GetChat("work"));
        Assert.Equal(("solo", "reading", "pages", "console", "local"),
            (chat.AgentId, chat.SessionId, chat.StorageId, chat.Channel, chat.UserId));
        var agent = Assert.IsType<AgentProfile>(store.GetAgent("solo"));
        Assert.False(agent.ToolsEnabled);
        Assert.False(agent.ShellEnabled);
        var options = ScrollOptions.Load(store, agent.Id);
        Assert.False(options.AllowCrossAgentRecall);
        Assert.False(options.EnableHistoryQueries);

        var rows = store.Rows(chat.Id);
        Assert.True(rows[0].Seq > 1);
        var manager = new ScrollContextManager(store, chat);
        var state = manager.State;
        Assert.Equal(7, state.EvictedRows);
        Assert.Equal(rows[6].Seq, state.Through);
        Assert.Equal(new ContinuationSummary(rows[0].Seq, rows[6].Seq, Markdown) { Imported = true }, state.Summary);
        Assert.Equal(0, state.AcknowledgedThrough);
        Assert.Empty(state.Folded);
        Assert.Empty(state.FoldedReasoning);
        Assert.Empty(state.DecisionLimits);
        var block = Assert.Single(Assert.Single(state.Index.Tiers));
        Assert.Equal((rows[0].Seq, rows[6].Seq), (block.Lo, block.Hi));
        Assert.Equal([
            new IndexLine(rows[4].Seq, rows[4].Seq, "paper | chosen", "paper | chosen"),
            new IndexLine(rows[6].Seq, rows[6].Seq, "label | ready", "label | ready")
        ], block.Lines);

        var receipt = manager.Recall.Read(new("recall_tool", ToolCallId: Call, Seq: rows[3].Seq), Token);
        Assert.Contains($"[seq {rows[2].Seq} ", receipt.Text);
        Assert.Contains($"[seq {rows[3].Seq} ", receipt.Text);
        Assert.Contains(Receipt, receipt.Text);
        var range = manager.Recall.Read(new("expand", block.Lo, block.Hi), Token);
        Assert.Contains("I chose blue paper.", range.Text);
        Assert.Contains("The label is ready.", range.Text);
        Assert.DoesNotContain("Another chat", range.Text);
        Assert.DoesNotContain("What remains to do?", range.Text);
        Assert.DoesNotContain(Secret, range.Text);
        Assert.DoesNotContain(Secret, store.Setting("scroll:work"));

        var window = await manager.PrepareAsync(Assert.Single(store.Providers()), "Offline", [], cancellationToken: Token);
        Assert.Equal([Role.System, Role.User, Role.User, Role.Assistant], window.Messages.Select(m => m.Role));
        Assert.Equal("scroll_memory", window.Messages[1].ContextTag);
        Assert.Contains(Markdown, window.Messages[1].Text);
        Assert.DoesNotContain("Archived turns remain", window.Messages[1].Text);
        Assert.Equal(["public-8", "public-9"], window.Messages.Skip(2).Select(m => m.Id));
        Assert.Equal(["What remains to do?", "I will check the receipt."],
            window.Messages.Skip(2).Select(EvictionIndex.VisibleText));
        Assert.DoesNotContain("synthetic-fixture-only", JsonSerializer.Serialize(window.Messages));
        AssertPublicRows(store, PublicOrder);
    }

    [Theory]
    [InlineData("DROP TABLE session_runtime")]
    [InlineData("DELETE FROM session_runtime")]
    [InlineData("UPDATE session_runtime SET state_json=json_remove(state_json,'$.agent.scroll')")]
    public void QpceMissingCheckpointIsNotAnAttempt(string sql)
    {
        CurrentProfile();
        Sql(Transcript, sql);
        AssertPublicOnly(0);
    }

    [Theory]
    [InlineData("broken-state")]
    [InlineData("oversized-state")]
    [InlineData("malformed-scroll")]
    [InlineData("missing-history")]
    [InlineData("broken-history")]
    [InlineData("wrong-owner")]
    [InlineData("wrong-session")]
    [InlineData("wrong-index-owner")]
    [InlineData("wrong-index-generation")]
    [InlineData("changed-generation")]
    [InlineData("missing-original-id")]
    [InlineData("active-question")]
    [InlineData("active-answer-id")]
    [InlineData("stale-summary")]
    [InlineData("hidden-summary")]
    [InlineData("missing-raw")]
    [InlineData("extra-raw")]
    [InlineData("unfinished-turn")]
    public void QpceUnverifiedCheckpointCannotHideOrRevealMessages(string fault)
    {
        CurrentProfile();
        void Change(string path, object value) => Sql(Transcript,
            "UPDATE session_runtime SET state_json=json_set(state_json,$1,$2)", path, value);
        switch (fault)
        {
            case "broken-state":
                Sql(Transcript, "UPDATE session_runtime SET state_json=$1", "not-json " + Secret);
                break;
            case "oversized-state":
                // 5.4M characters but over 16M bytes as UTF-8. A character limit is insufficient.
                Sql(Transcript, """
                    UPDATE session_runtime SET state_json=json_set(state_json,'$.agent.padding',
                        replace(hex(zeroblob(2700000)), '0', '雪'))
                    """);
                break;
            case "malformed-scroll": Change("$.agent.scroll", Secret); break;
            case "missing-history": Sql(Transcript, "DROP TABLE conversation_history"); break;
            case "broken-history": Sql(Transcript, "UPDATE conversation_history SET blocks=$1 WHERE seq=4", Secret); break;
            case "wrong-owner": Sql(Transcript, "UPDATE conversation_history SET agent_id='other' WHERE seq=4"); break;
            case "wrong-session": Sql(Transcript, "UPDATE conversation_history SET session_id='other' WHERE seq=4"); break;
            case "wrong-index-owner": Change("$.agent.scroll.index.agent_id", "other"); break;
            case "wrong-index-generation": Change("$.agent.scroll.index.session_id", Generation); break;
            case "changed-generation":
                // The reset precedes the public transcript. No visible messages should be cleared.
                Sql(Transcript, """
                    INSERT INTO event_log VALUES(2,'clear','runtime.committed',1,NULL,NULL,NULL,
                        '{"generation":1,"reason":"clear","revision_id":"reset"}','hash','runtime:reset',$1);
                    UPDATE session_runtime SET context_generation=1;
                    UPDATE event_log SET payload_json=json_set(payload_json,'$.generation',1)
                        WHERE idempotency_key='runtime:current';
                    """, Time);
                break;
            case "missing-original-id":
                Sql(Transcript, """
                    UPDATE transcript_messages SET envelope_json=json_remove(envelope_json,'$.metadata.original_id')
                        WHERE message_id='public-1'
                    """);
                break;
            case "active-question": Change("$.agent.state.context[1].content[0].text", Secret); break;
            case "active-answer-id": Change("$.agent.state.context[2].id", Secret); break;
            case "stale-summary":
                Sql(Transcript, """
                    UPDATE session_runtime SET state_json=json_set(state_json,'$.agent.scroll.summary_update_failed',json('true'))
                    """);
                break;
            case "hidden-summary": Change("$.agent.scroll.continuation_summary.active_task", Secret); break;
            case "missing-raw": Sql(Transcript, "DELETE FROM conversation_history WHERE seq=4"); break;
            case "extra-raw":
                Sql(Transcript, """
                    INSERT INTO conversation_history(seq,session_id,agent_id,kind,role,content,blocks,created_at,dedup_key)
                        VALUES(9,'reading','solo','context_msg','user',$1,
                            json_array(json_object('type','text','text',$1)),$2,'unexpected')
                    """, Secret, Time);
                break;
            case "unfinished-turn": Sql(Transcript, "UPDATE transcript_turns SET status='running' WHERE turn_id='turn-6'"); break;
            default: throw new ArgumentOutOfRangeException(nameof(fault));
        }
        AssertPublicOnly();
    }

    [Theory]
    [InlineData("wrong-original-id")]
    [InlineData("wrong-tool-origin")]
    [InlineData("wrong-call-origin")]
    [InlineData("hidden-prose")]
    [InlineData("wrong-headline")]
    [InlineData("changed-call")]
    [InlineData("changed-tool-output")]
    [InlineData("changed-raw")]
    public void QpceCommittedProjectionsStillNeedToAgree(string fault)
    {
        CurrentProfile(fault);
        AssertPublicOnly();
    }

    [Theory]
    [InlineData("DELETE FROM event_log WHERE event_type='runtime.committed'")]
    [InlineData("UPDATE event_log SET turn_id='unknown' WHERE event_type='runtime.committed'")]
    [InlineData("DELETE FROM event_log WHERE event_type='message.committed' AND message_id='public-3'")]
    [InlineData("DELETE FROM content_objects WHERE codec='message-block-v1'")]
    [InlineData("UPDATE event_log SET payload_json=json_set(payload_json,'$.source_seq',4) WHERE event_type='recall.entry_committed'")]
    [InlineData("UPDATE event_log SET payload_json=json_set(payload_json,'$.history_session_id','other') WHERE event_type='recall.entry_committed'")]
    [InlineData("UPDATE event_log SET payload_json=json_set(payload_json,'$.agent_id','other') WHERE event_type='recall.entry_committed'")]
    public void QpceMissingOrContradictoryJournalDoesNotResume(string sql)
    {
        CurrentProfile(turnCommit: true);
        Sql(Transcript, sql);
        AssertPublicOnly();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QpceCompetingEvidencePreservesTheCurrentPublicOrder(bool reverseCall)
    {
        CurrentProfile(reverseCall ? "reversed" : "changed-public");
        if (reverseCall)
            AssertPublicOnly(order: [1, 3, 2, 4, 5, 6, 7, 8, 9]);
        else
            AssertPublicOnly(changed: "A changed public reply.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QpceSupersededTurnNeverBecomesEvidence(bool replacement)
    {
        CurrentProfile();
        Sql(Transcript, """
            UPDATE transcript_blocks SET payload_json=json_set(payload_json,'$.text',$1)
                WHERE message_id IN ('public-6','public-7')
            """, Secret);
        if (replacement)
            Sql(Transcript, """
                UPDATE transcript_turns SET replaces_turn_id='turn-4' WHERE turn_id='turn-6';
                UPDATE event_log SET payload_json=json_set(payload_json,'$.replaces_turn_id','turn-4','$.replaces_from_ordinal',0)
                    WHERE idempotency_key='turn:turn-6:started';
                """);
        else
            Sql(Transcript, "UPDATE transcript_messages SET superseded_at=$1 WHERE turn_id='turn-4'", Time);
        AssertPublicOnly(order: [1, 2, 3, 4, 5, 8, 9], replaced: 2);
    }
}
