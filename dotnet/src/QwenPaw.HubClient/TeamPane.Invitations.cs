using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace QwenPaw.HubClient;

internal sealed partial class TeamPane
{
    private const string Batches = "/api/hub/admin/invite-batches";
    private const int PageSize = 8;

    private sealed record Invitation(string InvitationId, string BatchId, DateTimeOffset ExpiresAt, bool Revoked, string? UsedBy);

    // Keep codes out of history, record string representations and accessibility labels.
    private sealed class Issued
    {
        public required string InvitationId { get; init; }
        public required string BatchId { get; init; }
        public required string Code { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    private Border? _createForm;
    private string? _visibleBatch;

    private async Task LoadInvitationsAsync()
    {
        var history = await _connection.GetAsync<Invitation[]>(Batches, _token);
        _token.ThrowIfCancellationRequested();
        if (history.Any(item => !ValidId(item.BatchId) || !ValidId(item.InvitationId) || item.ExpiresAt == default))
            throw new InvalidDataException();
        ShowInvitations(history, 0);
    }

    private void ShowInvitations(Invitation[] history, int page)
    {
        var groups = history.GroupBy(item => item.BatchId).ToArray();
        _body.Children.Clear();
        _createForm = InvitationForm(history);
        _createForm.IsVisible = _codes == null;
        _body.Children.Add(_createForm);
        _body.Children.Add(Text("Invitation history", "section"));
        if (groups.Length == 0)
        {
            _body.Children.Add(Text("No invitations yet. Create a batch to invite your first team member.", "muted"));
            return;
        }

        foreach (var group in groups.Skip(page * PageSize).Take(PageSize))
            _body.Children.Add(BatchCard(group, history, page));

        int pages = (groups.Length + PageSize - 1) / PageSize;
        if (pages <= 1) return;
        var previous = ButtonFor("Previous", "team.invites.previous");
        var next = ButtonFor("Next", "team.invites.next");
        previous.IsEnabled = page > 0;
        next.IsEnabled = page + 1 < pages;
        previous.Click += (_, _) => { if (Current(previous)) ShowInvitations(history, page - 1); };
        next.Click += (_, _) => { if (Current(next)) ShowInvitations(history, page + 1); };
        _body.Children.Add(Row(previous, Text($"Page {page + 1} of {pages}"), next));
    }

    private Border InvitationForm(Invitation[] history)
    {
        var count = Named(new TextBox { Text = "1", MinWidth = 128 }, "Number of codes", "team.invites.count");
        var hours = Named(new TextBox { Text = "24", MinWidth = 152 }, "Lifetime in hours", "team.invites.hours");
        var submit = ButtonFor("Create invitations", "team.invites.create", "primary");
        submit.VerticalAlignment = VerticalAlignment.Bottom;
        submit.Click += async (_, _) =>
        {
            if (!Current(submit) || _codes != null) return;
            if (!int.TryParse(count.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int quantity)
                || quantity is < 1 or > 100)
            {
                Notice("Enter a whole number from 1 to 100 for the number of codes.", true);
                count.Focus();
                return;
            }
            if (!int.TryParse(hours.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int lifetime)
                || lifetime is < 1 or > 2160)
            {
                Notice("Enter a whole number from 1 to 2,160 for the lifetime in hours.", true);
                hours.Focus();
                return;
            }
            await RunAsync("Creating invitations…", async () =>
            {
                var created = await _connection.PostAsync<Issued[]>(Batches, new { count = quantity, lifetimeHours = lifetime }, _token);
                _token.ThrowIfCancellationRequested();
                if (created.Length != quantity || created.Any(item => !ValidId(item.BatchId) || !ValidId(item.InvitationId)
                    || item.BatchId != created[0].BatchId || item.ExpiresAt == default ||
                    item.Code is not { Length: 64 } || !item.Code.All(char.IsAsciiHexDigit)) ||
                    created.DistinctBy(item => item.Code).Count() != quantity)
                    throw new InvalidDataException();
                var added = created.Select(item => new Invitation(item.InvitationId, item.BatchId, item.ExpiresAt, false, null));
                ShowInvitations([.. added, .. history], 0);
                RevealCodes(created);
            });
        };
        return Card(Text("New batch", "section"), Text("Each code lets one person join. Share it privately.", "muted"),
            Row(Field("Codes (1–100)", count), Field("Hours (1–2,160)", hours), submit));
    }

    private static StackPanel Field(string label, TextBox field) =>
        new() { Spacing = 4, Children = { Text(label, "label"), field } };

    private void RevealCodes(Issued[] invitations)
    {
        _visibleBatch = invitations[0].BatchId;
        _codes = Named(new TextBox
        {
            Classes = { "code" }, IsReadOnly = true, IsUndoEnabled = false, AcceptsReturn = true, MaxHeight = 176,
            Text = string.Join(Environment.NewLine, invitations.Select(item => item.Code))
        }, "Single-use invitation codes", "team.invites.codes");
        var hide = ButtonFor("Hide codes", "team.invites.hide");
        hide.Click += (_, _) => { if (Current(hide)) ClearCodes(); };
        _reveal.Content = Card(Text("Copy your invitation codes", "section"),
            Text("Save these now. Hiding them, refreshing or leaving this page removes them permanently.", "muted"),
            _codes, hide);
        _reveal.IsVisible = true;
        if (_createForm != null) _createForm.IsVisible = false;
        _codes.Focus();
    }

    private void ClearCodes()
    {
        if (_codes != null) _codes.Text = "";
        _codes = null;
        _visibleBatch = null;
        _reveal.Content = null;
        _reveal.IsVisible = false;
        if (_createForm != null) _createForm.IsVisible = true;
    }

    private Border BatchCard(IGrouping<string, Invitation> batch, Invitation[] history, int page)
    {
        int used = 0, revoked = 0, expired = 0, available = 0;
        var now = DateTimeOffset.UtcNow;
        foreach (var invite in batch)
        {
            if (invite.UsedBy != null) used++;
            else if (invite.Revoked) revoked++;
            else if (invite.ExpiresAt <= now) expired++;
            else available++;
        }
        var expiry = batch.Max(item => item.ExpiresAt).ToLocalTime();
        var summary = Text($"{available} available · {used} used · {revoked} revoked · {expired} expired");
        var description = Text($"Batch {batch.Key} · Expires {expiry:MMM d, yyyy HH:mm zzz}", "muted");
        if (available == 0) return Card(summary, description);

        var revoke = ButtonFor("Revoke batch", "team.invites.revoke." + batch.Key, "danger");
        AutomationProperties.SetName(revoke, $"Revoke batch {batch.Key}");
        var slot = new ContentControl { Content = revoke, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        revoke.Click += (_, _) => Confirm(slot, revoke,
            $"Revoke all unused codes in batch {batch.Key}? Existing accounts will keep their access.",
            "Confirm revocation", () => RunAsync("Revoking invitations…", async () =>
            {
                await _connection.PostAsync($"{Batches}/{batch.Key}/revoke", null, _token);
                _token.ThrowIfCancellationRequested();
                if (_visibleBatch == batch.Key) ClearCodes();
                var updated = history.Select(item => item.BatchId == batch.Key && item.UsedBy == null
                    ? item with { Revoked = true } : item);
                ShowInvitations([.. updated], page);
                Notice("Unused codes in this batch have been revoked.");
            }));
        return Card(summary, description, slot);
    }
}
