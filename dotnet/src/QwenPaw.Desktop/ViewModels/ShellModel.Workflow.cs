using QwenPaw.Modes;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ShellModel
{
    internal void ResumeWorkflow(ModeSession reviewed)
    {
        if (Chat?.Id != reviewed.ChatId || Agent.Id != reviewed.AgentId || Busy || Archived || HasFiles ||
            !string.IsNullOrWhiteSpace(Draft) || SharingChrome || SkillOnly || HasToolSelection || PlainChat || ScrollOnly)
            throw new InvalidOperationException(Loc.Get("ChatTools.ResumeChat"));
        var prompt = "/" + reviewed.Mode.ToString().ToLowerInvariant() + " resume";
        var run = Host.StartMode(Chat.Id, prompt, ModeCommand.Parse(prompt)!, new(), reviewed);
        Navigate("Chat");
        ShowStartedTurn(DraftKey, run);
    }
}
