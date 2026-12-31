using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using QwenPaw.Desktop.ViewModels;

namespace QwenPaw.Desktop.Views;

public partial class MessageView : UserControl
{
    public MessageView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            bool user = DataContext is MessageModel { IsUser: true };
            Actions.HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            Actions.Margin = new Thickness(user ? 0 : 34, 0, 0, 0);
        };
    }
}
