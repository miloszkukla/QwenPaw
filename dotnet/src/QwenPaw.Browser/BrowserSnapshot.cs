using System.Text;
using System.Text.Json;

namespace QwenPaw.Browser;

internal sealed partial class BrowserPage
{
    private sealed record AccessibleNode(string Role, string Name, int BackendId, string State);

    private async Task<List<AccessibleNode>> ReadTreeAsync(CancellationToken token)
    {
        var tree = await SendAsync("Accessibility.getFullAXTree", null, token).ConfigureAwait(false);
        var nodes = new List<AccessibleNode>();
        foreach (var node in tree.GetProperty("nodes").EnumerateArray())
        {
            if (node.GetProperty("ignored").GetBoolean() || !node.TryGetProperty("backendDOMNodeId", out var domId) ||
                !node.TryGetProperty("role", out var roleInfo))
                continue;
            var role = roleInfo.GetProperty("value").GetString();
            if (role is null or "" or "none" or "generic" or "InlineTextBox" or "LineBreak" or "RootWebArea")
                continue;
            string name = node.TryGetProperty("name", out var label) ? label.GetProperty("value").GetString() ?? "" : "";
            name = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (name.Length > 1024) name = name[..1024];
            var state = new StringBuilder();
            if (node.TryGetProperty("properties", out var properties))
                foreach (var prop in properties.EnumerateArray())
                {
                    if (prop.GetProperty("name").GetString() is "checked" or "expanded" or "disabled" or "selected" or "focused" &&
                        prop.GetProperty("value").TryGetProperty("value", out var value))
                        state.Append(' ').Append(prop.GetProperty("name").GetString()).Append('=').Append(value);
                }
            nodes.Add(new(role, name, domId.GetInt32(), state.ToString()));
        }
        return nodes;
    }

    private async Task<BrowserResult> SnapshotAsync(string? query, CancellationToken token)
    {
        var surface = await SurfaceAsync(token).ConfigureAwait(false);
        var frame = await FrameAsync(token).ConfigureAwait(false);
        Check(frame.Url);
        references.Clear();
        snapshotLoader = frame.Loader;
        var nodes = await ReadTreeAsync(token).ConfigureAwait(false);
        var text = new StringBuilder();
        var prefix = "r" + Guid.NewGuid().ToString("N")[..8] + "-";
        int matches = 0;
        bool truncated = false;
        foreach (var node in nodes)
        {
            string label = $"{node.Role} {node.Name}{node.State}".TrimEnd();
            if (!string.IsNullOrEmpty(query) && !label.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            matches++;
            if (text.Length + label.Length + 24 > 24_000 || references.Count >= 400)
            {
                truncated = true;
                continue;
            }
            if (node.Role != "StaticText")
            {
                string key = prefix + (references.Count + 1);
                references[key] = node.BackendId;
                text.Append('[').Append(key).Append("] ");
            }
            text.AppendLine(label);
        }
        return new(new { surface, text = text.ToString(), matches, truncated, untrusted = true });
    }

    private async Task<int[]> ResolveIdsAsync(BrowserCommand command, Frame frame, CancellationToken token)
    {
        if (command.Reference != null)
        {
            if (snapshotLoader != frame.Loader || !references.TryGetValue(command.Reference, out var backend))
                throw new BrowserException("Invalid or expired reference. Request a fresh snapshot of this tab.");
            return [backend];
        }
        if (command.Role == null) return [];
        var nodes = await ReadTreeAsync(token).ConfigureAwait(false);
        return nodes.Where(x => x.Role.Equals(command.Role, StringComparison.OrdinalIgnoreCase) &&
                (command.Name == null || x.Name.Equals(command.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(x => x.BackendId).Distinct().ToArray();
    }
}
