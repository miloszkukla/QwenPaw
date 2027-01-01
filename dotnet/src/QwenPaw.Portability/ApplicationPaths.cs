namespace QwenPaw.Portability;

public static partial class ProfileArchive
{
    private static bool Identifier(string text) => text is { Length: 32 } && text.All(char.IsAsciiHexDigitLower);

    private static bool CreatorPath(string[] parts, bool directory)
    {
        if (!Transfer.IsHash(parts[1])) return false;
        if (parts.Length == 2) return directory;
        if (parts[2] != "projects") return false;
        if (parts.Length == 3) return directory;
        if (!Identifier(parts[3])) return false;
        return parts.Length switch
        {
            4 => directory,
            5 => directory ? parts[4] is "media" or "revisions" : parts[4] == "project.json",
            6 when !directory && parts[4] == "media" =>
                parts[5].EndsWith(".bin", StringComparison.Ordinal) && Identifier(parts[5][..^4]),
            6 when !directory && parts[4] == "revisions" =>
                parts[5].EndsWith(".json", StringComparison.Ordinal) && Transfer.IsHash(parts[5][..^5]),
            _ => false
        };
    }

    private static bool AnalysisPath(string[] parts, bool directory)
    {
        if (!parts[1].StartsWith("agent-", StringComparison.Ordinal) || !Transfer.IsHash(parts[1][6..])) return false;
        if (parts.Length == 2) return directory;
        if (!parts[2].StartsWith("dataset-", StringComparison.Ordinal)) return false;
        var id = parts[2][8..];
        if (id.Length is < 1 or > 64 || !char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) return false;
        if (parts.Length == 3) return directory;
        return parts.Length == 4 && !directory && (parts[3] is "schema.qpd" or "tables.qpd" ||
            parts[3].EndsWith(".qpr", StringComparison.Ordinal) && Identifier(parts[3][..^4]));
    }

    internal static long FileLimit(string path)
    {
        if (path.StartsWith(SkillPoolTransfer.Area + "/", StringComparison.Ordinal))
            return SkillPoolTransfer.FileLimit(path);
        if (path.StartsWith("creator/", StringComparison.Ordinal))
            return path.EndsWith(".bin", StringComparison.Ordinal) ? 32 * 1024 * 1024 : 8 * 1024 * 1024;
        if (path.StartsWith("analysis/", StringComparison.Ordinal))
        {
            if (path.EndsWith("/schema.qpd", StringComparison.Ordinal)) return 512 * 1024 + 32;
            return path.EndsWith(".qpr", StringComparison.Ordinal) ? 256 * 1024 + 32 : 32 * 1024 * 1024 + 32;
        }
        return Transfer.MaxFile;
    }

    internal static bool Portable(string segment)
    {
        var name = segment.ToLowerInvariant();
        if (name.Contains(".so.", StringComparison.Ordinal) || name is "python" or "python3") return false;
        if (name is "node_modules" or "bin" or "obj" or "cache" or "caches" or "__pycache__" or "venv" or
            "dotnet" or "ffmpeg" or "ffprobe" or "llama-server" or "playwright" or "runtimes" or "chromium")
            return false;
        return Path.GetExtension(name) is not (".exe" or ".dll" or ".so" or ".dylib" or ".pyc" or ".pyd" or
            ".class" or ".jar" or ".wasm" or ".gguf" or ".safetensors" or ".onnx" or ".cache" or ".pdb");
    }

    internal static bool RuntimeImage(string path)
    {
        using var file = Transfer.Open(path);
        return RuntimeImage(file);
    }

    internal static bool RuntimeImage(Stream file)
    {
        Span<byte> start = stackalloc byte[4];
        if (file.ReadAtLeast(start, 4, throwOnEndOfStream: false) < 4) return false;
        uint word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(start);
        return word is 0x7F454C46 or 0xFEEDFACE or 0xCEFAEDFE or 0xFEEDFACF or 0xCFFAEDFE or
            0xCAFEBABE or 0xBEBAFECA or 0x0061736D || start[..2].SequenceEqual("MZ"u8) && start[2] == 0x90;
    }
}
