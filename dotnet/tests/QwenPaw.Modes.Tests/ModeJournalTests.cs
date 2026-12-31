using System.Text.Json.Nodes;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Modes.Tests;

public sealed class ModeJournalTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-mode-journal-");
    private readonly PawStore _store;
    private readonly ModeJournal _journal;
    private readonly ChatSpec _chat = ChatSpec.Create("main", sessionId: "session");
    private string Key => "modes:" + _chat.Id;

    public ModeJournalTests()
    {
        _store = new PawStore(_root.FullName);
        _store.SaveProvider(new("test", "Offline", ProviderKind.OpenAI, "https://offline.invalid", "placeholder"));
        _store.SaveAgent(new("main", "Coordinator", "Main agent", "test"));
        _store.SaveChat(_chat);
        _journal = new(_store);
    }

    private ModeSession Workflow() => new(Guid.NewGuid().ToString("N"), _chat.Id, _chat.AgentId,
        WorkflowMode.Team, "Review the plan", new ModeOptions(), ModePhase.Exec);

    private ModeSlot? Read() => _journal.Access<ModeSlot?>(_chat.Id, (_, slot) => (slot, slot));
    private void Save(ModeSlot? slot) => _journal.Access(_chat.Id, (_, _) => (slot, true));

    [Fact]
    public void ReadsPreserveStoredBytesAndMutableChatMetadataDoesNotInvalidateTheSession()
    {
        Assert.Null(Read());
        Assert.Null(_store.Setting(Key));
        var session = Workflow();
        Save(new(session));
        string formatted = " \n" + _store.Setting(Key);
        _store.SetSetting(Key, formatted);
        _store.SaveChat(_chat with { Name = "Renamed", Pinned = true, UpdatedAt = _chat.UpdatedAt.AddMinutes(2) });
        Assert.Equal(session.Id, Read()!.Session.Id);
        Assert.Equal(formatted, _store.Setting(Key));

        var replacement = Workflow();
        Save(new(replacement));
        using var other = new PawStore(_root.FullName);
        var reopened = new ModeJournal(other);
        Assert.Equal(replacement.Id, reopened.Access(_chat.Id, (_, slot) => (slot, slot!.Session.Id)));
        Save(null);
        Assert.Null(other.Setting(Key));
        Assert.Null(Read());
    }

    [Fact]
    public void RecycledChatIdsCannotAdoptAStaleSession()
    {
        Save(new(Workflow()));
        string? stored = _store.Setting(Key);
        foreach (var replacement in new[]
        {
            _chat with { StorageId = "other" }, _chat with { SessionId = "other" },
            _chat with { UserId = "other" }, _chat with { Channel = "other" },
            _chat with { Source = "other" }, _chat with { CreatedAt = _chat.CreatedAt.AddSeconds(1) }
        })
        {
            _store.DeleteChat(_chat.Id);
            _store.SaveChat(replacement);
            _store.SetSetting(Key, stored);
            Assert.Throws<InvalidDataException>(() => Read());
            Assert.Throws<InvalidDataException>(() => Save(new(Workflow())));
            Assert.Equal(stored, _store.Setting(Key));
        }
    }

    [Fact]
    public void ChatAndRecordAreRecheckedImmediatelyBeforeCommit()
    {
        using var other = new PawStore(_root.FullName);
        var session = Workflow();
        Assert.Throws<InvalidOperationException>(() => _journal.Access(_chat.Id, (_, _) =>
        {
            other.DeleteChat(_chat.Id);
            other.SaveChat(_chat with { UserId = "replacement" });
            return (new ModeSlot(session), true);
        }));
        Assert.Null(other.Setting(Key));

        Save(new(session));
        string newer = _store.Setting(Key) + " ";
        Assert.Throws<InvalidOperationException>(() => _journal.Access(_chat.Id, (_, _) =>
        {
            other.SetSetting(Key, newer);
            return ((ModeSlot?)null, true);
        }));
        Assert.Equal(newer, _store.Setting(Key));
    }

    [Fact]
    public void CorruptOrMismatchedSlotsNeverReachTheEditor()
    {
        var session = Workflow();
        Save(new(session));
        string raw = _store.Setting(Key)!;
        string Change(string field, JsonNode? value)
        {
            var entry = JsonNode.Parse(raw)!;
            entry["Slot"]!["Session"]![field] = value;
            return entry.ToJsonString();
        }

        foreach (string value in new[]
        {
            "{", "null", "{}", Change("ChatId", "other"), Change("AgentId", "other"),
            Change("Status", "Unknown"), Change("Revision", -1), Change("Events", new JsonArray((JsonNode?)null)),
            Change("Options", null), Change("Pending", new JsonObject())
        })
        {
            _store.SetSetting(Key, value);
            bool edited = false;
            Assert.Throws<InvalidDataException>(() => _journal.Access(_chat.Id, (_, slot) =>
            {
                edited = true;
                return (slot, true);
            }));
            Assert.False(edited);
            Assert.Equal(value, _store.Setting(Key));
        }

        _store.SetSetting(Key, raw);
        Assert.Throws<InvalidDataException>(() => Save(new(session with { ChatId = "foreign" })));
        Assert.Throws<InvalidDataException>(() => Save(new(session with { AgentId = "foreign" })));
        Assert.Throws<InvalidDataException>(() => Save(new(session, "invalid")));
        Assert.Equal(raw, _store.Setting(Key));
    }

    [Fact]
    public void InvalidAttemptHistoryOrReceiptSetsCannotReplaceTheStoredWorkflow()
    {
        var attempt = new ModeAttempt("one", ModePhase.Exec, 1, 1, ["child"], ["fork"]);
        var session = Workflow() with { Revision = 2, Iterations = 1, Attempts = [attempt], LastAttempt = attempt };
        Save(new(session));
        string? stored = _store.Setting(Key);
        foreach (var invalid in new[]
        {
            session with { Attempts = [null!] },
            session with { Attempts = [attempt, attempt] },
            session with { Attempts = [attempt with { ChildIds = ["child", "child"] }] },
            session with { Pending = attempt with { ChildIds = [" "] } },
            session with { LastAttempt = attempt with { ForkIds = [null!] } },
            session with { LastAttempt = attempt with { InputRevision = session.Revision + 1 } },
            session with { Attempts = [attempt with { ForkIds = Enumerable.Range(1, 11).Select(i => $"f{i}").ToArray() }] },
            session with { Attempts = Enumerable.Range(1, 61).Select(i => attempt with { Id = $"attempt-{i}" }).ToArray() }
        })
        {
            Assert.Throws<InvalidDataException>(() => Save(new(invalid)));
            Assert.Equal(stored, _store.Setting(Key));
        }
    }

    [Fact]
    public async Task CompetingStoreInstancesCommitEachRevisionExactlyOnce()
    {
        using var other = new PawStore(_root.FullName);
        Save(new(Workflow()));
        var token = TestContext.Current.CancellationToken;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<long[]> Advance(ModeJournal journal) => Task.Run(async () =>
        {
            await start.Task.WaitAsync(token);
            var results = new long[15];
            for (int i = 0; i < results.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                results[i] = journal.Access(_chat.Id, (_, slot) =>
                {
                    var current = slot!.Session;
                    var next = current with { Revision = current.Revision + 1 };
                    return (new ModeSlot(next), next.Revision);
                });
                await Task.Yield();
            }
            return results;
        }, token);

        var first = Advance(_journal);
        var second = Advance(new ModeJournal(other));
        start.SetResult();
        var revisions = await Task.WhenAll(first, second);
        Assert.Equal(Enumerable.Range(1, 30).Select(i => (long)i), revisions.SelectMany(r => r).Order());
        Assert.Equal(30, Read()!.Session.Revision);
    }

    [Theory]
    [InlineData(ModeStatus.Ready)]
    [InlineData(ModeStatus.Running)]
    public void InterruptedChargedAttemptIsRetainedForReconciliationExactlyOnce(ModeStatus status)
    {
        var attempt = new ModeAttempt("attempt", ModePhase.Exec, 6, 3, ["one", "two"], ["fork"]);
        var session = Workflow() with
        {
            Status = status, Revision = 7, Pending = attempt, Iterations = 3, PhaseAttempts = 2
        };
        string id;
        using (var runner = new ModeRunner())
        {
            id = runner.Id;
            Assert.True(ModeRunner.Alive(id));
            Save(new(session, id));
            Assert.Equal(id, Read()!.Runner);
            Assert.Equal(status, Read()!.Session.Status);
        }
        Assert.False(ModeRunner.Alive(id));
        Assert.False(ModeRunner.Alive("malformed"));

        var recovered = Read()!;
        Assert.Null(recovered.Runner);
        Assert.Equal(ModeStatus.NeedsReconciliation, recovered.Session.Status);
        Assert.Equal(8, recovered.Session.Revision);
        Assert.Equal(3, recovered.Session.Iterations);
        Assert.Equal(2, recovered.Session.PhaseAttempts);
        var pending = Assert.IsType<ModeAttempt>(recovered.Session.Pending);
        Assert.Equal(attempt.Id, pending.Id);
        Assert.Equal(attempt.InputRevision, pending.InputRevision);
        Assert.Equal(attempt.Number, pending.Number);
        Assert.Equal(attempt.ChildIds, pending.ChildIds);
        Assert.Equal(attempt.ForkIds, pending.ForkIds);

        using var other = new PawStore(_root.FullName);
        var durable = new ModeJournal(other).Access(_chat.Id, (_, slot) => (slot, slot!));
        Assert.Null(durable.Runner);
        Assert.Equal(8, durable.Session.Revision);
        Assert.Equal(attempt.Id, durable.Session.Pending!.Id);
    }

    [Theory]
    [InlineData(ModeStatus.Ready, false)]
    [InlineData(ModeStatus.Running, true)]
    [InlineData(ModeStatus.Completed, false)]
    [InlineData(ModeStatus.Cancelled, false)]
    [InlineData(ModeStatus.Failed, false)]
    [InlineData(ModeStatus.Exhausted, false)]
    public void AbandonedRunnerPausesNonterminalWorkAndPreservesIntegrationAndFinalStates(
        ModeStatus status, bool pendingIntegration)
    {
        var attempt = new ModeAttempt("settled", ModePhase.Exec, 0, 1, ["child"], ["fork"]);
        var original = Workflow() with
        {
            Status = status, PendingIntegration = pendingIntegration, Reason = "prior", Iterations = 1,
            Attempts = [attempt], LastAttempt = attempt, IntegrationTarget = "reviewed-target"
        };
        using (var runner = new ModeRunner())
        {
            Save(new(original, runner.Id));
            Assert.Equal(status, Read()!.Session.Status);
        }
        var result = Read()!;
        Assert.Null(result.Runner);
        Assert.Equal(original.IsTerminal ? status : ModeStatus.Paused, result.Session.Status);
        if (original.IsTerminal) Assert.Equal("prior", result.Session.Reason);
        Assert.Equal(pendingIntegration, result.Session.PendingIntegration);
        Assert.Equal("reviewed-target", result.Session.IntegrationTarget);
        Assert.Equal(attempt.ForkIds, Assert.Single(result.Session.Attempts).ForkIds);
        Assert.Equal(attempt.Id, result.Session.LastAttempt!.Id);
        Assert.Equal(1, result.Session.Revision);
        Assert.Equal(1, Read()!.Session.Revision);
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(recursive: true);
    }
}
