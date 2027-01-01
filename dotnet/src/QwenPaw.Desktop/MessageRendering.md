# Code, diagrams and formulas in chat

Use **Preview** to switch between a drawing and the source of a completed code block. You can also tab to this button and press Space. With the source visible, select a passage and press Alt+Shift+Q to quote it in a follow-up. Switching back to a drawing clears that selection.

**Copy code** and **Save code** use the same source in either view. They omit the outer Markdown fences. Saving opens the file picker with a suggested name such as `block.mmd` or `block.tex`. An unknown language gets `block.md`. Review a saved script before running it.

![A native chat reply showing a Scroll flowchart and a fraction with subscripts](../../images/previews.png)

## Try a small diagram

Ask the agent to put this in a `mermaid` code block.

~~~text
flowchart LR
A[Live turns] -->|archive| B[Scroll index] -->|expand| C[Original rows]
~~~

Use `graph` or `flowchart` with `LR` for left to right, or `TD` and `TB` for top to bottom. Use simple identifiers, rectangular labels and `-->` arrows. Small branching graphs work when their edges join neighboring layers without crossings or obscured labels. Give each node a distinct name.

For a sequence diagram, declare participants first or introduce them in the messages. Use `->>` for a solid arrow and `-->>` for a dashed arrow.

~~~text
sequenceDiagram
participant U as User
participant A as Agent
participant H as History
U->>A: Find a receipt
A->>H: Expand range
H-->>A: Saved receipt
A-->>U: Receipt code
~~~

![A dark theme chat reply showing a sequence diagram with three participants](../../images/sequence.png)

## Try a formula

Use a `math`, `tex` or `latex` block containing a single expression. For example, the mean in the first screenshot uses the following expression.

~~~text
m=\frac{x_1 + x_2}{2}
~~~

The renderer supports basic arithmetic, decimals, parentheses, common Greek letters and symbols, subscripts, superscripts, fractions and square roots. Use braces to group a script such as `x_{12}`. Leave out dollar signs and document commands.

## When the chat shows source

QwenPaw draws these previews locally with Avalonia. It never evaluates the expression, invokes a TeX executable or loads a web page to draw a diagram. The [diagram parser](DiagramSyntax.cs) and [formula parser](FormulaSyntax.cs) accept a subset of each language. An unsupported statement, missing glyph, ambiguous layout or oversized drawing leaves the whole block as source.

- The desktop tries the first four diagram or formula blocks per message. It checks each drawing against a maximum of 2,048 by 1,220 device-independent pixels.
- Mermaid input fits in 4,096 UTF-16 code units with up to 16 arrows, 12 flowchart nodes or six sequence participants.
- A formula fits in 512 UTF-16 code units with up to 128 syntax nodes and eight levels of nesting.
- Code coloring uses at most 16,384 UTF-16 code units and 600 colored spans per block, with 900 spans shared across a message. The [local highlighter](CodeSyntax.cs) recognizes C#, JavaScript, TypeScript, Python, JSON, SQL, shell, diff, HTML and XML.
- While a reply is arriving, the chat can display plain text. Very large or deeply nested Markdown may also stay in plain text. The saved conversation and [Scroll](../QwenPaw.Scroll/README.md) keep the original message regardless of the display mode.
