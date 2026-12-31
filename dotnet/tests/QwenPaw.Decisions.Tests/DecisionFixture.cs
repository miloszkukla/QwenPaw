using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QwenPaw.Core;

namespace QwenPaw.Decisions.Tests;

public abstract class DecisionFixture
{
    protected const string ModelName = "piccolo-fixture";
    protected static DecisionOptions Enabled => new(ModelName, ReviewEnabled: true, CompactionEnabled: true,
        PreserveRecentMessages: 0);

    protected static ToolCall Write(string file = "report.md", string content = "private-value-never-sent") =>
        new("call-a", "write_file", JsonSerializer.Serialize(new { file_path = file, content }));

    protected static ChatMessage User(string text) => new(Role.User, text);

    protected static ChatMessage[] Pair(string id = "a", string? text = null) =>
    [
        new(Role.Assistant, "", [new(id, "read_file", """{"file_path":"private-input.md"}""")]),
        new(Role.Tool, text ?? string.Concat(Enumerable.Repeat("Earlier evidence. ", 100)), ToolCallId: id,
            ToolName: "read_file")
    ];

    protected static List<ChatMessage> History() => [User("Earlier task"), .. Pair(), User("Check the report")];
    protected static Dictionary<string, string> Refs(params string[] ids) =>
        ids.ToDictionary(id => id, id => $"recall_history(op=\"recall_tool\", tool_call_id=\"{id}\")");

    protected static JsonObject Valid(JsonElement request, double keep = .01)
    {
        var answers = new JsonObject();
        foreach (var question in request.GetProperty("questions").EnumerateObject())
        {
            answers[question.Name] = question.Name == "impact" ? new JsonObject
            {
                ["type"] = "choice",
                ["choice"] = "routine",
                ["confidence"] = .98,
                ["probabilities"] = new JsonObject
                {
                    ["read_only"] = .01, ["routine"] = .97, ["risky"] = .01, ["unclear"] = .01
                }
            } : new JsonObject { ["type"] = "noul", ["noul"] = keep };
        }
        return new JsonObject
        {
            ["model"] = ModelName,
            ["answers"] = answers,
            ["usage"] = new JsonObject { ["input_tokens"] = 40, ["output_tokens"] = 0 }
        };
    }

    protected sealed class Model
    {
        internal ConcurrentQueue<JsonElement> Requests { get; } = new();
        internal Func<JsonElement, CancellationToken, Task<byte[]>>? Handler { get; init; }
        internal Action<JsonObject>? Modify { get; init; }

        internal Task<byte[]> SendAsync(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            var request = JsonElement.Parse(data.Span);
            Requests.Enqueue(request);
            if (Handler != null)
                return Handler(request, token);
            var response = Valid(request);
            Modify?.Invoke(response);
            return Task.FromResult(Encoding.UTF8.GetBytes(response.ToJsonString()));
        }
    }
}
