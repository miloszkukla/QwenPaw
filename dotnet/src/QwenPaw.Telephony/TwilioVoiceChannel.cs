using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using QwenPaw.Channels;

namespace QwenPaw.Telephony;

/// <summary>Incoming Twilio ConversationRelay calls behind a configured HTTPS reverse proxy.</summary>
public sealed class TwilioVoiceChannel : LoopbackChannel
{
    private readonly TelephonyAccess _access;
    private readonly TwilioWebhook _webhook;
    private readonly string _account;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TwilioTicket> _tokens = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TwilioCall> _calls = new(StringComparer.Ordinal);

    public TwilioVoiceChannel(TelephonyAccess access, Uri publicBaseUri, int port = 8080,
        string accountSidVariable = "TWILIO_ACCOUNT_SID", string authTokenVariable = "TWILIO_AUTH_TOKEN")
        : this(access, publicBaseUri, port, accountSidVariable, authTokenVariable, TimeProvider.System) { }

    internal TwilioVoiceChannel(TelephonyAccess access, Uri publicBaseUri, int port,
        string accountSidVariable, string authTokenVariable, TimeProvider clock) : base(port)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
        _account = TelephonySecrets.Get(accountSidVariable);
        _webhook = new TwilioWebhook(publicBaseUri, TelephonySecrets.Get(authTokenVariable));
        _clock = clock;
    }

    public override string Name => "voice";

    public static void ValidatePublicBaseUri(Uri publicBaseUri)
    {
        ArgumentNullException.ThrowIfNull(publicBaseUri);
        if (!publicBaseUri.IsAbsoluteUri || publicBaseUri.Scheme != Uri.UriSchemeHttps ||
            publicBaseUri.Host.Length == 0 || publicBaseUri.IsLoopback || publicBaseUri.UserInfo.Length != 0 ||
            publicBaseUri.Query.Length != 0 || publicBaseUri.Fragment.Length != 0)
            throw new ArgumentException("Expected a public HTTPS base URL.", nameof(publicBaseUri));
    }

    private protected override Task HandleAsync(HttpContext context, IChannelHandler handler, CancellationToken ct) =>
        ProcessAsync(context, handler, ct);

    internal async Task ProcessAsync(HttpContext context, IChannelHandler handler, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var request = context.Request;
        var response = context.Response;
        var path = request.Path.Value;
        if (path == "/voice/ws")
        {
            await UpgradeAsync(context, handler, ct);
            return;
        }
        if (path is not ("/voice/incoming" or "/voice/status-callback"))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!HttpMethods.IsPost(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var form = await _webhook.SignedFormAsync(request, ct);
        if (form == null || form.GetValueOrDefault("AccountSid") != _account)
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (form.GetValueOrDefault("CallSid") is not { Length: > 0 and <= 128 } sid ||
            sid.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (path == "/voice/status-callback")
        {
            response.StatusCode = Status(form, sid);
            return;
        }

        string from = form.GetValueOrDefault("From") ?? "";
        string to = form.GetValueOrDefault("To") ?? "";
        if (!_access.Accepts(from, to))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var token = RandomNumberGenerator.GetHexString(64, lowercase: true);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            PurgeExpired();
            if (_tokens.Count >= 100)
            {
                response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            _tokens.Add(token, new(_account, sid, from, to, _clock.GetTimestamp()));
        }
        response.ContentType = "application/xml; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        await response.WriteAsync(_webhook.Twiml(token), ct);
    }

    private void PurgeExpired()
    {
        foreach (var (token, ticket) in _tokens)
            if (_clock.GetElapsedTime(ticket.Issued) >= TimeSpan.FromMinutes(1))
                _tokens.Remove(token);
    }

    private int Status(IReadOnlyDictionary<string, string> form, string sid)
    {
        if (string.IsNullOrWhiteSpace(form.GetValueOrDefault("CallStatus")))
            return StatusCodes.Status400BadRequest;
        if (form["CallStatus"] is not ("completed" or "failed" or "no-answer" or "busy" or "canceled"))
            return StatusCodes.Status204NoContent;

        TwilioCall? call;
        lock (_gate)
        {
            _calls.TryGetValue(sid, out call);
            bool Mismatch(TwilioTicket ticket) =>
                form.TryGetValue("From", out var from) && from != ticket.From ||
                form.TryGetValue("To", out var to) && to != ticket.To;
            if (call != null && Mismatch(call.Ticket))
                return StatusCodes.Status403Forbidden;
            foreach (var (token, ticket) in _tokens)
                if (ticket.Sid == sid && !Mismatch(ticket))
                    _tokens.Remove(token);
        }
        call?.End();
        return StatusCodes.Status204NoContent;
    }

    private async Task UpgradeAsync(HttpContext context, IChannelHandler handler, CancellationToken ct)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) || !context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!_webhook.SignedUpgrade(request) || request.Query["token"] is not { Count: 1 } values ||
            values[0] is not { Length: 64 } token)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        TwilioCall call;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            PurgeExpired();
            if (!_tokens.Remove(token, out var ticket))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (_calls.Count >= 64 || _calls.ContainsKey(ticket.Sid))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            call = new TwilioCall(ticket, ct);
            _calls.Add(ticket.Sid, call);
        }

        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await call.RunAsync(socket, handler);
        }
        finally
        {
            lock (_gate)
            {
                if (_calls.GetValueOrDefault(call.Ticket.Sid) == call)
                    _calls.Remove(call.Ticket.Sid);
            }
            call.Dispose();
        }
    }

    public override Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text,
        CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > 4096)
            throw new ArgumentOutOfRangeException(nameof(text), "A voice reply cannot exceed 4096 characters.");
        if (target.ThreadId == null)
            throw new ArgumentException("Use the original voice turn target.", nameof(target));

        TwilioCall? call;
        lock (_gate)
            call = _calls.Values.FirstOrDefault(c => c.Target == target);
        if (call == null)
            throw new InvalidOperationException("Voice turn is no longer active.");
        return call.SendAsync(target, text, cancellationToken);
    }

    private protected override void Stopped()
    {
        TwilioCall[] calls;
        lock (_gate)
        {
            _tokens.Clear();
            calls = _calls.Values.ToArray();
            _calls.Clear();
        }
        foreach (var call in calls)
            call.End();
    }

    protected override void DisposeResources() => Stopped();
}

internal sealed record TwilioTicket(string Account, string Sid, string From, string To, long Issued);
