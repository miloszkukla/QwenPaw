using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;

namespace QwenPaw.Desktop.Views;

public partial class ChatPage : UserControl
{
    private ShellModel? _model;
    private ScrollViewer? _scroll;
    private bool _follow = true;
    private bool _pending;

    public ChatPage()
    {
        InitializeComponent();
        Input.AddHandler(KeyDownEvent, ComposerKey, RoutingStrategies.Tunnel);
        InitializeHistory();
        InitializePaste();
        Transcript.AddHandler(ScrollViewer.ScrollChangedEvent, Reading, RoutingStrategies.Bubble);
        DataContextChanged += (_, _) =>
        {
            ResetHistory();
            if (_model != null) _model.PropertyChanged -= Changed;
            _model = DataContext as ShellModel;
            if (_model != null) _model.PropertyChanged += Changed;
            ArrangeComposer();
        };
        SizeChanged += (_, args) =>
        {
            bool small = args.NewSize.Height < 620;
            Mascot.Width = Mascot.Height = small ? 58 : 88;
            WelcomePanel.Margin = new Thickness(16, 4, 16, small ? 14 : 28);
            Suggestions.IsVisible = _model?.Welcome == true && args.NewSize.Height > 500 && args.NewSize.Width > 570;
            Input.MaxHeight = Math.Clamp(args.NewSize.Height / 4, 68, 170);
        };
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellModel.Welcome)) ArrangeComposer();
        if (_history != null && (_model?.InChat != true || !_history.Matches(_model.Chat) ||
            _model.Chat?.AgentId != _model.Agent.Id)) ResetHistory();
    }

    private void ArrangeComposer()
    {
        var welcome = _model?.Welcome == true;
        Body.RowDefinitions[2].Height = welcome ? new GridLength(0.82, GridUnitType.Star) : GridLength.Auto;
        Suggestions.IsVisible = welcome && Bounds.Height > 500 && Bounds.Width > 570;
    }

    private void ComposerKey(object? sender, KeyEventArgs e)
    {
        if (_model == null || e.Key is not (Key.Enter or Key.Up or Key.Down)) return;
        var presenter = ComposerPresenter;
        if (!string.IsNullOrEmpty(presenter?.PreeditText)) return;
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.Enter && e.KeyModifiers == command && _model.ShowQueue)
        {
            e.Handled = true;
            _model.QueueMessageCommand.Execute(null);
            return;
        }
        if (e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key != Key.Enter)
        {
            if (presenter != null) CheckHistoryKey(e, presenter);
            return;
        }
        e.Handled = true;
        if (_model.CanSend) _model.SendCommand.Execute(null);
    }

    public void FocusComposer() => Dispatcher.UIThread.Post(() =>
    {
        if (IsEffectivelyVisible && _model?.Archived == false)
        {
            Input.Focus();
            Input.CaretIndex = Input.Text?.Length ?? 0;
        }
    }, DispatcherPriority.Input);

    private void Reading(object? sender, ScrollChangedEventArgs e)
    {
        _scroll ??= Transcript.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (_scroll == null || e.Source != _scroll || _model?.BrowsingHistory == true) return;
        double remaining = _scroll.Extent.Height - _scroll.Offset.Y - _scroll.Viewport.Height;
        // Growing the viewport (e.g. clearing a multiline draft) can move the
        // offset up while keeping the bottom edge fixed. A wheel gesture moves
        // both edges even when virtualization also changes the measured extent.
        if (e.OffsetDelta.Y < 0 && e.OffsetDelta.Y + e.ViewportDelta.Y < -1 && remaining >= 36) _follow = false;
        else if (e.OffsetDelta.Y != 0 && remaining < 36) _follow = true;
        if (_follow && remaining > 1 && (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0))
            ScrollToLatest(false);
    }

    public void ScrollToLatest(bool force)
    {
        if (_model?.BrowsingHistory == true) return;
        if (force) _follow = true;
        if (_pending || !_follow) return;
        _pending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _pending = false;
            if (!_follow || _model?.BrowsingHistory == true || _model?.Messages.LastOrDefault() is not { } last) return;
            Transcript.ScrollIntoView(last);
            _scroll ??= Transcript.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            _scroll?.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    public void ScrollToMessage(MessageModel message) => Dispatcher.UIThread.Post(() =>
    {
        if (_model?.BrowsingHistory == true && _model.TranscriptMessages.Contains(message))
            Transcript.ScrollIntoView(message);
    }, DispatcherPriority.Loaded);

    private void SelectProvider(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProviderProfile provider })
        {
            ModelPicker.Flyout?.Hide();
            _model?.ChooseProviderCommand.Execute(provider);
        }
    }

    private void SelectReasoning(object? sender, RoutedEventArgs e)
    {
        ModelPicker.Flyout?.Hide();
        _model?.ChooseReasoningCommand.Execute(null);
    }

    private void UseAgentDefault(object? sender, RoutedEventArgs e)
    {
        ModelPicker.Flyout?.Hide();
        _model?.UseAgentDefaultCommand.Execute(null);
    }

    private void ManageModels(object? sender, RoutedEventArgs e)
    {
        ModelPicker.Flyout?.Hide();
        _model?.Navigate("Models");
    }

    private void SelectMode(object? sender, RoutedEventArgs e)
    {
        ModePicker.Flyout?.Hide();
        if (sender is not Button { Tag: string mode } || _model == null) return;
        if (mode == "loops") _model.Navigate("Goals and missions");
        else if (mode == "skills") _model.Navigate("Skills");
        else if (mode == "tools") _model.ChooseToolsCommand.Execute(null);
        else if (mode == "project") _model.Navigate("Coding");
        else if (mode == "screenshot") _model.CaptureScreenCommand.Execute(null);
        else if (mode == "computer") _model.ComputerTaskCommand.Execute(null);
        else _model.PrepareMode(mode);
    }

    private void RemoveFile(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Attachment file }) _model?.RemoveFileCommand.Execute(file);
    }
}
