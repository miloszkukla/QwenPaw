using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.Desktop.Views;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [Theory]
    [InlineData("cs", "csharp", "cs")]
    [InlineData("C#", "csharp", "cs")]
    [InlineData("language-CSharp", "csharp", "cs")]
    [InlineData("Py", "python", "py")]
    [InlineData("bash", "bash", "sh")]
    [InlineData("ts", "typescript", "ts")]
    [InlineData("axaml", "xml", "axaml")]
    [InlineData("math", "latex", "tex")]
    [InlineData("mermaid", "mermaid", "mmd")]
    [InlineData(null, "", "md")]
    [InlineData("../../evil.exe", "", "md")]
    [InlineData("py\r\nexploit", "", "md")]
    [InlineData("js\u202E.exe", "", "md")]
    [InlineData("C:\\evil.cmd", "", "md")]
    [InlineData(".bat", "", "md")]
    [InlineData("json:preview", "", "md")]
    [InlineData("html\0.cmd", "", "md")]
    [InlineData("language-", "", "md")]
    public void SnippetUsesKnownLanguageAndSafeExtension(string? info, string key, string extension)
    {
        var language = CodeSnippet.Language(info);
        Assert.Equal(key, language.Key);
        Assert.Equal(extension, language.Extension);
        Assert.Equal(key.Length == 0, language.Caption == null);
    }

    [AvaloniaFact]
    public async Task SnippetRetainsOneSelectableSourceAndChangesColorWithTheTheme()
    {
        await WithWindowAsync(async (window, host) =>
        {
            const string code = "public sealed record Exhibit(string Label, int Count);\n\n" +
                "var label = new Exhibit(\"Blue 🐾\", 2);\n" +
                "// Keep the original label for the archive.\n" +
                "Console.WriteLine(label.Label);";
            const string answer = "### Gallery labels\n\nUse a record to keep the label and language count together.\n\n" +
                "~~~csharp\n" + code + "\n~~~\n\nUse the same value in the manifest.\n\n~~~json\n" +
                "{ \"label\": \"Blue\", \"languages\": 2 }\n~~~";
            var chat = host.CreateChat("default", "Gallery labels", "codex");
            host.Store.Append(chat.Id, new(Role.User, "Show me a C# record and a JSON example."));
            host.Store.Append(chat.Id, new(Role.Assistant, answer));
            window.RequestedThemeVariant = ThemeVariant.Light;
            window.Model.SelectChat(chat);
            await DrawAsync(window, "code-light");
            var snippets = window.GetVisualDescendants().OfType<CodeSnippet>().Where(s => s.IsEffectivelyVisible).ToArray();
            Assert.Equal(2, snippets.Length);
            Assert.Equal("C#", snippets[0].FindControl<TextBlock>("Caption")!.Text);
            Assert.Equal("JSON", snippets[1].FindControl<TextBlock>("Caption")!.Text);
            var text = Assert.Single(snippets[0].GetVisualDescendants().OfType<QuoteText>());
            Assert.Equal(code, text.Inlines!.Text);
            var keyword = Assert.Single(text.Inlines.OfType<Run>(), r => r.Text == "public");
            var before = Assert.IsAssignableFrom<ISolidColorBrush>(keyword.Foreground).Color;
            text.Focus();
            text.SelectAll();
            Assert.Equal(code, text.SelectedText);
            window.RequestedThemeVariant = ThemeVariant.Dark;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.NotEqual(before, Assert.IsAssignableFrom<ISolidColorBrush>(keyword.Foreground).Color);
            Assert.Equal(code, text.Inlines.Text);
            Assert.Equal(code, text.SelectedText);
            text.ClearSelection();
            await DrawAsync(window, "code-dark");
            Assert.Equal("C#", snippets[0].FindControl<TextBlock>("Caption")!.Text);
            text.Focus();
            text.SelectionStart = code.IndexOf("Blue", StringComparison.Ordinal);
            text.SelectionEnd = text.SelectionStart + "Blue 🐾".Length;
            Assert.Equal("Blue 🐾", text.SelectedText);
            Assert.True(QuoteButton(text).IsVisible);
        });
    }

    [AvaloniaTheory]
    [InlineData("Py title", "block.py")]
    [InlineData("../../evil.exe", "block.md")]
    [InlineData("unknown", "block.md")]
    public async Task SnippetCopiesAndSavesTheSamePayloadOnlyOnDemand(string info, string suggested)
    {
        await WithWindowAsync(async (window, host) =>
        {
            const string code = "\tif ready:  \r\n\r\n    print('冬 🐾')\r\n";
            var answer = "~~~" + info + "\r\n" + code + "\r\n~~~";
            var capture = new SnippetActions();
            using var shell = new ShellModel(host, capture);
            var message = new MessageModel(new(Role.Assistant, answer), shell);
            var markdown = new MessageMarkdown { Source = message.Markdown, DataContext = message };
            var preview = new Window { Content = markdown, Width = 480, Height = 260 };
            try
            {
                preview.Show(window);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                preview.UpdateLayout();
                var snippet = Assert.Single(markdown.GetVisualDescendants().OfType<CodeSnippet>());
                Assert.Equal(suggested == "block.py" ? "Python" : Loc.Get("Chat.Code"), snippet.FindControl<TextBlock>("Caption")!.Text);
                var text = Assert.Single(snippet.GetVisualDescendants().OfType<QuoteText>());
                text.Focus();
                text.SelectAll();
                Assert.Equal(code, text.SelectedText);
                Assert.Null(capture.Copied);
                Assert.Null(capture.Saved);

                void Click(string id) => Assert.Single(snippet.GetVisualDescendants().OfType<Button>(),
                    b => AutomationProperties.GetAutomationId(b) == id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Click("CopyCode");
                Assert.Equal(code, capture.Copied);
                Assert.Null(capture.Saved);
                shell.Report(null);
                Click("SaveCode");
                Assert.Null(shell.Notice);
                Assert.Null(capture.Saved);
                capture.Accept = true;
                Click("SaveCode");
                Assert.Equal(suggested, capture.Suggested);
                Assert.Equal(code, capture.Saved);
                Assert.Equal(Loc.Get("Chat.CodeSaved"), shell.Notice);
                Assert.False(shell.Error);
                message.Update(message.Raw with { IsPartial = true });
                capture.Saved = null;
                Click("SaveCode");
                Assert.Null(capture.Saved);
                Assert.Null(message.Markdown);
            }
            finally { preview.Close(); }
        });
    }

    [AvaloniaFact]
    public async Task EscapedWindowsNewlineOccupiesOneLineBreakAcrossColoredRuns()
    {
        await WithWindowAsync(async (window, host) =>
        {
            const string code = "const caption = \"one\\\r\ntwo\";";
            var chat = host.CreateChat("default", "A continued string", "codex");
            host.Store.Append(chat.Id, new(Role.User, "Show me a continued string."));
            host.Store.Append(chat.Id, new(Role.Assistant, "~~~js\r\n" + code + "\r\n~~~"));
            window.Model.SelectChat(chat);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            window.UpdateLayout();
            var text = Assert.Single(window.GetVisualDescendants().OfType<QuoteText>(), b => b.IsEffectivelyVisible);
            Assert.Equal(code, text.Inlines!.Text);
            Assert.Equal(2, text.TextLayout.TextLines.Count);
        });
    }

    [AvaloniaFact]
    public void HighlightBudgetFallsBackToPlainTextWithoutChangingSource()
    {
        var remaining = 1;
        const string code = "public int value = 42;";
        var snippet = new CodeSnippet("csharp", code, ref remaining);
        Assert.Equal(code, snippet.FindControl<QuoteText>("Body")!.Text);
        var large = new string('x', 17_000);
        remaining = 900;
        snippet = new CodeSnippet("python", large, ref remaining);
        Assert.Equal(large, snippet.FindControl<QuoteText>("Body")!.Text);
        Assert.Equal(900, remaining);
    }

    private sealed class SnippetActions : IWindowActions
    {
        public string? Copied { get; private set; }
        public string? Suggested { get; private set; }
        public string? Saved { get; set; }
        public bool Accept { get; set; }

        public Task CopyAsync(string text)
        {
            Copied = text;
            return Task.CompletedTask;
        }

        public Task<bool> SaveAsync(string name, string text)
        {
            Suggested = name;
            if (Accept) Saved = text;
            return Task.FromResult(Accept);
        }

        public Task<bool> ConfirmAsync(string title, string message, string confirm) => throw new NotSupportedException();
        public Task<bool> ReviewDesktopAsync(string title, string details, CancellationToken token) => throw new NotSupportedException();
        public Task<string?> AskAsync(string title, string label, string value = "", bool multiline = false) => throw new NotSupportedException();
        public Task<IReadOnlyList<Attachment>> PickFilesAsync() => throw new NotSupportedException();
        public Task<string[]?> ChooseToolsAsync(IReadOnlyList<ToolDefinition> choices, string[] selected, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Attachment?> CaptureScreenAsync(string model, Func<bool> current, CancellationToken token) => throw new NotSupportedException();
        public Task<string?> DictateAsync(VoiceProfile profile, Func<bool> current, CancellationToken token) => throw new NotSupportedException();
        public Task<string?> ChooseReasoningAsync(ProviderProfile profile, string? effort, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<string?> PickAudioAsync() => throw new NotSupportedException();
        public Task ShowReceivedAsync(IReadOnlyList<ReceivedFile> files, Func<ReceivedFile, Task<byte[]>> read,
            Action<ReceivedFile> remove, CancellationToken token) => throw new NotSupportedException();
    }
}
