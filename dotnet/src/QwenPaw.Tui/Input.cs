namespace QwenPaw.Tui;

internal sealed partial class TerminalSession
{
    internal async Task KeyAsync(ConsoleKeyInfo key)
    {
        if (Quitting) return;
        try
        {
            var control = key.Modifiers.HasFlag(ConsoleModifiers.Control);
            if (control && key.Key is ConsoleKey.C or ConsoleKey.Q)
            {
                Quitting = true;
                return;
            }
            if (Approval != null)
            {
                DecisionKey(key, control);
                return;
            }
            Alert = null;
            if (Menu != null)
            {
                if (key.Key == ConsoleKey.Escape) Menu = null;
                else if (key.Key == ConsoleKey.Enter && Menu.Selected != null)
                {
                    var id = Menu.Selected.Id;
                    Menu = null;
                    _choose!(id);
                }
                else Menu.Key(key);
                return;
            }

            var suggestions = Suggestions;
            switch (key.Key)
            {
                case ConsoleKey.Escape:
                    if (Busy) Interrupt();
                    else
                    {
                        Editor.Set("");
                        _files.Clear();
                        Info = null;
                        Offset = 0;
                    }
                    break;
                case ConsoleKey.PageUp: Scroll(Math.Max(1, PageRows - 1)); break;
                case ConsoleKey.PageDown: Scroll(-Math.Max(1, PageRows - 1)); break;
                case ConsoleKey.End when control: Offset = 0; break;
                case ConsoleKey.T when control: ToolsHidden = !ToolsHidden; break;
                case ConsoleKey.Tab when suggestions.Length > 0:
                    Editor.Set(suggestions[SuggestionIndex].Id + " ");
                    SuggestionIndex = 0;
                    break;
                case ConsoleKey.Tab:
                case ConsoleKey.I when control:
                    Inspect = !Inspect;
                    break;
                case ConsoleKey.UpArrow or ConsoleKey.DownArrow when suggestions.Length > 0:
                    var step = key.Key == ConsoleKey.UpArrow ? -1 : 1;
                    SuggestionIndex = (SuggestionIndex + step + suggestions.Length) % suggestions.Length;
                    break;
                case ConsoleKey.UpArrow when Editor.Text.Length == 0 && _files.Count == 0 && _queue.Count > 0:
                    var draft = _queue[^1];
                    _queue.RemoveAt(_queue.Count - 1);
                    // Re-editing an escaped literal must never reinterpret it as a slash command.
                    Editor.Set(draft.Prompt.StartsWith('/') ? "/" + draft.Prompt : draft.Prompt);
                    _files.AddRange(draft.Files);
                    if (_queue.Count == 0) _queuePaused = false;
                    break;
                case ConsoleKey.Enter when key.Modifiers == 0 && key.KeyChar != '\n':
                    await SubmitAsync();
                    break;
                default:
                    Editor.Key(key, EditWidth);
                    SuggestionIndex = 0;
                    break;
            }
        }
        catch (Exception ex) { Alert = ex.Message; }
    }

    private async Task SubmitAsync()
    {
        var input = Editor.Text.Trim();
        if (input.Length == 0 && _files.Count == 0) return;
        Info = null;
        Offset = 0;
        var suggestions = Suggestions;
        if (suggestions.Length > 0 && suggestions.All(c => c.Id != input))
            input = suggestions[SuggestionIndex].Id;
        SuggestionIndex = 0;

        if (input.StartsWith('/') && !input.StartsWith("//", StringComparison.Ordinal))
        {
            Editor.Set("");
            await CommandAsync(input);
            return;
        }

        if (input.StartsWith("//", StringComparison.Ordinal)) input = input[1..];
        var draft = new Draft(input, _files.ToArray());
        if (Busy || _queue.Count > 0)
        {
            if (_queue.Count >= 32) throw new InvalidOperationException("Queue full. Recall a draft with ↑.");
            _queue.Add(draft);
        }
        else Start(draft);
        Editor.Set("");
        _files.Clear();
        Tick();
    }

    private void DecisionKey(ConsoleKeyInfo key, bool control)
    {
        var request = Approval!;
        var step = Math.Max(1, ApprovalPage - 1);
        switch (key.Key)
        {
            case ConsoleKey.PageUp: ApprovalStart = Math.Max(0, ApprovalStart - step); break;
            case ConsoleKey.UpArrow: ApprovalStart = Math.Max(0, ApprovalStart - 1); break;
            case ConsoleKey.PageDown: ApprovalStart += step; break;
            case ConsoleKey.DownArrow: ApprovalStart++; break;
            case ConsoleKey.Home: ApprovalStart = 0; break;
            case ConsoleKey.End: ApprovalStart = ApprovalRows; break;
            case ConsoleKey.Escape:
            case ConsoleKey.N when control:
            case ConsoleKey.Y when control && Reviewed == request:
                // The runtime and inbox also verify the live run, expiry and one-time request ID.
                Reviewed = null;
                if (!_host.Tasks.Decide(request, key.Key == ConsoleKey.Y))
                    Alert = "That request expired or was already decided.";
                return;
        }
        Reviewed = null;
    }
}
