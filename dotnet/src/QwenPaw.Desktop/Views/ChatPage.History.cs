using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Desktop.ViewModels;

namespace QwenPaw.Desktop.Views;

public partial class ChatPage
{
    private ComposerHistory? _history;
    private CancellationTokenSource? _reading;
    private KeyEventArgs? _historyKey;
    private bool _recalling;

    internal ComposerHistory.ReadPage ReadPrompts { get; set; } = ComposerHistory.ReadAsync;
    internal Task PendingRecall { get; private set; } = Task.CompletedTask;

    private TextPresenter? ComposerPresenter => Input.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();

    private void InitializeHistory()
    {
        Input.AddHandler(KeyDownEvent, RecallKey, RoutingStrategies.Bubble, handledEventsToo: true);
        Input.LostFocus += (_, _) => ResetHistory();
        DetachedFromVisualTree += (_, _) => ResetHistory();
        Input.PropertyChanged += (_, e) =>
        {
            if (_recalling || _history == null) return;
            if (e.Property == TextBox.TextProperty || _reading != null &&
                (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty ||
                 e.Property == TextBox.CaretIndexProperty))
                ResetHistory();
        };
    }

    private void ResetHistory()
    {
        _historyKey = null;
        _history = null;
        _reading?.Cancel();
        _reading = null;
        PendingRecall = Task.CompletedTask;
    }

    private bool CanRecall => _model is { InChat: true, LocalConversation: true, HasComposer: true, Chat: { } chat } &&
        chat.AgentId == _model.Agent.Id && Input.IsFocused && Input.IsEffectivelyVisible && Input.IsEffectivelyEnabled &&
        !Input.IsReadOnly && Input.SelectionStart == Input.SelectionEnd && Input.Text?.StartsWith('/') != true;

    // Check the line before TextBox moves the caret. Let the native key run, including at the history boundary.
    private void CheckHistoryKey(KeyEventArgs e, TextPresenter presenter)
    {
        if (!PendingRecall.IsCompleted || !CanRecall || e.Key == Key.Down && _history is not { AtDraft: false }) return;
        bool older = e.Key == Key.Up;
        var text = (Input.Text ?? "").AsSpan();
        int caret = Input.CaretIndex;
        if ((older ? text[..caret] : text[caret..]).ContainsAny('\r', '\n')) return;
        var layout = presenter.TextLayout;
        if (layout.GetLineIndexFromCharacterIndex(caret, trailingEdge: false) != (older ? 0 : layout.TextLines.Count - 1)) return;
        _historyKey = e;
    }

    private void RecallKey(object? sender, KeyEventArgs e)
    {
        if (_historyKey != e) return;
        _historyKey = null;
        if (!CanRecall || _model?.Chat is not { } chat || ComposerPresenter is not { } presenter ||
            !string.IsNullOrEmpty(presenter.PreeditText)) return;
        _history ??= new(chat, _model.Draft);
        PendingRecall = RecallAsync(_model, _history, presenter, e.Key == Key.Up);
    }

    private async Task RecallAsync(ShellModel model, ComposerHistory history, TextPresenter presenter, bool older)
    {
        var before = model.Draft;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(model.Lifetime);
        _reading = stop;
        void Composing(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TextPresenter.PreeditTextProperty && !string.IsNullOrEmpty(presenter.PreeditText))
                ResetHistory();
        }
        presenter.PropertyChanged += Composing;
        try
        {
            var text = await history.MoveAsync(older, model.Host.Store, ReadPrompts, stop.Token);
            if (text == null || stop.IsCancellationRequested || history != _history || !CanRecall ||
                !history.Matches(model.Chat) || model.Draft != before || (Input.Text ?? "") != before ||
                presenter != ComposerPresenter || !string.IsNullOrEmpty(presenter.PreeditText)) return;
            _recalling = true;
            model.Draft = text;
            Input.CaretIndex = text.Length;
            Input.ClearSelection();
            if (history.AtDraft) _history = null;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException or System.Text.Json.JsonException)
        {
            // A failed read leaves the current draft and cursor available for a retry.
        }
        finally
        {
            _recalling = false;
            presenter.PropertyChanged -= Composing;
            if (_reading == stop) _reading = null;
        }
    }
}
