namespace QwenPaw.Memory;

public delegate Task<string> MemorySummarizer(string prompt, CancellationToken cancellationToken);
public delegate Task<float[]> MemoryEmbedder(string text, CancellationToken cancellationToken);

public sealed record MemoryDocument(string Path, string Name, string Description, string Content, string Revision,
    IReadOnlyList<string> Tags, IReadOnlyList<string> Links, IReadOnlyList<string> Sources);

public sealed record MemoryHit(string Path, string Name, int StartLine, int EndLine, string Text, double Score,
    IReadOnlyList<string> Tags, IReadOnlyList<string> Inlinks, IReadOnlyList<string> Outlinks,
    int? KeywordRank = null, int? SemanticRank = null);

public sealed class MemoryConflictException(string path)
    : IOException($"The memory note '{path}' changed. Reload it before saving.");
