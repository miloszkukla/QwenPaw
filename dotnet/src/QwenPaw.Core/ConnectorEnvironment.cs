namespace QwenPaw.Core;

/// <summary>Local vault keys and owner credentials cannot double as connector credentials.</summary>
public static class ConnectorEnvironment
{
    public static bool IsReserved(string name) =>
        name.Equals("QWENPAW_VARIABLES_KEY", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("QWENPAW_OAUTH_KEY", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("QWENPAW_MOBILE_KEY", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("QWENPAW_API_TOKEN", StringComparison.OrdinalIgnoreCase);

    public static string? Read(string name)
    {
        if (IsReserved(name)) throw new ArgumentException("Use a dedicated service credential variable.");
        return Environment.GetEnvironmentVariable(name);
    }
}
