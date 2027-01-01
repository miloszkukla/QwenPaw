using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    private const string TimeZoneSetting = "user-timezone";
    public bool UsesSystemTimeZone => Store.Setting(TimeZoneSetting) == null;

    public TimeZoneInfo TimeZone
    {
        get
        {
            var id = Store.Setting(TimeZoneSetting);
            if (id == null) return UserTimeZone.SystemZone;
            try { return UserTimeZone.Resolve(id); }
            catch (ArgumentException) { return TimeZoneInfo.Utc; }
        }
    }

    public void SetTimeZone(string? zone)
    {
        string? value = zone == null ? null : UserTimeZone.Resolve(zone).Id;
        Store.SetSetting(TimeZoneSetting, value);
    }

    private ToolBinding TimeZoneTool() => new(new("set_user_timezone",
        "Change this profile's default IANA time zone only if the user explicitly requests it. Existing schedules keep their zones.",
        """{"type":"object","properties":{"timezone_name":{"type":"string","maxLength":128}},"required":["timezone_name"],"additionalProperties":false}""",
        RequiresApproval: true), (call, token) =>
    {
        token.ThrowIfCancellationRequested();
        using var args = JsonDocument.Parse(call.Arguments);
        if (args.RootElement.ValueKind != JsonValueKind.Object ||
            args.RootElement.EnumerateObject().ToArray() is not [{ Name: "timezone_name", Value.ValueKind: JsonValueKind.String } field])
            throw new ArgumentException("Supply only timezone_name.");
        var zone = UserTimeZone.Resolve(field.Value.GetString()!);
        token.ThrowIfCancellationRequested();
        SetTimeZone(zone.Id);
        return Task.FromResult(new ChatMessage(Role.Tool, $"Time zone set to {zone.Id}. " +
            UserTimeZone.Describe(DateTimeOffset.UtcNow, zone)));
    })
    {
        Review = _ => new(Message: "Changes the time zone used by all agents for clock readings and new schedules.")
    };
}
