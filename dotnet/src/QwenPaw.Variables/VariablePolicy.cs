using System.Text;
using System.Text.Unicode;

namespace QwenPaw.Variables;

internal static class VariablePolicy
{
    internal const int MaxCount = 128;
    internal const int MaxSelected = 32;
    internal const int MaxName = 128;
    internal const int MaxValueBytes = 8192;
    internal const int MaxStoredBytes = 256 * 1024;
    internal const int MaxShellBytes = 24 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Keep platform control settings out of the store even on hosts where they are currently inert.
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    {
        "_", "ALL_PROXY", "APPDATA", "BASH", "BASH_ENV", "BASHOPTS", "CDPATH", "CLASSPATH",
        "COMSPEC", "CURL_CA_BUNDLE", "DBUS_SESSION_BUS_ADDRESS", "DISPLAY", "ENV", "FPATH", "GCONV_PATH",
        "GLOBIGNORE", "GOENV", "GOFLAGS", "GOPATH", "GOROOT", "HISTFILE", "HISTCONTROL", "HOME", "HOMEDRIVE",
        "HOMEPATH", "HTTP_PROXY", "HTTPS_PROXY", "IFS", "INPUTRC", "LANG", "LANGUAGE", "LIBPATH",
        "LOCALAPPDATA", "LOCPATH", "LOGNAME", "MAIL", "MAILPATH", "MANPATH", "NLSPATH", "NO_PROXY",
        "OLDPWD", "PAGER", "PATH", "PATHEXT", "PROMPT", "PROMPT_COMMAND", "PS0", "PS1", "PS2", "PS3", "PS4",
        "PSMODULEPATH", "PWD", "REQUESTS_CA_BUNDLE", "RUBYLIB", "RUBYOPT", "SHELL", "SHELLOPTS", "SHLVL",
        "SSH_AUTH_SOCK", "SSH_ASKPASS", "SYSTEMDRIVE", "SYSTEMROOT", "TEMP", "TERM", "TMP", "TMPDIR",
        "USER", "USERNAME", "USERPROFILE", "VIRTUAL_ENV", "WINDIR", "XAUTHORITY", "ZDOTDIR",
        "_JAVA_OPTIONS", "AWS_CONFIG_FILE", "AWS_SHARED_CREDENTIALS_FILE", "AWS_CA_BUNDLE",
        "BROWSER", "EDITOR", "VISUAL", "LESSOPEN", "LESSCLOSE", "TMPPREFIX", "R_HOME", "R_PROFILE",
        "R_ENVIRON", "R_PROFILE_USER", "R_ENVIRON_USER", "MAKEFLAGS", "MAKEFILES",
        "GLIBC_TUNABLES", "GETCONF_DIR", "HOSTALIASES", "RES_OPTIONS", "LOCALDOMAIN", "TZ", "TZDIR",
        "LOCALE_ARCHIVE", "TERMINFO", "TERMINFO_DIRS", "TERMCAP",
        "CPATH", "CPLUS_INCLUDE_PATH", "C_INCLUDE_PATH", "LIBRARY_PATH", "COMPILER_PATH",
        "GCC_EXEC_PREFIX", "CMAKE_PREFIX_PATH", "BROWSER_PATH", "HTTPS_CA_FILE", "WGETRC", "CURL_HOME",
        "KRB5_CONFIG", "KRB5_KTNAME", "KRB5CCNAME", "KRB5_TRACE", "HISTFILESIZE", "MAILCHECK",
        "SSH_ASKPASS_REQUIRE", "QT_PLUGIN_PATH", "QT_QPA_PLATFORM_PLUGIN_PATH"
    };

    private static readonly string[] ReservedPrefixes =
    [
        "BASH_", "BUNDLE_", "CARGO_", "COMPLUS_", "CONDA_", "CORECLR_", "COR_", "DENO_", "DOTNET_",
        "DYLD_", "GDK_", "GEM_", "GIT_", "GTK_", "JAVA_", "JDK_", "LC_", "LD_", "LUA_", "MALLOC_", "MONO_", "MSBUILD",
        "NODE_", "NPM_CONFIG_", "OPENSSL_", "PERL", "PIP_", "PKG_CONFIG_", "POWERSHELL_", "PYTHON", "QWENPAW_",
        "RUST", "SSL_", "UV_", "XDG_", "ZSH_", "__COMPAT_LAYER"
    ];

    internal static bool Allowed(string? name)
    {
        if (name is not { Length: > 0 and <= MaxName } || !char.IsAsciiLetter(name[0]) && name[0] != '_' ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') || Controls.Contains(name))
            return false;
        return !ReservedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    internal static void Name(string name)
    {
        if (!Allowed(name))
            throw new ArgumentException("Choose a portable, non-reserved variable name.", nameof(name));
    }

    internal static HashSet<string> Names(IEnumerable<string> names, int maximum)
    {
        ArgumentNullException.ThrowIfNull(names);
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            Name(name);
            if (!selected.Add(name) || selected.Count > maximum)
                throw new ArgumentException("Choose distinct names within the selection limit.", nameof(names));
        }
        return selected;
    }

    internal static byte[] Encode(string value)
    {
        if (value is not { Length: > 0 and <= MaxValueBytes } || value.Any(char.IsControl) ||
            value.Contains('\u2028') || value.Contains('\u2029'))
            throw new ArgumentException("Supply nonempty, single-line text up to 8192 UTF-8 bytes.", nameof(value));
        try
        {
            if (StrictUtf8.GetByteCount(value) <= MaxValueBytes) return StrictUtf8.GetBytes(value);
        }
        catch (EncoderFallbackException) { }
        throw new ArgumentException("Supply valid text up to 8192 UTF-8 bytes.", nameof(value));
    }

    internal static bool ValidBytes(byte[]? value)
    {
        if (value is not { Length: > 0 and <= MaxValueBytes } || !Utf8.IsValid(value)) return false;
        ReadOnlySpan<byte> rest = value;
        while (!rest.IsEmpty)
        {
            Rune.DecodeFromUtf8(rest, out var rune, out int size);
            if (Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029) return false;
            rest = rest[size..];
        }
        return true;
    }
}
