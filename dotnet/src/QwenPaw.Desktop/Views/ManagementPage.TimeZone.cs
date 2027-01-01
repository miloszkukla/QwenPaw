using Avalonia.Automation;
using Avalonia.Controls;
using QwenPaw.Core;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task TimeZoneAsync()
    {
        var system = UserTimeZone.SystemZone;
        var automatic = Toggle("Use system time zone · " + system.Id, Host.UsesSystemTimeZone);
        var id = Entry(Host.TimeZone.Id, "Europe/Warsaw");
        id.MaxLength = 128;
        var clock = Text("", "label");
        AutomationProperties.SetAutomationId(automatic, "UseSystemTimeZone");
        AutomationProperties.SetAutomationId(id, "ZoneIdentifier");
        AutomationProperties.SetAutomationId(clock, "TimeZonePreview");

        TimeZoneInfo Selected() => automatic.IsChecked == true ? system : UserTimeZone.Resolve(Value(id));
        void Preview()
        {
            id.IsEnabled = automatic.IsChecked != true;
            try { clock.Text = UserTimeZone.Describe(DateTimeOffset.UtcNow, Selected()); }
            catch (ArgumentException) { clock.Text = "Enter an IANA time zone such as Europe/Warsaw or UTC."; }
        }

        automatic.IsCheckedChanged += (_, _) => Preview();
        id.TextChanged += (_, _) => Preview();
        Preview();
        var body = Stack(Text("All agents use this clock for time requests and new schedules. Existing schedules keep their time zones."),
            automatic, Field("IANA time zone", id), clock);
        if (!await WindowActions.DialogAsync(Owner, "Profile time zone", body, "Save time zone",
            validate: () => _ = Selected(), token: Token)) return;
        Host.SetTimeZone(automatic.IsChecked == true ? null : Value(id));
        await ReloadAsync("Profile time zone saved.");
    }
}
