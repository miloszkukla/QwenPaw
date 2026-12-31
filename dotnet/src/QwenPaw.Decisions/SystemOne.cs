using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;

namespace QwenPaw.Decisions;

internal sealed record Question(string Instructions, IReadOnlyDictionary<string, string>? Criteria = null)
{
    public string Type => Criteria == null ? "noul" : "choice";
}

internal sealed record Answer(double Probability, string? Choice = null, double? Confidence = null);
internal sealed record Response(IReadOnlyDictionary<string, Answer> Answers, TokenUsage Usage);

internal static class SystemOne
{
    internal const int MaximumResponse = 64 * 1024;
    internal static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 32 };
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static byte[] Serialize(object value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);

    internal static byte[] Request(string model, object state, IReadOnlyDictionary<string, Question> questions) =>
        Serialize(new { model, state, questions });

    internal static Response Parse(byte[] data, string model, IReadOnlyDictionary<string, Question> questions)
    {
        try
        {
            if (data is not { Length: > 0 and <= MaximumResponse })
                throw new InvalidDataException();
            var root = JsonElement.Parse(data, Strict);
            if (root.GetProperty("model").GetString() != model)
                throw new InvalidDataException();
            var answers = root.GetProperty("answers");
            if (answers.EnumerateObject().Count() != questions.Count)
                throw new InvalidDataException();
            var values = new Dictionary<string, Answer>(StringComparer.Ordinal);
            foreach (var (id, question) in questions)
            {
                var item = answers.GetProperty(id);
                if (item.GetProperty("type").GetString() != question.Type)
                    throw new InvalidDataException();
                values[id] = question.Criteria == null
                    ? new(Probability(item.GetProperty("noul")))
                    : Choice(item, question.Criteria);
            }
            var usage = root.GetProperty("usage");
            int input = usage.GetProperty("input_tokens").GetInt32();
            int output = usage.GetProperty("output_tokens").GetInt32();
            if (input < 0 || output < 0)
                throw new InvalidDataException();
            return new(values, new(input, output));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or
            KeyNotFoundException or FormatException or OverflowException)
        {
            throw new InvalidDataException();
        }
    }

    private static Answer Choice(JsonElement item, IReadOnlyDictionary<string, string> criteria)
    {
        string? selected = item.GetProperty("choice").GetString();
        double confidence = Probability(item.GetProperty("confidence"));
        var distribution = item.GetProperty("probabilities");
        if (selected == null || !criteria.ContainsKey(selected) || distribution.EnumerateObject().Count() != criteria.Count)
            throw new InvalidDataException();
        double highest = 0, total = 0, chosen = 0;
        foreach (var key in criteria.Keys)
        {
            double value = Probability(distribution.GetProperty(key));
            highest = Math.Max(value, highest);
            total += value;
            if (key == selected)
                chosen = value;
        }
        if (Math.Abs(total - 1) > 1e-4 || chosen != highest)
            throw new InvalidDataException();
        return new(chosen, selected, confidence);
    }

    private static double Probability(JsonElement value)
    {
        double number = value.GetDouble();
        return double.IsFinite(number) && number is >= 0 and <= 1 ? number : throw new InvalidDataException();
    }
}
