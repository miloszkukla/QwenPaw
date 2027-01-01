using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace QwenPaw.HubClient;

internal sealed partial class TeamPane
{
    private sealed record Member(string UserId, string Username, bool IsAdmin, bool Disabled)
    {
        public override string ToString() => Username + (IsAdmin ? " (admin)" : "") + (Disabled ? " (disabled)" : "");
    }

    private sealed record Usage(string Subject, string Period, long? TokenLimit, bool InheritsBudget, long Charged,
        long Actual, long Reserved, long Conservative, long Requests, long? Remaining);
    private sealed record PersonalUsage(Usage Member, string TimeZone, bool OrganizationBlocked);
    private sealed record TeamUsage(Usage Organization, Usage[] Members, string TimeZone);
    private sealed record RuntimeInfo(string UserId, bool Disabled, string Status, int Leases);

    private string? _selectedUser;

    private async Task LoadAccountAsync()
    {
        var identity = _connection.Identity;
        if (!identity.IsAdmin)
        {
            var usage = await _connection.GetAsync<PersonalUsage>("/api/hub/me/usage", _token);
            var runtime = await _connection.GetAsync<RuntimeInfo>("/api/hub/me/runtime", _token);
            _token.ThrowIfCancellationRequested();
            if (usage.Member.Subject != identity.UserId || runtime.UserId != identity.UserId)
                throw new InvalidDataException();
            var me = new Member(identity.UserId, identity.Username, false, false);
            var dashboard = Dashboard(me, usage.Member, usage.TimeZone, usage.OrganizationBlocked, runtime);
            _body.Children.Clear();
            _body.Children.Add(dashboard);
            return;
        }

        var users = await _connection.GetAsync<Member[]>("/api/hub/admin/users", _token);
        var report = await _connection.GetAsync<TeamUsage>("/api/hub/admin/usage", _token);
        var profiles = await _connection.GetAsync<RuntimeInfo[]>("/api/hub/runtimes", _token);
        _token.ThrowIfCancellationRequested();
        if (users.Any(user => !ValidId(user.UserId) || string.IsNullOrWhiteSpace(user.Username)) ||
            users.DistinctBy(user => user.UserId).Count() != users.Length)
            throw new InvalidDataException();

        var usageById = report.Members.ToDictionary(item => item.Subject);
        var runtimeById = profiles.ToDictionary(item => item.UserId);
        var selected = users.SingleOrDefault(user => user.UserId == _selectedUser)
            ?? users.Single(user => user.UserId == identity.UserId);
        var picker = Named(new ComboBox { ItemsSource = users, SelectedItem = selected, MinWidth = 220 },
            "Team member", "team.member");
        var details = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };

        void Select(Member user)
        {
            _selectedUser = user.UserId;
            details.Content = Dashboard(user, usageById.GetValueOrDefault(user.UserId), report.TimeZone,
                report.Organization.Remaining == 0, runtimeById.GetValueOrDefault(user.UserId),
                runtime => runtimeById[user.UserId] = runtime);
        }

        Select(selected);
        picker.SelectionChanged += (_, _) =>
        {
            if (!Current(picker) || picker.SelectedItem is not Member member) return;
            Notice("");
            Select(member);
        };
        _body.Children.Clear();
        _body.Children.Add(Row(Text("Team member", "label"), picker));
        _body.Children.Add(details);
    }

    private StackPanel Dashboard(Member user, Usage? usage, string zone, bool blocked, RuntimeInfo? runtime,
        Action<RuntimeInfo>? updated = null)
    {
        var dashboard = new StackPanel { Spacing = 16 };
        var runtimeSlot = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var heading = Text($"{user.Username} · Token usage", "section");
        if (usage == null)
            dashboard.Children.Add(Card(heading, Text("Usage unavailable. Refresh to try again.", "muted")));
        else
        {
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(heading);
            panel.Children.Add(Text($"{usage.Period} · {zone}" + (usage.InheritsBudget ? " · Team default" : ""), "muted"));
            var limit = usage.TokenLimit is { } cap ? $"{cap:N0}" : "Unlimited";
            var remaining = usage.Remaining is { } left ? $"{left:N0}" : "Unlimited";
            panel.Children.Add(Row(Metric("Charged", $"{usage.Charged:N0}"), Metric("Reserved", $"{usage.Reserved:N0}"),
                Metric("Remaining", remaining), Metric("Monthly limit", limit)));
            if (usage.TokenLimit is > 0 && usage.Remaining.HasValue)
            {
                double allocated = 100 * (1 - (double)usage.Remaining.Value / usage.TokenLimit.Value);
                panel.Children.Add(Named(new ProgressBar { Value = Math.Clamp(allocated, 0, 100) },
                    "Monthly budget charged or reserved", "team.budget"));
            }
            panel.Children.Add(Text($"{usage.Requests:N0} requests · {usage.Actual:N0} measured tokens · " +
                $"{usage.Conservative:N0} tokens charged conservatively", "muted"));
            if (blocked || usage.Remaining == 0)
                panel.Children.Add(Text(blocked ? "The organization has no tokens left this month."
                    : "This member has no tokens left this month.", "error"));
            dashboard.Children.Add(Card(panel));
        }

        void ShowRuntime(RuntimeInfo? info)
        {
            var actions = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var row = Row();
            actions.Content = row;

            void Add(string operation, string label, bool confirm = false, string? style = null)
            {
                var button = ButtonFor(label, $"team.runtime.{operation}", style);
                AutomationProperties.SetName(button, $"{label} runtime for {user.Username}");
                row.Children.Add(button);
                button.Click += async (_, _) =>
                {
                    if (!Current(button)) return;
                    Task ChangeAsync() => RunAsync("Updating runtime…", async () =>
                    {
                        bool own = user.UserId == _connection.Identity.UserId;
                        string path = own && operation is not ("enable" or "disable")
                            ? "/api/hub/me/runtime" : $"/api/hub/admin/users/{user.UserId}/runtime";
                        var result = await _connection.PostAsync<RuntimeInfo>($"{path}/{operation}", null, _token);
                        _token.ThrowIfCancellationRequested();
                        if (result.UserId != user.UserId) throw new InvalidDataException();
                        updated?.Invoke(result);
                        ShowRuntime(result);
                        Notice($"Runtime updated for {user.Username}.");
                    });
                    if (confirm)
                        Confirm(actions, button, $"{label} the runtime for {user.Username}? Active requests may be interrupted.",
                            $"Confirm {operation}", ChangeAsync);
                    else await ChangeAsync();
                };
            }

            var state = info?.Status switch
            {
                "starting" => "Starting", "running" => "Running", "stopping" => "Stopping",
                "failed" => "Failed", "stopped" => "Stopped", "disabled" => "Disabled",
                _ => info == null ? "Not started" : "Unknown"
            };
            var detail = user.Disabled ? "Account disabled" : info?.Disabled == true ? "Disabled" : state;
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(Text("Runtime", "section"));
            panel.Children.Add(Text($"{detail} · {info?.Leases ?? 0:N0} active connections"));
            if (!user.Disabled && info?.Status is not ("starting" or "stopping"))
            {
                if (info?.Disabled != true)
                {
                    if (info?.Status == "running")
                    {
                        Add("restart", "Restart", true);
                        Add("stop", "Stop", true);
                    }
                    else if (info == null || info.Status is "stopped" or "failed")
                        Add("start", "Start", style: "primary");
                }
                if (_connection.Identity.IsAdmin)
                {
                    if (info?.Disabled == true) Add("enable", "Enable", style: "primary");
                    else Add("disable", "Disable", true, "danger");
                }
            }
            if (row.Children.Count > 0) panel.Children.Add(actions);
            runtimeSlot.Content = Card(panel);
        }

        ShowRuntime(runtime);
        dashboard.Children.Add(runtimeSlot);
        return dashboard;
    }

    private static StackPanel Metric(string label, string value) =>
        new() { MinWidth = 124, Spacing = 4, Children = { Text(label, "label"), Text(value, "section") } };
}
