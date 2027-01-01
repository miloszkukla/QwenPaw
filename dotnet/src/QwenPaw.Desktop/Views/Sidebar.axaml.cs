using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;

namespace QwenPaw.Desktop.Views;

public partial class Sidebar : UserControl
{
    private ShellModel? _model;

    public Sidebar()
    {
        InitializeComponent();
        SizeChanged += (_, e) => MenuScroll.MaxHeight = Math.Max(104, e.NewSize.Height - 412);
        DataContextChanged += (_, _) =>
        {
            if (_model != null) _model.PropertyChanged -= OnChange;
            _model = DataContext as ShellModel;
            if (_model != null) _model.PropertyChanged += OnChange;
            SetActive();
        };
    }

    private void OnChange(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellModel.Page)) SetActive();
    }

    private void SetActive()
    {
        foreach (var button in Sections.Children.Concat(Footer.Children).OfType<Button>())
            button.Classes.Set("active", button.Tag as string == _model?.Page);
    }

    public void FocusSearch()
    {
        FindBox.Focus();
        FindBox.SelectAll();
    }

    private void FindMessages(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow owner) _ = owner.FindMessagesAsync(false);
    }

    private void SelectAgent(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentProfile agent })
        {
            AgentPicker.Flyout?.Hide();
            _model?.ChooseAgentCommand.Execute(agent);
        }
    }

    private void ManageAgents(object? sender, RoutedEventArgs e)
    {
        AgentPicker.Flyout?.Hide();
        _model?.Navigate("Agents");
    }
}
