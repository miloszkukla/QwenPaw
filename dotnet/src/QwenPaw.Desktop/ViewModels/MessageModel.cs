using CommunityToolkit.Mvvm.ComponentModel;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class MessageModel(ChatMessage message, ShellModel shell) : ObservableObject
{
    public ShellModel Shell => shell;
    public ChatMessage Raw { get; private set; } = message;
    public string Id => Raw.Id;
    public bool IsSearchHit { get; init; }
    [ObservableProperty] public partial bool ReasoningExpanded { get; set; }
    [ObservableProperty] public partial bool OriginalReplyExpanded { get; set; }
    [ObservableProperty] public partial bool ToolRequestExpanded { get; set; }
    [ObservableProperty] public partial bool ToolResultExpanded { get; set; }
    public bool IsUser => Raw.Role == Role.User;
    public bool IsAssistant => Raw.Role == Role.Assistant;
    public bool IsTool => Raw.Role == Role.Tool;
    public bool LongToolResult => IsTool && Raw.ContextTag == ScrollContextManager.LongToolResult;
    public string? UserText => IsUser ? Content : null;
    public string? PartialText => IsAssistant && Raw.IsPartial ? Content : null;
    public string? ToolPreview => !IsTool ? null :
        LongToolResult && Raw.Text.Length > 8000 ? TextBounds.Clip(Raw.Text, 8000) + "…" : Content;
    public bool HasCalls => Raw.ToolCalls?.Length > 0;
    public bool HasAttachments => Raw.Attachments?.Length > 0;
    public bool HasText => Content.Length > 0;
    public bool HasMarkdown => IsAssistant && !Raw.IsPartial && HasText;
    public string? Markdown => HasMarkdown ? Content : null;
    public bool HasReasoning => !string.IsNullOrWhiteSpace(Raw.Reasoning);
    public bool HasOriginalReply => IsAssistant && Raw.LocalAnswerPrefix is { Length: > 0 };
    public string? OriginalReply => HasOriginalReply ? Raw.LocalAnswerPrefix + Raw.Text : null;
    public bool CanReuse => IsUser && shell.HasComposer;
    public bool CanFork => !shell.MobileChat && !Raw.IsPartial && !HasCalls && !IsTool && (!IsUser || Raw.IsRequest);
    public bool Interrupted => Raw.IsPartial && !shell.Busy;
    public string Content => EvictionIndex.VisibleText(Raw);
    public string AttachmentNames => string.Join(" · ", Raw.Attachments?.Select(a => a.Name) ?? []);
    public string ToolLabel => (Raw.IsError ? "Error · " : "") + (Raw.ToolName ?? "Tool result");
    public string Calls => string.Join("\n", Raw.ToolCalls?.Select(call => call.Name + "  " + call.Arguments) ?? []);
    public string Time => Raw.CreatedAt.ToLocalTime().ToString("t");
    public string Name => IsUser ? Raw.IsRequest ? "You" : "Continuation" : shell.Agent.Name;

    public void Update(ChatMessage message)
    {
        Raw = message;
        OnPropertyChanged(string.Empty);
    }
}
