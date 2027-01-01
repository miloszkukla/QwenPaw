using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.CloudAgents;

public sealed partial class CloudAgentClient
{
    private sealed record Plan(ChatSpec Chat, CloudAgent Agent, CloudApproval Approval);
    private sealed record Context(string Chat, string Storage, string Session, string Credential);
    private readonly Dictionary<(string Alias, string Id), Context> _contexts = [];

    public Task<CloudResult> InvokeAsync(ChatSpec chat, CloudRequest request,
        Func<CloudApproval, CancellationToken, Task<bool>> approve, Action<CloudProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(approve);
        return InvokeCoreAsync(Prepare(chat, request), approve, progress, cancellationToken);
    }

    private Plan Prepare(ChatSpec chat, CloudRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Local(chat))
            throw new CloudAgentException("Cloud agents require the selected agent's active local chat.");
        var agent = Resolve(request.AgentAlias);
        if (string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > 32768 ||
            request.Message.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t') ||
                c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
            throw new CloudAgentException("Choose a bounded plain text message.");
        // A replacement character introduced by JSON encoding would change the approved request.
        for (int i = 0; i < request.Message.Length; i++)
        {
            if (!char.IsSurrogate(request.Message[i])) continue;
            if (!char.IsSurrogatePair(request.Message, i))
                throw new CloudAgentException("Choose a well-formed Unicode message.");
            i++;
        }
        string? context = string.IsNullOrEmpty(request.ContextId) ? null : request.ContextId;
        if (context != null)
            CheckContext(chat, agent.Alias, context, null);
        return new(chat, agent, new(_agentId, chat.Id, agent.Alias, agent.RpcUrl, agent.Auth, request.Message, context,
            agent.Streaming));
    }

    private void CheckContext(ChatSpec chat, string alias, string id, string? credential)
    {
        lock (_gate)
        {
            if (!_contexts.TryGetValue((alias, id), out var prior) || prior.Chat != chat.Id ||
                prior.Storage != chat.StorageId || prior.Session != chat.SessionId ||
                credential != null && prior.Credential != credential)
                throw CloudAgentException.Context();
        }
    }

    private void Remember(Plan plan, string id, string credential, CancellationToken token)
    {
        if (id == "") return;
        var scope = new Context(plan.Chat.Id, plan.Chat.StorageId, plan.Chat.SessionId, credential);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            var key = (plan.Agent.Alias, id);
            if (_contexts.TryGetValue(key, out var current) && current != scope)
                throw CloudAgentException.Context();
            if (_contexts.Count >= 512 && current == null)
                _contexts.Remove(_contexts.Keys.First());
            _contexts[key] = scope;
        }
    }

    private async Task<CloudResult> InvokeCoreAsync(Plan plan,
        Func<CloudApproval, CancellationToken, Task<bool>>? approve, Action<CloudProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new CloudAgentException("Another cloud agent call is in progress.");
        try
        {
            if (approve != null && !await BoundedAsync(300, ct => approve(plan.Approval, ct).WaitAsync(ct), token)
                .ConfigureAwait(false))
                throw new CloudAgentException("The owner declined this cloud agent call.");
            return await BoundedAsync(plan.Agent.TimeoutSeconds, ct => SendAsync(plan, progress, ct), token)
                .ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    private async Task<CloudResult> SendAsync(Plan plan, Action<CloudProgress>? progress, CancellationToken token)
    {
        var agent = plan.Agent;
        var input = plan.Approval;
        await CardAsync(agent, false, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var secret = Credential(agent);
        string identity = Fingerprint(secret);
        if (input.ContextId != null)
            CheckContext(plan.Chat, agent.Alias, input.ContextId, identity);
        if (secret != null && (input.Message.Contains(secret, StringComparison.Ordinal) ||
            input.ContextId?.Contains(secret, StringComparison.Ordinal) == true))
            throw CloudAgentException.Secret();

        var message = new Dictionary<string, object>
        {
            ["messageId"] = Guid.NewGuid().ToString("D"),
            ["role"] = "ROLE_USER",
            ["parts"] = new[] { new { text = input.Message } }
        };
        if (input.ContextId != null)
            message.Add("contextId", input.ContextId);
        using var request = CloudWire.Request(HttpMethod.Post, input.RpcUrl);
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = input.Streaming ? "SendStreamingMessage" : "SendMessage",
            @params = new { message }
        }), Encoding.UTF8, "application/json");
        if (input.Streaming)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (secret != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);

        using var response = await CloudWire.SendAsync(_messages, request, token).ConfigureAwait(false);
        var tracker = new CloudResponse(input.ContextId, secret, progress);
        var body = response.Content;
        bool stream = string.Equals(body.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
        if (stream && input.Streaming)
            await EventStream.ReadAsync(body, tracker, token).ConfigureAwait(false);
        else
            tracker.Accept(await CloudWire.ReadJsonAsync(body, CloudWire.ReplyBytes, token).ConfigureAwait(false));
        token.ThrowIfCancellationRequested();
        var result = tracker.Finish(stream);
        Remember(plan, result.ContextId, identity, token);
        return result;
    }

    private string? Credential(CloudAgent agent)
    {
        if (agent.Auth == CloudAuth.None)
            return null;
        string? value = _credential(agent.KeyVariable!);
        if (string.IsNullOrEmpty(value) || value.Length > 8192 ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or '_' or '~' or '+' or '/' or '=')))
            throw CloudAgentException.Secret();
        return value;
    }

    private static string Fingerprint(string? secret)
    {
        if (secret == null) return "";
        byte[] bytes = Encoding.UTF8.GetBytes(secret);
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}