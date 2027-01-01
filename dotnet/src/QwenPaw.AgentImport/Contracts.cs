using QwenPaw.Core;

namespace QwenPaw.AgentImport;

public enum ImportProvider { Codex, Qoder }
public enum ImportKind { Conversation, Skill, Memory, Schedule, Mcp, Plugin, Marketplace }

/// <summary>Only these explicit local directories are considered. UserData is optional and Qoder-only.</summary>
public sealed record AgentSource(ImportProvider Provider, string Home, string? UserData = null);

public sealed record ImportAsset(string Key, ImportKind Kind, string SourceId, string Name, string Snippet,
    bool Existing, int MessageCount = 0, int OmittedTools = 0, bool SourceArchived = false,
    DateTimeOffset? Updated = null, string? Schedule = null, string? TimeZone = null);

public sealed record ImportPreview(string Fingerprint, ImportAsset[] Assets, string[] Warnings);
public sealed record ImportReceipt(string[] ChatIds, int Messages, string[] DraftKeys, string[] SkippedKeys);

/// <summary>Review data only. Name-only entries contain no launch or connection configuration.</summary>
public sealed record Draft(ImportKind Kind, string SourceId, string Name, string Content = "",
    string? Schedule = null, string? TimeZone = null)
{
    public bool Enabled => false;
}

public sealed record SavedDraft(string Key, ImportProvider Provider, Draft Draft);

internal sealed record SourceFile(string Path, DateTimeOffset Modified);
internal sealed record Dialogue(Role Role, string Text, DateTimeOffset? At = null);
internal sealed record Conversation(string SourceId, string Title, Dialogue[] Messages,
    DateTimeOffset? Created = null, DateTimeOffset? Updated = null, bool Archived = false, int OmittedTools = 0);
