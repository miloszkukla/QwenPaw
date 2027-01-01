using System.Text;
using Avalonia.Controls;
using QwenPaw.CloudPlans;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void CloudPlanning()
    {
        if (_shell.Chat is not { UserId: "local", Channel: "console", Source: "chat" } chat || chat.AgentId != _agentId)
        {
            Add(Card(Text("Cloud plans", "section"), Text("Open a local chat to compare proposals or review requirements.")));
            return;
        }
        var plans = Host.CloudPlans;
        var id = chat.Id;
        var current = plans.Load(id);
        var editable = !chat.Archived;
        var tools = Toggle("Allow the agent to propose edits in this chat", Host.CloudPlanToolsEnabled(id));
        tools.IsEnabled = editable;
        tools.IsCheckedChanged += (_, _) => _shell.Guard(() => Host.EnableCloudPlanTools(id, tools.IsChecked == true));
        var heading = Stack(Text(chat.Name, "section"), Text($"Revision {current.Revision} · " +
            "Plans stay in this chat. Each tool edit needs approval. A choice records a preference and never deploys resources."), tools);
        var actions = new List<Control>();
        if (editable)
        {
            actions.Add(ActionButton("Compare proposals", () => EditCloudPlanAsync(id, current, true)));
            actions.Add(ActionButton("Edit requirements", () => EditCloudPlanAsync(id, current, false)));
        }
        if (current.Revision > 0) actions.Add(ActionButton("Plan history", () => PlanHistoryAsync(id)));
        if (actions.Count > 0) heading.Children.Add(Row([.. actions]));
        Add(Card(heading));
        if (current.Comparison is { } comparison) ResourceChoices(id, current.Revision, comparison, editable);
        if (current.Prd is { } prd) Requirements(id, current, prd, editable);
        if (current.Revision == 0)
            Add(Text("Start with a local comparison or requirements document, or enable edits and ask in chat for a proposal."));
    }

    private async Task EditCloudPlanAsync(string id, CloudPlan current, bool comparison)
    {
        var input = Entry(lines: 9);
        var title = comparison ? "Compare proposals" : "Edit requirements";
        var description = comparison
            ? "Paste JSON rows or an array of tables. Each row has type, purpose, specification, region, quantity, " +
              "billing, duration, original price, discount and estimated cost. Include a Total row for each estimate."
            : "Paste a requirements edit as JSON. Choose create, add, update or delete. Each story needs an ID such as " +
              "US-001, title, description, acceptanceCriteria and priority. A change requires a new review.";
        var body = Stack(Text(description), Field("Draft JSON", input));
        if (!await WindowActions.DialogAsync(Owner, title, body, "Save draft", validate: () =>
        {
            if (comparison) Host.CloudPlans.Compare(id, current.Revision, Value(input), cancellationToken: Token);
            else Host.CloudPlans.ManagePrd(id, current.Revision, Value(input), Token);
        }, token: Token)) return;
        await ReloadAsync("Draft saved in this chat.");
    }

    private static string ProposalDetails(ResourceProposal proposal)
    {
        string[] labels = ["Type", "Purpose", "Specification", "Region", "Quantity", "Billing", "Duration",
            "Original price", "Discount", "Estimated cost"];
        var text = new StringBuilder();
        foreach (var row in proposal.Rows)
        {
            for (var i = 0; i < row.Cells.Length; i++)
            {
                var cell = row.Cells[i];
                if (string.IsNullOrEmpty(cell.Text) && cell.Url == null) continue;
                text.Append(labels[i]).Append("  ").AppendLine(cell.Text);
                if (cell.Url != null) text.AppendLine(cell.Url);
            }
            text.AppendLine();
        }
        return text.ToString().TrimEnd();
    }

    private void ResourceChoices(string id, long revision, ProposalComparison comparison, bool editable)
    {
        var pending = comparison.Status == ProposalStatus.Pending;
        var status = pending ? $"Choose by {comparison.ExpiresAt.LocalDateTime:g}" :
            comparison.Choice?.ProposalNumber is { } chosen ? $"Selected proposal {chosen}" : comparison.Status switch
            {
                ProposalStatus.ChangesRequested => "Changes requested",
                ProposalStatus.Declined => "Declined",
                _ => "Expired without a selection"
            };
        Add(Text("Resource estimates", "section"), Text(status + " · Figures and references are supplied by the author."));
        if (comparison.Choice?.Notes is { Length: > 0 } notes) Add(Selectable(notes));
        for (var i = 0; i < comparison.Proposals.Length; i++)
        {
            var number = i + 1;
            var proposal = comparison.Proposals[i];
            var controls = Row(ActionButton("Details", async () =>
                await WindowActions.DialogAsync(Owner, $"Proposal {number}", Stack(Selectable(proposal.Name),
                    Selectable(ProposalDetails(proposal))), "Close", token: Token)));
            if (editable && pending)
                controls.Children.Add(ActionButton($"Choose {number}", () => DecideAsync(number, false), "primary"));
            Add(Card(Text($"{number}. {proposal.Name}", "section"), Selectable(proposal.EstimatedCost ?? "No total supplied"), controls));
        }
        if (editable && pending) Add(Row(ActionButton("Request changes", () => DecideAsync(null, true)),
            ActionButton("Decline proposals", () => DecideAsync(null, false))));

        async Task DecideAsync(int? selection, bool feedback)
        {
            var notes = Entry(lines: 3);
            var prompt = selection is { } index ? $"Choose proposal {index}" : feedback ? "Request changes" : "Decline proposals";
            var details = Stack(Text($"Revision {revision} · This records your decision locally."));
            if (selection is { } n)
            {
                var proposal = comparison.Proposals[n - 1];
                details.Children.Add(Selectable(proposal.Name));
                details.Children.Add(Selectable(ProposalDetails(proposal)));
            }
            details.Children.Add(Field(feedback ? "Requested changes" : "Notes (optional)", notes));
            if (!await WindowActions.DialogAsync(Owner, prompt, details, "Record decision", validate: () =>
            {
                var text = notes.Text?.Trim();
                if (selection is { } choice)
                    Host.CloudPlans.Choose(id, revision, comparison.Id, choice, text, Token);
                else if (feedback) Host.CloudPlans.RequestChanges(id, revision, comparison.Id, text ?? "", Token);
                else Host.CloudPlans.Decline(id, revision, comparison.Id, text, Token);
            }, token: Token)) return;
            await ReloadAsync("Decision saved. No cloud request was sent.");
        }
    }

    private static string StoryDetail(PrdStory story) =>
        $"{story.Id} · {story.Title}\n{story.Description}\n" +
        string.Join("\n", story.AcceptanceCriteria.Select(c => "• " + c)) +
        (story.Notes.Length == 0 ? "" : "\n" + story.Notes);

    private void Requirements(string id, CloudPlan plan, PrdDocument document, bool editable)
    {
        Add(Text("Requirements", "section"), Card(Text(document.Project, "section"), Selectable(document.Description),
            Text($"{plan.Passed} of {plan.Total} passed · " + (plan.IsReviewed ? "Reviewed" : "Awaiting review"))));
        if (plan.IsReviewed && plan.Review?.Notes is { Length: > 0 } notes) Add(Selectable(notes));
        if (editable && !plan.IsReviewed && plan.Total > 0)
            Add(ActionButton("Review requirements", async () =>
            {
                var notes = Entry(lines: 2);
                var body = Stack(Selectable(document.Project), Selectable(document.Description),
                    Selectable(string.Join("\n\n", document.UserStories.Select(StoryDetail))), Field("Notes (optional)", notes));
                if (!await WindowActions.DialogAsync(Owner, $"Review revision {plan.Revision}", body, "Mark reviewed", token: Token)) return;
                Host.CloudPlans.Review(id, plan.Revision, notes.Text, Token);
                await ReloadAsync("Requirements reviewed.");
            }, "primary"));
        Add(ListItems(document.UserStories, story =>
        {
            var content = Stack(Text($"Priority {story.Priority} · " + (story.Passes ? "Passed" : "Open")),
                Selectable(StoryDetail(story)));
            if (editable && plan.IsReviewed && !story.Passes)
                content.Children.Add(ActionButton("Mark passed", async () =>
                {
                    if (!await WindowActions.DialogAsync(Owner, "Confirm acceptance", Selectable(StoryDetail(story)),
                        "Mark passed", token: Token)) return;
                    Host.CloudPlans.MarkPassed(id, plan.Revision, [story.Id], Token);
                    await ReloadAsync($"{story.Id} marked passed.");
                }));
            return Card(content);
        }, "No stories yet.", 8));
    }

    private async Task PlanHistoryAsync(string id)
    {
        var entries = Host.CloudPlans.History(id);
        var selection = Select(entries.Select(p => $"{p.Revision} · {p.Operation} · {p.UpdatedAt?.LocalDateTime:g}"), "");
        var text = Selectable("");
        selection.SelectionChanged += (_, _) =>
        {
            if (selection.SelectedIndex < 0) return;
            var plan = entries[selection.SelectedIndex];
            text.Text = System.Text.Json.JsonSerializer.Serialize(plan, QwenPaw.Host.PawHost.Json);
        };
        selection.SelectedIndex = 0;
        await WindowActions.DialogAsync(Owner, "Saved plan revisions", Stack(Field("Revision", selection), text), "Close", token: Token);
    }
}
