using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using QwenPaw.Host;
using QwenPaw.Storage;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private bool _showReceipts;
    private bool _unresolved;
    private string? _receiptChannel;
    private int _receiptOffset;

    private void ReceiptPage()
    {
        const int size = 20;
        var filter = Select(new[] { "All channels" }.Concat(ChannelConfig.Platforms.Select(p => p.Id)),
            _receiptChannel ?? "All channels");
        var unresolved = Toggle("Needs review only", _unresolved);
        var list = Stack();
        var previous = new Button { Content = "Previous", IsEnabled = false };
        var next = new Button { Content = "Next", IsEnabled = false };
        var position = Text("");
        var revision = 0;
        previous.Click += async (_, _) => await _shell.GuardAsync(() => Page(_receiptOffset - size));
        next.Click += async (_, _) => await _shell.GuardAsync(() => Page(_receiptOffset + size));
        var refresh = ActionButton("Refresh receipts", () => Page(_receiptOffset));
        Add(Pair(Text("Delivery receipts", "section"), ActionButton("Back to channels", async () =>
        {
            _showReceipts = false;
            await ReloadAsync();
        }, "flat")), Text("If a connection stopped during a send, the recipient may have received some or all of the reply. " +
            "Check the destination before recording a note. QwenPaw never resends from this page."),
            Columns(Field("Channel", filter), unresolved), Pair(position, Row(refresh, previous, next)), list);
        async Task Page(int offset)
        {
            int request = ++revision;
            var channel = _receiptChannel;
            bool pending = _unresolved;
            var items = await Task.Run(() => Host.DeliveryReceipts(_agentId, channel, pending, size + 1, offset), Token);
            if (request != revision || Token.IsCancellationRequested || !list.IsAttachedToVisualTree()) return;
            _receiptOffset = offset;
            list.Children.Clear();
            previous.IsEnabled = offset > 0;
            next.IsEnabled = items.Count > size;
            position.Text = items.Count == 0 ? "No matching receipts." : $"{offset + 1}–{offset + Math.Min(items.Count, size)}";
            foreach (var item in items.Take(size)) list.Children.Add(ReceiptCard(item, () => Page(_receiptOffset)));
        }
        filter.SelectionChanged += async (_, _) =>
        {
            _receiptChannel = filter.SelectedIndex > 0 ? filter.SelectedItem as string : null;
            await _shell.GuardAsync(() => Page(0));
        };
        unresolved.IsCheckedChanged += async (_, _) =>
        {
            _unresolved = unresolved.IsChecked == true;
            await _shell.GuardAsync(() => Page(0));
        };
        _ = _shell.GuardAsync(() => Page(_receiptOffset));
    }

    private Control ReceiptCard(DeliveryReceipt item, Func<Task> refresh)
    {
        string state = item.ResolvedAt != null ? "Reviewed · outcome uncertain" : item.State switch
        {
            DeliveryState.NoReply => "No text to send",
            DeliveryState.Uncertain => "Needs review",
            DeliveryState.Confirmed => "Confirmed",
            _ => "Sending"
        };
        var detail = Stack(Selectable($"Receipt {item.Id}\nChat {item.ChatId}\nRun {item.RunId}", true),
            Text(item.AcknowledgementCount == 1 ? "1 acknowledgement" : $"{item.AcknowledgementCount} acknowledgements"));
        if (item.Reason != null) detail.Children.Add(Text(item.Reason switch
        {
            "interrupted" => "QwenPaw closed before it recorded the result.",
            "local_only" => "This channel reports local handoff only.",
            "cancelled" => "The send was cancelled before confirmation.",
            "transport_error" => "The channel reported an error while sending.",
            _ => "The channel did not confirm every part of the reply."
        }));
        if (item.ResolvedAt is { } reviewed)
        {
            detail.Children.Add(Text($"Reviewed {reviewed.LocalDateTime:g}", "label"));
            detail.Children.Add(Selectable(item.ResolutionNote ?? ""));
        }
        if (item.NeedsReview) detail.Children.Add(ActionButton("Record verification", async () =>
        {
            var note = Entry(lines: 4);
            note.MaxLength = DeliveryReceipt.MaxNoteLength;
            AutomationProperties.SetAutomationId(note, "DeliveryNote");
            var form = Stack(Text($"{item.Channel} · {item.ClaimedAt.LocalDateTime:g}", "section"),
                Selectable(item.Id, true), Text("This note stays in the local profile. Keep credentials and message bodies out of it. " +
                    "Saving marks this receipt reviewed and keeps duplicate protection in place."),
                Field("What did you verify?", note));
            if (!await WindowActions.DialogAsync(Owner, "Record verification", form, "Mark reviewed", validate: () =>
            {
                if (Value(note).Length == 0) throw new ArgumentException("Enter a verification note.");
            }, token: Token)) return;
            Host.ResolveDeliveryReceipt(_agentId, item.Id, Value(note));
            await refresh();
        }, "primary"));
        return Card(Pair(Text(item.Channel + " · " + state, "label"), Text($"{item.ClaimedAt.LocalDateTime:g}")),
            new Expander { Header = "Delivery details", Content = detail, IsExpanded = item.NeedsReview,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch });
    }
}
