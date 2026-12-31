using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.ComputerUse;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop.ViewModels;

/// <summary>Process-local setup. A helper can run only for a separately confirmed, foreground task.</summary>
public sealed class ComputerAccess : IAsyncDisposable
{
    internal static readonly ToolDefinition Definition = new("computer_use",
        "Use the owner's computer. Obtain window IDs with list_windows, then observe_window. Use only fresh element or " +
        "screenshot IDs from that observation. Coordinates are local to the screenshot. Every action needs owner consent.",
        """
        {"type":"object","properties":{
          "action":{"type":"string","enum":["list_apps","list_windows","observe_window","click","double_click",
            "right_click","scroll","drag","invoke","begin_text_edit","set_value","type","press_key","sequence",
            "close_window","wait","stop"]},
          "app":{"type":"string"},"window_id":{"type":"string"},"element_id":{"type":"string"},
          "source_element_id":{"type":"string"},"target_element_id":{"type":"string"},"screenshot_id":{"type":"string"},
          "x":{"type":"number"},"y":{"type":"number"},"delta_y":{"type":"integer"},"start_x":{"type":"number"},
          "start_y":{"type":"number"},"end_x":{"type":"number"},"end_y":{"type":"number"},
          "text":{"type":"string"},"key":{"type":"string"},"value":{"type":"string"},
          "steps":{"type":"array","maxItems":20,"items":{"type":"object","properties":{
            "action":{"type":"string","enum":["type","press_key"]},"text":{"type":"string"},"key":{"type":"string"}},
            "required":["action"],"additionalProperties":false}},
          "wait_ms":{"type":"integer","minimum":0,"maximum":30000}
        },"required":["action"],"additionalProperties":false}
        """, RequiresApproval: true);

    private readonly PawHost _host;
    private readonly IWindowActions _actions;
    private readonly string _profile;
    private readonly ComputerUseController _control;
    private DesktopChat? _active;
    private string? _agent;
    private LiveRun? _run;
    private volatile bool _disposed;

    internal ComputerAccess(PawHost host, IWindowActions actions, string executable, string pin)
    {
        if (!ComputerUseController.PlatformSupported)
            throw new PlatformNotSupportedException("Computer use requires Windows or macOS.");
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable) ||
            Path.GetFileName(executable) != (OperatingSystem.IsWindows() ? "qwenpaw-computer-use-helper.exe" : "qwenpaw-computer-use-helper"))
            throw new ArgumentException("Select the installed QwenPaw computer-use helper.");
        _host = host;
        _actions = actions;
        HelperPath = Path.GetFullPath(executable);
        Sha256 = pin.ToUpperInvariant();
        _profile = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(host.Root)));
        _control = new(_profile, HelperPath, Sha256,
            chat => !_disposed && chat == Volatile.Read(ref _active), ApproveApplicationAsync);
        _control.SetEnabled(true);
    }

    public string HelperPath { get; }
    public string Sha256 { get; }
    public bool EnabledFor(string id) => !_disposed && id == _agent && _control.Enabled;
    internal void EnableAgent(string? agent)
    {
        Stop();
        if (_agent != null) _control.SetAgentEnabled(_agent, false);
        _agent = null;
        if (agent == null) return;
        _control.SetAgentEnabled(agent, true);
        _agent = agent;
    }

    private async ValueTask<AppDecision> ApproveApplicationAsync(AppApproval prompt, CancellationToken ct)
    {
        if (prompt.Chat != Volatile.Read(ref _active)) return AppDecision.Deny;
        bool permitted = await _actions.ReviewDesktopAsync("Allow this application once?",
            $"{prompt.Action} · {prompt.Risk}\n\n{prompt.DisplayName}\n{prompt.Path}\n\n{prompt.Warning}\n\n" +
            "The selected model can receive window content and screenshots. Reject this request if it involves sensitive information.", ct);
        return permitted && prompt.Chat == Volatile.Read(ref _active) ? AppDecision.AllowOnce : AppDecision.Deny;
    }

    internal LiveRun Start(ChatSpec chat, ProviderProfile provider, string input)
    {
        if (!EnabledFor(chat.AgentId) || _run is { Completion.IsCompleted: false })
            throw new InvalidOperationException("Enable this agent for computer use and finish any current desktop task.");
        var run = _host.Runtime.StartDesktopTask(chat, provider, input, Definition, (id, ct) =>
        {
            var task = new DesktopChat(_profile, chat.AgentId, chat.SessionId, id, true, true);
            if (Interlocked.CompareExchange(ref _active, task, null) != null)
                throw new InvalidOperationException();
            try { return new Connection(this, _control.BeginTurn(task, ct), provider); }
            catch
            {
                Interlocked.CompareExchange(ref _active, null, task);
                throw;
            }
        });
        _run = run;
        return run;
    }

    internal void Stop()
    {
        Interlocked.Exchange(ref _active, null);
        if (_run?.Snapshot.Info is { } info) _host.Runtime.Stop(info.ChatId, info.Id);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        await _control.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class Connection(ComputerAccess owner, ComputerUseTurn turn, ProviderProfile provider) : IDesktopTool
    {
        private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 5 };
        private static readonly JsonSerializerOptions Display = new() { WriteIndented = true };

        public async Task<bool> ConfirmAsync(ToolCall action, CancellationToken token)
        {
            using var input = JsonDocument.Parse(action.Arguments, Options);
            string? operation = input.RootElement.GetProperty("action").GetString();
            if (operation == "stop") return true;
            if (operation == "launch_app" || turn.IsStopped) return false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            return await owner._actions.ReviewDesktopAsync("Allow one computer action?",
                $"Model · {provider.Name} / {provider.Model}\n\n{JsonSerializer.Serialize(input.RootElement, Display)}\n\n" +
                "This request can disclose app and window information or change your computer. " +
                "Check the target and the exact input. Cancel ends the task.", timeout.Token);
        }

        public async Task<ChatMessage> InvokeAsync(ToolCall action, CancellationToken token)
        {
            using var input = JsonDocument.Parse(action.Arguments, Options);
            var result = await turn.ExecuteAsync(input.RootElement, token).ConfigureAwait(false);
            var images = result.Images.Select(image => new Attachment(image.Id, image.MediaType,
                Convert.ToBase64String(image.Bytes.Span))).ToArray();
            return new(Role.Tool, result.Text, Attachments: images.Length == 0 ? null : images, IsError: !result.Success);
        }

        public async ValueTask DisposeAsync()
        {
            try { await turn.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                Interlocked.CompareExchange(ref owner._active, null, turn.Chat);
                owner._control.EndSession(turn.Chat.AgentId, turn.Chat.SessionId);
            }
        }
    }
}
