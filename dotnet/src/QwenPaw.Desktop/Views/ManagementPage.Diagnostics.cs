using Avalonia.Controls;
using QwenPaw.Diagnostics;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task LocalChecksAsync()
    {
        var chat = _shell.Chat is { } current && current.AgentId == _agentId ? current.Id : null;
        var report = await PawDoctor.InspectAsync(Host, _agentId, chat, Token);
        Token.ThrowIfCancellationRequested();
        var summary = Text(report.Summary(), "section");
        static int Priority(DoctorFinding item) => item.Status switch
        {
            DoctorStatus.Error => 0, DoctorStatus.Warning => 1, DoctorStatus.Skipped => 2, _ => 3
        };
        var body = Stack(summary, Text("These checks run locally. Use Test model in Models for a live request."),
            ListItems(report.Findings.OrderBy(Priority).ToArray(), item =>
            {
                var heading = Text($"{item.Status} · {item.Area}", "label");
                var message = Selectable(item.Message);
                return item.Action == null ? Stack(heading, message) : Card(heading, message, Text(item.Action));
            }, "No findings returned."));
        if (await WindowActions.DialogAsync(Owner, "Local checks", body, "Copy report", token: Token))
        {
            await _shell.Actions.CopyAsync(report.Format());
            _shell.Report("Copied the local diagnostic report.", false);
        }
    }
}
