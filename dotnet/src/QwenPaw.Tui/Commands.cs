using System.Text;
using QwenPaw.Core;
using QwenPaw.Host;

namespace QwenPaw.Tui;

internal sealed partial class TerminalSession
{
    internal static readonly Choice[] Commands =
    [
        new("/help", "Commands and keyboard shortcuts"),
        new("/resume", "Choose a recent chat, list all, or enter an ID prefix"),
        new("/theme", "Choose a theme or enter a name or prompt"),
        new("/inspect", "Expand reasoning, tool parameters and results"),
        new("/tools", "Hide or show completed tool calls"),
        new("/model", "Show your model, list presets, select provider:model, or reset"),
        new("/clear", "Start fresh and keep this chat in history"),
        new("/compact", "Compact this chat with optional focus text"),
        new("/compact_str", "Read the continuation summary"),
        new("/context", "Show Scroll context usage"),
        new("/history", "List recent rows or search for words"),
        new("/message", "Expand a message by sequence number"),
        new("/usage", "Show input, output and cached tokens"),
        new("/goal", "Start or manage a verified goal"),
        new("/advisor", "Start a guided task or inspect the advisor"),
        new("/checkpoint", "Snapshot, compare or reopen a conversation"),
        new("/new", "Save eligible memories and start a fresh chat"),
        new("/status", "Show the agent and local model status"),
        new("/auto_memory_status", "Show automatic capture status"),
        new("/proactive", "Configure idle suggestions in the local inbox"),
        new("/dump_history", "Export a private debugging copy"),
        new("/load_history", "Review or restore a verified chat export"),
        new("/mission", "Plan or review a multi-step mission"),
        new("/skills", "List enabled skills"),
        new("/attach", "Stage a workspace file by relative path"),
        new("/detach", "Remove staged attachments"),
        new("/retry", "Retry a paused queue"),
        new("/cancel", "Stop the current run or command"),
        new("/quit", "Close the terminal")
    ];

    // Keep completion, help and dispatch on the same local-only command list.
    private static readonly Choice[] ProjectCommands =
    [
        new("/project", "Show this launch's directory and approval scope"),
        .. Commands.Where(c => c.Id is "/help" or "/resume" or "/theme" or "/inspect" or "/tools" or "/model"
            or "/clear" or "/compact" or "/compact_str" or "/context" or "/history" or "/message" or "/usage"
            or "/status" or "/attach" or "/detach" or "/retry" or "/cancel" or "/quit")
    ];

    private Choice[] AvailableCommands => _project == null ? Commands : ProjectCommands;

    private const string HelpKeys = """
        Enter sends or queues    Shift+Enter or Ctrl+J adds a line
        ↑ recalls the last queued draft when the editor is empty
        Tab completes a command    PgUp/PgDn scroll    Ctrl+End follows
        Ctrl+A/E line start/end    Ctrl+W delete word    Ctrl+U/K trim line
        Ctrl+T hides tools    Ctrl+I inspects    Esc cancels    Ctrl+C quits
        """;

    private Action<string>? _choose;
    internal int SuggestionIndex { get; private set; }

    internal Choice[] Suggestions => Editor.Text.StartsWith('/') && !Editor.Text.Any(char.IsWhiteSpace)
        ? AvailableCommands.Where(c => c.Id.StartsWith(Editor.Text, StringComparison.OrdinalIgnoreCase)).ToArray()
        : [];

    private void Pick(string title, Choice[] choices, Action<string> select)
    {
        if (choices.Length == 0) throw new InvalidOperationException("There are no options for this agent yet.");
        _choose = select;
        Menu = new(title, choices);
    }

    private void SetTheme(string name)
    {
        var theme = TerminalTheme.Resolve(name);
        _host.Store.SetSetting("tui:theme", theme.Id);
        Theme = theme;
        Info = $"Theme · {theme.Name}";
    }

    private void SetModel(string id)
    {
        var reset = id == "reset";
        var provider = reset ? _host.Provider(Agent.ProviderId) :
            _host.Store.Providers().FirstOrDefault(p => id == p.Id || id == $"{p.Id}:{p.Model}")
            ?? throw new ArgumentException("Choose a configured provider or provider:model from /model list.");
        if (Chat != null)
            Chat = _host.Runtime.SetChatProvider(Chat, reset ? null : provider);
        _provider = reset ? null : provider.Id;
        Model = provider;
        Info = $"Model · {Model.Id}:{Model.Model}";
    }

    private async Task CommandAsync(string input)
    {
        var parts = input.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var command = parts[0].ToLowerInvariant();
        var arg = parts.ElementAtOrDefault(1) ?? "";
        if (_project != null && (!ProjectCommands.Any(c => c.Id == command) ||
            (command is "/clear" or "/project" && arg.Length > 0)))
            throw new InvalidOperationException("Unavailable in Coding Mode. Type /help or use // for a literal slash.");
        switch (command)
        {
            case "/help":
                var hint = _project == null
                    ? "Use /[skill] for details, /[skill] <task> to run it, or // for a literal slash."
                    : "Use /project for file permissions and // for a literal slash.";
                Info = "Keyboard\n" + HelpKeys + "\n" + hint + "\n\nCommands\n" +
                    string.Join('\n', AvailableCommands.Select(c => $"{c.Id,-14} {c.Label}"));
                return;
            case "/project" when _project != null:
                Info = $"Coding Mode · {_project.Directory}\n" +
                    "This launch only. Every list, read, replacement and file creation requires your approval.\n" +
                    "Project tool calls and results become part of chat history. /attach reads the agent workspace.";
                return;
            case "/quit": Quitting = true; return;
            case "/cancel": Interrupt(); return;
            case "/retry": _queuePaused = false; return;
            case "/inspect": Inspect = !Inspect; return;
            case "/tools": ToolsHidden = !ToolsHidden; return;
            case "/theme":
                if (arg is "" or "gallery")
                    Pick("Theme gallery", TerminalTheme.Gallery.Select(t => new Choice(t.Id, $"{t.Name}  ·  {t.Id}")).ToArray(), SetTheme);
                else SetTheme(arg);
                return;
            case "/skills":
                Info = await _host.ChatCommandAsync(Chat ?? ChatSpec.Create(Agent.Id), "/skills", _stop.Token);
                return;
            case "/attach":
                if (arg.Length == 0) throw new ArgumentException("Enter a workspace path after /attach.");
                var bytes = await _host.Workspace(Agent.Id).ReadBytesAsync(arg, _stop.Token);
                await AddFileAsync(Path.GetFileName(arg), bytes);
                return;
            case "/detach": _files.Clear(); return;
            case "/advisor":
                if (Busy || _queue.Count != 0)
                    throw new InvalidOperationException("Finish or cancel the current work first.");
                if (arg == "on") Chat ??= _host.CreateChat(Agent.Id, providerId: _provider);
                var advice = _host.AdvisorCommand(Chat ?? ChatSpec.Create(Agent.Id), arg);
                if (advice != null) { Info = advice; return; }
                if (_files.Count > 0) throw new InvalidOperationException("Turn Advisor on before attaching files.");
                Start(new Draft("/advisor " + arg, []), workflow: true);
                return;
            case "/goal" or "/mission":
                var loop = QwenPaw.Loops.LoopCommand.Parse(input)!;
                var detail = _host.LoopControl(Chat ?? ChatSpec.Create(Agent.Id), loop);
                if (detail != null) { Info = detail; return; }
                if (Busy || _queue.Count != 0)
                    throw new InvalidOperationException("Finish or cancel the current work first.");
                if (_files.Count > 0) throw new InvalidOperationException("Detach files before starting a loop.");
                Start(new Draft(input, []), workflow: true);
                return;
        }

        if (Busy || _queue.Count != 0)
            throw new InvalidOperationException("Finish or cancel the current work first.");
        switch (command)
        {
            case "/resume":
                if (arg is "" or "list")
                {
                    var chats = _host.Store.Chats(Agent.Id).Where(CanResume).OrderByDescending(c => c.UpdatedAt)
                        .Take(arg.Length == 0 ? 20 : int.MaxValue);
                    Pick("Resume chat", chats.Select(c => new Choice(c.Id,
                        $"{c.Id[..Math.Min(8, c.Id.Length)]}  {c.UpdatedAt.LocalDateTime:MMM dd HH:mm}  {c.Name}")).ToArray(), Resume);
                }
                else Resume(arg);
                return;
            case "/model":
                if (arg == "") Info = $"Model · {Model.Id}:{Model.Model}";
                else if (arg == "list")
                    Pick("Model presets", _host.Store.Providers().Select(p =>
                        new Choice(p.Id, $"{p.Id}:{p.Model}  ·  {p.Name}")).ToArray(), SetModel);
                else SetModel(arg);
                return;
            case "/new":
                Select(Chat == null ? null : await _host.NewConversationAsync(Chat, _stop.Token));
                Info = "New chat. Eligible messages were saved to memory.";
                return;
            case "/clear" when arg == "":
                Select(null);
                Info = "New chat. Use /resume to return to a previous conversation.";
                return;
            case "/clear" or "/load_history":
                if (Chat == null) throw new InvalidOperationException("Send a message or resume a chat first.");
                var answer = await _host.ChatCommandAsync(Chat, input, _stop.Token);
                Select(_host.Chat(Chat.Id));
                Info = answer;
                return;
            case "/status" or "/auto_memory_status" or "/dump_history" or "/proactive":
            case "/compact" or "/compact_str" or "/context" or "/history" or "/message" or "/usage" or "/checkpoint":
                if (Chat == null) throw new InvalidOperationException("Send a message or resume a chat first.");
                _commandStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                _command = _host.ChatCommandAsync(Chat, (command + " " + arg).Trim(), _commandStop.Token);
                return;
            default:
                if (_host.ResolveSkill(Chat ?? ChatSpec.Create(Agent.Id), input) is { } skill)
                {
                    if (!skill.HasInput && _files.Count == 0) { Info = skill.Preview; return; }
                    Start(new Draft(input, _files.ToArray()), workflow: true);
                    _files.Clear();
                    return;
                }
                throw new ArgumentException("Unknown command. Type /help or use // for a literal slash.");
        }
    }

    private async Task AddFileAsync(string name, byte[] bytes)
    {
        if (_files.Count >= 10) throw new ArgumentException("Attach up to ten files per message.");
        using var stream = new MemoryStream(bytes, writable: false);
        var file = await PawHost.AttachmentAsync(name, stream, _stop.Token);
        if (_files.Sum(a => a.DataBase64.Length) + file.DataBase64.Length > 24 * 1024 * 1024)
            throw new ArgumentException("Attachments exceed the combined upload limit.");
        _files.Add(file);
    }

    internal void PasteTooLarge() => Alert = "Paste exceeds 2 MiB. Shorten it or attach a smaller file.";

    internal async Task PasteAsync(string text)
    {
        if (Approval != null || Menu != null) return;
        try
        {
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            if (text.Length > 2000 || text.Count(c => c == '\n') >= 12)
                await AddFileAsync($"paste-{_files.Count + 1}.md", Encoding.UTF8.GetBytes(text));
            else Editor.Insert(TerminalText.Clean(text));
            Alert = null;
            SuggestionIndex = 0;
        }
        catch (Exception ex) { Alert = ex.Message; }
    }
}
