# Sequential tool batches

`QwenPaw.Batch.ToolBatch` implements the native version of
[`run_tool_batch`](../../../src/qwenpaw/agents/tools/run_tool_batch.py).
A batch executes in order. It may read an earlier result, update a variable
or jump to a label. Completed tool actions retain their side effects if a
later step fails or is cancelled.

## Host integration

Expose `ToolBatch.Definition` in the host's eligible tool catalog. When the
runtime receives a batch, call the following method inside the active turn.

```csharp
ChatMessage result = await ToolBatch.ExecuteAsync(call, dispatch, cancellationToken);
```

`dispatch` is the host's `QwenPaw.Core.ExecuteTool` callback. For each resolved
child call, the host must enforce the same enabled-tool list, policy checks,
budgets, workspace restrictions, approval of the exact arguments, cancellation
and bookkeeping it enforces on a direct tool request. A batch supplies no
authorization for its children. The callback must also enforce restrictions
on the initial `read_file` call when loading a saved plan.

If the runtime already holds its tool semaphore, pass the inner guarded
dispatcher to avoid reacquiring the same semaphore. Keep child execution
sequential. The engine assigns each child a fresh call ID. The callback
returns a completed `Role.Tool` message, with `IsError` on denial or failure.
Any supplied `ToolCallId` and `ToolName` must match that child. The final
summary belongs to the outer batch ID. Cancellation propagates to the
caller and interrupts pending waits.

## Input

Pass either an inline `actions` array or a workspace-relative `file_path`
ending in `.json`. A saved plan contains a plain array or an object with an
`actions` array. The engine has no direct filesystem access. The host's
`read_file` must return the entire valid JSON document in one response.
Both inline `actions` and the input object `args` may also be JSON strings.

Each action takes a static `tool_name`, an `arguments` object, an optional
`stop_on_error` override and an optional `wait` in seconds. The aliases
`tool` and `args` are accepted. Top-level `stop_on_error` defaults to true.
Duplicate labels, missing jump targets, invalid action structures and
missing input references fail before the first action.

This example reads the same approved workspace document twice and returns
the latest execution's text.

```json
{
  "args": { "source": "MEMORY.md", "repetitions": 2 },
  "maxstep": 12,
  "last_only": true,
  "actions": [
    { "tool_name": "set_var", "arguments": { "expr": "i=0" } },
    { "tool_name": "label", "arguments": { "name": "again" } },
    { "tool_name": "read_file", "arguments": { "file_path": "${args.source}" } },
    { "tool_name": "set_var", "arguments": { "expr": "i=i+1" } },
    { "tool_name": "goto", "arguments": { "label": "again", "condition": "i<${args.repetitions}" } },
    { "tool_name": "set_var", "arguments": { "expr": "answer=${steps.2.text}" } }
  ]
}
```

An exact reference preserves the JSON type. Within surrounding text, strings
are inserted directly and other values use JSON. Values are substituted once.
Dotted paths traverse objects and zero-based arrays. For example,
`${steps.2.items.0.name}` selects the first item's name from the latest
execution of action 2. `${vars.i}` reads a batch-local variable.

The three control operations run locally.

- `set_var` assigns a scalar, a referenced JSON value or a numeric expression.
  Use an identifier on the left of `=`. The right side supports decimal
  arithmetic, parentheses, unary signs and `+`, `-`, `*`, `/` and `%`.
  Use JSON double quotes around a literal identifier to distinguish it from
  a variable.
- `label` defines a named jump target.
- `goto` jumps unconditionally when `condition` is absent or empty. It accepts
  booleans, integers and one comparison using `==`, `!=`, `<`, `<=`, `>` or
  `>=`. References are operands. Text returned by a tool cannot supply
  additional operators or executable code.

## Results and limits

The result contains `ok`, `total`, `completed` and `results`. The total counts
planned actions. Completed counts successful executions, including controls
and repeated steps. With `last_only`, `last_step_result` replaces the results
array. The first failure still determines the final error. Plain text appears
under `text`, non-object JSON under `value`, and JSON objects expose their
fields directly. The runner owns `step`, `tool_name` and `ok`. Attachments
stay on the returned message. References can use their `files` metadata.

| Resource | Bound |
|---|---|
| Actions and executed steps | 50 actions, 500 executions including jumps. `maxstep` can lower the latter. |
| Waiting | 60 seconds per action and 5 minutes total |
| JSON input, resolved arguments or individual result | 256 KiB each |
| Aggregate arguments and normalized results | 8 MiB and 2 MiB respectively |
| Expressions | 2048 characters, 256 terms and 24 nesting levels |
| References | 1024 per action and 8192 evaluations per batch |
| Attachments | 16 and 8 MiB of base64 data in total |

Recursive calls are rejected. Budget exhaustion and mismatched or incomplete
host replies halt the batch even when ordinary errors are recoverable.
From the native `dotnet` directory, run `dotnet test tests/QwenPaw.Batch.Tests -c Release`
for offline expression, workflow, cancellation and disposable workspace tests.
