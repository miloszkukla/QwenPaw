using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;

namespace QwenPaw.Desktop.Views;

public partial class MessageView
{
    // The window already handles Escape in the tunnel. A class handler runs before that instance handler.
    private static readonly AttachedProperty<MessageView?> ActiveQuoteProperty =
        AvaloniaProperty.RegisterAttached<MessageView, MainWindow, MessageView?>("ActiveQuote");

    private sealed record Selection(MainWindow Window, MessageModel Source, ChatMessage Reply,
        string AgentId, string ChatId, QuoteText Block, string Text, ScrollViewer? Scroll);

    private Selection? _selection;

    static MessageView()
    {
        KeyDownEvent.AddClassHandler<MainWindow>((window, e) =>
        {
            if (window.GetValue(ActiveQuoteProperty) is not { } view) return;
            if (e.Key == Key.Escape)
                view.DismissQuote();
            else if (e.KeyModifiers == (KeyModifiers.Alt | KeyModifiers.Shift) &&
                     (e.Key == Key.Q || e.PhysicalKey == PhysicalKey.Q))
                view.QuoteFollowUp(view, e);
            else return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    internal static string AppendQuote(string draft, string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var separator = draft.Length == 0 || draft.EndsWith("\n\n", StringComparison.Ordinal) ? "" : "\n\n";
        return draft + separator + "> " + string.Join("\n> ", lines) + "\n\n";
    }

    private bool Current(Selection selected)
    {
        var model = selected.Source;
        var shell = model.Shell;
        return ReferenceEquals(DataContext, model) && ReferenceEquals(model.Raw, selected.Reply) &&
            ReferenceEquals(selected.Window.Model, shell) && model.HasMarkdown && shell.InChat && shell.HasComposer &&
            shell.Agent.Id == selected.AgentId && shell.Chat?.Id == selected.ChatId &&
            shell.Chat.AgentId == selected.AgentId && shell.TranscriptMessages.Contains(model) &&
            selected.Block.IsEffectivelyVisible && selected.Block.FindAncestorOfType<MessageView>() == this;
    }

    internal void UpdateQuote(QuoteText block, string text)
    {
        if (TopLevel.GetTopLevel(this) is not MainWindow window) return;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (_selection?.Block == block) DismissQuote();
            return;
        }
        if (DataContext is not MessageModel model || model.Shell.Chat is not { } chat) return;
        var selected = new Selection(window, model, model.Raw, model.Shell.Agent.Id, chat.Id, block, text,
            this.FindAncestorOfType<ScrollViewer>());
        if (!Current(selected)) return;
        if (window.GetValue(ActiveQuoteProperty) is { } previous && previous._selection?.Block != block)
            previous.DismissQuote();
        if (_selection == null)
        {
            window.SetValue(ActiveQuoteProperty, this);
            block.DetachedFromVisualTree += BlockDetached;
            window.AddHandler(PointerPressedEvent, OutsidePress, RoutingStrategies.Tunnel);
            window.AddHandler(GotFocusEvent, FocusMoved, RoutingStrategies.Bubble, true);
            window.Deactivated += Deactivated;
            window.SizeChanged += WindowResized;
            model.Shell.PropertyChanged += ScopeChanged;
            model.PropertyChanged += ScopeChanged;
            if (selected.Scroll is { } scroll) scroll.ScrollChanged += Scrolled;
        }
        _selection = selected;
        QuoteAction.IsVisible = true;
        QuoteAction.MaxWidth = Math.Max(1, QuoteLayer.Bounds.Width);
        QuoteAction.Measure(Size.Infinity);
        var position = block.TextLayout.HitTestTextPosition(Math.Min(block.SelectionStart, block.SelectionEnd));
        var origin = block.TranslatePoint(position.TopLeft, QuoteLayer) ?? default;
        double width = QuoteAction.DesiredSize.Width;
        var beside = block.TranslatePoint(new Point(block.TextLayout.Width + 12, 0), QuoteLayer);
        if (block.TextLayout.TextLines.Count == 1 && beside is { } right && right.X + width <= QuoteLayer.Bounds.Width)
        {
            Canvas.SetTop(QuoteAction, origin.Y + (position.Height - QuoteAction.DesiredSize.Height) / 2);
            Canvas.SetLeft(QuoteAction, right.X);
            return;
        }
        double top = origin.Y - QuoteAction.DesiredSize.Height - 4;
        if (top < 0 || selected.Scroll is { } viewer &&
            QuoteLayer.TranslatePoint(new Point(0, top), viewer)?.Y < 0)
            top = origin.Y + position.Height + 4;
        Canvas.SetTop(QuoteAction, top);
        Canvas.SetLeft(QuoteAction, Math.Clamp(origin.X, 0, Math.Max(0, QuoteLayer.Bounds.Width - width)));
    }

    private void QuoteFollowUp(object? sender, RoutedEventArgs e)
    {
        if (_selection is not { } selected) return;
        bool current = Current(selected);
        DismissQuote();
        if (!current) return;
        selected.Block.ClearSelection();
        var shell = selected.Source.Shell;
        shell.PromptCommand.Execute(AppendQuote(shell.Draft, selected.Text));
    }

    private void OutsidePress(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Avalonia.Visual target || target != QuoteAction && !QuoteAction.IsVisualAncestorOf(target))
            DismissQuote();
    }

    private void FocusMoved(object? sender, FocusChangedEventArgs e)
    {
        if (e.Source != QuoteAction && e.Source != _selection?.Block) DismissQuote();
    }

    private void ScopeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_selection != null && !Current(_selection)) DismissQuote();
    }

    private void Scrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (e.OffsetDelta != default) DismissQuote();
    }

    private void BlockDetached(object? sender, VisualTreeAttachmentEventArgs e) => DismissQuote();
    private void Deactivated(object? sender, EventArgs e) => DismissQuote();
    private void WindowResized(object? sender, SizeChangedEventArgs e) => DismissQuote();

    protected override void OnDataContextChanged(EventArgs e)
    {
        DismissQuote();
        base.OnDataContextChanged(e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DismissQuote();
        base.OnDetachedFromVisualTree(e);
    }

    internal bool IsQuoteAction(IInputElement? element) => element == QuoteAction;

    private void DismissQuote()
    {
        if (_selection is not { } selected) return;
        _selection = null;
        var window = selected.Window;
        window.ClearValue(ActiveQuoteProperty);
        selected.Block.DetachedFromVisualTree -= BlockDetached;
        window.RemoveHandler(PointerPressedEvent, OutsidePress);
        window.RemoveHandler(GotFocusEvent, FocusMoved);
        window.Deactivated -= Deactivated;
        window.SizeChanged -= WindowResized;
        selected.Source.Shell.PropertyChanged -= ScopeChanged;
        selected.Source.PropertyChanged -= ScopeChanged;
        if (selected.Scroll is { } scroll) scroll.ScrollChanged -= Scrolled;
        selected.Block.ClearExtended();
        QuoteAction.IsVisible = false;
    }
}
