# Channel reply receipts

`ChannelBridge` records one attempt for each completed channel turn. The three local operations on `QwenPaw.Host.PawHost` use `QwenPaw.Storage.DeliveryReceipt` and take an explicit agent ID.

```csharp
var page = host.DeliveryReceipts(agentId, channel: "telegram", unresolvedOnly: true, limit: 50, offset: 0);
var receipt = host.GetDeliveryReceipt(agentId, receiptId);
var reviewed = host.ResolveDeliveryReceipt(agentId, receiptId, "Checked the conversation in the channel app.");
```

Only call the last method after a person checks the remote conversation and supplies a note. Review neither sends a message nor lifts the duplicate block. A subsequent review replaces the note and review time, preserving the original outcome.

Lists show the newest claims first. The exact channel filter is optional. The default page contains up to 100 items. Choose a limit from 1 through 1,000 and a nonnegative offset. A detail lookup returns null for a missing ID or an ID belonging to another agent. Resolution rejects unknown IDs and outcomes other than `Uncertain`.

| State | What the operator can infer |
| --- | --- |
| `Sending` | A process holds the send lease. Wait for it to finish. |
| `Confirmed` | The transport returned one or more acknowledgements with no missing values. This cannot establish that a recipient read the reply. |
| `Uncertain` | Delivery might have occurred, including partial delivery. Check the conversation manually. |
| `NoReply` | No visible reply remained after removing hidden context headlines. The bridge skipped sending the reply. |

`NeedsReview` selects uncertain attempts without a resolution. The reason codes are `cancelled`, `transport_error`, `missing_acknowledgement`, `local_only` and `interrupted`. A successful local write to the native XiaoYi, iMessage, Twilio Voice or SIP adapter gives no remote acknowledgement. The bridge records these attempts as `local_only`. The acknowledgement count only includes nonblank acknowledgements returned by a completed transport call. An uncertain reply never becomes the automatic heartbeat destination.

## Concurrency and recovery

The bridge coordinates duplicate events before model generation. It then commits the original `received:` marker and a private receipt in one SQLite transaction **before** calling the transport. This closes the race between listeners in separate processes. Old markers continue to suppress repeated events without inventing receipts for historical sends. Upgrade all listeners sharing a profile together because earlier binaries do not participate in the new lock protocol.

A send lease spans the transport call and the final database update. It belongs to the current OS user and database path and works across terminal sessions. After process exit, the next inspection of an abandoned claim records `Uncertain` with reason `interrupted`. Its finish time is the observation time. A live process can take arbitrarily long. There is no age-based retry or background resend.

The immutable reference fields are the local agent, channel, chat, run and opaque receipt IDs. Receipts omit the sender, recipient, reply handle, account, event ID, message bodies, acknowledgement values and transport exception details. The operator note accepts 1–8,192 trimmed UTF-16 code units. Use plain text without credentials or message contents. The input filter catches common secret formats but cannot detect every possible secret.

Receipts live in the private SQLite profile under `delivery:channel:v1:` and the current agent generation. A portable profile export omits them. Treat a raw database snapshot as private because it includes receipts and notes. A restored copy in a different directory checks its own leases. Deleting a conversation leaves the receipt available for review. Removing its agent clears the receipt and rotates the generation. The original opaque duplicate marker survives both operations, so replaying a historical event cannot send a second reply.
