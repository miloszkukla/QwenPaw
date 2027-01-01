# Scroll reference data

[ScrollReferenceTests](../../ScrollReferenceTests.cs) replays synthetic examples against the C# implementation. The reference outputs come from [QwenPaw 2.3.2b1](https://github.com/agentscope-ai/QwenPaw/tree/f1489f0daef7396e40e1fb9b1ca8a9f9ce4266a8). They contain no user conversations, model output or account data.

Run this group from the `dotnet` directory with the .NET 11 SDK.

```sh
dotnet test tests/QwenPaw.Runtime.Tests -c Release --filter FullyQualifiedName~ScrollReferenceTests
```

The test assembly embeds four gzip files. Each expands to UTF-8 JSON. They are excluded from the desktop and command-line applications.

| File | Contents |
| --- | --- |
| `tokens.json.gz` | 4,746 strings mapped to token counts from the [bundled tokenizer](../../../../../src/qwenpaw/tokenizer/tokenizer.json). Includes special tokens, scripts outside the BMP, combining marks, whitespace and source code. |
| `batches.jsonl.gz` | 12,001 evictions spanning 47,652 synthetic assistant messages. Each record contains a checkpoint flag and a list of sequence numbers paired with optional milestone labels. Gaps represent interleaved writes. |
| `tiers.jsonl.gz` | 460 successive states from the [Python eviction index](../../../../../src/qwenpaw/agents/context/scroll/eviction_index.py). After each comparison the test reloads the C# index from its own JSON before appending more rows. |
| `views.jsonl.gz` | 1,440 sets of first and last labels with the expanded and folded versions. They exercise equal and nearly equal text, Unicode and length limits. The reference uses an en dash for the native range separator. |

## Check the data against upstream

This optional audit runs separately from the .NET tests. Use a trusted checkout. It checks the source digests and imports the original Python index directly. It does not initialize an agent, contact a provider or modify a profile. Python 3.11 or later can check the tier and display cases with the standard library.

```sh
python3 -I -B tests/QwenPaw.Runtime.Tests/Fixtures/Scroll/audit.py
```

To audit the token counts as well, use a Python environment containing `tokenizers==0.22.2` and add `--tokens`. When changing upstream versions, review any differences in behavior before updating the expected outputs.
