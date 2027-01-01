using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed class RetryBranchTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly ProviderProfile Model = new("chosen", "Main", ProviderKind.Responses,
        "https://offline.invalid/v1", "gpt-6.3-astra");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-retry-");
    private readonly ChatSpec _chat = ChatSpec.Create("main", "Original") with
    {
        ProviderId = Model.Id,
        GroupId = "examples",
        Pinned = true
    };
    private readonly PawStore _store;
    private int _next;

    public RetryBranchTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(Model);
        _store.SaveProvider(Model with { Id = "fallback" });
        _store.SaveAgent(new("main", "Main", "", "fallback"));
        _store.SaveChat(_chat);
    }

    private RunInfo Start(ChatSpec? chat = null)
    {
        var run = new RunInfo($"turn-{++_next}", (chat ?? _chat).Id, Model.Id, Model.Model,
            RunState.Running, DateTimeOffset.UnixEpoch.AddMinutes(_next));
        _store.SaveRun(run);
        return run;
    }

    private void Turn(RunInfo run, RunState state, params ChatMessage[] messages)
    {
        foreach (var message in messages) _store.Append(run.ChatId, message, run.Id);
        _store.SaveRun(run with { State = state, EndedAt = run.StartedAt.AddSeconds(1), Usage = new(7, 3) });
    }

    private RetrySnapshot Sample()
    {
        Turn(Start(), RunState.Completed, new(Role.User, "prior"), new(Role.Assistant, "settled"));
        Turn(Start(), RunState.Completed,
            new(Role.User, "/goal as text", Attachments: [new("note.md", "text/markdown", "eA==")]),
            new(Role.Assistant, "discarded"));
        return _store.ReviewRetry(_chat, Token);
    }

    [Fact]
    public void ReopenedBranchCopiesOnlyTheSettledPrefixAndAnIndependentUnsentDraft()
    {
        var configured = _store.SetChatReasoning(_chat, Model, "low");
        _store.SetSetting("scroll:" + _chat.Id, "original scroll");
        _store.SetSetting("cloud-tools:" + _chat.Id, "grant");
        var review = Sample();
        var original = _store.GetSession(_chat.AgentId, _chat.Id, Token);
        var usage = _store.Usage().ToArray();
        Assert.Equal(2, review.PrefixCount);
        Assert.Equal(review.RequestSeq, _store.GetMessage(_chat.Id, review.Request.Id)!.Seq);
        Assert.Equal(original!.Revision, review.Revision);
        Assert.Equal("turn-2", review.Run.Id);
        Assert.Single(_store.Chats("main"));

        using var other = new PawStore(_root.FullName);
        var draft = other.BranchRetry(review, cancellationToken: Token);
        var child = draft.Chat;
        Assert.Equal(child, other.GetChat(child.Id));
        Assert.NotEqual(_chat.Id, child.Id);
        Assert.NotEqual(_chat.StorageId, child.StorageId);
        Assert.NotEqual(_chat.SessionId, child.SessionId);
        Assert.Equal(_chat.Id, child.ParentChatId);
        Assert.Equal("Retry · Original", child.Name);
        Assert.False(child.Pinned);
        Assert.Equal(_chat.GroupId, child.GroupId);
        Assert.Equal(_chat.ProviderId, child.ProviderId);
        Assert.Equal(configured.ReasoningPreferences, child.ReasoningPreferences);
        Assert.Null(other.Setting("scroll:" + child.Id));
        Assert.Null(other.Setting("cloud-tools:" + child.Id));
        Assert.Equal("original scroll", other.Setting("scroll:" + _chat.Id));
        Assert.Equal("/goal as text", draft.Text);
        Assert.NotSame(review.Request.Attachments, draft.Attachments);
        Assert.Equal(new Attachment("note.md", "text/markdown", "eA=="), Assert.Single(draft.Attachments!));
        Assert.Equal(_store.History(_chat.Id).Take(2), other.History(child.Id));
        Assert.All(other.Messages(child.Id), row => Assert.Null(row.RunId));
        Assert.Empty(other.Runs(child.Id));
        Assert.Equal(usage, other.Usage());
        Assert.Equal(original, _store.GetSession(_chat.AgentId, _chat.Id, Token));
    }

    [Theory]
    [InlineData(RunState.Completed, true)]
    [InlineData(RunState.Cancelled, true)]
    [InlineData(RunState.Failed, true)]
    [InlineData(RunState.Interrupted, true)]
    [InlineData(RunState.Failed, false)]
    [InlineData(RunState.Cancelled, false)]
    [InlineData(RunState.Interrupted, false)]
    public void FirstRequestCanReturnAnAttachmentOnlyDraftEvenAfterAStoppedRun(RunState state, bool answer)
    {
        var request = new ChatMessage(Role.User, "", Attachments: [new("input.md", "text/markdown", "eA==")]);
        var last = new ChatMessage(Role.Assistant, "response", IsPartial: state != RunState.Completed);
        Turn(Start(), state, answer ? [request, last] : [request]);
        var review = _store.ReviewRetry(_chat, Token);
        Assert.Equal(state, review.Run.State);
        Assert.Equal(0, review.PrefixCount);
        var draft = _store.BranchRetry(review, "  Another attempt  ", Token);
        Assert.Equal("Another attempt", draft.Chat.Name);
        Assert.Empty(_store.History(draft.Chat.Id));
        Assert.Empty(draft.Text);
        Assert.Equal(request.Attachments, draft.Attachments);
        if (answer) Assert.Equal(last, _store.History(_chat.Id).Last());
    }

    [Fact]
    public void CompleteToolGroupsAllowRepeatedIdsAndOutOfOrderResultsWithoutPromotingContinuationPrompts()
    {
        Turn(Start(), RunState.Completed, new(Role.User, "first"),
            new(Role.Assistant, "", [new("a", "read", "{}"), new("b", "search", "{}")]),
            new(Role.Tool, "found", ToolCallId: "b", ToolName: "search"),
            new(Role.Tool, "file", ToolCallId: "a", ToolName: "read"),
            new(Role.Assistant, "", [new("a", "query", "{}")]),
            new(Role.Tool, "denied", ToolCallId: "a", ToolName: "query", IsError: true),
            new(Role.Assistant, "done\n⟦topic⟧"));
        Turn(Start(), RunState.Completed, new(Role.User, "  original\nprompt  "),
            new(Role.User, "keep going") { ContextTag = "auto_continue" }, new(Role.Assistant, "last"));
        var draft = _store.BranchRetry(_store.ReviewRetry(_chat, Token), cancellationToken: Token);
        Assert.Equal("  original\nprompt  ", draft.Text);
        Assert.Null(draft.Attachments);
        var copied = _store.History(draft.Chat.Id);
        Assert.Equal(7, copied.Count);
        Assert.Equal("done\n⟦topic⟧", copied[^1].Text);
        Assert.Equal("b", copied[2].ToolCallId);
        Assert.Equal("query", Assert.Single(copied[4].ToolCalls!).Name);
    }

    [Theory]
    [InlineData("console", "chat", "visitor")]
    [InlineData("external", "chat", "local")]
    [InlineData("console", "import-codex", "local")]
    [InlineData("console", "import-qoder", "local")]
    [InlineData("console", "mission-import", "local")]
    [InlineData("console", "task", "local")]
    [InlineData("console", "scheduled", "local")]
    [InlineData("mobile", "mobile", "local")]
    public void OwnerAndProvenanceMustMatchBothStoredAndSelectedChat(string channel, string source, string user)
    {
        var foreign = ChatSpec.Create("main", channel: channel, source: source, userId: user);
        _store.SaveChat(foreign);
        Turn(Start(foreign), RunState.Completed, new(Role.User, "test"), new(Role.Assistant, "done"));
        Assert.Throws<InvalidOperationException>(() => _store.ReviewRetry(foreign, Token));
        Assert.Throws<InvalidOperationException>(() =>
            _store.ReviewRetry(foreign with { Channel = "console", Source = "chat", UserId = "local" }, Token));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("orphan")]
    [InlineData("pending")]
    [InlineData("duplicate call")]
    [InlineData("duplicate result")]
    [InlineData("wrong name")]
    [InlineData("wrong id")]
    [InlineData("interleaved")]
    [InlineData("cross-run")]
    public void AmbiguousOrUnfinishedPrefixesCannotBeRetried(string problem)
    {
        var call = new ToolCall("one", "read", "{}");
        var result = new ChatMessage(Role.Tool, "found", ToolCallId: "one", ToolName: "read");
        var prompt = new ChatMessage(Role.Assistant, "", [call]);
        ChatMessage[] prefix = problem switch
        {
            "partial" => [new(Role.Assistant, "unfinished", IsPartial: true)],
            "orphan" => [result],
            "pending" => [prompt],
            "duplicate call" => [prompt with { ToolCalls = [call, call] }, result],
            "duplicate result" => [prompt, result, result with { Id = "repeat" }],
            "wrong name" => [prompt, result with { ToolName = "write" }],
            "wrong id" => [prompt, result with { ToolCallId = "two" }],
            "interleaved" => [prompt, new(Role.User, "interrupt"), result],
            "cross-run" => [prompt],
            _ => throw new ArgumentException(problem)
        };
        Turn(Start(), RunState.Failed, prefix);
        if (problem == "cross-run") _store.Append(_chat.Id, result);
        Turn(Start(), RunState.Completed, new(Role.User, "test"), new(Role.Assistant, "done"));
        Assert.Throws<InvalidOperationException>(() => _store.ReviewRetry(_chat, Token));
        Assert.Single(_store.Chats("main"));
    }

    [Theory]
    [InlineData("missing user")]
    [InlineData("synthetic user")]
    [InlineData("partial user")]
    [InlineData("empty user")]
    [InlineData("multiple users")]
    [InlineData("unfinished tool")]
    [InlineData("partial success")]
    [InlineData("partial before end")]
    [InlineData("missing answer")]
    [InlineData("missing run link")]
    [InlineData("unrelated suffix")]
    public void NeverFallsBackToAnEarlierEligibleTurn(string problem)
    {
        Sample();
        var user = new ChatMessage(Role.User, "next");
        var reply = new ChatMessage(Role.Assistant, "next answer");
        ChatMessage[] messages = problem switch
        {
            "missing user" => [reply],
            "synthetic user" => [user with { ContextTag = "scroll_memory" }, reply],
            "partial user" => [user with { IsPartial = true }, reply],
            "empty user" => [user with { Text = "  " }, reply],
            "multiple users" => [user, new(Role.User, "second"), reply],
            "unfinished tool" => [user, new(Role.Assistant, "", [new("id", "read", "{}")])],
            "partial success" => [user, reply with { IsPartial = true }],
            "partial before end" => [user, reply with { IsPartial = true }, new(Role.Assistant, "later")],
            "missing answer" => [user],
            "missing run link" => [],
            "unrelated suffix" => [user, reply],
            _ => throw new ArgumentException(problem)
        };
        var failed = problem is "partial before end" or "unfinished tool";
        Turn(Start(), failed ? RunState.Failed : RunState.Completed, messages);
        if (problem == "unrelated suffix") _store.Append(_chat.Id, new(Role.User, "later"));
        Assert.Throws<InvalidOperationException>(() => _store.ReviewRetry(_chat, Token));
    }

    [Fact]
    public void AReviewCannotBeRewrittenByTheCallerOrAppliedToAProfileCopy()
    {
        var review = Sample();
        void Refuse(RetrySnapshot changed) => Assert.ThrowsAny<InvalidOperationException>(() =>
            _store.BranchRetry(changed, cancellationToken: Token));
        Refuse(review with { Chat = review.Chat with { StorageId = "other" } });
        Refuse(review with { Chat = review.Chat with { AgentId = "other" } });
        Refuse(review with { Chat = review.Chat with { GroupId = "other" } });
        Refuse(review with { RequestSeq = review.RequestSeq + 1 });
        Refuse(review with { PrefixCount = 0 });
        Refuse(review with { Run = review.Run with { Model = "other" } });
        Refuse(review with { Request = review.Request with { Text = "altered" } });
        Refuse(review with { Revision = "forged" });
        var copy = _root.CreateSubdirectory("copy");
        _store.Backup(Path.Combine(copy.FullName, "qwenpaw.db"));
        using var duplicate = new PawStore(copy.FullName);
        Assert.Throws<SessionConflictException>(() => duplicate.BranchRetry(review, cancellationToken: Token));
        review.Request.Attachments![0] = new("note.md", "text/markdown", "eQ==");
        Refuse(review);
        Assert.Single(_store.Chats("main"));
        Assert.Single(duplicate.Chats("main"));
    }

    [Theory]
    [InlineData("prefix")]
    [InlineData("request")]
    [InlineData("answer")]
    [InlineData("running")]
    [InlineData("approval")]
    [InlineData("newer run")]
    [InlineData("newer request")]
    [InlineData("archive")]
    [InlineData("recreated")]
    [InlineData("model")]
    [InlineData("reasoning")]
    public void ChangesAfterReviewNeverCreateAChild(string change)
    {
        var review = Sample();
        using var second = new PawStore(_root.FullName);
        switch (change)
        {
            case "prefix" or "request" or "answer":
                var before = _store.History(_chat.Id);
                int index = change == "prefix" ? 0 : change == "request" ? 2 : 3;
                Execute("""
                    UPDATE messages SET payload = json_set(payload, '$.Text', $1) WHERE message_id = $2
                    """, new string('x', before[index].Text.Length), before[index].Id);
                Assert.Equal(review.Chat, _store.GetChat(_chat.Id));
                break;
            case "running" or "approval":
                var run = Start();
                if (change == "approval") _store.SaveRun(run with { State = RunState.WaitingForApproval });
                Assert.Throws<InvalidOperationException>(() => second.ReviewRetry(_chat, Token));
                break;
            case "newer run": Turn(Start(), RunState.Failed); break;
            case "newer request": Turn(Start(), RunState.Failed, new ChatMessage(Role.User, "more")); break;
            case "archive":
                _store.SaveChat(_chat with { Archived = true });
                Assert.Throws<InvalidOperationException>(() => second.ReviewRetry(_chat, Token));
                break;
            case "recreated":
                _store.DeleteChat(_chat.Id);
                _store.SaveChat(_chat with { SessionId = "other" });
                break;
            case "model": _store.SetChatProvider(_chat, null); break;
            case "reasoning": _store.SetChatReasoning(_chat, Model, "low"); break;
        }

        Assert.ThrowsAny<InvalidOperationException>(() => second.BranchRetry(review, cancellationToken: Token));
        Assert.Single(second.Chats("main", includeArchived: true));
    }

    [Fact]
    public void CancelledReviewAndFailedCopyLeaveNoPartialBranch()
    {
        var review = Sample();
        var stopped = new CancellationToken(canceled: true);
        Assert.ThrowsAny<OperationCanceledException>(() => _store.ReviewRetry(_chat, stopped));
        Assert.ThrowsAny<OperationCanceledException>(() => _store.BranchRetry(review, cancellationToken: stopped));
        Assert.Throws<ArgumentException>(() => _store.BranchRetry(review, "line\nbreak", Token));
        Execute("""
            CREATE TRIGGER reject_copy BEFORE INSERT ON messages
            BEGIN SELECT RAISE(ABORT, 'fixture failure'); END
            """);
        Assert.Throws<InvalidOperationException>(() => _store.BranchRetry(review, cancellationToken: Token));
        Assert.Single(_store.Chats("main"));
        Assert.Equal(review.Revision, _store.ReviewRetry(_chat, Token).Revision);
    }

    [Fact]
    public void EarlierBodiesAndAttachmentsAreCopiedVerbatimAndInvalidateAReviewWhenChanged()
    {
        var file = new Attachment("file.md", "text/markdown", new string('A', 1_000_000));
        var input = new ChatMessage(Role.User, "prior", Attachments: [file]);
        var output = new ChatMessage(Role.Assistant, "settled", Reasoning: "reasoning");
        Turn(Start(), RunState.Completed, input, output);
        Turn(Start(), RunState.Completed, new(Role.User, "question"), new(Role.Assistant, "done"));
        var review = _store.ReviewRetry(_chat, Token);
        var draft = _store.BranchRetry(review, cancellationToken: Token);
        var prefix = _store.History(draft.Chat.Id);
        Assert.Equal("prior", prefix[0].Text);
        Assert.Equal(file, Assert.Single(prefix[0].Attachments!));
        Assert.Equal(output, prefix[1]);

        Execute("UPDATE messages SET payload = json_set(payload, '$.Attachments[0].DataBase64', $1) WHERE seq = $2",
            new string('B', 1_000_000), _store.GetMessage(_chat.Id, input.Id)!.Seq.ToString());
        Assert.Throws<SessionConflictException>(() => _store.BranchRetry(review, cancellationToken: Token));
        Assert.Equal(2, _store.Chats("main").Count);
    }

    [Fact]
    public void AnUnboundTranscriptCannotBorrowAnEarlierRun()
    {
        _store.Append(_chat.Id, new(Role.User, "unbound"));
        Assert.Throws<InvalidOperationException>(() => _store.ReviewRetry(_chat, Token));
        var review = Sample();
        _store.ReplaceHistory(_chat.Id, _store.History(_chat.Id));
        Assert.Throws<InvalidOperationException>(() => _store.ReviewRetry(_chat, Token));
        Assert.Throws<InvalidOperationException>(() => _store.BranchRetry(review, cancellationToken: Token));
        Assert.Single(_store.Chats("main"));
    }

    private void Execute(string sql, params string[] parameters)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "qwenpaw.db"),
            Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < parameters.Length; ++i) command.Parameters.AddWithValue($"${i + 1}", parameters[i]);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(recursive: true);
    }
}
