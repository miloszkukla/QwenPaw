using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed partial class LegacyScrollResumeTests
{
    [Theory]
    [InlineData("origin")]
    [InlineData("sender")]
    [InlineData("ordinal")]
    [InlineData("call-id")]
    [InlineData("receipt-id")]
    [InlineData("receipt-name")]
    [InlineData("delta")]
    [InlineData("incomplete")]
    public async Task QpceUnrelatedPublicRowsCannotFormAParallelInvocation(string fault)
    {
        await CreateParallelSource();
        const string file = "transcripts/reading.db";
        void Change(string column, string path, string value, int index)
        {
            string table = column == "envelope_json" ? "transcript_messages" : "transcript_blocks";
            Sql(file, $"UPDATE {table} SET {column}=json_set({column},$1,$2) WHERE message_id=$3",
                path, value, ParallelRows[index].Id);
        }

        switch (fault)
        {
            case "origin":
                Change("envelope_json", "$.metadata.original_id", "unrelated", 3);
                break;
            case "sender":
                Change("envelope_json", "$.metadata.original_name", "another assistant", 4);
                break;
            case "ordinal":
                Sql(file, """
                    UPDATE transcript_messages SET ordinal=ordinal+10 WHERE turn_id='turn-1' AND ordinal>=3
                    """);
                break;
            case "call-id":
                Change("payload_json", "$.data.call_id", "paper-2027", 3);
                break;
            case "receipt-id":
                Change("payload_json", "$.data.call_id", "paper-2027", 5);
                break;
            case "receipt-name":
                Change("payload_json", "$.data.name", "unrelated", 4);
                break;
            case "delta":
                Sql(file, "UPDATE transcript_blocks SET payload_json=json_set(payload_json,'$.delta',json('true')) WHERE message_id=$1",
                    ParallelRows[3].Id);
                break;
            case "incomplete":
                Sql(file, "UPDATE transcript_turns SET status='running' WHERE turn_id='turn-1'");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fault));
        }

        Assert.Equal(16, ReviewAndApply(0, 1).Messages);
        using var store = new PawStore(Target);
        var rows = store.Rows("reading");
        Assert.Equal(ParallelRows.Select(item => item.Id), rows.Select(r => r.Message.Id));
        Assert.All(rows.Take(9), r => Assert.Null(r.Message.TranscriptGroup));
        Assert.All(rows.Skip(11).Take(4), r => Assert.NotNull(r.Message.TranscriptGroup));
        var projected = ScrollContextManager.CompleteRows(rows, Token).Select(r => r.Message);
        var valid = Assert.Single(projected, message => message.ToolCalls is { Length: > 1 });
        Assert.Equal(["review-live", "review-live-index"], valid.ToolCalls!.Select(c => c.Id));
    }

    [Theory]
    [InlineData("DELETE FROM event_log WHERE event_type='recall.entry_committed'")]
    [InlineData("UPDATE session_runtime SET state_json='invalid'")]
    [InlineData("DROP TABLE conversation_history")]
    public async Task QpceParallelReplayIsIndependentOfTheOptionalCheckpoint(string change)
    {
        await CreateParallelSource();
        Sql("transcripts/reading.db", change);
        Assert.Equal(16, ReviewAndApply(0, 1).Messages);
        using var store = new PawStore(Target);
        Assert.Null(store.Setting("scroll:reading"));
        var model = ScrollContextManager.CompleteRows(store.Rows("reading"), Token).ToArray();
        Assert.Equal(14, model.Length);
        Assert.Equal(16, model.Sum(r => r.SourceCount));
        Assert.Equal(["paper-2027", "paper-2027-index", "review-live", "review-live-index"],
            model.Where(r => r.Message.Role == Role.Tool).Select(r => r.Message.ToolCallId));
        Assert.Equal([2, 2], model.Where(r => r.Message.ToolCalls != null).Select(r => r.Message.ToolCalls!.Length));
    }
}
