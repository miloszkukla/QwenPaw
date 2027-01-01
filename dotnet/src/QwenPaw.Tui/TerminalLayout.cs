using QwenPaw.Runtime;

namespace QwenPaw.Tui;

internal sealed record Frame(Strip[] Rows, TerminalTheme Theme, int CursorX = -1, int CursorY = -1);

internal sealed class TerminalLayout
{
    private readonly Transcript _transcript = new();
    private (ToolApproval Request, int Width)? _tool;
    private readonly List<Strip> _details = [];

    internal Frame Build(TerminalSession session, int columns, int lines)
    {
        var width = Math.Clamp(columns - 1, 1, 500);
        var height = Math.Clamp(lines, 1, 250);
        var theme = session.Theme;
        var rows = new List<Strip>();
        var x = -1;
        var y = -1;
        session.Reviewed = null;
        if (session.Approval == null && _tool != null)
        {
            _tool = null;
            _details.Clear();
        }
        if (width < 37 || height < 10)
            rows.Add(new("  Resize to 38 × 10 or larger", Tone.Error));
        else if (session.Approval != null)
            Approval(session, rows, width, height);
        else if (session.Menu is { } menu)
        {
            if (menu.Title == "Theme gallery" && menu.Selected != null)
                theme = TerminalTheme.Resolve(menu.Selected.Id);
            PickerRows(menu, rows, height);
        }
        else
            (x, y) = Chat(session, rows, width, height);

        while (rows.Count < height) rows.Add(new(""));
        // This is the last boundary before writing to the terminal, including labels and model-supplied values.
        var visible = rows.Take(height).Select(r => r with { Text = TerminalText.Fit(r.Text, width) }).ToArray();
        return new(visible, theme, x, y);
    }

    private static void PickerRows(Picker menu, List<Strip> rows, int height)
    {
        rows.Add(new($"  QwenPaw   /   {menu.Title}   ·   {menu.Items.Length} options", Tone.Label));
        rows.Add(new($"   Filter  ›  {menu.Query}▏", Tone.Panel));
        rows.Add(new(""));
        var count = height - 4;
        var start = Math.Clamp(menu.Index - count / 2, 0, Math.Max(0, menu.Items.Length - count));
        for (var i = 0; i < count; i++)
        {
            var index = i + start;
            if (menu.Items.Length == 0 && i == 0) rows.Add(new("   No matches", Tone.Subtle));
            else if (index >= menu.Items.Length) rows.Add(new(""));
            else rows.Add(index == menu.Index
                ? new($"  ›  {menu.Items[index].Label}", Tone.Highlight)
                : new($"     {menu.Items[index].Label}"));
        }
        rows.Add(new("  ↑↓ move   Enter choose   Esc close", Tone.Panel));
    }

    private void Approval(TerminalSession session, List<Strip> rows, int width, int height)
    {
        var request = session.Approval!;
        if (_tool != (request, width))
        {
            _tool = (request, width);
            session.ApprovalStart = session.ApprovalReadThrough = 0;
            _details.Clear();
            void Put(string text, Tone tone = Tone.Body, bool multiline = false)
            {
                var safe = TerminalText.Clean(text, multiline || !request.LocalOnly, review: request.LocalOnly);
                foreach (var line in TerminalText.Wrap(safe, width - 4))
                    _details.Add(new("   " + line.Text, tone));
            }
            if (session.ProjectDirectory is { } project)
                Put("Directory  ·  " + project, Tone.Label);
            Put("Tool  ·  " + request.Call.Name, Tone.Accent);
            Put("Agent  ·  " + request.AgentId);
            Put("Chat  ·  " + request.ChatId);
            Put("Run  ·  " + request.RunId, Tone.Subtle);
            Put("Call  ·  " + request.Call.Id, Tone.Subtle);
            Put("Request  ·  " + request.Id, Tone.Subtle);
            if (request.Call.Name == "execute_shell_command" && request.Warning == null)
                Put("Shell commands can access files outside the workspace.", Tone.Error);
            if (request.Warning != null) Put(request.Warning, Tone.Error, multiline: true);
            Put(request.LocalOnly ? "Model arguments" : "Arguments", Tone.Accent);
            Put(request.Call.Arguments, multiline: true);
        }
        var remaining = Math.Max(0, Math.Ceiling((request.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds));
        rows.Add(new($"  Approval required   ·   {remaining:0}s left", Tone.Label));
        rows.Add(new(request.LocalOnly ? "  Coding Mode · one operation only" : "  Review this single request", Tone.Error));
        session.ApprovalRows = _details.Count;
        var page = session.ApprovalPage = height - 4;
        // A jump or several buffered PageDown keys cannot skip unseen arguments.
        var lastStart = Math.Min(session.ApprovalReadThrough, Math.Max(0, _details.Count - page));
        var start = session.ApprovalStart = Math.Clamp(session.ApprovalStart, 0, lastStart);
        for (var i = start; i < start + page; i++) rows.Add(i < _details.Count ? _details[i] : new(""));
        var end = Math.Min(start + page, _details.Count);
        session.ApprovalReadThrough = Math.Max(session.ApprovalReadThrough, end);
        rows.Add(new($"  ↑↓ PgUp PgDn   ·   {start + 1}–{end} / {_details.Count}", Tone.Subtle));
        if (end == _details.Count && remaining > 0) session.Reviewed = request;
        rows.Add(new(session.Reviewed != null ? "  Ctrl+Y allow once   Esc deny" : "  PgDn review    Esc deny", Tone.Highlight));
    }

    private (int X, int Y) Chat(TerminalSession session, List<Strip> rows, int width, int height)
    {
        var heading = session.ProjectDirectory == null ? "QwenPaw" : "Coding Mode · files need approval";
        rows.Add(new($"  {heading}   /   {session.Agent.Id}   /   {session.Chat?.Name ?? "New chat"}", Tone.Label));
        if (session.ProjectDirectory is { } project)
        {
            var path = TerminalText.Clean(project, review: true);
            rows.Add(new(TerminalText.Width(path) + 2 <= width ? "  " + path :
                $"  /project  …{Path.DirectorySeparatorChar}{Path.GetFileName(path)}", Tone.Accent));
        }
        var (lines, row, column) = session.Editor.Layout(session.EditWidth = width - 5);
        var count = Math.Min(lines.Length, Math.Min(6, height / 3));
        var start = Math.Clamp(row - count + 1, 0, lines.Length - count);
        var extra = new List<Strip>();

        if (session.Alert != null) extra.Add(new($"  ! {session.Alert}", Tone.Error));
        if (session.Files.Count != 0)
            extra.Add(new($"  + {string.Join("   + ", session.Files.Select(f => f.Name))}", Tone.Accent));
        if (session.Queue.Count != 0)
            extra.Add(new($"  {session.Queue.Count} queued   ↑ edit last   ·   {session.Queue[^1].Prompt}", Tone.Subtle));

        var matches = session.Suggestions;
        var slots = Math.Clamp(height - rows.Count - 5 - count - extra.Count, 0, Math.Min(5, matches.Length));
        var first = Math.Max(0, session.SuggestionIndex - slots + 1);
        for (var i = first; i < first + slots; i++)
        {
            var selected = i == session.SuggestionIndex;
            extra.Add(new($"  {(selected ? '›' : ' ')} {matches[i].Id,-14} {matches[i].Label}",
                selected ? Tone.Highlight : Tone.Panel));
        }

        var available = height - rows.Count - 2 - count - extra.Count;
        rows.AddRange(_transcript.Visible(session, width, available));
        rows.AddRange(extra);
        rows.Add(new(Status(session), Tone.Label));
        var y = rows.Count + row - start;
        for (var i = start; i < start + count; i++)
        {
            var mark = i == 0 ? "›" : "│";
            rows.Add(new($"  {mark} {lines[i].Text}", Tone.Panel));
        }
        rows.Add(new(Shortcuts(session, width), Tone.Subtle));
        return (4 + column, y);
    }

    private static string Status(TerminalSession session)
    {
        var state = session.Interrupting ? "Stopping" : session.Busy ?
            session.Snapshot?.Status ?? (session.Snapshot?.Partial == null ? "Working…" : "Streaming…")
            : session.Last?.State.ToString() ?? "Ready";
        var scroll = session.Offset > 0 ? $"↑ {session.Offset}   " : "";
        var detail = (session.Inspect ? "   inspect" : "") + (session.ToolsHidden ? "   tools hidden" : "");
        var usage = session.Last?.Usage is { } u ? $"   ·   {u.InputTokens:N0} in  {u.OutputTokens:N0} out" : "";
        var model = session.Busy && session.Snapshot != null ? session.Snapshot.Info.Model : session.Model.Model;
        return $"  {scroll}{state}{detail}   ·   {model}{usage}";
    }

    private static string Shortcuts(TerminalSession session, int width)
    {
        if (session.Offset > 0) return "  PgUp/PgDn scroll   Ctrl+End follow";
        if (session.Busy) return "  Esc cancel   Enter queue   ↑ edit last   Ctrl+C quit";
        return width >= 77
            ? "  Enter send   Ctrl+J newline   Ctrl+I inspect   PgUp scroll   /help   Ctrl+C quit"
            : "  Enter send   /help   Ctrl+C quit";
    }
}
