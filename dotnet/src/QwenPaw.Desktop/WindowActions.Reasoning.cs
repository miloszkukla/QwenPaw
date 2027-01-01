using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using QwenPaw.Core;

namespace QwenPaw.Desktop;

public sealed partial class WindowActions
{
    public async Task<string?> ChooseReasoningAsync(ProviderProfile profile, string? effort, CancellationToken token)
    {
        var options = ChatReasoning.Options(profile).ToArray();
        if (options.Length == 0) return null;
        var inherited = Loc.Get("Reasoning.Default");
        if (profile.ReasoningEffort is { Length: > 0 } initial) inherited += $" ({initial})";
        var title = Loc.Get("Reasoning.Title");
        var chooser = new ComboBox
        {
            ItemsSource = new[] { inherited }.Concat(options).ToArray(),
            SelectedIndex = Array.IndexOf(options, effort) + 1,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(chooser, "EffortOptions");
        AutomationProperties.SetName(chooser, title);
        var body = new StackPanel
        {
            Spacing = 12, Children =
            {
                new TextBlock { Text = $"{profile.Name} · {profile.Model}", TextWrapping = TextWrapping.Wrap },
                chooser,
                new TextBlock { Text = Loc.Get("Reasoning.Scope"), TextWrapping = TextWrapping.Wrap, Classes = { "muted" } }
            }
        };
        if (!await DialogAsync(owner, title, body, Loc.Get("Reasoning.Save"), token: token) || chooser.SelectedIndex < 0)
            return null;
        return chooser.SelectedIndex == 0 ? "" : options[chooser.SelectedIndex - 1];
    }
}
