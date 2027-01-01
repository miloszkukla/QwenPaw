using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop;

public sealed partial class WindowActions
{
    public async Task<string[]?> ChooseToolsAsync(IReadOnlyList<ToolDefinition> choices, string[] selected,
        CancellationToken token)
    {
        var sizes = await Task.Run(() => choices.ToDictionary(t => t.Name, ToolSelection.Estimate), token);
        var total = new TextBlock { Classes = { "label" }, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(total, AutomationLiveSetting.Polite);
        var body = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 16, 0), Children =
        {
            new TextBlock
            {
                Classes = { "muted" }, TextWrapping = TextWrapping.Wrap,
                Text = "For the next message only. The model receives your chat and the checked tools. " +
                    "Automatic workspace notes, extensions and model fallback are off. Choose recall_history for Scroll."
            }, total
        } };
        var boxes = new Dictionary<string, CheckBox>();
        string[] Checked() => boxes.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToArray();
        void Count()
        {
            var names = Checked();
            total.Text = $"{names.Length} selected · about {names.Sum(name => sizes[name]):N0} Qwen tokens for tool definitions";
        }
        foreach (var tool in choices)
        {
            var check = new CheckBox { Content = new TextBlock { Text = tool.Name }, IsChecked = selected.Contains(tool.Name) };
            AutomationProperties.SetAutomationId(check, "SelectTool-" + tool.Name);
            AutomationProperties.SetName(check, tool.Name);
            AutomationProperties.SetHelpText(check, tool.Description);
            check.IsCheckedChanged += (_, _) => Count();
            boxes.Add(tool.Name, check);
            var cost = new TextBlock { Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center,
                Text = (tool.RequiresApproval ? "Approval · " : "") + $"{sizes[tool.Name]:N0} tokens" };
            Grid.SetColumn(cost, 1);
            body.Children.Add(new Grid { ColumnDefinitions = new("*,Auto"), Children = { check, cost } });
            body.Children.Add(new TextBlock
            {
                Classes = { "muted" }, Margin = new Thickness(30, -6, 0, 0),
                TextWrapping = TextWrapping.Wrap, Text = tool.Description
            });
        }
        Count();
        return await DialogAsync(owner, "Choose tools", body, "Use for next message",
            validate: () => ToolSelection.Check(choices, Checked()), token: token) ? Checked() : null;
    }
}
