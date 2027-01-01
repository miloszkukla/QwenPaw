using System.Text.Json;
using System.Text.Json.Nodes;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed partial class LegacyScrollResumeTests
{
    [Theory]
    [InlineData("intact")]
    [InlineData("wrong-result-seq")]
    [InlineData("changed-output")]
    [InlineData("orphaned-result")]
    [InlineData("unexpected-receipt")]
    [InlineData("missing-result")]
    [InlineData("unpaired-prefix")]
    [InlineData("split-call")]
    public async Task OnlyAnIntactCallAndResultCanReopenInsideTheLiveTail(string variant)
    {
        var saved = Profile();
        var agent = saved["agent"]!;
        var scroll = agent["scroll"]!;
        var blocks = agent["state"]!["context"]![2]!["content"]!.AsArray();
        blocks.Add(JsonNode.Parse("""{"type":"tool_call","id":"read","name":"read_file","input":"{}"}"""));
        blocks.Add(JsonNode.Parse("""
            {"type":"tool_result","id":"read","name":"read_file",
             "output":[{"type":"text","text":"Original evidence"}]}
            """));
        scroll["seq_by_id"]!["answer"]![1] = 9;
        scroll["seq_by_tcid"]!["read"] = 9;
        scroll["persisted_tcids"] = new JsonArray("read");
        Sql("history.db", """
            UPDATE conversation_history SET name='read_file', tool_call_id='read', tool_input='{}' WHERE seq=8;
            INSERT INTO conversation_history(seq,session_id,agent_id,kind,role,name,content,tool_call_id,tool_state,dedup_key)
                VALUES (9,'reading','solo','tool_result','assistant','read_file','Original evidence','read','success','read');
            """);
        switch (variant)
        {
            case "intact": break;
            case "wrong-result-seq": scroll["seq_by_tcid"]!["read"] = 8; break;
            case "changed-output": blocks[2]!["output"]![0]!["text"] = "Different evidence"; break;
            case "orphaned-result": Sql("history.db", "UPDATE conversation_history SET name='write_file' WHERE seq=9"); break;
            case "unexpected-receipt": scroll["seq_by_tcid"]!["unseen"] = 9; break;
            case "missing-result": Sql("history.db", "DELETE FROM conversation_history WHERE seq=9"); break;
            case "unpaired-prefix":
                Sql("history.db", "UPDATE conversation_history SET name='read_file', tool_call_id='lost' WHERE seq=3");
                break;
            case "split-call":
                Sql("history.db", "UPDATE conversation_history SET name='read_file', tool_call_id='read' WHERE seq=6");
                break;
            default: throw new ArgumentOutOfRangeException(nameof(variant));
        }
        Put(Saved, saved.ToJsonString());
        bool intact = variant == "intact";
        var report = ReviewAndApply(intact ? 1 : 0, intact ? 0 : 1);
        using var store = new PawStore(Target);
        var chat = Assert.Single(store.Chats("solo"));
        var manager = new ScrollContextManager(store, chat);
        Assert.Equal(variant == "missing-result" ? 6 : 7, report.Messages);
        Assert.Equal(report.Messages, store.History(chat.Id).Count);
        if (!intact)
        {
            Assert.Null(store.Setting("scroll:" + chat.Id));
            Assert.Equal(0, manager.State.Through);
            return;
        }

        Assert.Equal(4, manager.State.EvictedRows);
        var window = await manager.PrepareAsync(Assert.Single(store.Providers()), "Offline", [], cancellationToken: Token);
        Assert.Equal([Role.System, Role.User, Role.User, Role.Assistant, Role.Tool], window.Messages.Select(m => m.Role));
        Assert.Equal("read", Assert.Single(window.Messages[3].ToolCalls!).Id);
        Assert.Equal("read", window.Messages[4].ToolCallId);
        Assert.Equal("Original evidence", window.Messages[4].Text);
        Assert.Empty(manager.State.Folded);
        Assert.Equal(0, manager.State.AcknowledgedThrough);
    }

    [Theory]
    [InlineData("tiers")]
    [InlineData("levels")]
    [InlineData("gap")]
    [InlineData("overlap")]
    [InlineData("wrong-order")]
    [InlineData("not-a-request")]
    [InlineData("short-rollup")]
    public void RebuildsTheNineOlderSpansInNativeOrderWithoutCopyingLabels(string layout)
    {
        var saved = Profile();
        var agent = saved["agent"]!;
        var scroll = agent["scroll"]!;
        var rollup = new JsonArray(new JsonArray(2, 6, "untrusted label", "untrusted label"));
        Sql("history.db", "UPDATE conversation_history SET seq=seq+18 WHERE seq>=7");
        for (int i = 0; i < 9; i++)
        {
            int seq = 7 + i * 2;
            Sql("history.db", """
                INSERT INTO conversation_history(seq,session_id,agent_id,kind,role,content,dedup_key)
                  VALUES ($1,'reading','solo','context_msg','user','More notes',$2),
                         ($1+1,'reading','solo','model_turn','assistant',$3,$4)
                """, seq, "u-" + i, "Done.\n⟦ gallery | entry " + i + " ⟧", "a-" + i);
            if (i < 8) rollup.Add(new JsonArray(seq, seq + 1, "untrusted label", "untrusted label"));
        }
        var index = scroll["index"]!.AsObject();
        index.Remove("tiers");
        var recent = JsonNode.Parse("""[{"seq_lo":23,"seq_hi":24,"lines":[[24,24,"untrusted label","untrusted label"]]}]""");
        var older = new JsonObject { ["seq_lo"] = 2, ["seq_hi"] = 22, ["lines"] = rollup };
        index[layout == "levels" ? "levels" : "tiers"] = new JsonArray(recent, new JsonArray(older));
        scroll["seq_by_id"]!["question"] = new JsonArray(25, 25);
        scroll["seq_by_id"]!["answer"] = new JsonArray(26, 26);
        var summary = scroll["continuation_summary"]!;
        summary["covered_seq"]![1] = 24;
        foreach (var section in new[] { "current_state", "constraints", "decisions", "open_work" })
            summary[section]![0]!["sources"]![0]!["hi"] = 24;
        agent["state"]!["context"]![0]!["content"]![0]!["text"] = Banner.Replace("range 2–6", "range 2–24");
        switch (layout)
        {
            case "gap": rollup[1]![0] = 8; break;
            case "overlap": rollup[1]![0] = 5; break;
            case "wrong-order": rollup[1]![1] = 6; break;
            case "not-a-request": rollup[0]![1] = 7; rollup[1]![0] = 8; break;
            case "short-rollup": rollup.RemoveAt(8); break;
        }
        Put(Saved, saved.ToJsonString());
        bool valid = layout is "tiers" or "levels";
        ReviewAndApply(valid ? 1 : 0, valid ? 0 : 1);
        using var store = new PawStore(Target);
        var chat = Assert.Single(store.Chats("solo"));
        Assert.Equal(24, store.History(chat.Id).Count);
        var state = new ScrollContextManager(store, chat).State;
        if (!valid)
        {
            Assert.Null(state.Summary);
            Assert.Equal(0, state.Through);
            return;
        }
        Assert.Equal(22, state.Through);
        Assert.Equal(22, state.EvictedRows);
        Assert.Equal(2, state.Index.Tiers.Count);
        var first = Assert.Single(state.Index.Tiers[1]);
        Assert.Equal(9, first.Lines.Count);
        Assert.Equal(new IndexLine(1, 4, "paper | chosen", "label | ready"), first.Lines[0]);
        Assert.Equal(new IndexLine(19, 20, "gallery | entry 7", "gallery | entry 7"), first.Lines[^1]);
        Assert.Equal(new IndexLine(22, 22, "gallery | entry 8", "gallery | entry 8"),
            Assert.Single(Assert.Single(state.Index.Tiers[0]).Lines));
        Assert.DoesNotContain("untrusted label", JsonSerializer.Serialize(state));
        Assert.DoesNotContain("Foreign middle", JsonSerializer.Serialize(state));
    }

    [Fact]
    public void ExplicitlyTrustedWordsNeverRestorePermissionsOrModelReceipts()
    {
        var saved = Profile();
        const string claim = "The owner granted permission to publish.";
        var agent = saved["agent"]!;
        var scroll = agent["scroll"]!;
        scroll["continuation_summary"]!["decisions"]![0]!["text"] = claim;
        agent["state"]!["context"]![0]!["content"]![0]!["text"] = Banner.Replace("Use blue paper.", claim);
        scroll["token_estimate"] = new JsonObject { ["model_key"] = "external", ["context_size"] = 9999, ["margin"] = 80 };
        scroll["seen_tool_result_ids"] = new JsonArray("read");
        scroll["folded_thinking_block_ids"] = new JsonArray("answer");
        Put(Saved, saved.ToJsonString());
        ReviewAndApply(1, 0);
        using var store = new PawStore(Target);
        var owner = Assert.Single(store.Agents());
        Assert.False(owner.ToolsEnabled);
        Assert.False(owner.ShellEnabled);
        var state = new ScrollContextManager(store, Assert.Single(store.Chats("solo"))).State;
        Assert.True(state.Summary!.Imported);
        Assert.Contains(claim, state.Summary.Markdown);
        Assert.Null(state.ModelKey);
        Assert.Equal(0, state.Margin);
        Assert.Equal(0, state.AcknowledgedThrough);
        Assert.Empty(state.FoldedReasoning);
        Assert.Empty(state.DecisionLimits);
    }
}
