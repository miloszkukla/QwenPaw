namespace QwenPaw.Desktop.Tests;

public sealed class DiagramSyntaxTests
{
    private static Diagram Read(string text) => Assert.IsType<Diagram>(DiagramSyntax.Parse(text));

    [Theory]
    [InlineData("flowchart TD")]
    [InlineData("graph TB")]
    [InlineData("flowchart \t TB")]
    [InlineData("graph TD")]
    public void DirectedChainsUseStableFirstAppearanceIndices(string header)
    {
        var diagram = Read($"  \r\n{header};\t A[Start] -->|Choose| B --> C[Finish];\r\n B[Review]\r\n ");
        Assert.Equal(DiagramKind.FlowDown, diagram.Kind);
        Assert.Equal([new DiagramNode("A", "Start"), new("B", "Review"), new("C", "Finish")], diagram.Nodes);
        Assert.Equal([new DiagramEdge(0, 1, "Choose"), new(1, 2, null)], diagram.Edges);
    }

    [Fact]
    public void FlowAllowsBranchingMergingAndConsistentDeclarations()
    {
        var diagram = Read("""
            graph LR
            A["A plan"]; B[準備]; C[🛰️ Launch]
            A[A plan] --> |"begin now"| B --> D
            A -->|other| C --> |done| D
            """);
        Assert.Equal(DiagramKind.FlowRight, diagram.Kind);
        Assert.Equal(["A plan", "準備", "🛰️ Launch", "D"], diagram.Nodes.Select(node => node.Label));
        Assert.Equal([new DiagramEdge(0, 1, "begin now"), new(1, 3, null), new(0, 2, "other"),
            new(2, 3, "done")], diagram.Edges);
    }

    [Fact]
    public void SequenceRequiresDeclarationsAndKeepsMessageOrder()
    {
        var diagram = Read("sequenceDiagram\r\nparticipant api as \"API gateway\"\r\n participant _client2 as Client app\r\n" +
            "_client2->>api: Request: data\r\napi -->> _client2 : \"回答 🌎\"\r\n_client2->>api: Again");
        Assert.Equal(DiagramKind.Sequence, diagram.Kind);
        Assert.Equal([new DiagramNode("api", "API gateway"), new("_client2", "Client app")], diagram.Nodes);
        Assert.Equal([new DiagramEdge(1, 0, "Request: data"), new(0, 1, "回答 🌎", true),
            new(1, 0, "Again")], diagram.Edges);
    }

    [Fact]
    public void SequenceAllowsRepeatedMessagesAndDefaultsLabelsToIds()
    {
        var diagram = Read(SequenceHeader + "A->>B: Ping\nA->>B: Ping\nB-->>A: Pong");
        Assert.Equal(["A", "B"], diagram.Nodes.Select(n => n.Label));
        Assert.Equal(new DiagramEdge(0, 1, "Ping"), diagram.Edges[0]);
        Assert.Equal(diagram.Edges[0], diagram.Edges[1]);
        Assert.True(diagram.Edges[2].Dashed);
    }

    private const string SequenceHeader = "sequenceDiagram\nparticipant A\nparticipant B\n";

    [Theory]
    [InlineData("")]
    [InlineData("  \n  ")]
    [InlineData("A --> B")]
    [InlineData("Graph TD\nA-->B")]
    [InlineData("graph BT\nA-->B")]
    [InlineData("flowchart RL\nA-->B")]
    [InlineData("flowchart\nA-->B")]
    [InlineData("graph TD A --> B")]
    [InlineData("pie\nA-->B")]
    [InlineData("graph TD\nA")]
    [InlineData("graph TD; A[hello]; B[there]")]
    [InlineData("graph TD;A-->B;;B-->C")]
    [InlineData("graph TD\nA-->B\ngraph LR")]
    [InlineData("graph TD\nA-->B dangling")]
    [InlineData("graph TD\nA-->B\nunknown")]
    [InlineData("graph TD\nA-->B\nsubgraph X\nX-->C\nend")]
    [InlineData("graph TD\nA-->B;click B callback")]
    [InlineData("graph TD\nA-->B\nclassDef red fill:red")]
    [InlineData("graph TD\nA-->B\nlinkStyle 0 color:red")]
    [InlineData("graph TD\nA-->B\nstyle B color:red")]
    [InlineData("%%{init: {}}%%\ngraph TD\nA-->B")]
    [InlineData("graph TD\nA-->B\n%% comment")]
    [InlineData("graph TD\nA-->B\n---")]
    [InlineData("graph TD\rA-->B")]
    [InlineData("graph TD\u2028A-->B")]
    [InlineData("graph TD\nA-->B\0")]
    [InlineData("graph TD\nA-->B\nsequenceDiagram")]
    [InlineData("sequenceDiagram")]
    [InlineData("sequenceDiagram;\nparticipant A\nparticipant B\nA->>B: x")]
    [InlineData("sequenceDiagram\nparticipant A\nparticipant B")]
    [InlineData("sequenceDiagram\nA->>B: ping")]
    [InlineData("sequenceDiagram\nactor A\nparticipant B\nA->>B: ping")]
    [InlineData("sequenceDiagram\nparticipant A\nparticipant A as Other\nparticipant B\nA->>B: x")]
    [InlineData("sequenceDiagram\nparticipant A as\nparticipant B\nA->>B: x")]
    [InlineData("sequenceDiagram\nparticipant A as \"\"\nparticipant B\nA->>B: x")]
    public void UnsupportedOrMalformedBlocksFallBackInFull(string text) => Assert.Null(DiagramSyntax.Parse(text));

    [Theory]
    [InlineData("A-->A")]
    [InlineData("A-->B-->A")]
    [InlineData("A-->B; C-->D; B-->C; D-->A")]
    [InlineData("B-->C; E-->A; D-->E; C-->D; A-->B")]
    [InlineData("A-->B; A-->B")]
    [InlineData("A-->|x|B; A-->|y|B")]
    [InlineData("A[first]-->B; A[second]-->C")]
    [InlineData("A[A]-->B; A[second]-->C")]
    [InlineData("A-->B-->")]
    [InlineData("A-->")]
    [InlineData("-->A")]
    [InlineData("A->B")]
    [InlineData("A---B")]
    [InlineData("A--->B")]
    [InlineData("A-- label -->B")]
    [InlineData("A-.->B")]
    [InlineData("A==>B")]
    [InlineData("A-->B & C")]
    [InlineData("A-->| |B")]
    [InlineData("A-->||B")]
    [InlineData("A-->|open B")]
    [InlineData("A-->|x|")]
    [InlineData("A[]-->B")]
    [InlineData("A[ ]-->B")]
    [InlineData("A[unclosed-->B")]
    [InlineData("A[\"unclosed]-->B")]
    [InlineData("A['quoted']-->B")]
    [InlineData("A[one][two]-->B")]
    [InlineData("A(rounded)-->B")]
    [InlineData("A{choice}-->B")]
    [InlineData("A[[helper]]-->B")]
    [InlineData("A[(database)]-->B")]
    [InlineData("A[/parallelogram/]-->B")]
    [InlineData("A[\\shape\\]-->B")]
    [InlineData("A@{shape: circle}-->B")]
    [InlineData("A-->B:::class")]
    [InlineData("A-->B;click-->C")]
    [InlineData("A-->B;end-->A")]
    [InlineData("A-->B;A-->B|label|")]
    [InlineData("1A-->B")]
    [InlineData("A-B-->C")]
    [InlineData("A-->B;C[detached]")]
    public void RejectsCyclesAndUnrecognizedFlowStatements(string flow) =>
        Assert.Null(DiagramSyntax.Parse("flowchart TD\n" + flow));

    [Theory]
    [InlineData("A->>A: self")]
    [InlineData("A->>C: undeclared")]
    [InlineData("C-->>A: undeclared")]
    [InlineData("A->B: invalid")]
    [InlineData("A--xB: invalid")]
    [InlineData("A->>+B: activate")]
    [InlineData("A->>B")]
    [InlineData("A->>B: ")]
    [InlineData("A->>B: \"\"")]
    [InlineData("A->>B: ping;B-->>A: pong")]
    [InlineData("A->>B: ping\nparticipant C")]
    [InlineData("A->>B: ping\nactivate A")]
    [InlineData("A->>B: ping\nNote over A: note")]
    [InlineData("A->>B: ping\nloop forever")]
    [InlineData("A->>B: ping\nlink A: docs")]
    public void InvalidSequenceSyntaxNeverReturnsAPartialDiagram(string message) =>
        Assert.Null(DiagramSyntax.Parse(SequenceHeader + message));

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("`inline`")]
    [InlineData("**bold**")]
    [InlineData("_italic_")]
    [InlineData("[target](https://example.test)")]
    [InlineData("https://example.test")]
    [InlineData("file:///private")]
    [InlineData("www.example.test")]
    [InlineData("javascript:alert(1)")]
    [InlineData("JAVASCRIPT: alert(1)")]
    [InlineData("VBScript: code")]
    [InlineData("mailto: address")]
    [InlineData("data:text/html,test")]
    [InlineData("mailto:person@example.test")]
    [InlineData("%%{init}%%")]
    [InlineData("plain; statement")]
    [InlineData("x\"align")]
    [InlineData("x\\escape")]
    [InlineData("x\talign")]
    [InlineData("x\u202Ealign")]
    [InlineData("x\u2067align")]
    [InlineData("\u200D")]
    [InlineData("\uFE0F")]
    [InlineData("\u0301")]
    public void UnsafeContentIsRejectedInEveryLabelPosition(string label)
    {
        Assert.Null(DiagramSyntax.Parse($"graph LR\nA[\"{label}\"]-->B"));
        Assert.Null(DiagramSyntax.Parse($"graph LR\nA-->|\"{label}\"|B"));
        Assert.Null(DiagramSyntax.Parse($"sequenceDiagram\nparticipant A as \"{label}\"\nparticipant B\nA->>B: x"));
        Assert.Null(DiagramSyntax.Parse(SequenceHeader + $"A->>B: \"{label}\""));
    }

    [Fact]
    public void LimitsCountTextElementsAndOriginalSourceUnits()
    {
        string node = string.Concat(Enumerable.Repeat("e\u0301", 40));
        string edge = string.Concat(Enumerable.Repeat("👨‍👩‍👧‍👦", 60));
        var diagram = Read($"graph LR\nA[{node}]-->|{edge}|B");
        Assert.Equal(node, diagram.Nodes[0].Label);
        Assert.Equal(edge, diagram.Edges[0].Label);
        Assert.Null(DiagramSyntax.Parse($"graph LR\nA[{node}x]-->B"));
        Assert.Null(DiagramSyntax.Parse($"graph LR\nA-->|{edge}x|B"));
        Read($"sequenceDiagram\nparticipant A as {node}\nparticipant B\nA->>B: {edge}");
        Assert.Null(DiagramSyntax.Parse($"sequenceDiagram\nparticipant A as {node}x\nparticipant B\nA->>B: x"));
        Assert.Null(DiagramSyntax.Parse(SequenceHeader + $"A->>B: {edge}x"));

        string exact = "graph TD\nA[🦊]-->B".PadRight(4096);
        Read(exact);
        Assert.Null(DiagramSyntax.Parse(exact + " "));
        Assert.Null(DiagramSyntax.Parse("graph TD\nA[\ud800]-->B"));
        Assert.Null(DiagramSyntax.Parse("graph TD\nA[\udfff]-->B"));
    }

    [Fact]
    public void NodeIdentifierAndEdgeLimitsAreInclusive()
    {
        string chain = "graph TD;" + string.Join("-->", Enumerable.Range(1, 12).Select(i => "a" + i));
        Assert.Equal(12, Read(chain).Nodes.Count);
        Assert.Null(DiagramSyntax.Parse(chain + "-->a13"));
        string graph = chain + ";a1-->a3;a1-->a4;a1-->a5;a1-->a6;a1-->a7";
        Assert.Equal(16, Read(graph).Edges.Count);
        Assert.Null(DiagramSyntax.Parse(graph + ";a1-->a8"));

        string id = new('a', 40);
        Read("graph TB;" + id + "-->B");
        Assert.Null(DiagramSyntax.Parse("graph TB;" + id + "a-->B"));
        string participants = SequenceHeader + "participant C\nparticipant D\nparticipant E\nparticipant F\n";
        Assert.Equal(6, Read(participants + "A->>B: question").Nodes.Count);
        Assert.Null(DiagramSyntax.Parse(participants + "participant G\nA->>B: question"));
        string messages = participants + string.Concat(Enumerable.Repeat("A->>B: ping\n", 16));
        Assert.Equal(16, Read(messages).Edges.Count);
        Assert.Null(DiagramSyntax.Parse(messages + "B-->>A: extra"));
    }

    [Fact]
    public void EveryFourNodeGraphMatchesIndependentTopologicalRemoval()
    {
        var pairs = (from start in "ABCD" from end in "ABCD" where start != end select (start, end)).ToArray();
        for (int mask = 1; mask < 1 << pairs.Length; mask++)
        {
            var edges = pairs.Where((_, index) => (mask & 1 << index) != 0).ToArray();
            var pending = edges.ToList();
            while (pending.Count != 0)
            {
                var ready = pending.Select(edge => edge.start).Except(pending.Select(edge => edge.end)).ToArray();
                if (ready.Length == 0) break;
                pending.RemoveAll(edge => ready.Contains(edge.start));
            }

            var statements = edges.Select(edge => $"{edge.start}-->{edge.end}").ToArray();
            bool valid = pending.Count == 0;
            Assert.Equal(valid, DiagramSyntax.Parse("graph TD;" + string.Join(';', statements)) != null);
            Assert.Equal(valid, DiagramSyntax.Parse("flowchart LR\n" + string.Join('\n', statements.Reverse())) != null);
        }
    }

    [Fact]
    public void LongMalformedInputsStayBounded()
    {
        Assert.Null(DiagramSyntax.Parse("graph TD\nA-->|" + new string('x', 4000)));
        Assert.Null(DiagramSyntax.Parse("graph LR\n" + new string(';', 4000)));
        Assert.Null(DiagramSyntax.Parse("graph LR\n" + new string('_', 4000) + "-->B"));
        Assert.Null(DiagramSyntax.Parse(SequenceHeader + "A->>B: " + new string('"', 4000)));
        Assert.Null(DiagramSyntax.Parse("graph TD\nA-->B\n" + string.Concat(Enumerable.Repeat("A;", 1900)) + "??"));
    }
}
