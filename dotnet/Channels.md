# Native channel host mappings

These four adapters use the existing `ITextChannel`, `ChannelAccess`, `IChannelHandler` and `ChannelTarget` from [Integrations.md](Integrations.md). Create one adapter per account, run a single receiver, and use that same instance for replies. Forward the complete incoming `Target` to `SendAsync`. Keep the account, workspace and agent in the host's session and deduplication keys. An empty allowlist denies everything.

| Host key | Adapter | Environment variables | Exact sender | Exact conversation |
| --- | --- | --- | --- | --- |
| `mqtt` | `MqttChannel` | `MQTT_USERNAME` and `MQTT_PASSWORD` for authenticated brokers | Second component of the incoming topic | Usually the same topic component |
| `wechat` | `WeChatChannel` | `WECHAT_BOT_TOKEN` | Full native `from_user_id` | `wechat:<sender>` or `wechat:group:<group_id>` |
| `yuanbao` | `YuanbaoChannel` | `YUANBAO_APP_ID` and `YUANBAO_APP_SECRET` | Full raw `from_account` | `dm:<account>` or `group:<group_code>` |
| `xiaoyi` | `XiaoYiChannel` | `XIAOYI_AK`, `XIAOYI_SK` and `XIAOYI_AGENT_ID` | Native `sessionId` | Same native `sessionId` |

```csharp
using System;
using QwenPaw.Channels;

public static class NativeChannelFactory
{
    public static ITextChannel Open(string key, ChannelAccess access, bool requireMention = false,
        Uri? broker = null, string? subscribeTopic = null, string? publishTopic = null) => key switch
    {
        "mqtt" => new MqttChannel(access,
            broker ?? throw new ArgumentNullException(nameof(broker)),
            subscribeTopic ?? throw new ArgumentNullException(nameof(subscribeTopic)),
            publishTopic ?? throw new ArgumentNullException(nameof(publishTopic)),
            usernameVariable: "MQTT_USERNAME", passwordVariable: "MQTT_PASSWORD"),
        "wechat" => new WeChatChannel(access),
        "yuanbao" => new YuanbaoChannel(access, requireMention),
        "xiaoyi" => new XiaoYiChannel(access),
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };
}
```

Only MQTT requires the broker URI and topic templates. Map those to dedicated non-secret host settings. Omit both credential variable arguments for anonymous MQTT. For multiple accounts, pass distinct environment variable **names** and assign each adapter a stable non-secret account label. Never use credential values, rotating tokens or opaque reply handles as account labels.

## Desktop and CLI

Choose **Connections → Channels** or configure an adapter from the terminal. The sender and conversation arguments are comma-separated lists of exact IDs. Configuration alone never opens a connection. Starting a listener enables automatic replies.

```sh
qwenpaw channels configure mqtt unit-17 unit-17 --server mqtts://broker.example.org \
  --subscribe 'devices/+/in' --publish 'devices/{client_id}/out' --mqtt-auth --account-label lab
qwenpaw channels show mqtt
qwenpaw channels listen mqtt
```

Use `--mqtt-auth` only for authenticated brokers. Change `--account-label` when switching accounts so a new account starts with a separate conversation history. The host scopes MQTT sessions to the server and topic settings too. Broker URLs cannot include credentials. `mqtt://` requires a loopback IP address.

The host uses the official iLink, Yuanbao and XiaoYi endpoints. Yuanbao supports mention filtering. The iLink adapter skips automatic replies without a fresh reply context. WeChat and XiaoYi reply handles stay tied to individual messages. A suppressed or duplicate XiaoYi task is finished without sending text.

## MQTT

Use a broker such as `mqtts://broker.example.org`, a subscription such as `devices/+/in` and a reply topic such as `devices/{client_id}/out`. A message on `devices/unit-17/in` needs `unit-17` in both lists. The adapter uses `mqtt:unit-17` as the session ID. The broker must enforce who can publish to each topic because MQTT 3.1.1 does not identify the publisher in a delivered message. Protect the host's reply topic on the broker too.

- TLS uses system certificate trust and defaults to port 8883. Plain `mqtt://` requires a loopback IP and defaults to port 1883. Credentials, paths, query strings and fragments are forbidden in the broker URI. The adapter supports TCP, with a 1 MiB packet limit. WebSockets and custom client certificates are outside its scope.
- Receive UTF-8 text or a JSON object such as `{"text":"status"}`. JSON scalars are ignored. Outgoing text goes to a single topic with exactly one complete `{client_id}` level. The adapter rejects wildcards and destinations matching its own subscription.
- Leave `allowRedirect: false` unless the broker policy permits redirected answers. A different `redirect_client_id` then requires explicit opt-in and both IDs in **both** lists. The sender and session retain the original topic ID. Only the reply conversation changes.
- Defaults are `qos: 2` and `cleanSession: true`. QoS 0 returns a local send ID. QoS 1 and 2 wait for broker confirmation, with a three-second deadline. IDs can repeat. The receiver acknowledges accepted QoS 1 and 2 messages after the handler returns. A non-clean session can resume only on the same adapter instance. The host must restart `RunAsync` after disconnects.

## WeChat Personal iLink

Supply an existing bot token. The adapter long-polls the official iLink endpoint and admits text, supplied voice transcripts and quoted text. The conversation key is also the session ID. Group replies use the original sender and context token through an opaque `ThreadId`. A message with a stable ID but no context token is receive-only. The adapter cannot start a conversation or perform QR login.

The poll cursor, duplicate history and reply targets live in memory. Up to 2,000 events are retained. The same text from the same sender in the same conversation is suppressed for 30 seconds. A failed callback leaves the poll cursor unchanged and revokes that reply handle. A stale context or token can invalidate handles sooner. On status-only success, `SendAsync` returns the generated client ID. Recreate the adapter after replacing an expired environment token.

## Yuanbao

Launch one receiver per app. It signs an HTTPS token request, binds a binary WebSocket and exchanges heartbeat frames. Use full account IDs, including any prefix, and full group codes. Sessions are `yuanbao:dm:<account>` and `yuanbao:group:<group_code>`. With `requireMention: true`, group messages must contain a structured mention of the authenticated bot. Nicknames and shortened account suffixes never identify a sender.

The adapter acknowledges native push receipt immediately. A frame can be acknowledged even if a callback later fails or the message is denied. Successful admission suppresses repeated event IDs for up to 5,000 events. The last 4,096 reply routes on this connection use opaque handles. While connected, the host may also send to an explicitly allowlisted `new ChannelTarget("dm:full-account")` or `new ChannelTarget("group:full-code")`. Each text chunk requires a matching successful business response. The returned IDs identify the accepted requests. A disconnect or timeout can leave delivery uncertain. Restart `RunAsync` with backoff to obtain a fresh token. No media transfer or persistent session map is included.

## Huawei XiaoYi

The official gateway is `wss://hag.cloud.huawei.com/openclaw/v1/ws/link`. Leave `endpoint` unset for that gateway. Any override must be a trusted host setting because the signed handshake goes to that WSS server. TLS validation stays enabled and redirects are disabled. The protocol exposes a session identity, with no independent author identity. Allowlist the same native session ID twice and scope the host session by `xiaoyi:<sessionId>`.

Pass the original target to `SendAsync` exactly once with the complete answer. The adapter writes text artifacts, a terminal task status and a final empty artifact. The returned artifact ID confirms a local write only. To finish without text, call `FinishAsync(target, XiaoYiOutcome.Failed, ct)`, `Completed` or `Canceled` instead. A target expires on completion, clear or disconnect. A gateway cancel acknowledgement does not stop host work. The host owns cancellation of any agent run. Reconnects use backoff and deduplication is in memory. There is no proactive send or media support.

## Operational limits

Keep environment variable selection and endpoints under trusted host control. Avoid logging authentication headers, protocol frames or native reply contexts. Never replay a send automatically after an ambiguous failure. A handler can await its reply and should honor cancellation. Tests exercise simulated HTTP, WebSocket and broker streams without accounts, live messages or external network access. Production gateway compatibility and TLS handshakes remain unverified.
