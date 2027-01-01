namespace QwenPaw.Coding;

public sealed record ProjectEntry(string Name, string Path, bool IsDirectory, long Size);

public sealed record ProjectListing(string Directory, string? Parent, IReadOnlyList<ProjectEntry> Entries, bool Truncated);

/// <summary>Reload the file and review the external version before attempting another save.</summary>
public sealed class ProjectFileConflictException : IOException
{
    internal ProjectFileConflictException() : base("The selected file or project changed. Reload it before saving.") { }
}

/// <summary>One immutable editor snapshot. Text uses LF. The original bytes remain private.</summary>
public sealed class ProjectTextFile
{
    public string Path { get; }
    public string Text { get; }
    public string EncodingName => Format.Name;
    public string LineEnding => Format.LineEnding;
    public int ByteCount => Original.Length;

    internal EditorScope Scope { get; }
    internal TextFormat Format { get; }
    internal byte[] Original { get; }

    internal ProjectTextFile(EditorScope scope, string path, byte[] bytes)
    {
        Scope = scope;
        Path = path;
        Original = bytes;
        (Format, Text) = TextFormat.Decode(bytes);
    }
}

internal sealed record EditorScope(string Root, string? Metadata, string? Workspace, string? ChatId, Guid? TurnId = null);
