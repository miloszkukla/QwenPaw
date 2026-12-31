using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Workspace;

namespace QwenPaw.Mailbox;

/// <summary>One configured personal account. Bind Tools to the interactive runtime for this agent only.</summary>
public sealed partial class MailboxService
{
    private readonly MailboxOptions _options;
    private readonly MailProvider _provider;
    private readonly MailTransport _transport;
    private readonly WorkspaceService? _workspace;
    private readonly string _stateDirectory;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public IReadOnlyList<ToolBinding> Tools { get; }
    public MailAccessControl Access { get; }

    public MailboxService(MailboxOptions options, WorkspaceService? workspace = null)
        : this(options, workspace, Environment.GetEnvironmentVariable, null) { }

    internal MailboxService(MailboxOptions options, WorkspaceService? workspace, Func<string, string?> environment,
        Func<bool, CancellationToken, Task<Stream>>? fixture)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _provider = MailProvider.ForAddress(options.Address);
        _stateDirectory = MailProvider.StatePath(options);
        if (workspace != null)
        {
            string relative = Path.GetRelativePath(workspace.Root, _stateDirectory);
            if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ArgumentException("Store private mailbox state outside the agent workspace.");
        }
        _workspace = workspace;
        _transport = new(options, _provider, environment, fixture);
        Access = new(_stateDirectory);
        Tools = MailboxTools.Operations.Select(operation => new ToolBinding(operation.Definition(),
            (call, token) => ExecuteAsync(operation, call, token))).ToArray();
    }

    private async Task<ChatMessage> ExecuteAsync(Operation operation, ToolCall call, CancellationToken token)
    {
        ChatMessage Result(string text, bool error = true) =>
            new(Role.Tool, text, ToolCallId: call.Id, ToolName: operation.Name, IsError: error);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        try
        {
            token.ThrowIfCancellationRequested();
            var args = new MailCall(operation, call);
            var result = await DispatchAsync(args, timeout.Token).ConfigureAwait(false);
            string output = JsonSerializer.Serialize(result, Json);
            if (output.Length > 256 * 1024)
                return Result("The mailbox result is too large. Narrow the request or choose a smaller page.");
            return Result(output, false);
        }
        catch (MailboxException ex)
        {
            token.ThrowIfCancellationRequested();
            return Result(ex.Message);
        }
        catch (JsonException)
        {
            return Result("Invalid mailbox request or local data.");
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return Result(timeout.IsCancellationRequested
                ? "The mail operation timed out. Verify the current state before retrying."
                : "The mail operation failed. Check the account, folder and message identity before retrying.");
        }
    }

    private async Task<object> DispatchAsync(MailCall call, CancellationToken token)
    {
        switch (call.Name)
        {
            case "create_mailbox":
                return MailProvider.Registration(call["domain"].ToLowerInvariant(), call.Get("username"));
            case "check_auth":
                return await _transport.CheckAsync(token).ConfigureAwait(false);
            case "send_message":
                return await SendAsync(call, null, token).ConfigureAwait(false);
            case "list_threads" or "search_threads" or "get_thread" or "update_thread" or "delete_thread" or "get_mailbox_stats":
                return await ThreadsAsync(call, token).ConfigureAwait(false);
            case "get_attachment" when call.Get("save_path") != null && _workspace == null:
                throw new MailboxException("This host has no authorized attachment workspace.");
        }

        using var client = await _transport.OpenAsync(token).ConfigureAwait(false);
        if (call.Name == "list_folders")
        {
            var folders = await FoldersAsync(client, token).ConfigureAwait(false);
            return new { folders = folders.Select(f => new { name = f.FullName, flags = f.Attributes.ToString() }) };
        }
        if (call.Name == "create_folder")
        {
            var created = await EnsureFolderAsync(client, call["name"], token).ConfigureAwait(false);
            return new { folder = created.FullName, exists = true };
        }

        bool write = call.Name is "move_message" or "delete_message" or "mark_messages";
        var folder = await OpenFolderAsync(client, call.Folder, call.Validity, write, token).ConfigureAwait(false);
        if (write)
            return await ChangeAsync(client, folder, call, token).ConfigureAwait(false);
        if (call.Name is "list_messages" or "search_messages")
            return await ListAsync(folder, call, token).ConfigureAwait(false);

        using var message = await ReadMessageAsync(folder, call.Uid, token).ConfigureAwait(false);
        return call.Name switch
        {
            "get_message" => Detail(folder, call.Uid, message),
            "get_attachment" => await AttachmentAsync(call, message, token).ConfigureAwait(false),
            "reply_message" or "forward_message" => await SendAsync(call, message, token).ConfigureAwait(false),
            _ => throw new MailboxException("Unknown mailbox operation.")
        };
    }
}
