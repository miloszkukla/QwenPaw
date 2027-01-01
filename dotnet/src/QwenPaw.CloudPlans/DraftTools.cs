using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.CloudPlans;

public sealed partial class CloudPlanService
{
    /// <summary>The host must approve the exact arguments and capture the plan revision before invoking a draft tool.</summary>
    public static IReadOnlyList<ToolDefinition> Tools { get; } = Array.AsReadOnly<ToolDefinition>(
    [
        new("proposal_choice",
            "Draft 1–5 resource tables for the owner. Each row has type, purpose, specification, region, quantity, " +
            "billing, duration, original price, discount, estimated cost. Use strings or {text,url} cells. " +
            "Supply the total as a final row. Stop for an owner choice in the UI or CLI. Never deploy.",
            """
            {"type":"object","properties":{
              "data":{"type":"string","description":"JSON array of rows or array of tables, ten cells per row."},
              "strategy_names":{"type":"string","description":"Optional JSON array of matching proposal names."}
            },"required":["data"],"additionalProperties":false}
            """, RequiresApproval: true),
        new("manage_prd",
            "Draft requirements in this chat. Story fields are id (US-001), title, description, acceptanceCriteria " +
            "(string array) and positive priority. Use story_id and fields to update, story_ids to delete. " +
            "Stop for owner review in the UI or CLI. Only the owner can record passed stories.",
            """
            {"type":"object","properties":{
              "operation":{"type":"string","enum":["create","add","update","delete"]},
              "project":{"type":"string"},"description":{"type":"string"},"branch_name":{"type":"string"},
              "stories":{"type":"string","description":"JSON array of stories for create."},
              "story":{"type":"string","description":"JSON story object for add."},
              "story_id":{"type":"string"},"story_ids":{"type":"array","items":{"type":"string"}},
              "fields":{"type":"string","description":"JSON object of changed fields. Never include id or passes."}
            },"required":["operation"],"additionalProperties":false}
            """, RequiresApproval: true)
    ]);

    public Task<ChatMessage> ExecuteDraftAsync(string chatId, long expectedRevision, ToolCall call,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(call);
        Task<ChatMessage> Reply(string text, bool error = false) => Task.FromResult(
            new ChatMessage(Role.Tool, text, ToolCallId: call.Id, ToolName: call.Name, IsError: error));

        try
        {
            CloudPlan updated;
            if (call.Name == "proposal_choice")
            {
                updated = Change(chatId, expectedRevision, (plan, now) =>
                {
                    var args = PlanInput.Parse(call.Arguments);
                    args.Fields("data", "strategy_names");
                    return Present(plan, now, args.Required("data"),
                        args.TryGetProperty("strategy_names", out var names) ? names : null, cancellationToken);
                }, cancellationToken);
            }
            else if (call.Name == "manage_prd")
                updated = ManagePrd(chatId, expectedRevision, call.Arguments, cancellationToken);
            else return Reply("Unknown planning tool.", true);

            bool comparison = call.Name == "proposal_choice";
            return Reply(JsonSerializer.Serialize(new
            {
                status = comparison ? "pending_owner_choice" : "pending_owner_review",
                revision = updated.Revision,
                comparison_id = comparison ? updated.Comparison?.Id : null,
                proposals = comparison ? updated.Comparison?.Proposals.Length : null,
                stories_count = updated.Total,
                stop = true,
                message = comparison
                    ? "Draft saved. Stop now and wait for the owner to choose a proposal in the UI or CLI. No deployment is authorized."
                    : "PRD draft saved. Stop now and wait for the owner to review it in the UI or CLI. No execution is authorized."
            }));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException
            or KeyNotFoundException or InvalidDataException)
        {
            return Reply(ex.Message, true);
        }
    }
}
