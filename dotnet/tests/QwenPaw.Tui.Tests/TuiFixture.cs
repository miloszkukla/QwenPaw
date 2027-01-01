using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Host;

namespace QwenPaw.Tui.Tests;

internal sealed class TuiFixture : IAsyncDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("qwenpaw-tui-").FullName;
    private readonly TerminalLayout _layout = new();
    private readonly CancellationToken _token = TestContext.Current.CancellationToken;

    internal TuiFixture(bool coding = false)
    {
        Host = new PawHost(Path.Combine(_directory, "profile"), new ScriptedLoop(this));
        ProjectDirectory = Directory.CreateDirectory(Path.Combine(_directory, "project")).FullName;
        Session = new TerminalSession(Host, projectDirectory: coding ? ProjectDirectory : null);
    }

    internal string ProjectDirectory { get; }
    internal ConcurrentQueue<TurnRequest> Requests { get; } = new();
    internal ConcurrentQueue<Func<ChatMessage?, ToolCall>> Script { get; } = new();
    internal PawHost Host { get; }
    internal TerminalSession Session { get; }
    internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal ConcurrentQueue<string> Prompts { get; } = new();
    internal Frame Draw(int width = 90, int height = 28) => _layout.Build(Session, width, height);
    internal string Screen(int width = 90, int height = 28) => string.Join('\n', Draw(width, height).Rows.Select(r => r.Text));

    internal Task Key(ConsoleKey key, bool ctrl = false, char c = '\0', bool shift = false) =>
        Session.KeyAsync(new(c, key, shift, false, ctrl));

    internal Task Send(string text)
    {
        Session.Editor.Set(text);
        return Key(ConsoleKey.Enter, c: '\r');
    }

    internal async Task Wait(Func<bool> done)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            Session.Tick();
            if (done()) return;
            await Task.Delay(10, limit.Token);
        }
    }

    internal Task Idle() => Wait(() => !Session.Busy && Session.Queue.Count == 0);

    public async ValueTask DisposeAsync()
    {
        await Session.DisposeAsync();
        await Host.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    private sealed class ScriptedLoop(TuiFixture app) : IAgentLoop
    {
        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(["fake"]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var prompt = request.History.Last(m => m.Role == Role.User).Text;
            app.Requests.Enqueue(request);
            app.Prompts.Enqueue(prompt);
            ChatMessage? previous = null;
            while (app.Script.TryDequeue(out var next))
            {
                var call = next(previous);
                yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, "", [call]));
                previous = await execute(call, cancellationToken);
                yield return new(TurnEventKind.Message, Message: previous);
            }
            if (prompt is "write" or "twice" or "long")
            {
                var count = prompt == "twice" ? 2 : 1;
                for (var index = 0; index < count; index++)
                {
                    var args = JsonSerializer.Serialize(new
                    {
                        file_path = $"output-{index}.md",
                        content = prompt == "long" ? new string('x', 2400) + "THE END" : "approved"
                    });
                    var call = new ToolCall($"call-{index}", "write_file", args);
                    yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, "", [call]));
                    var result = await execute(call, cancellationToken);
                    yield return new(TurnEventKind.Message, Message: result);
                }
            }

            yield return new(TurnEventKind.Text, Text: "Partial\n⟦pending");
            if (prompt == "hold") await app.Continue.Task.WaitAsync(cancellationToken);
            if (prompt == "fail") throw new InvalidOperationException("Failed on purpose");
            yield return new(TurnEventKind.Message,
                Message: new ChatMessage(Role.Assistant, $"Reply to {prompt}\n⟦private headline⟧", Reasoning: "Detailed reasoning"));
            yield return new(TurnEventKind.Usage, Usage: new TokenUsage(13, 7, 3));
        }
    }
}
