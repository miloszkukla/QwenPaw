using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.Desktop.Views;
using QwenPaw.Host;
using QwenPaw.Pet;

namespace QwenPaw.Desktop;

public partial class MainWindow : Window
{
    public ShellModel Model { get; private set; } = null!;
    internal ApprovalReminders Reminders { get; private set; } = null!;
    internal PetWindow? Companion { get; private set; }
    internal event Action? CompanionChanged;

    internal void Restore()
    {
        Reminders.Dismiss();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal void ShowPet(PetPackage package, bool reducedMotion, bool labels)
    {
        var pet = new PetWindow(this, package);
        pet.Preferences(reducedMotion, labels);
        var previous = Companion;
        pet.Closed += (_, _) =>
        {
            if (Companion != pet) return;
            Companion = null;
            CompanionChanged?.Invoke();
        };
        pet.Show(this);
        Companion = pet;
        previous?.Close();
        CompanionChanged?.Invoke();
    }

    public MainWindow() => InitializeComponent();

    public MainWindow(PawHost host) : this()
    {
        Model = new(host, new WindowActions(this));
        Reminders = new(this);
        DataContext = Model;
        Model.PropertyChanged += ModelChanged;
        Model.FocusRequested += ChatView.FocusComposer;
        Model.ScrollRequested += ChatView.ScrollToLatest;
        Model.AnchorRequested += ChatView.ScrollToMessage;
        SizeChanged += (_, e) => Adapt(e.NewSize.Width);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized ||
                e.Property == IsVisibleProperty && !IsVisible) Model.PauseQueue();
        };
        AddHandler(KeyDownEvent, Shortcut, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            Adapt(Bounds.Width);
            ChatView.FocusComposer();
            ChatView.ScrollToLatest(true);
            try { host.StartSchedules(); }
            catch (IOException) { Model.Report("Schedules are already open in another process."); }
        };
        void MobileStarted(string id) => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && Model.InChat && Model.Chat?.Id == id && host.Store.GetChat(id) is { } chat)
                Model.SelectChat(chat);
        });
        host.MobileTurnStarted += MobileStarted;
        void TitleChanged(string agentId, string chatId) => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && Model.Agent.Id == agentId) Model.RefreshTitle(chatId);
        });
        host.ChatTitleChanged += TitleChanged;
        Closed += (_, _) =>
        {
            host.MobileTurnStarted -= MobileStarted;
            host.ChatTitleChanged -= TitleChanged;
            Reminders.Dispose();
            Model.Dispose();
        };
    }

    private void Adapt(double width)
    {
        bool narrow = width < 910;
        Navigation.DisplayMode = narrow ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
        if (Model.Compact != narrow)
        {
            Model.Compact = narrow;
            Model.SidebarOpen = !narrow;
        }
        Details.DisplayMode = width < (Model.SidebarOpen ? 1180 : 960)
            ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Model.SidebarOpen)) Adapt(Bounds.Width);
        if (e.PropertyName != nameof(Model.Page)) return;
        Section.Content = Model.Page switch
        {
            "Chat" => null,
            "Sessions" => new SessionList(Model),
            _ => new ManagementPage(Model)
        };
    }

    internal Task FindMessagesAsync(bool currentChat) => Model.GuardAsync(async () =>
    {
        var dialog = new MessageSearch(this, currentChat);
        var hit = await dialog.ShowDialog<Storage.MessageHit?>(this);
        if (hit != null && IsVisible) await Model.OpenMatchAsync(hit);
    });

    private void FindInChat(object? sender, RoutedEventArgs e) => _ = FindMessagesAsync(true);

    private void Shortcut(object? sender, KeyEventArgs e)
    {
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.KeyModifiers == command)
        {
            switch (e.Key)
            {
                case Key.N: Model.NewChat(); break;
                case Key.F: _ = FindMessagesAsync(Model.InChat); break;
                case Key.K:
                    Model.SidebarOpen = true;
                    Dispatcher.UIThread.Post(() => (Navigation.Pane as Sidebar)?.FocusSearch());
                    break;
                case Key.B: Model.SidebarOpen = !Model.SidebarOpen; break;
                case Key.OemComma: Model.Navigate("Settings"); break;
                default: return;
            }
        }
        else if (e.Key == Key.F && e.KeyModifiers == (command | KeyModifiers.Shift))
            _ = FindMessagesAsync(false);
        else if (e.Key == Key.Escape)
        {
            if (Model.InspectorOpen) Model.InspectorOpen = false;
            else if (Model.Compact && Model.SidebarOpen) Model.SidebarOpen = false;
            else if (Model.InChat && Model.BrowsingHistory) Model.LatestCommand.Execute(null);
            else if (Model.InChat && Model.Busy) Model.StopCommand.Execute(null);
            else if (!Model.InChat) Model.Navigate("Chat");
            else return;
        }
        else return;
        e.Handled = true;
    }
}
