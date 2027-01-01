using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace QwenPaw.Terminal;

public sealed partial class TerminalWindow
{
    private sealed record ReviewRequest(TerminalSession Session, PastePayload Payload, bool Bracketed);
    private ReviewRequest? _review;
    private TerminalSession? _reading;

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_review != null) DismissReview();
            else if (Output.IsKeyboardFocusWithin) Write("\u001b");
            return;
        }
        if (_review != null) return;
        if (e.Key == Key.F6 && Actions.IsVisible)
        {
            e.Handled = true;
            if (!Output.IsKeyboardFocusWithin) Output.Focus();
            else if (CopyButton.IsEnabled) CopyButton.Focus();
            else if (PasteButton.IsEnabled) PasteButton.Focus();
            else if (StopButton.IsVisible) StopButton.Focus();
            else RestartButton.Focus();
            return;
        }
        if (!Output.IsKeyboardFocusWithin) return;
        var mods = e.KeyModifiers;
        const KeyModifiers both = KeyModifiers.Control | KeyModifiers.Shift;
        if (e.Key == Key.C && (mods is both or KeyModifiers.Meta ||
            mods == KeyModifiers.Control && Output.SelectionStart != Output.SelectionEnd) ||
            e.Key == Key.Insert && mods == KeyModifiers.Control)
        {
            e.Handled = true;
            CopyClick(sender, e);
            return;
        }
        if (e.Key == Key.V && mods is both or KeyModifiers.Control or KeyModifiers.Meta ||
            e.Key == Key.Insert && mods == KeyModifiers.Shift)
        {
            e.Handled = true;
            PasteClick(sender, e);
            return;
        }
        if (e.Key == Key.A && mods == both)
        {
            e.Handled = true;
            Output.SelectAll();
            return;
        }
        if (mods == both && e.Key is Key.Left or Key.Right or Key.Home or Key.End)
        {
            e.Handled = true;
            int edge = Output.SelectionEnd;
            string text = Output.Text ?? "";
            int next = e.Key switch
            {
                Key.Left => edge == 0 ? 0 : edge - (edge >= 2 && char.IsSurrogatePair(text, edge - 2) ? 2 : 1),
                Key.Right => edge == text.Length ? edge : edge + (char.IsSurrogatePair(text, edge) ? 2 : 1),
                Key.Home => 0,
                _ => text.Length
            };
            Output.SelectionEnd = next;
            return;
        }
        if (_session is not { Running: true }) return;
        if (TerminalInput.Encode(e.Key, mods, _frame?.ApplicationCursor == true) is { } sequence)
        {
            e.Handled = true;
            Write(sequence);
        }
    }

    private void OnText(object? sender, TextInputEventArgs e)
    {
        if (!Output.IsKeyboardFocusWithin || _review != null) return;
        e.Handled = true;
        if (e.Text is not { Length: > 0 } text) return;
        if (TerminalInput.Printable(text)) Write(text);
        else Message("Use Paste to review line breaks. Control characters are blocked.", true);
    }

    private void Write(string text)
    {
        if (_session is not { Running: true } session || _review != null) return;
        Output.ClearSelection();
        if (!session.TryWrite(text)) Message("Input queue full. Some input was not sent.", true);
        else if (!Notice.Classes.Contains("error")) Message(Shortcuts);
    }

    private async void CopyClick(object? sender, RoutedEventArgs e)
    {
        if (_closed || _review != null || Output.Text is not { Length: > 0 } output) return;
        string text = Output.SelectedText is { Length: > 0 } selected ? selected : output;
        var session = _session;
        try
        {
            var clipboard = Clipboard ?? throw new InvalidOperationException();
            await clipboard.SetTextAsync(text);
            if (!_closed && _session == session)
            {
                Message(text == output ? "Output copied." : "Selection copied.");
                Output.Focus();
            }
        }
        catch (Exception)
        {
            if (!_closed && _session == session) Message("Could not copy to the clipboard.", true);
        }
    }

    private async void PasteClick(object? sender, RoutedEventArgs e)
    {
        if (_closed || _session is not { Running: true } session || _reading == session || _review != null) return;
        _reading = session;
        try
        {
            var clipboard = Clipboard ?? throw new InvalidOperationException();
            var value = await clipboard.TryGetTextAsync();
            if (_session != session || !session.Running || _closed) return;
            bool bracketed = _frame?.BracketedPaste == true;
            var payload = TerminalInput.Paste(value, bracketed);
            if (payload == null)
            {
                Message("Paste up to 16,384 characters of text without tabs or control characters.", true);
                return;
            }
            if (payload.Returns == 0)
            {
                Write(payload.Wire);
                Output.Focus();
                return;
            }
            _review = new(session, payload, bracketed);
            Preview.Text = payload.Preview;
            Preview.CaretIndex = 0;
            Warning.Text = (payload.Returns == 1 ? "One line break." : $"{payload.Returns} line breaks.") +
                (payload.Preview.EndsWith('\n') ? " The text ends with Return." : "") +
                " Pasting can execute commands immediately. Check every line before continuing.";
            Surface.IsEnabled = false;
            Review.IsVisible = true;
            RejectButton.Focus();
        }
        catch (Exception)
        {
            if (!_closed && _session == session) Message("Could not read the clipboard.", true);
        }
        finally
        {
            if (_reading == session) _reading = null;
        }
    }

    private void DismissReview()
    {
        if (_review == null) return;
        _review = null;
        Preview.Text = "";
        Review.IsVisible = false;
        Surface.IsEnabled = true;
        if (!_closed) Output.Focus();
    }

    private void RejectClick(object? sender, RoutedEventArgs e) => DismissReview();

    private void ApproveClick(object? sender, RoutedEventArgs e)
    {
        var request = _review;
        DismissReview();
        if (_closed || request == null || request.Session != _session || !request.Session.Running) return;
        Paint(request.Session);
        if ((_frame?.BracketedPaste == true) != request.Bracketed)
        {
            Message("The terminal input mode changed. Review the paste again.", true);
            return;
        }
        Write(request.Payload.Wire);
    }
}
