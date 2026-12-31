using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Plugins;

public sealed partial class PluginCatalog
{
    /// <summary>For PawRuntime's post-approval executor. Never call a binding directly without interactive approval.</summary>
    public Task<IReadOnlyList<ToolBinding>> BindToolsAsync(ChatSpec chat, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<ToolBinding>>(() =>
        {
            var bindings = new List<ToolBinding>();
            foreach (var plugin in Discover(chat.AgentId).Plugins)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!plugin.Enabled || !plugin.Trusted || !plugin.Runnable)
                    continue;
                foreach (var tool in plugin.Tools.Where(x => x.Enabled))
                {
                    var definition = new ToolDefinition(tool.QualifiedName, $"[{plugin.Id}] {tool.Description}",
                        tool.Schema, RequiresApproval: true);
                    bindings.Add(new(definition, (call, token) => ExecuteAsync(plugin, tool, chat, call, token)));
                }
            }
            return bindings;
        }, cancellationToken);

    private async Task<ChatMessage> ExecuteAsync(PluginInfo plugin, PluginTool tool, ChatSpec chat,
        ToolCall call, CancellationToken token)
    {
        ChatMessage Result(string text, bool error = true) => new(Role.Tool, text,
            ToolCallId: call.Id, ToolName: call.Name, IsError: error);

        token.ThrowIfCancellationRequested();
        if (call.Name != tool.QualifiedName || string.IsNullOrWhiteSpace(call.Id) || call.Id.Length > 512 ||
            string.IsNullOrWhiteSpace(chat.SessionId) || chat.SessionId.Length > 1024 ||
            Encoding.UTF8.GetByteCount(call.Arguments) > 256 * 1024)
            return Result("Invalid plugin call identity or argument size.");

        JsonElement args;
        try
        {
            args = PluginJson.Parse(call.Arguments);
            PluginSchema.Validate(PluginJson.Parse(tool.Schema), args);
        }
        catch (Exception ex) when (IsIssue(ex))
        {
            return Result("Arguments do not match the reviewed plugin schema.");
        }

        string? activeKey = null;
        using var access = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            Settings state;
            lock (Gate)
            {
                var current = Trusted(chat.AgentId, plugin.Id);
                state = current.State;
                if (state.Grant != plugin.Grant || !state.Enabled || !state.Tools.Contains(tool.Name))
                    return Result("Plugin settings changed. Refresh the tools and request approval again.");
                activeKey = SettingsPath(chat.AgentId, plugin.Id);
                if (!Active.TryGetValue(activeKey, out var runs))
                    Active[activeKey] = runs = [];
                if (runs.Count >= 4)
                    return Result("The plugin already has four active calls for this agent.");
                runs.Add(access);
            }

            var config = JsonNode.Parse(state.Config)!.AsObject();
            var secretValues = new HashSet<string>(StringComparer.Ordinal);
            if (readSecret != null)
            {
                foreach (string key in plugin.Secrets)
                {
                    string? secret = await readSecret(chat.AgentId, plugin.Id, key, access.Token)
                        .AsTask().WaitAsync(access.Token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(secret))
                        continue;
                    config[key] = secret;
                    secretValues.Add(secret);
                }
            }

            var payload = JsonSerializer.SerializeToElement(config);
            if (Encoding.UTF8.GetByteCount(payload.GetRawText()) > 128 * 1024)
                return Result("The plugin configuration exceeds its launch limit.");
            var response = await PluginProcess.RunAsync(plugin, tool, chat, call.Id, args, payload, access.Token)
                .ConfigureAwait(false);
            // Reject the entire text when a secret occurs. Partial replacement can expose
            // an overlapping value or expand a pathological output many times over.
            string text = secretValues.Any(value => response.Text.Contains(value, StringComparison.Ordinal))
                ? "[redacted]" : response.Text;
            if (text.Length > 50_000)
            {
                int end = char.IsHighSurrogate(text[49_999]) ? 49_999 : 50_000;
                text = text[..end] + "\n[truncated]";
            }
            return Result(text, response.IsError);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or OperationCanceledException)
        {
            return Result("Plugin access changed or was revoked. Review the current package and settings.");
        }
        catch (TimeoutException)
        {
            return Result("The plugin timed out. The tool may have run. Verify its outcome before retrying.");
        }
        catch (Exception)
        {
            // Worker messages, exception strings and host secret callbacks can contain private values.
            return Result("The plugin could not complete its request. Check the package and verify the outcome before retrying.");
        }
        finally
        {
            lock (Gate)
            {
                if (activeKey != null && Active.TryGetValue(activeKey, out var runs))
                {
                    runs.Remove(access);
                    if (runs.Count == 0)
                        Active.Remove(activeKey);
                }
            }
        }
    }
}
