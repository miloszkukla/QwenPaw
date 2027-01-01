using System.Runtime.InteropServices;

namespace QwenPaw.Harness;

internal static class CodexExecutable
{
    // Windows npm installs expose a batch shim. Resolve the native program next to
    // that shim without evaluating it, running Node or interpreting any arguments.
    internal static string? Windows(string? configured, string? path, Architecture architecture)
    {
        if (!string.IsNullOrEmpty(configured))
        {
            if (Path.IsPathFullyQualified(configured))
            {
                if (Path.GetExtension(configured).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    return configured;
                if (Path.GetFileName(configured).Equals("codex.cmd", StringComparison.OrdinalIgnoreCase))
                    return Npm(Path.GetDirectoryName(configured)!, architecture);
                return null;
            }
            if (configured.Contains('/') || configured.Contains('\\') || configured.Contains(':')) return null;
        }

        string name = string.IsNullOrEmpty(configured) ? "codex" : configured;
        bool standard = name.Equals("codex", StringComparison.OrdinalIgnoreCase);
        bool shim = name.Equals("codex.cmd", StringComparison.OrdinalIgnoreCase);
        string extension = Path.GetExtension(name);
        if (!shim && extension.Length > 0 && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var part in (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = part.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            var executable = Path.Combine(directory, extension.Length == 0 ? name + ".exe" : name);
            if (!shim && File.Exists(executable)) return executable;
            if ((standard || shim) && Npm(directory, architecture) is { } native) return native;
        }
        return null;
    }

    private static string? Npm(string directory, Architecture architecture)
    {
        if (architecture is not (Architecture.X64 or Architecture.Arm64) ||
            !File.Exists(Path.Combine(directory, "codex.cmd"))) return null;
        string scope = Path.Combine(directory, "node_modules", "@openai");
        string wrapper = Path.Combine(scope, "codex");
        if (!File.Exists(Path.Combine(wrapper, "bin", "codex.js"))) return null;
        string target = architecture == Architecture.Arm64 ? "aarch64-pc-windows-msvc" : "x86_64-pc-windows-msvc";
        string package = architecture == Architecture.Arm64 ? "codex-win32-arm64" : "codex-win32-x64";
        foreach (string root in new[]
        {
            Path.Combine(wrapper, "node_modules", "@openai", package),
            Path.Combine(scope, package),
            wrapper
        })
        {
            var vendor = Path.Combine(root, "vendor", target);
            var binary = Path.Combine(vendor, "bin", "codex.exe");
            if (File.Exists(binary)) return binary;
            var legacy = Path.Combine(vendor, "codex", "codex.exe");
            if (File.Exists(legacy)) return legacy;
        }
        return null;
    }
}
