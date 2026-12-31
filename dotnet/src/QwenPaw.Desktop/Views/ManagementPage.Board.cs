using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QwenPaw.Kanban;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private string? _selectedCard;
    private static string Stage(KanbanColumn column) => column switch
    {
        KanbanColumn.Todo => "To do",
        KanbanColumn.InProgress => "In progress",
        _ => column.ToString()
    };

    private void Board()
    {
        var board = Host.Board;
        var dispatch = Toggle("Run queued cards automatically while this app is open", board.DispatchEnabled);
        dispatch.IsCheckedChanged += async (_, _) => await _shell.GuardAsync(async () =>
        {
            if (dispatch.IsChecked == true && !board.DispatchEnabled && !await _shell.Actions.ConfirmAsync(
                "Enable automatic dispatch?", "Due cards in To do will start as agents become available. " +
                "This can use configured models and their token allowances. Tool approvals still apply.", "Enable"))
            {
                dispatch.IsChecked = false;
                return;
            }
            Host.SetBoardDispatch(dispatch.IsChecked == true);
        });
        var surface = Stack();
        Add(Pair(Text("Task board", "section"), Row(ActionButton("Import board", ImportBoardAsync),
            ActionButton("New card", () => EditCardAsync(null), "primary"))), dispatch, surface);

        string? revision = null;
        void Render(bool force)
        {
            var columns = board.Columns();
            var cards = columns.Values.SelectMany(c => c).ToArray();
            var selected = cards.FirstOrDefault(c => c.Id == _selectedCard) ??
                cards.FirstOrDefault(c => c.Column == KanbanColumn.InProgress) ?? cards.MaxBy(c => c.UpdatedAt);
            _selectedCard = selected?.Id;
            var progress = selected?.Column == KanbanColumn.InProgress ? board.Progress(selected.Id) : null;
            var key = string.Join(",", cards.Select(c => $"{c.Id}/{c.Revision}")) + "|" + progress?.Revision + "|" + progress?.Status;
            if (!force && revision == key) return;
            revision = key;
            var names = Host.Store.Agents().ToDictionary(a => a.Id, a => a.Name);
            string OwnerName(KanbanCard c) => c.Assignee == null ? "Unassigned" :
                names.GetValueOrDefault(c.Assignee) ?? "Agent removed";
            var lanes = new Grid { ColumnDefinitions = new("*,*,*,*,*"), ColumnSpacing = 8, MinWidth = 785 };
            foreach (var (column, items) in columns)
            {
                var lane = Stack(Pair(Text(Stage(column), "label"), Text(items.Count.ToString("N0"))));
                if (items.Count == 0) lane.Children.Add(Text("No cards"));
                else lane.Children.Add(ListItems(items, task =>
                {
                    var button = ActionButton(task.Title, () =>
                    {
                        _selectedCard = task.Id;
                        Render(true);
                    }, _selectedCard == task.Id ? "active" : null);
                    button.HorizontalAlignment = HorizontalAlignment.Stretch;
                    button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    button.Padding = new Thickness(10);
                    AutomationProperties.SetName(button, task.Title);
                    var title = Text(TextBounds.Clip(task.Title, 95), "body");
                    title.MaxWidth = 128;
                    var label = task.Error != null ? "Needs review" : task.DueAt?.ToLocalTime().ToString("g");
                    var content = Stack(title, Text(OwnerName(task)));
                    content.MaxWidth = 128;
                    if (label != null) content.Children.Add(Text(label, task.Error != null ? "error" : "muted"));
                    button.Content = content;
                    return button;
                }, "No cards", 8));
                var border = new Border { Classes = { "card" }, Padding = new Thickness(10), Child = lane, MinHeight = 124 };
                Grid.SetColumn(border, (int)column);
                lanes.Children.Add(border);
            }
            surface.Children.Clear();
            surface.Children.Add(new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = lanes
            });
            if (selected == null)
                surface.Children.Add(Card(Text("Plan a task", "section"),
                    Text("Add a card, choose an agent, then run it when you’re ready. Completed work goes to Review for your decision.")));
            else surface.Children.Add(CardDetail(selected, OwnerName(selected), progress));
        }
        Render(true);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => _shell.Guard(() => Render(false));
        surface.AttachedToVisualTree += (_, _) => timer.Start();
        surface.DetachedFromVisualTree += (_, _) => timer.Stop();
        if (surface.IsAttachedToVisualTree()) timer.Start();
    }

    private Control CardDetail(KanbanCard card, string assigned, KanbanProgress? progress)
    {
        var board = Host.Board;
        string attempts = card.Attempts.Length == 1 ? "1 attempt" : $"{card.Attempts.Length} attempts";
        var panel = Stack(Text(card.Title, "section"), Text($"{Stage(card.Column)} · {assigned} · {attempts}"));
        if (!string.IsNullOrEmpty(card.Description)) panel.Children.Add(Selectable(card.Description));
        if (card.Error != null) panel.Children.Add(Text(card.Error, "error"));
        if (progress != null)
        {
            panel.Children.Add(Text(progress.Status ?? "Working…", "label"));
            if (progress.Partial is { Length: > 0 } partial)
                panel.Children.Add(Selectable(TextBounds.Clip(partial, 2400)));
            if (progress.Approval is { } approval)
            {
                async Task DecideAsync(bool allow)
                {
                    if (!board.Decide(card.Id, approval, allow)) throw new InvalidOperationException("The request expired.");
                    await LoadAsync();
                }
                panel.Children.Add(Card(Text("Review " + approval.Call.Name, "section"),
                    Selectable(approval.Call.Arguments, true), Text(approval.Warning ?? "Check this operation before approving."),
                    Text($"Applies to this call only · expires at {approval.ExpiresAt.LocalDateTime:T}"),
                    Row(ActionButton("Decline", () => DecideAsync(false)), ActionButton("Allow once", () => DecideAsync(true), "primary"))));
            }
        }
        else if (card.Summary is { Length: > 0 } result) panel.Children.Add(new MessageMarkdown { Source = result });
        var buttons = Row();
        void Button(string name, Func<Task> command, string? style = null)
        {
            var button = ActionButton(name, async () =>
            {
                await command();
                await LoadAsync();
            }, style);
            button.Margin = new Thickness(0, 0, 8, 6);
            buttons.Children.Add(button);
        }
        void Move(string label, KanbanColumn target, string? style = null) =>
            Button(label, () => Task.FromResult(board.Move(card.Id, target, card.Revision)), style);
        if (card.Column == KanbanColumn.InProgress)
            Button("Stop task", () => board.CancelAsync(card.Id, Token, card.Revision), "danger");
        else
        {
            if (card.Column == KanbanColumn.Review) Move("Accept result", KanbanColumn.Done, "primary");
            if (card.Column == KanbanColumn.Done) Move("Reopen", KanbanColumn.Review);
            if (card.Column is KanbanColumn.Todo or KanbanColumn.Backlog)
            {
                if (card.Assignee != null)
                {
                    Button("Run now", () => Task.FromResult(board.Run(card.Id, card.Revision)), "primary");
                    Button("Schedule", async () =>
                    {
                        var value = await _shell.Actions.AskAsync("Schedule task", "Local date and time, or leave empty for now",
                            card.DueAt?.LocalDateTime.ToString("g") ?? "");
                        if (value != null) board.Schedule(card.Id,
                            string.IsNullOrWhiteSpace(value) ? null : DateTimeOffset.Parse(value), card.Revision);
                    });
                }
                Button("Edit", () => EditCardAsync(card));
                Button("Assign", () => AssignCardAsync(card));
            }
            if (card.Assignee != null && (card.Column != KanbanColumn.Todo || card.Error != null)) Move("Queue", KanbanColumn.Todo);
            if (card.Column != KanbanColumn.Backlog) Move("Back to planning", KanbanColumn.Backlog);
            Button("Delete", async () =>
            {
                if (await _shell.Actions.ConfirmAsync("Delete this card?",
                    "This also removes its private task conversations. Other chats are preserved.", "Delete"))
                    board.Delete(card.Id, card.Revision);
            }, "danger");
        }
        panel.Children.Add(buttons);
        if (card.Attempts.Length != 0)
            panel.Children.Add(new Expander
            {
                Header = "Attempt history", Content = ListItems(card.Attempts.Reverse().ToArray(), attempt =>
                    Pair(Text($"{attempt.StartedAt.LocalDateTime:g} · {attempt.AgentId} · {attempt.State}"),
                        ActionButton("View result", async () =>
                        {
                            var transcript = board.Result(card.Id, attempt.TaskId);
                            await WindowActions.DialogAsync(Owner, "Task result", Selectable(string.Join("\n\n",
                                transcript.Select(m => (m.ToolName ?? m.Role.ToString()) + "\n" + m.Text))), "Close");
                        })), "No previous attempts.")
            });
        return new Border { Classes = { "card" }, Child = panel };
    }

    private async Task EditCardAsync(KanbanCard? existing)
    {
        var title = Entry(existing?.Title);
        var description = Entry(existing?.Description, lines: 5);
        var agent = Select(Host.Store.Agents().Select(a => a.Id).Prepend("Unassigned"), "Unassigned");
        var form = Stack(Field("Title", title), Field("Task description", description));
        if (existing == null) form.Children.Add(Field("Agent", agent));
        if (!await WindowActions.DialogAsync(Owner, existing == null ? "New card" : "Edit card", form, "Save")) return;
        var updated = existing == null
            ? Host.Board.Create(Value(title), Value(description), agent.SelectedIndex > 0 ? agent.SelectedItem as string : null)
            : Host.Board.Edit(existing.Id, Value(title), Value(description), expectedRevision: existing.Revision);
        _selectedCard = updated.Id;
        if (existing == null) await LoadAsync();
    }

    private async Task AssignCardAsync(KanbanCard card)
    {
        var agent = Select(Host.Store.Agents().Select(a => a.Id).Prepend("Unassigned"), card.Assignee ?? "Unassigned");
        if (await WindowActions.DialogAsync(Owner, "Assign task", Field("Agent", agent), "Assign"))
            Host.Board.Assign(card.Id, agent.SelectedIndex > 0 ? agent.SelectedItem as string : null, card.Revision);
    }

    private async Task ImportBoardAsync()
    {
        if (await PickPathAsync("Choose the upstream issues.json file") is not { } source) return;
        if (new FileInfo(source).Length > 4 * 1024 * 1024) throw new InvalidDataException("Board file exceeds 4 MiB.");
        var preview = Host.Board.PreviewUpstream(await File.ReadAllTextAsync(source, Token));
        var body = Stack(Text($"Import {preview.Cards.Count} cards. Imported tasks stay on hold for review."),
            ListItems(preview.Cards, c => Card(Text(c.Title, "section"), Text(c.Description), Text(c.Assignee ?? "Unassigned")),
                "This board is empty."));
        if (!await WindowActions.DialogAsync(Owner, "Review board import", body, "Import")) return;
        int imported = Host.Board.Import(preview);
        await ReloadAsync($"Imported {imported} cards.");
    }

    private void AgentQueues()
    {
        Add(Pair(Text("Agent queues", "section"), ActionButton("View board", () => OpenBoardAsync(null))),
            ListItems(Host.Board.Agents(), lane => Card(Text(lane.Name, "section"),
                Text($"{lane.Queue.Count} queued · {lane.Cards.Count} assigned" + (lane.Available ? "" : " · Unavailable")),
                ListItems(lane.Cards, c => Pair(Text(c.Title, "body"), ActionButton(Stage(c.Column), () => OpenBoardAsync(c.Id))),
                    "No assigned tasks.", 8)), "No agents available."));
    }

    private Task OpenBoardAsync(string? id)
    {
        _selectedCard = id;
        _tab = "Board";
        return LoadAsync();
    }
}
