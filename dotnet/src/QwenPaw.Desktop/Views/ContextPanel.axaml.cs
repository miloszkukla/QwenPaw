using Avalonia.Controls;
using Avalonia.Input;
using QwenPaw.Desktop.ViewModels;

namespace QwenPaw.Desktop.Views;

public partial class ContextPanel : UserControl
{
    public ContextPanel() => InitializeComponent();

    private void QueryKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not ContextModel context) return;
        e.Handled = true;
        if (context.RecallCommand.CanExecute("search")) context.RecallCommand.Execute("search");
    }
}
