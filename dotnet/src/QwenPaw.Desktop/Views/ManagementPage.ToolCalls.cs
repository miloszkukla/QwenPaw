using Avalonia.Controls;
using Avalonia.Threading;
using QwenPaw.Inbox;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private sealed record ToolCard(Border Body, TextBlock Time, Button Keep, Button Move, Button Cancel);

    private void ActiveTools()
    {
        var list = Stack();
        var empty = Text(Loc.Get("ToolCalls.Empty"));
        var rows = new Dictionary<string, ToolCard>(StringComparer.Ordinal);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Update();
        list.AttachedToVisualTree += (_, _) => { Update(); timer.Start(); };
        list.DetachedFromVisualTree += (_, _) => timer.Stop();
        Add(Text(Loc.Get("ToolCalls.Description")), empty, list);

        void Update()
        {
            if (Token.IsCancellationRequested || _agentId != _shell.Agent.Id) { timer.Stop(); return; }
            var active = Host.Offloads.ActiveCalls(_agentId);
            empty.IsVisible = active.Count == 0;
            foreach (var id in rows.Keys.Except(active.Select(call => call.Id)).ToArray())
            {
                list.Children.Remove(rows[id].Body);
                rows.Remove(id);
            }
            foreach (var call in active)
            {
                if (!rows.TryGetValue(call.Id, out var card))
                {
                    card = MakeCard(call);
                    rows.Add(call.Id, card);
                    list.Children.Add(card.Body);
                }
                var status = call.Status == ToolCallStatus.Running
                    ? Loc.Get("Sessions.Running") : Loc.Get("ToolCalls." + call.Status);
                var elapsed = TimeSpan.FromSeconds(Math.Truncate(call.Elapsed.TotalSeconds));
                card.Time.Text = $"{status} · {elapsed:c}" + (call.MoveRemaining is { } remaining
                    ? " · " + Loc.Format("ToolCalls.Remaining", Math.Ceiling(remaining.TotalSeconds)) : "");
                card.Keep.IsVisible = call.CanKeep;
                card.Move.IsVisible = call.CanMove;
                card.Cancel.IsVisible = call.CanCancel;
            }
        }

        ToolCard MakeCard(ActiveToolCall call)
        {
            var time = Text("");
            var keep = ActionButton(Loc.Get("Chat.KeepInChat"), () => Apply(ToolCallAction.Keep));
            var move = ActionButton(Loc.Get("Chat.MoveToBackground"), () => Apply(ToolCallAction.Move));
            var cancel = ActionButton(Loc.Get("ToolCalls.Cancel"), () => Apply(ToolCallAction.Cancel), "danger");
            ToolTip.SetTip(cancel, Loc.Get("ToolCalls.CancelTip"));
            var open = ActionButton(Loc.Get("ToolCalls.Open"), () =>
            {
                var chat = Host.Chat(call.ChatId);
                if (chat.AgentId == _agentId && _agentId == _shell.Agent.Id) _shell.SelectChat(chat);
            }, "flat");
            var title = Host.Store.GetChat(call.ChatId) is { } chat && chat.AgentId == _agentId ? chat.Name : call.ChatId;
            var name = Text(title, "label");
            ToolTip.SetTip(name, call.ChatId);
            var body = Card(Pair(Text(call.Name, "section"), open), name, time, Row(keep, move, cancel));
            return new(body, time, keep, move, cancel);

            void Apply(ToolCallAction action)
            {
                if (_agentId != _shell.Agent.Id || !rows.ContainsKey(call.Id) ||
                    !Host.Offloads.Control(_agentId, call.RunId, call.Id, action, call.ChatId))
                    _shell.Report(Loc.Get("ChatActions.OffloadExpired"));
                Update();
            }
        }
    }
}
