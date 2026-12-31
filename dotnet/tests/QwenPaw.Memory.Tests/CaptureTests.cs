using QwenPaw.Core;

namespace QwenPaw.Memory.Tests;

public sealed class CaptureTests : MemoryFixture
{
    [Fact]
    public async Task RepeatedCaptureAcrossRestartsAddsOnlyUnseenEvidence()
    {
        var requests = new List<string>();
        Task<string> Summarize(string prompt, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            requests.Add(prompt);
            return Task.FromResult("The user prefers local storage. #configuration");
        }

        var chat = Chat;
        var history = new List<ChatMessage> { User("Prefer local files."), Assistant("Understood.") };
        var first = new MemoryService(Workspace, Summarize, timeZone: TimeZoneInfo.Utc);
        var note = Assert.Single(await first.CaptureAsync(chat, history, Ct));
        Assert.StartsWith("memory/2026-12-31/chat-", note.Path);
        Assert.Contains("source_conversation:", note.Content);
        Assert.DoesNotContain("private-session", note.Content);
        Assert.DoesNotContain("private-user", note.Content);
        Assert.Contains($"qwenpaw://chat/{chat.Id}/message/{history[0].Id}", note.Sources);
        Assert.Contains("configuration", note.Tags);
        Assert.Contains(note.Path, (await first.LoadAsync("memory/2026-12-31.md", Ct)).Links);
        Workspace.DeleteFile("memory/2026-12-31.md");
        var next = new MemoryService(Workspace, Summarize, timeZone: TimeZoneInfo.Utc);
        Assert.Empty(await next.CaptureAsync(chat, history, Ct));
        Assert.Single(requests);
        Assert.Contains(note.Path, (await next.LoadAsync("memory/2026-12-31.md", Ct)).Links);
        history.Add(User("Use encrypted volume storage."));
        var update = Assert.Single(await next.CaptureAsync(chat, history, Ct));
        Assert.Equal(note.Path, update.Path);
        Assert.NotEqual(note.Revision, update.Revision);
        Assert.Equal(2, requests.Count);
        Assert.DoesNotContain("Prefer local files", requests[^1]);
        Assert.Contains("encrypted volume", requests[^1]);
        Assert.Equal(4, update.Sources.Count);
        Assert.Equal(2, Workspace.ListMemory().Count);
    }

    [Fact]
    public async Task AutomaticCaptureWaitsForFiveUsefulNewUserTurns()
    {
        var chat = Chat;
        var history = Enumerable.Range(1, 4).Select(n => User($"Decision number {n}.")).ToList();
        history.Add(Assistant("Next step is deployment."));
        Assert.Empty(await Memory.CaptureIfDueAsync(chat, history, Ct));
        Assert.Empty(Workspace.ListMemory());
        history.Add(User("Finalize the last decision."));
        Assert.Single(await Memory.CaptureIfDueAsync(chat, history, Ct));
        history.Add(User("Another note."));
        Assert.Empty(await Memory.CaptureIfDueAsync(chat, history, Ct));
        Assert.Single(await Memory.CaptureAsync(chat, history, Ct));
    }

    [Fact]
    public async Task CaptureSkipsSecretsToolOutputImagesAndUnfinishedMessages()
    {
        string? submitted = null;
        var service = new MemoryService(Workspace, (prompt, _) =>
        {
            submitted = prompt;
            return Task.FromResult("User selected UTC.");
        }, timeZone: TimeZoneInfo.Utc);
        var chat = Chat with { Name = "api_key = sensitive-chat" };
        ChatMessage[] messages =
        [
            User("api_key = sensitive-key"),
            User("Timezone is UTC.") with { Reasoning = "sensitive-trace", Attachments = [new("a", "image/png", "sensitive-image")] },
            Assistant("sensitive-partial") with { IsPartial = true },
            Assistant("sensitive-error") with { IsError = true },
            Assistant("sensitive-action") with { ToolCalls = [new("id", "read_file", "{}")] },
            new(Role.Tool, "sensitive-output"),
            new(Role.System, "sensitive-system")
        ];
        var note = Assert.Single(await service.CaptureAsync(chat, messages, Ct));
        Assert.NotNull(submitted);
        Assert.Contains("Timezone is UTC", submitted);
        Assert.DoesNotContain("sensitive", submitted);
        Assert.DoesNotContain("sensitive", note.Content);
        Assert.Equal("Conversation", note.Name);
        Assert.Equal(2, note.Sources.Count);
    }

    [Fact]
    public async Task NoOpOrFailedSummariesDoNotPersistEmptyNotes()
    {
        var empty = new MemoryService(Workspace, (_, _) => Task.FromResult(" "));
        var chat = Chat;
        Assert.Empty(await empty.CaptureAsync(chat, [User("Consider alternatives.")], Ct));
        Assert.Empty(await Memory.CaptureAsync(chat, [User("Thanks!"), Assistant("Okay")], Ct));
        var stopped = new MemoryService(Workspace, (_, _) => throw new OperationCanceledException());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            stopped.CaptureAsync(chat, [User("Retain this note.")], Ct));
        var failed = new MemoryService(Workspace, (_, _) => Task.FromResult("password = sensitive-value"));
        await Assert.ThrowsAsync<InvalidDataException>(() => failed.CaptureAsync(chat, [User("Note this.")], Ct));
        Assert.Empty(Workspace.ListMemory());
    }

    [Fact]
    public async Task NotesSplitAtTheAgentTimeZoneMidnight()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+2", TimeSpan.FromHours(2), "UTC+2", "UTC+2");
        var service = new MemoryService(Workspace, timeZone: zone);
        var notes = await service.CaptureAsync(Chat, [
            User("Very late meeting.") with { CreatedAt = Time.AddHours(9) },
            User("Early meeting tomorrow.") with { CreatedAt = Time.AddHours(10) }
        ], Ct);
        Assert.Equal(2, notes.Count);
        Assert.StartsWith("memory/2026-12-31/", notes[0].Path);
        Assert.StartsWith("memory/2027-01-01/", notes[1].Path);
    }

    [Fact]
    public async Task ConcurrentDuplicateCaptureMergesExactlyOnce()
    {
        var chat = Chat;
        var message = User("Remember the blue notebook.");
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            new MemoryService(Workspace, timeZone: TimeZoneInfo.Utc).CaptureAsync(chat, [message], Ct)));
        var note = Assert.Single(responses.SelectMany(n => n));
        Assert.Equal(2, note.Sources.Count);
        Assert.Equal(2, Workspace.ListMemory().Count);
    }

    [Fact]
    public async Task EditingTheIndexPreservesManualSectionsAndRejectsBrokenMarkers()
    {
        const string indexPath = "memory/2026-12-31.md";
        const string index = "---\r\nname: My journal\r\n---\r\n# Written by hand\r\n" +
            "<!-- notes:auto -->\r\nobsolete\r\n<!-- /notes:auto -->\r\nKeep this text.\r\n";
        await Workspace.WriteTextAsync(indexPath, index, Ct);
        await Workspace.WriteTextAsync("memory/2026-12-31/one.md", "# Release\nKeep the original file.", Ct);
        var updated = await Memory.RebuildDayAsync(Day, Ct);
        Assert.NotNull(updated);
        Assert.StartsWith("---\r\nname: My journal\r\n---\r\n# Written by hand\r\n", updated.Content);
        Assert.EndsWith("\r\nKeep this text.\r\n", updated.Content);
        Assert.DoesNotContain("obsolete", updated.Content);
        Assert.Contains("[[memory/2026-12-31/one.md]]", updated.Content);
        var unchanged = await Memory.RebuildDayAsync(Day, Ct);
        Assert.Equal(updated.Revision, unchanged?.Revision);
        await Workspace.WriteTextAsync(indexPath, "<!-- notes:auto -->\nhandwritten", Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => Memory.RebuildDayAsync(Day, Ct));
        Assert.Equal("<!-- notes:auto -->\nhandwritten", await Workspace.ReadTextAsync(indexPath, Ct));
    }
}
