using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Coding;
using QwenPaw.Desktop.Views;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static Button? Named(Window window, string name) =>
        window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
            button.IsEffectivelyVisible && button.IsEffectivelyEnabled && button.Content?.ToString() == name);

    private static Button? EntryButton(Window window, string name) =>
        window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
            button.IsEffectivelyVisible && button.IsEffectivelyEnabled && button.DataContext is ProjectEntry file && file.Name == name);

    private static async Task<ProjectEditor> OpenProjectAsync(MainWindow window)
    {
        window.Model.Navigate("Coding");
        await UntilAsync(() => Named(window, "Project files") != null);
        Press(Named(window, "Project files")!);
        await UntilAsync(() => window.OwnedWindows.OfType<ProjectEditor>().Any());
        return Assert.Single(window.OwnedWindows.OfType<ProjectEditor>());
    }

    [AvaloniaFact]
    public async Task ProjectEditorPreservesTabsAndCrLfAndRejectsAnExternalWriteWithoutGit()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var selection = new ProjectSelection(host.Workspace("default").Root);
            var project = Directory.CreateDirectory(Path.Combine(host.Root, "ReadingRoom"));
            var source = Path.Combine(project.FullName, "Program.cs");
            const string original = "using System;\r\n\r\nConsole.WriteLine(\"Reading room\");\r\n";
            File.WriteAllText(source, original, new UTF8Encoding(true));
            var notes = Path.Combine(project.FullName, "Notes.md");
            File.WriteAllText(notes, "# Reading room\n");
            File.WriteAllText(Path.Combine(project.FullName, ".env"), "DISALLOWED");
            selection.Select(project.FullName);
            Assert.False(selection.Get().Enabled);
            var editor = await OpenProjectAsync(window);
            await UntilAsync(() => EntryButton(editor, "Program.cs") != null);
            Assert.Null(EntryButton(editor, ".env"));
            Press(EntryButton(editor, "Program.cs")!);
            TextBox? Editor() => editor.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(box => box.IsEffectivelyEnabled && box.Classes.Contains("code"));
            await UntilAsync(() => Editor()?.Text?.Contains("Console.WriteLine") == true);
            var input = Editor()!;
            var edited = original.Replace("Reading room", "West reading room");
            input.Text = edited.ReplaceLineEndings("\n");
            await UntilAsync(() => Named(editor, "Save") != null);
            Press(EntryButton(editor, "Notes.md")!);
            await UntilAsync(() => Editor()?.Text?.Contains("# Reading room") == true);
            Assert.Equal(original, File.ReadAllText(source));
            Press(EntryButton(editor, "Program.cs")!);
            await UntilAsync(() => Editor() == input && Named(editor, "Save") != null);
            await DrawAsync(editor, "project-editor");
            Press(Named(editor, "Save")!);
            await UntilAsync(() => Element<TextBlock>(editor, "ProjectFileStatus").Text == "Saved Program.cs");
            Assert.Equal(edited, File.ReadAllText(source));
            Assert.True(File.ReadAllBytes(source).AsSpan().StartsWith(Encoding.UTF8.Preamble));
            input.Text = "unsaved draft";
            File.WriteAllText(source, "change in a different editor");
            await UntilAsync(() => Named(editor, "Save") != null);
            Press(Named(editor, "Save")!);
            await UntilAsync(() => Element<TextBlock>(editor, "ProjectFileStatus").Text?.Contains("changed") == true);
            Assert.Equal("unsaved draft", input.Text);
            Assert.Equal("change in a different editor", File.ReadAllText(source));
            editor.Close();
            await UntilAsync(() => editor.OwnedWindows.Count > 0);
            var confirm = Assert.Single(editor.OwnedWindows.OfType<Window>());
            Assert.Equal("Close project files?", confirm.Title);
            confirm.Close(false);
            await UntilAsync(() => editor.OwnedWindows.Count == 0 && Named(editor, "Reload") != null);
            Assert.True(editor.IsVisible);
            Assert.Equal("unsaved draft", input.Text);
            Press(Named(editor, "Reload")!);
            await UntilAsync(() => editor.OwnedWindows.Count > 0);
            var discard = Assert.Single(editor.OwnedWindows.OfType<Window>());
            Assert.Equal("Discard changes?", discard.Title);
            discard.Close(true);
            await UntilAsync(() => Editor()?.Text == "change in a different editor");
            editor.Close();
            await UntilAsync(() => window.OwnedWindows.Count == 0);
            Assert.False(Directory.Exists(Path.Combine(project.FullName, ".git")));
            Assert.False(selection.Get().Enabled);
            Assert.Null(loop.Last);
        }, loop);
    }

    [AvaloniaFact]
    public async Task ProjectEditorCreatesOnlyInTheChosenFolderAndKeepsUnsavedChangesOnScopeChange()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var selection = new ProjectSelection(host.Workspace("default").Root);
            var project = Directory.CreateDirectory(Path.Combine(host.Root, "Event"));
            var nested = project.CreateSubdirectory("plans");
            var other = Directory.CreateDirectory(Path.Combine(host.Root, "Elsewhere"));
            selection.Select(project.FullName);
            var editor = await OpenProjectAsync(window);
            await UntilAsync(() => EntryButton(editor, "plans") != null);
            Press(EntryButton(editor, "plans")!);
            await UntilAsync(() => editor.FindControl<TextBlock>("Folder")?.Text == "plans");
            Press(Element<Button>(editor, "NewProjectFile"));
            await UntilAsync(() => editor.OwnedWindows.Count > 0);
            var dialog = Assert.Single(editor.OwnedWindows.OfType<Window>());
            await UntilAsync(() => dialog.GetVisualDescendants().OfType<TextBox>().Any());
            dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "Agenda.md";
            dialog.Close(true);
            await UntilAsync(() => EntryButton(editor, "Agenda.md") != null);
            var path = Path.Combine(nested.FullName, "Agenda.md");
            Assert.Equal("", File.ReadAllText(path));
            var input = Element<TextBox>(editor, "ProjectFileText");
            input.Text = "Opening remarks";
            selection.Select(other.FullName);
            await UntilAsync(() => Named(editor, "Save") != null);
            Press(Named(editor, "Save")!);
            await UntilAsync(() => Element<TextBlock>(editor, "ProjectFileStatus").Text?.Contains("changed") == true);
            Assert.Equal("Opening remarks", input.Text);
            Assert.Equal("", File.ReadAllText(path));
            Assert.Empty(other.GetFileSystemInfos());
            editor.Close();
            await UntilAsync(() => editor.OwnedWindows.Count > 0);
            Assert.Single(editor.OwnedWindows.OfType<Window>()).Close(true);
            await UntilAsync(() => window.OwnedWindows.Count == 0);
        });
    }
}
