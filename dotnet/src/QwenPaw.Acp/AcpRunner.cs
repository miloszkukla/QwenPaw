using QwenPaw.Core;

namespace QwenPaw.Acp;

/// <summary>A trusted owner-selected ACP process. Only Name is addressable by a tool call.</summary>
public sealed record AcpRunner(string Name, AcpLaunch Launch, int MaxRuntimeSeconds = 300)
{
    public AcpRunner Validate()
    {
        if (string.IsNullOrEmpty(Name) || Name.Length > 64 || !char.IsAsciiLetterOrDigit(Name[0]) ||
            Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new ArgumentException("Choose a short runner name using letters, digits, underscores, dots or hyphens.");
        if (MaxRuntimeSeconds is < 1 or > 3600)
            throw new ArgumentOutOfRangeException(nameof(MaxRuntimeSeconds));
        ArgumentNullException.ThrowIfNull(Launch);
        if (!Path.IsPathFullyQualified(Launch.Executable) || !File.Exists(Launch.Executable) ||
            Launch.Executable.Any(char.IsControl) || !Path.IsPathFullyQualified(Launch.WorkingDirectory) ||
            !Directory.Exists(Launch.WorkingDirectory) || Launch.WorkingDirectory.Any(char.IsControl))
            throw new ArgumentException("Choose an existing executable and working directory by absolute path.");

        var arguments = Launch.Arguments?.ToArray() ?? [];
        if (arguments.Length > 128 || arguments.Any(a => a == null || a.Length > 8192 || a.Any(char.IsControl)) ||
            arguments.Sum(a => a.Length) > 32768)
            throw new ArgumentException("Pass bounded arguments as separate values.");
        var variables = Launch.EnvironmentVariables?.ToArray() ?? [];
        if (variables.Length > 32 || variables.Distinct(StringComparer.OrdinalIgnoreCase).Count() != variables.Length ||
            variables.Any(v => string.IsNullOrEmpty(v) || v.Length > 128 || char.IsAsciiDigit(v[0]) ||
                v.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') || ConnectorEnvironment.IsReserved(v)))
            throw new ArgumentException("Pass dedicated runner credential variable names only.");
        return this with
        {
            Launch = new AcpLaunch(Path.GetFullPath(Launch.Executable), Path.GetFullPath(Launch.WorkingDirectory),
                Array.AsReadOnly(arguments), Array.AsReadOnly(variables))
        };
    }
}