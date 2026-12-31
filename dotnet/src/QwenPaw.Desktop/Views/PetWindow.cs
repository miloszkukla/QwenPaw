using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.Pet;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop.Views;

/// <summary>One owned status window. No chat content, arguments or approval buttons enter this view.</summary>
public sealed class PetWindow : Window
{
    private readonly MainWindow _parent;
    private readonly PetController _controller = new();
    private readonly DispatcherTimer _timer = new();
    private readonly SheetView _portrait;
    private readonly TextBlock _caption = new() { TextAlignment = TextAlignment.Center, Classes = { "label" } };
    private readonly Border _bubble;
    private string? _selected, _runId, _approvalId;
    private long _generation;
    private int _lastRows;
    private bool _ended;

    public PetWindow(MainWindow parent, PetPackage package)
    {
        _parent = parent;
        Title = "QwenPaw desktop pet";
        Icon = parent.Icon;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        CanResize = false;
        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        Width = 194;
        Height = 248;
        if (parent.Screens.ScreenFromTopLevel(parent) is { } screen)
        {
            var area = screen.WorkingArea;
            Position = new(Math.Max(area.X, area.Right - (int)((Width + 18) * screen.Scaling)),
                Math.Max(area.Y, area.Bottom - (int)((Height + 20) * screen.Scaling)));
        }
        else WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _portrait = new SheetView(package) { Width = 144, Height = 156 };
        _portrait.PointerPressed += Drag;
        ToolTip.SetTip(_portrait, "Drag to move");
        AutomationProperties.SetName(_portrait, package.DisplayName);
        _bubble = new Border
        {
            Classes = { "card" }, Padding = new(12, 6), Child = _caption,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var show = new Button { Content = "Open chat", Classes = { "flat" } };
        show.Click += (_, _) =>
        {
            if (_parent.WindowState == WindowState.Minimized) _parent.WindowState = WindowState.Normal;
            _parent.Model.Navigate("Chat");
            _parent.Activate();
        };
        var hide = new Button { Content = "Hide", Classes = { "flat" } };
        hide.Click += (_, _) => Close();
        var actions = new Border
        {
            Classes = { "card" }, Padding = new(4), HorizontalAlignment = HorizontalAlignment.Center,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { show, hide } }
        };
        Grid.SetRow(_portrait, 1);
        Grid.SetRow(actions, 2);
        Content = new Grid { RowDefinitions = new("40,*,Auto"), Children = { _bubble, _portrait, actions } };
        _timer.Tick += (_, _) => RefreshFrame();
        Opened += (_, _) =>
        {
            parent.Model.PropertyChanged += ModelChanged;
            parent.Model.ObservedRun += Observe;
            SelectChat();
        };
        Closed += (_, _) =>
        {
            parent.Model.PropertyChanged -= ModelChanged;
            parent.Model.ObservedRun -= Observe;
            _ended = true;
            _timer.Stop();
            _controller.Dispose();
            _portrait.Dispose();
        };
    }

    public void Preferences(bool reducedMotion, bool labels)
    {
        if (_ended) return;
        _controller.ReducedMotion = reducedMotion;
        _controller.NotificationsEnabled = labels;
        RefreshFrame();
    }

    private void Drag(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(_portrait).Properties.IsLeftButtonPressed) return;
        BeginMoveDrag(args);
        args.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else base.OnKeyDown(e);
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ShellModel.Chat)) SelectChat();
    }

    private void SelectChat()
    {
        var model = _parent.Model;
        string? chat = model.Chat is { Channel: "console", Source: "chat", UserId: "local", Archived: false } c ? c.Id : null;
        if (_selected != chat)
        {
            _controller.Clear();
            _selected = chat;
            _runId = null;
        }
        if (chat != null && model.Host.Runtime.Find(chat) is { } current) Observe(current.Snapshot);
        RefreshFrame();
    }

    private void Observe(RunSnapshot frame)
    {
        if (_ended || frame.Info.ChatId != _selected) return;
        if (_runId != frame.Info.Id)
        {
            _runId = frame.Info.Id;
            _approvalId = null;
            _lastRows = 0;
            _generation = _controller.BeginRun("active");
        }
        bool Apply(PetEvent kind, string? id = null) => _controller.Apply("active", _generation, kind, id);
        if (_approvalId != frame.Approval?.Id)
        {
            if (_approvalId != null) Apply(PetEvent.ApprovalResolved, _approvalId);
            _approvalId = frame.Approval?.Id;
            if (_approvalId != null) Apply(PetEvent.ApprovalPending, _approvalId);
        }
        if (frame.IsTerminal)
            Apply(frame.Info.State switch
            {
                RunState.Completed => PetEvent.Done,
                RunState.Cancelled => PetEvent.Cancelled,
                _ => PetEvent.Error
            });
        else if (frame.Partial != null) Apply(PetEvent.FirstToken);
        else if (frame.Messages != _lastRows && _parent.Model.Messages.LastOrDefault() is { } last)
        {
            if (last.HasCalls) Apply(PetEvent.ToolDetected);
            else if (last.IsTool) Apply(PetEvent.ToolResult);
        }
        _lastRows = frame.Messages;
        RefreshFrame();
    }

    private void RefreshFrame()
    {
        _timer.Stop();
        if (_ended) return;
        var snapshot = _controller.Snapshot("active");
        _caption.Text = snapshot.Bubble;
        _bubble.IsVisible = snapshot.Bubble.Length != 0;
        _portrait.SetFrame(snapshot.Frame);
        if (!IsVisible || snapshot.NextUpdateMilliseconds == 0) return;
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, snapshot.NextUpdateMilliseconds));
        _timer.Start();
    }

    private sealed class SheetView : Control, IDisposable
    {
        private Bitmap? _bitmap;
        private PetFrame _frame;

        internal SheetView(PetPackage package)
        {
            using var stream = package.OpenSpriteSheet();
            _bitmap = new Bitmap(stream);
            ClipToBounds = true;
        }

        public void SetFrame(PetFrame next)
        {
            if (_frame.X == next.X && _frame.Y == next.Y && _frame.Width != 0) return;
            _frame = next;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (_bitmap == null || _frame.Width == 0) return;
            var size = _bitmap.Size;
            double x = size.Width / PetAnimation.AtlasWidth;
            double y = size.Height / PetAnimation.AtlasHeight;
            var source = new Rect(_frame.X * x, _frame.Y * y, _frame.Width * x, _frame.Height * y);
            context.DrawImage(_bitmap, source, new Rect(Bounds.Size));
        }

        public void Dispose()
        {
            _bitmap?.Dispose();
            _bitmap = null;
        }
    }
}
