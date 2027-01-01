using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using QwenPaw.Desktop.ViewModels;

namespace QwenPaw.Desktop.Views;

public sealed partial class CodeSnippet : UserControl
{
    private readonly string _source = "";
    private readonly string _fileName = "block.md";
    private readonly List<(Run Run, CodeToken Kind)> _colored = [];

    public CodeSnippet() => InitializeComponent();

    internal CodeSnippet(string? info, string source, ref int remaining, bool preview = false) : this()
    {
        _source = source;
        var (language, caption, extension) = Language(info);
        if (caption != null) Caption.Text = caption;
        else Caption.Bind(TextBlock.TextProperty, Caption.GetResourceObservable("Loc.Chat.Code"));
        _fileName = "block." + extension;
        if (preview && SnippetPreview.Create(language, source) is { } drawing)
        {
            PreviewPane.Content = drawing;
            PreviewToggle.IsVisible = true;
            PreviewToggle.IsChecked = true;
        }
        var spans = remaining > 0 ? CodeSyntax.Highlight(language, source) : [];
        if (spans.Count == 0 || spans.Count > remaining)
        {
            Body.Text = source;
            return;
        }

        // All source text remains in one selectable block. Whitespace, offsets,
        // copy, save and the quote action refer to the same Markdown payload.
        remaining -= spans.Count;
        var inlines = new InlineCollection();
        int at = 0;
        foreach (var span in spans)
        {
            if (at < span.Start) inlines.Add(new Run(source[at..span.Start]));
            var run = new Run(source.Substring(span.Start, span.Length));
            _colored.Add((run, span.Kind));
            inlines.Add(run);
            at = span.Start + span.Length;
        }
        if (at < source.Length) inlines.Add(new Run(source[at..]));
        Body.Inlines = inlines;
        AttachedToVisualTree += (_, _) => ApplyColors();
        ActualThemeVariantChanged += (_, _) => ApplyColors();
    }

    private void SwitchPreview(object? sender, RoutedEventArgs args)
    {
        if (PreviewPane.Content == null) return;
        Body.ClearExtended();
        Body.ClearSelection();
        PreviewPane.IsVisible = PreviewToggle.IsChecked == true;
        Body.IsVisible = !PreviewPane.IsVisible;
    }

    private void ApplyColors()
    {
        foreach (var (run, kind) in _colored)
        {
            var key = kind switch
            {
                CodeToken.Keyword => "CodeKeywordBrush",
                CodeToken.Type => "CodeTypeBrush",
                CodeToken.String => "CodeStringBrush",
                CodeToken.Property => "CodePropertyBrush",
                CodeToken.Number => "AccentTextBrush",
                CodeToken.Comment => "SecondaryBrush",
                CodeToken.Added => "SuccessBrush",
                CodeToken.Removed => "ErrorBrush",
                _ => "TextBrush"
            };
            if (this.TryFindResource(key, ActualThemeVariant, out var item) && item is IBrush brush)
                run.Foreground = brush;
        }
    }

    // Fence info is untrusted. Only suggest explicitly supported extensions.
    internal static (string Key, string? Caption, string Extension) Language(string? info)
    {
        string key = info is { Length: > 0 and <= 48 } ? info.Trim().ToLowerInvariant() : "";
        if (key.StartsWith("language-", StringComparison.Ordinal)) key = key[9..];
        return key switch
        {
            "cs" or "csharp" or "c#" => ("csharp", "C#", "cs"),
            "js" or "javascript" or "jsx" => ("javascript", "JavaScript", key == "jsx" ? "jsx" : "js"),
            "ts" or "typescript" or "tsx" => ("typescript", "TypeScript", key == "tsx" ? "tsx" : "ts"),
            "py" or "python" or "python3" => ("python", "Python", "py"),
            "json" => ("json", "JSON", "json"),
            "sql" => ("sql", "SQL", "sql"),
            "sh" or "shell" or "bash" or "zsh" => ("bash", key == "zsh" ? "Zsh" : "Shell", "sh"),
            "diff" or "patch" => ("diff", "Diff", "diff"),
            "xml" or "xaml" or "axaml" => ("xml", key == "xml" ? "XML" : "XAML", key),
            "html" or "htm" => ("html", "HTML", "html"),
            "md" or "markdown" => ("markdown", "Markdown", "md"),
            "yaml" or "yml" => ("yaml", "YAML", "yml"),
            "rs" or "rust" => ("rust", "Rust", "rs"),
            "rb" or "ruby" => ("ruby", "Ruby", "rb"),
            "kotlin" or "kt" => ("kotlin", "Kotlin", "kt"),
            "c++" or "cpp" => ("cpp", "C++", "cpp"),
            "c" or "go" or "java" or "css" or "swift" => (key, key, key),
            "tex" or "math" or "latex" => ("latex", "LaTeX", "tex"),
            "mermaid" => ("mermaid", "Mermaid", "mmd"),
            _ => ("", null, "md")
        };
    }

    private async void CopyCode(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not MessageModel { HasMarkdown: true } model) return;
        await model.Shell.GuardAsync(async () =>
        {
            await model.Shell.Actions.CopyAsync(_source);
            model.Shell.Report(Loc.Get("ChatActions.Copied"), false);
        });
    }

    private async void SaveCode(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not MessageModel { HasMarkdown: true } model) return;
        await model.Shell.GuardAsync(async () =>
        {
            if (await model.Shell.Actions.SaveAsync(_fileName, _source))
                model.Shell.Report(Loc.Get("Chat.CodeSaved"), false);
        });
    }
}
