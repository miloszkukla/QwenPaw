# Upstream Scroll transcripts

These are synthetic SQLite databases created with the Python writers at QwenPaw commit `f1489f0daef7396e40e1fb9b1ca8a9f9ce4266a8` and AgentScope 2.0.10. They contain no account, personal conversation or model weights. [QpceOriginalTranscriptTests](../../QpceOriginalTranscriptTests.cs) extracts each database into a fresh test directory. Only the test assembly contains these resources.

The [upstream test doubles](../../../../../tests/unit/agents/context/test_scroll_manager.py) supplied the messages, deterministic summary and token estimates. The test driver set the display timezone to UTC. The [message converter](../../../../../src/qwenpaw/app/chats/utils.py) projected each message into one or more envelopes. [TranscriptStore](../../../../../src/qwenpaw/app/chats/transcript.py) and [HistoryStore](../../../../../src/qwenpaw/agents/context/scroll/history.py) shared one database. The original [Scroll manager](../../../../../src/qwenpaw/agents/context/scroll/manager.py) compressed prior turns, kept the active suffix and produced the saved index. The test driver closed the stores, checked that the WAL was empty and compressed the main file with `gzip -n`.

| Fixture | Runtime operation | Source rows | Public messages | Archived after import | Live |
| --- | --- | ---: | ---: | ---: | ---: |
| `tiers.db.gz` | `commit_turn` with runtime, after twelve evictions | 30 | 31 | 29 | 2 |
| `live.db.gz` | `write_runtime_state` with a tool exchange in the saved suffix | 10 | 12 | 7 | 5 |
| `parallel.db.gz` | `write_runtime_state` with archived and live parallel exchanges | 12 | 16 | 9 | 7 |

A single tool step has one original ID, one tool call ID and three separate public message IDs. A parallel step has one original ID, two tool call IDs and five public message IDs. The model sees each pair of calls in one invocation. Each result keeps its own sequence number, CRLF and Japanese text. The rolled-up tier covers the first nine evictions. The most recent three blocks retain their own entries.

Run the cases offline from `dotnet` with the .NET 11 SDK.

```sh
dotnet test tests/QwenPaw.Portability.Tests -c Release --filter FullyQualifiedName~Qpce
```
