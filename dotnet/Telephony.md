# Native telephony and connector channels

Reference `QwenPaw.Telephony` and import `QwenPaw.Telephony` and `QwenPaw.Channels`. These adapters implement `ITextChannel`. Create one instance per account and use it for both `RunAsync` and replies. Preserve the complete `IncomingMessage.Target`, including its opaque `ThreadId`. Scope sessions and received-event keys by workspace, agent, channel, account, session and sender.

| Host key | Construction | Exact sender | Exact conversation | Environment |
| --- | --- | --- | --- | --- |
| `azure_bot` | `new AzureBotChannel(access, port: 3978, requireMention: true, tenantId: tenantId)` | `from.aadObjectId` or `from.id` | `<channelId>:<conversation.id>` | `AZURE_BOT_APP_ID`, `AZURE_BOT_APP_PASSWORD` |
| `imessage` | `new IMessageChannel(access, databasePath, executablePath)` | Direct iMessage handle | `imessage:<sender>` | Explicit trusted absolute paths and local macOS permissions |
| `voice` | `new TwilioVoiceChannel(access, publicBaseUri, port: 8080)` | Signed `From` | Signed `To` | `TWILIO_ACCOUNT_SID`, `TWILIO_AUTH_TOKEN` |
| `sip` | `new SipChannel(access, port: 5061, speech: speech)` | SIP From URI | SIP To URI | `SIP_BRIDGE_TOKEN` |

`new TelephonyAccess(allowedSenders, allowedConversations)` takes two sequences of full case-sensitive IDs. Both must match. Empty lists deny access. The SIP and Twilio conversation grants identify the called line, while the call ID identifies the session. Set `speech` to an `ISipSpeech` implementation for calls or omit it for SIP MESSAGE only. Keep credential variable names, paths, gateway settings and account labels under trusted host control.

All listeners bind IPv4 loopback only. Public cloud webhooks require an independently configured, trusted ingress proxy. This library never creates a tunnel, deploys a service, changes account webhooks or dials a number. Avoid logging webhook bodies, URL queries, credentials, transcripts or reply handles.

## Desktop and CLI

Choose **Connections → Channels** and select a channel. Save exact sender and conversation allowlists. Start the listener only when replies should go to that account. The selected model receives the transcript and can spend model credits. Incoming calls cannot access workspace files or tools. The desktop asks for confirmation before starting. The CLI starts only with `channels listen <name>`.

```sh
qwenpaw channels configure azure_bot sender-id msteams:conversation-id --tenant example.org
qwenpaw channels configure imessage +12025550120 imessage:+12025550120 --messages-db /absolute/path/chat.db --imsg /absolute/path/imsg
qwenpaw channels configure voice +12025550120 +12025550121 --server https://example.org/calls
qwenpaw channels configure sip sip:sender@example.org sip:line@example.org
qwenpaw channels show sip
```

Use `--port` to change the loopback port and `--account-label` to separate accounts on the same service. Select a non-secret label. SIP and iMessage settings contain local paths and are excluded from transfers. Voice, SIP and Azure Bot reply handles are never used as heartbeat destinations.

SIP accepts text by default. To accept audio, configure local Whisper first with **Models → Voice** or `voice local`. Add either `--espeak-ng /absolute/path/espeak-ng` or `--flite /absolute/path/ffmpeg` to `channels configure sip`. An optional `--speech-voice` selects a supported voice. The [local speech adapter](src/QwenPaw.Speech/README.md) processes recognition and synthesis offline. The selected chat model can still be remote. A slow call need not hold up the next caller. The host admits four simultaneous voice turns and serializes turns within each call.

## Embedding the adapters

The host registers all four keys in `ChannelConfig.Platforms`. For a custom host, construct the adapters only after explicit enablement, particularly iMessage.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using QwenPaw.Channels;
using QwenPaw.Telephony;

public sealed class TelephonyHandler(
    ITextChannel channel,
    Func<IncomingMessage, CancellationToken, Task<string>> answer) : IChannelHandler
{
    public async Task HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        if (message.Channel != channel.Name) throw new InvalidOperationException();
        var reply = await answer(message, ct);
        await channel.SendAsync(message.Target, reply, ct);
    }

    public static async Task ListenAsync(string key, TelephonyAccess access, string? tenantId,
        string databasePath, string executablePath, Uri publicBaseUri, ISipSpeech? speech,
        Func<IncomingMessage, CancellationToken, Task<string>> answer, CancellationToken ct)
    {
        using ITextChannel channel = key switch
        {
            "azure_bot" => new AzureBotChannel(access, requireMention: true, tenantId: tenantId),
            "imessage" => new IMessageChannel(access, databasePath, executablePath),
            "voice" => new TwilioVoiceChannel(access, publicBaseUri),
            "sip" => new SipChannel(access, speech: speech),
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
        await channel.RunAsync(new TelephonyHandler(channel, answer), ct);
    }
}
```

For slow Connector responses, have the callback accept work into a bounded host queue and return promptly. Preserve the active adapter for delivery. Respect callback cancellation, handle calls concurrently, and deduplicate received events within their account and session. Treat an interrupted or failed write as potentially delivered. Keep voice and Connector targets out of saved proactive destinations. A reply is separate from hangup. Stop by canceling the receive token and awaiting `RunAsync` before disposal. Port zero requests an ephemeral local port. Read `LoopbackChannel.Address` or `SipChannel.LocalEndpoint` while the listener is running.

## Azure Bot Connector

Forward POST `/api/messages` unchanged, preserving the bearer header. A missing tenant selects the multi-tenant Bot Framework authority. The adapter verifies the Connector's RS256 signature using Microsoft OpenID keys, the allowed issuers, application audience, validity interval, signed service URL and any channel endorsements. OAuth client credentials are cached per adapter. Redirects are disabled. App-specific credential variable names can be supplied as `appIdVariable` and `appPasswordVariable`.

Use the full channel and conversation IDs, for example `msteams:conversation-42`. Group mentions are optional and checked against structured entities. Sessions use `azure_bot:<channelId>:<conversation.id>`. The last 4,096 authenticated message routes retain the service URL and bot recipient in memory. A failed callback invalidates its route. Replies post text to the authenticated conversation and return the activity ID if supplied. Invoke activities receive a native status acknowledgement. Attachments, durable proactive references, legacy imports, Emulator and skill authentication are outside this adapter.

## iMessage

Use macOS with an already installed `imsg` and explicit access to the selected Messages database. Pass normalized absolute paths to the database and real binary. Resolve installation symlinks before configuration. Files must be regular, single-link files in trusted directories with no symlink components. The executable must be executable, at most 128 MiB, and neither group nor world writable. Path verification and process startup are separate OS operations, so protect both paths against replacement.

At startup the read-only SQLite watcher records the maximum message row ID. It polls once a second by default and ignores old rows, self messages, groups, ambiguous chat membership, unsupported services and empty text. Set `pollInterval` or a nonempty `botPrefix` to change polling or filter bot-prefixed text. The adapter requires the modern direct-chat schema, including the native chat and message service fields, chat style and handle joins. It reads the plain text field only. If the callback fails, the same instance retains that pending row for an explicit restart. A new instance starts at the current high-water mark.

Allowlist a full international number beginning with `+` or a simple email address. Local numbers are rejected because [imsg normalizes them by region](https://github.com/openclaw/imsg/blob/main/docs/send.md). The adapter runs `imsg send --service imessage` with separate arguments, a clean environment, bounded output and a 30-second deadline. Text is limited to 64 KiB of UTF-8. A successful process exit returns a local receipt. Delivery to a device remains unknown. No attachment, group, install or permission-management workflow is included.

## Twilio ConversationRelay

Use a publicly reachable HTTPS base URI without credentials, query or fragment. An optional external path prefix is allowed. At the trusted proxy, strip that prefix, preserve the raw query and signature, and forward WebSocket upgrades. Configure Twilio to use POST `/voice/incoming` and POST `/voice/status-callback`. The generated TwiML points at WSS `/voice/ws` under the same public prefix. Caller-supplied forwarding headers never determine the signed URL. Use `accountSidVariable` and `authTokenVariable` for alternative environment names.

The adapter checks signed requests against the configured account and accepts calls only when the signed numbers match both lists. A signed WebSocket upgrade must consume a one-use 60-second ticket. Setup must arrive within 10 seconds, match the call SID and agree with any supplied account and number fields. There are at most 100 pending tickets and 64 active calls. The session is `voice:<CallSid>`. Each final prompt creates a new single-use reply target. A later prompt, interrupt or disconnect cancels the previous turn. Completed calls can also be closed by a signed status callback.

`SendAsync` writes one final text token, up to 4,096 UTF-16 code units. The receipt confirms a local write. The relay uses the default English greeting, Google voice and Deepgram transcription settings. This adapter does not stream model deltas, provision phone numbers or originate calls.

## SIP gateway profile

Point a trusted local PBX or gateway at TCP `127.0.0.1:5061`. The adapter understands a deliberately limited [SIP signaling profile](https://www.rfc-editor.org/rfc/rfc3261) and [SIP MESSAGE](https://www.rfc-editor.org/rfc/rfc3428). Configure the gateway to authenticate its callers, validate their identities and add `Authorization: Bearer <bridge-token>` to **every request**, including ACK and BYE. Set `SIP_BRIDGE_TOKEN` to a random secret of 32–512 visible ASCII characters. Override only its variable name with `tokenVariable`. This credential authenticates the gateway. The gateway vouches for each From URI. Use trusted local hosts only. Neither cleartext loopback signaling nor RTP provides encryption.

- Use a single TCP Via with a branch, full header names, CRLF framing, a numeric Content-Length, and angle-bracketed From and To SIP URIs. The From header requires a tag. Initial requests use the exact To URI as the request URI. Example grants are `sip:alice@example.org` and `sip:paw@example.org`. The parser rejects folded, compact and duplicate headers. Header and body limits are 16 KiB and 64 KiB respectively.
- Send UTF-8 MESSAGE bodies as `text/plain` or `text/plain; charset=utf-8`. A 202 response acknowledges queue admission. A host reply creates a fresh MESSAGE on that same authenticated connection and awaits the matching final 2xx response. The gateway must support reverse requests on its connection. It must not forward the bridge credential. Text session keys use `sip:message:<line>` with the actual sender scoped separately.
- INVITE requires a configured `ISipSpeech` and an SDP offer with one bidirectional audio stream, `c=IN IP4 127.0.0.1`, a UDP port from 1024 through 65535, and `RTP/AVP` payload 0 ([G.711 PCMU](https://www.rfc-editor.org/rfc/rfc3551)) at 8 kHz. Use 20 ms frames, a basic RTP header and 160 samples. Send media from the negotiated local port. The adapter pins the source address, port and first accepted SSRC, discards late packets and advertises its ephemeral local UDP port in the answer. There is no jitter correction, RTCP, SRTP, transcoder service, alternate codec or NAT traversal.
- The adapter answers immediately, waits up to 32 seconds for the matching ACK and closes a confirmed call on a matching BYE or disconnection. A late CANCEL cannot terminate a confirmed call. At most 16 TCP peers and four simultaneous calls per peer are supported. Text queues hold 32 items. Duplicate transaction history and message reply targets are bounded to 128 per connection. Call sessions use `sip:<Call-ID>`.
- `ISipSpeech.RecognizeAsync` receives the `SipCall`, an async stream of 160-sample signed 16-bit mono PCM frames and a cancellation token. Keep the recognizer running for the call. Yield final transcripts up to 65,536 characters or an empty string on speech start to interrupt playback. Audio buffering drops the oldest frame beyond 150 frames. A new utterance revokes the previous reply target. The host owns agent cancellation.
- `ISipSpeech.SynthesizeAsync` yields 1–8,000 signed 16-bit samples per block at 8 kHz without file headers. Playback is paced in 20 ms frames, pads the final frame with silence and has a two-minute deadline. Speech callbacks must honor cancellation. Receipts cover local audio writes only. Audio stays out of the text callback.

The host supplies recognition and synthesis. This limited gateway does not implement SIP registration, digest authentication, DTMF, outbound dialing, LiveKit room setup or call transfer.

## Verification

Run the executable xUnit project directly from the checkout with `dotnet run --project dotnet/tests/QwenPaw.Telephony.Tests -c Release`. Tests use generated credentials and RSA keys, simulated HTTP and WebSocket responses, in-memory Kestrel connections, disposable SQLite fixtures, a controlled fake executable, paired SIP streams and synthetic PCM. Two additional tests bind only ephemeral loopback sockets and report a skip when the runner denies that capability. No live vendor credentials or personal databases are needed.
