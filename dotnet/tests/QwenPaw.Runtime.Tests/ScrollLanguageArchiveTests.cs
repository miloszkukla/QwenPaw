using System.Text;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScrollLanguageReopenUsesCurrentCuesWithoutTranslatingArchivedEvidence(bool chinese)
    {
        SetScrollLanguage(chinese ? "en" : "zh");
        var prior = LocalizedSummary(!chinese);
        Add(new(Role.User, "Check order #123 and inventory"));
        var answer = new ChatMessage(Role.Assistant, "Located order #123\n⟦ 订单 #123 · verified ⟧");
        Add(answer);
        Add(new(Role.User, "Check stock"));
        var model = _provider with { ContextSize = 8000 };
        var first = Manager();
        await first.PrepareAsync(model, first.ModelGuidance, [], (_, _) => Task.FromResult(prior),
            force: true, cancellationToken: Token);
        var originalDirectory = first.State.Index.Describe();
        SetScrollLanguage(chinese ? "zh-Hans" : "ru");
        _store.Dispose();

        using var store = new PawStore(_root.FullName);
        var current = new ScrollContextManager(store, _chat, counter: new CharacterCounter());
        var window = await current.PrepareAsync(model, current.ModelGuidance, [], cancellationToken: Token);
        var banner = Assert.Single(window.Messages, m => m.ContextTag == "scroll_memory");
        Assert.Equal(0, window.Evicted);
        Assert.Equal(Role.User, banner.Role);
        Assert.False(banner.IsRequest);
        Assert.StartsWith("<system-info>", banner.Text);
        Assert.EndsWith("</system-info>", banner.Text);
        Assert.Contains("[context compressed]", banner.Text);
        Assert.Contains("END OF ARCHIVED INDEX", banner.Text);
        Assert.Contains("recall_history(op=\"expand\"", banner.Text);
        Assert.Contains(chinese ? "归档索引" : "Archived evidence", banner.Text);
        Assert.Contains(chinese ? "覆盖 seq 1-2" : "Covered seq 1-2", banner.Text);
        Assert.Contains(chinese ? "用户最新的实际请求" : "latest live user request", banner.Text);
        Assert.Contains("订单 #123 · verified", banner.Text);
        Assert.Contains(prior, banner.Text);
        Assert.Equal("Check stock", window.Messages[^1].Text);
        Assert.Equal(originalDirectory, current.State.Index.Describe());
        Assert.Equal(answer.Text, store.History(_chat.Id)[1].Text);
        Assert.Equal(3, store.History(_chat.Id).Count);

        store.Append(_chat.Id, new(Role.Assistant, "Stock checked"));
        store.Append(_chat.Id, new(Role.User, "What remains?"));
        string? submitted = null;
        var updated = await current.PrepareAsync(model, current.ModelGuidance, [], (prompt, _) =>
        {
            submitted = prompt;
            throw new IOException("Synthetic offline provider");
        }, force: true, cancellationToken: Token);
        Assert.NotNull(submitted);
        Assert.Contains(chinese ? "更新上一份 continuation summary" : "Update the previous continuation summary", submitted);
        Assert.Contains(prior, submitted);
        Assert.Contains("Stock checked", submitted);
        Assert.DoesNotContain("What remains?", submitted);
        Assert.Equal(new ContinuationSummary(1, 2, prior, Stale: true), current.State.Summary);
        Assert.Contains(chinese ? "已过时" : "stale", updated.Messages[1].Text);
        Assert.Equal(4, current.State.Through);
    }

    [Fact]
    public async Task ScrollLanguageSmallModelUsesLocalizedRecoveryCueAndPreservesSavedSummary()
    {
        SetScrollLanguage("zh");
        Add(new(Role.User, "first"));
        Add(new(Role.Assistant, "done\n⟦ 确认完成 ⟧"));
        Add(new(Role.User, "next"));
        var state = new ScrollState
        {
            Through = 2,
            EvictedRows = 2,
            Summary = new(1, 2, LocalizedSummary(true) + "\n- " + new string('文', 1500))
        };
        state.Index.Add(_store.Rows(_chat.Id, 1, 2));
        Save(state);

        var manager = Manager();
        var view = await manager.PrepareAsync(_provider with { ContextSize = 650 }, "", [], cancellationToken: Token);
        var banner = Assert.Single(view.Messages, m => m.ContextTag == "scroll_memory");
        Assert.Contains("[seq 1-2] 明细已折叠", banner.Text);
        Assert.Contains("recall_history(op=\"expand\", lo=1, hi=2)", banner.Text);
        Assert.DoesNotContain("## Active Task", banner.Text);
        Assert.Equal(state.Summary, Manager().State.Summary);
        Assert.Equal("next", view.Messages[^1].Text);
    }

    [Fact]
    public async Task ScrollLanguagePreviewAndFoldKeepTheSameExactRecoveryPointer()
    {
        SetScrollLanguage("zh");
        new ScrollOptions(ToolPreviewBytes: 512).Save(_store, _chat.AgentId);
        Add(new(Role.User, "检查结果"));
        var original = Tool(0, string.Concat(Enumerable.Repeat("测试🟢", 300)));
        var manager = Manager();
        var preview = await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        const string pointer = "recall_history(op=\"recall_tool\", tool_call_id=\"call-0\", seq=3)";
        Assert.Contains("完整输出保存在历史记录中", preview.Messages[^1].Text);
        Assert.Contains(pointer, preview.Messages[^1].Text);
        Assert.True(Encoding.UTF8.GetByteCount(preview.Messages[^1].Text) <= 512);
        Assert.DoesNotContain('\uFFFD', preview.Messages[^1].Text);
        manager.Acknowledge("answer", "answer");
        for (int i = 1; i < 6; i++) Tool(i, new string('n', 80));

        var folded = await Manager().PrepareAsync(_provider, "", [], force: true, cancellationToken: Token);
        Assert.Equal(1, folded.ActiveFolded);
        Assert.Contains("[scroll folded]", folded.Messages[3].Text);
        Assert.Contains("找回结果", folded.Messages[3].Text);
        Assert.Contains(pointer, folded.Messages[3].Text);
        SetScrollLanguage("en");
        var restored = Manager();
        var english = await restored.PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Contains("recover with", english.Messages[3].Text);
        Assert.Contains(pointer, english.Messages[3].Text);
        var replay = restored.Recall.Read(new("recall_tool", ToolCallId: "call-0", Seq: 3), Token);
        Assert.Contains(original.Text, replay.Text);
        Assert.Equal(original.Text, _store.History(_chat.Id)[2].Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScrollLanguageRecallCueAcceptsOnlyARealCursor(bool valid)
    {
        SetScrollLanguage("zh-CN");
        Add(new(Role.User, "检查历史"));
        Add(new(Role.Assistant, "", [new("recall", "recall_history", "{}")]));
        string cursor = new string('a', 24) + "." + new string('b', 24) + ".200";
        string suffix = valid ? cursor : "invalid input";
        Add(new(Role.Tool, new string('x', 400) + "\nnext_cursor=" + suffix,
            ToolCallId: "recall", ToolName: "recall_history"));
        for (int i = 1; i < 6; i++) Tool(i, "new");
        var manager = Manager();
        await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        manager.Acknowledge("answer", "answer");

        var next = await Manager().PrepareAsync(_provider, "", [], force: true, cancellationToken: Token);
        var stub = next.Messages[3].Text;
        Assert.Contains("[scroll recall folded]", stub);
        Assert.Contains("请勿重复读取此页", stub);
        Assert.DoesNotContain("invalid input", stub);
        Assert.Contains(valid ? $"cursor=\"{cursor}\"" : "请缩小范围", stub);
    }
}
