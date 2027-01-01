using Avalonia.Controls;
using Avalonia.Interactivity;

namespace QwenPaw.Desktop.Views;

public partial class ApprovalNotice : Window
{
    internal event Action? ReviewRequested;

    public ApprovalNotice() => InitializeComponent();

    internal void Present(MainWindow main)
    {
        if ((main.Screens.ScreenFromTopLevel(main) ?? main.Screens.Primary) is { } screen)
        {
            void Place(double height)
            {
                var area = screen.WorkingArea;
                Position = new(Math.Max(area.X, area.Right - (int)((Width + 18) * screen.Scaling)),
                    Math.Max(area.Y, area.Bottom - (int)((height + 20) * screen.Scaling)));
            }
            Place(170);
            SizeChanged += (_, e) => Place(e.NewSize.Height);
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // An owned window would be minimized with the main window.
        Show();
    }

    private void Dismiss(object? sender, RoutedEventArgs args) => Close();

    private void Review(object? sender, RoutedEventArgs args) => ReviewRequested?.Invoke();
}
