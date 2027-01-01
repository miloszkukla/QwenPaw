namespace QwenPaw.Core;

/// <summary>Time zone for agent clocks and newly created schedules, independent of the OS clock.</summary>
public static class UserTimeZone
{
    // Match the upstream profile's legacy aliases before asking the platform for a zone.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["America/Buenos_Aires"] = "America/Argentina/Buenos_Aires",
        ["America/Godthab"] = "America/Nuuk",
        ["America/Indianapolis"] = "America/Indiana/Indianapolis",
        ["Asia/Beijing"] = "Asia/Shanghai",
        ["Asia/Calcutta"] = "Asia/Kolkata",
        ["Asia/Saigon"] = "Asia/Ho_Chi_Minh",
        ["Asia/Katmandu"] = "Asia/Kathmandu",
        ["Asia/Rangoon"] = "Asia/Yangon",
        ["Asia/Thimbu"] = "Asia/Thimphu",
        ["Asia/Ujung_Pandang"] = "Asia/Makassar",
        ["Asia/Ulan_Bator"] = "Asia/Ulaanbaatar",
        ["Pacific/Samoa"] = "Pacific/Pago_Pago",
        ["Pacific/Ponape"] = "Pacific/Pohnpei",
        ["Pacific/Truk"] = "Pacific/Chuuk",
        ["Atlantic/Faeroe"] = "Atlantic/Faroe",
        ["Europe/Kiev"] = "Europe/Kyiv",
        ["PRC"] = "Asia/Shanghai"
    };

    public static TimeZoneInfo Resolve(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string id = name.Trim();
        if (id.Length > 128 || id.StartsWith('/') || id.EndsWith('/') || id.Contains("//") ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '_' or '/')))
            throw InvalidName();
        if (Aliases.TryGetValue(id, out var alias) && TimeZoneInfo.TryFindSystemTimeZoneById(alias, out var modern))
            return modern;
        if (id == "UTC") return TimeZoneInfo.Utc;
        return TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) && zone.HasIanaId ? zone : throw InvalidName();

        static ArgumentException InvalidName() => new("Use an IANA time zone such as Europe/Warsaw or UTC.");
    }

    public static TimeZoneInfo SystemZone
    {
        get
        {
            var local = TimeZoneInfo.Local;
            string id = !local.HasIanaId && TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out var converted)
                ? converted : local.Id;
            try { return Resolve(id); }
            catch (ArgumentException) { return TimeZoneInfo.Utc; }
        }
    }

    public static string Describe(DateTimeOffset utc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(utc, zone);
        return FormattableString.Invariant($"{local:dddd} · {local:O} ({zone.Id})");
    }
}
