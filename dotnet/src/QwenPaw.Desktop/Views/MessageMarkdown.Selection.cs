using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace QwenPaw.Desktop.Views;

/// <summary>Only assistant prose and code use this control. Reasoning, tool output and UI chrome are excluded.</summary>
internal sealed class QuoteText : SelectableTextBlock
{
    // Keep trailing line space selectable when a drag starts just past the last glyph.
    public QuoteText() => Background = Avalonia.Media.Brushes.Transparent;

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    private bool _dragging;
    private bool _adjusting;
    private int _anchor;
    private QuoteText[]? _blocks;
    private QuoteText[] _extended = [];

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SelectedTextProperty || _dragging || _adjusting) return;
        ClearExtended();
        this.FindAncestorOfType<MessageView>()?.UpdateQuote(this, SelectedText);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        // Native selection clears on focus loss, including while tabbing to the quote action.
        _adjusting = this.FindAncestorOfType<MessageView>()?.IsQuoteAction(e.NewFocusedElement) == true;
        try { base.OnLostFocus(e); }
        finally { _adjusting = false; }
    }

    protected override void OnHolding(HoldingRoutedEventArgs e)
    {
        base.OnHolding(e);
        if (e.PointerType != PointerType.Touch || e.HoldingState != HoldingState.Started) return;
        var hit = TextLayout.HitTestPoint(e.Position);
        if (!hit.IsInside) return;
        var words = new Avalonia.Media.TextFormatting.Unicode.WordBreakEnumerator(Text ?? Inlines?.Text);
        while (words.MoveNext(out var word))
        {
            if (hit.CharacterHit.FirstCharacterIndex >= word.Offset + word.Length) continue;
            Focus();
            _anchor = word.Offset;
            SetRange(_anchor, _anchor + word.Length);
            e.Handled = true;
            return;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _dragging = e.Pointer.Type == PointerType.Touch || e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
        ClearExtended();
        base.OnPointerPressed(e);
        _anchor = SelectionStart;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging) ExtendTo(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        bool selecting = _dragging;
        _dragging = false;
        base.OnPointerReleased(e);
        if (!selecting) return;
        var markdown = this.FindAncestorOfType<MessageMarkdown>();
        if (markdown != null && new Rect(markdown.Bounds.Size).Contains(e.GetPosition(markdown)))
        {
            ExtendTo(e);
            var text = _extended.Length == 0 ? SelectedText :
                string.Join("\n\n", _extended.Select(b => b.SelectedText));
            this.FindAncestorOfType<MessageView>()?.UpdateQuote(this, text);
        }
        else ClearExtended();
        _blocks = null;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!_dragging) return;
        ClearExtended();
        _blocks = null;
        _dragging = false;
    }

    // Avalonia selects within one text block. Extend a drag only through sibling rendered text
    // in the same response, never through headers, buttons or a different message.
    private void ExtendTo(PointerEventArgs e)
    {
        if (new Rect(Bounds.Size).Contains(e.GetPosition(this)))
        {
            ClearExtended();
            return;
        }
        if (this.FindAncestorOfType<MessageMarkdown>() is not { } markdown) return;
        _blocks ??= markdown.GetVisualDescendants().OfType<QuoteText>().Where(b => b.IsEffectivelyVisible).ToArray();
        int start = Array.IndexOf(_blocks, this);
        int end = Array.FindIndex(_blocks, block => new Rect(block.Bounds.Size).Contains(e.GetPosition(block)));
        if (start < 0 || end < 0 || start == end) { ClearExtended(); return; }
        var target = _blocks[end];
        int offset = target.TextLayout.HitTestPoint(e.GetPosition(target)).TextPosition;
        if (_extended.Length == 0 || !_extended.Contains(target) || _extended.Length != Math.Abs(start - end) + 1)
        {
            ClearExtended();
            _extended = _blocks[Math.Min(start, end)..(Math.Max(start, end) + 1)];
            foreach (var block in _extended)
                if (block != this && block != target) block.SetRange(0, block.Length);
        }
        SetRange(_anchor, end > start ? Length : 0);
        target.SetRange(end > start ? 0 : target.Length, offset);
    }

    private int Length => (Text ?? Inlines?.Text)?.Length ?? 0;

    private void SetRange(int start, int end)
    {
        _adjusting = true;
        try { SelectionStart = start; SelectionEnd = end; }
        finally { _adjusting = false; }
    }

    internal void ClearExtended()
    {
        foreach (var block in _extended)
            if (block != this) block.SetRange(0, 0);
        _extended = [];
    }
}
