using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>Correlates OneBot v11 API calls to replies on a single socket. Never replays a send.</summary>
internal sealed class OneBotConnection(WebSocket socket, TimeSpan timeout, CancellationToken disconnected)
{
    private sealed record Pending(string Echo, TaskCompletionSource<JsonElement> Response);

    private readonly SemaphoreSlim _send = new(1, 1);
    private Pending? _pending;

    internal void Complete(JsonElement frame)
    {
        var request = Volatile.Read(ref _pending);
        if (request != null && frame.Text("echo") == request.Echo)
            request.Response.TrySetResult(frame);
    }

    internal async Task<IReadOnlyList<string>> SendAsync(
        bool group, long id, string text, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disconnected);
        await _send.WaitAsync(lifetime.Token);
        try
        {
            var receipts = new List<string>();
            foreach (var part in ChannelTransport.Chunks(text, 3000))
            {
                var message = new[] { new { type = "text", data = new { text = part } } };
                object parameters = group ? new { group_id = id, message } : new { user_id = id, message };
                var response = await CallAsync(group ? "send_group_msg" : "send_private_msg", parameters, lifetime.Token);
                var data = response.Field("data");
                var receipt = data.Number("message_id")?.ToString(CultureInfo.InvariantCulture) ?? data.Text("message_id");
                if (string.IsNullOrWhiteSpace(receipt))
                    throw new InvalidDataException("OneBot did not return a delivery receipt.");
                receipts.Add(receipt);
            }
            return receipts;
        }
        catch (OperationCanceledException) when (disconnected.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new IOException("OneBot disconnected. Delivery status is unknown.");
        }
        finally
        {
            _send.Release();
        }
    }

    private async Task<JsonElement> CallAsync(string action, object parameters, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var pending = new Pending(Guid.NewGuid().ToString("N"), new(TaskCreationOptions.RunContinuationsAsynchronously));
        Volatile.Write(ref _pending, pending);
        try
        {
            var frame = new { action, @params = parameters, echo = pending.Echo };
            await ChannelTransport.SendAsync(socket, frame, deadline.Token);
            var reply = await pending.Response.Task.WaitAsync(deadline.Token);
            if (reply.Text("status") == "async")
                throw new IOException("OneBot deferred the request. Delivery status is unknown.");
            if (reply.Number("retcode") != 0 || reply.Text("status") != "ok")
                throw new IOException("OneBot rejected the request.");
            return reply;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("OneBot acknowledgement timed out. Delivery status is unknown.");
        }
        finally
        {
            Volatile.Write(ref _pending, null);
        }
    }
}
