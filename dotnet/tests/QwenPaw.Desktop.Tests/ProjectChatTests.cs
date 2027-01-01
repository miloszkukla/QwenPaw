using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using QwenPaw.Coding;
using QwenPaw.Core;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task EnableProjectAsync(MainWindow window)
    {
        window.Model.Navigate("Coding");
        await UntilAsync(() => Named(window, "Ask about project") != null);
        Press(Element<Button>(window, "AskProject"));
        await UntilAsync(() => window.Model.InChat || window.Model.Error);
        Assert.False(window.Model.Error, window.Model.Notice);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectChatApprovesOnlyTheReviewedFolderForOneMessage(bool switchFolder)
    {
        var loop = new MockLoop { Call = new("read-project", "project_read", """{"path":"sample.md"}""") };
        var roots = Directory.CreateTempSubdirectory("paw-ui-project-");
        try
        {
            var a = roots.CreateSubdirectory("Reading Room");
            var b = roots.CreateSubdirectory("Archive");
            File.WriteAllText(Path.Combine(a.FullName, "sample.md"), "Room A-635");
            File.WriteAllText(Path.Combine(b.FullName, "sample.md"), "Room B-941");
            await WithWindowAsync(async (window, host) =>
            {
                var selection = new ProjectSelection(host.Workspace("default").Root);
                selection.Select(a.FullName);
                var model = window.Model;
                var chat = host.CreateChat("default", "June map exhibit", "codex");
                model.SelectChat(chat);
                model.Draft = "Check sample.md for the exhibit room.";
                await EnableProjectAsync(window);
                Assert.True(model.HasToolSelection);
                Assert.Equal("Project files", model.ToolLabel);
                Assert.Contains(a.FullName, model.SelectionLabel);
                Assert.Equal("Check sample.md for the exhibit room.", model.Draft);
                await model.SendCommand.ExecuteAsync(null);
                await UntilAsync(() => model.Approval != null || !model.Busy);
                Assert.NotNull(model.Approval);
                Assert.True(model.Approval.LocalOnly);
                Assert.Equal("Project files", model.ToolLabel);
                Assert.Equal("project_read", model.ApprovalTool);
                Assert.Equal(model.Approval.Warning, model.ApprovalWarning);
                Assert.Null(model.ApprovalArguments);
                Assert.Contains(a.FullName.Replace(@"\", @"\\"), model.Approval.Warning);
                Assert.False(model.HasToolSelection);
                if (switchFolder) selection.Select(b.FullName);
                model.DecideCommand.Execute("allow");
                await UntilAsync(() => !model.Busy);
                Assert.Equal("Tools on", model.ToolLabel);
                Assert.Null(model.ApprovalTool);
                Assert.Null(model.ApprovalWarning);
                Assert.Null(model.ApprovalArguments);
                Assert.False(model.Error, model.Notice);
                var tool = Assert.Single(host.Store.History(chat.Id), row => row.Role == Role.Tool);
                Assert.Equal(switchFolder, tool.IsError);
                Assert.DoesNotContain("Room B-941", tool.Text);
                if (switchFolder) Assert.DoesNotContain("Room A-635", tool.Text);
                else Assert.Contains("Room A-635", tool.Text);
                model.Draft = "Continue with the regular tool set.";
                await model.SendCommand.ExecuteAsync(null);
                await UntilAsync(() => !model.Busy || model.Approval != null);
                Assert.Null(model.Approval);
                Assert.DoesNotContain(loop.Last!.Tools, t => t.Name.StartsWith("project_", StringComparison.Ordinal));
                Assert.Equal("Tools on", model.ToolLabel);
            }, loop);
        }
        finally { roots.Delete(true); }
    }

    [AvaloniaFact]
    public async Task ProjectDraftClearsWhenSwitchingChatsAndNeverWidensSlashCommands()
    {
        var project = Directory.CreateTempSubdirectory("paw-ui-draft-");
        try
        {
            await WithWindowAsync(async (window, host) =>
            {
                new ProjectSelection(host.Workspace("default").Root).Select(project.FullName);
                var chat = host.CreateChat("default", "Draft", "codex");
                var model = window.Model;
                model.SelectChat(chat);
                await EnableProjectAsync(window);
                model.Draft = "/mission Change the project";
                await model.SendCommand.ExecuteAsync(null);
                Assert.True(model.Error);
                Assert.Empty(host.Store.Runs());
                Assert.True(model.HasToolSelection);
                model.NewChat();
                Assert.False(model.HasToolSelection);
                model.SelectChat(chat);
                Assert.Equal("/mission Change the project", model.Draft);
                Assert.False(model.HasToolSelection);
                await EnableProjectAsync(window);
                model.ClearToolsCommand.Execute(null);
                Assert.False(model.HasToolSelection);
                Assert.Empty(host.Store.Runs());
            });
        }
        finally { project.Delete(true); }
    }
}
