using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QwenPaw.Decisions.Tests;

public sealed class ProtocolTests : DecisionFixture
{
    [Theory]
    [InlineData("malformed")]
    [InlineData("truncated")]
    [InlineData("oversized")]
    [InlineData("duplicate")]
    [InlineData("duplicate_probability")]
    [InlineData("foreign_model")]
    [InlineData("no_model")]
    [InlineData("no_usage")]
    [InlineData("negative_usage")]
    [InlineData("overflow_usage")]
    [InlineData("no_probability")]
    [InlineData("wrong_type")]
    [InlineData("boolean")]
    [InlineData("numeric_string")]
    [InlineData("negative")]
    [InlineData("too_high")]
    [InlineData("nonfinite")]
    [InlineData("no_choice")]
    [InlineData("bad_choice")]
    [InlineData("no_confidence")]
    [InlineData("wrong_confidence")]
    [InlineData("bad_sum")]
    [InlineData("missing_label")]
    [InlineData("extra_label")]
    [InlineData("foreign_answer")]
    [InlineData("no_risk_answer")]
    [InlineData("all_null")]
    public async Task MalformedResponsesNeverReduceApprovalOrExposeProviderBodies(string mode)
    {
        const string privateValue = "provider-data-that-must-not-leak";
        var model = new Model
        {
            Handler = (request, _) =>
            {
                var response = Valid(request);
                response["provider_note"] = privateValue;
                var answers = response["answers"]!.AsObject();
                var risk = answers["destructive"]!.AsObject();
                var impact = answers["impact"]!.AsObject();
                var probabilities = impact["probabilities"]!.AsObject();
                switch (mode)
                {
                    case "foreign_model": response["model"] = "other"; break;
                    case "no_model": response.Remove("model"); break;
                    case "no_usage": response.Remove("usage"); break;
                    case "negative_usage": response["usage"]!["output_tokens"] = -1; break;
                    case "overflow_usage": response["usage"]!["input_tokens"] = long.MaxValue; break;
                    case "no_probability": risk.Remove("noul"); break;
                    case "wrong_type": risk["type"] = "binary"; break;
                    case "boolean": risk["noul"] = false; break;
                    case "numeric_string": risk["noul"] = "0.01"; break;
                    case "negative": risk["noul"] = -.01; break;
                    case "too_high": risk["noul"] = 1.01; break;
                    case "no_choice": impact.Remove("choice"); break;
                    case "bad_choice": impact["choice"] = "read_only"; break;
                    case "no_confidence": impact.Remove("confidence"); break;
                    case "wrong_confidence": impact["confidence"] = 1.1; break;
                    case "bad_sum": probabilities["unclear"] = .05; break;
                    case "missing_label": probabilities.Remove("unclear"); break;
                    case "extra_label": probabilities["extra"] = 0; break;
                    case "foreign_answer": answers["other"] = new JsonObject(); break;
                    case "no_risk_answer": answers.Remove("privilege_change"); break;
                    case "all_null": response["answers"] = null; break;
                }
                string body = response.ToJsonString();
                body = mode switch
                {
                    "malformed" => privateValue,
                    "truncated" => body[..^1],
                    "oversized" => body + new string(' ', 65536),
                    "duplicate" => body.Replace("\"model\":", "\"model\":\"other\",\"model\":"),
                    "duplicate_probability" => body.Replace("\"noul\":", "\"noul\":0.9,\"noul\":"),
                    "nonfinite" => body.Replace("\"noul\":0.01", "\"noul\":1e999"),
                    _ => body
                };
                return Task.FromResult(Encoding.UTF8.GetBytes(body));
            }
        };
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var review = await client.ReviewAsync(Write(), false);
        Assert.Equal(DecisionStatus.InvalidResponse, review.Status);
        Assert.True(review.RequiresApproval);
        Assert.False(review.LowRisk);
        Assert.DoesNotContain(privateValue, JsonSerializer.Serialize(review));
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task DisabledByDefaultPreservesTheExistingPolicy()
    {
        var model = new Model();
        var options = new DecisionOptions(ModelName);
        using var client = new DecisionClient(options, model.SendAsync);
        var review = await client.ReviewAsync(Write(), true);
        Assert.Equal(DecisionStatus.Disabled, review.Status);
        Assert.True(review.RequiresApproval);
        Assert.False((await client.ReviewAsync(Write(), false)).RequiresApproval);
        var selection = await client.SelectAsync(History(), Refs("a"));
        Assert.Equal(DecisionStatus.Disabled, selection.Status);
        Assert.Empty(selection.Previews);
        Assert.Empty(model.Requests);
        Assert.Equal(7, options.ReviewTimeoutSeconds);
        Assert.Equal(30, options.CompactionTimeoutSeconds);
        Assert.Equal(.1, options.DropThreshold);
        Assert.Equal(6, options.PreserveRecentMessages);
        Assert.Equal(300, options.PreviewChars);
        Assert.Equal(2000, options.EvidenceChars);
        Assert.Equal(options, JsonSerializer.Deserialize<DecisionOptions>(JsonSerializer.Serialize(options)));
    }

    [Fact]
    public async Task MissingTransportDoesNotSelectAChatOrRemoteModel()
    {
        using var client = new DecisionClient(Enabled);
        var review = await client.ReviewAsync(Write(), false);
        Assert.Equal(DecisionStatus.Unavailable, review.Status);
        Assert.True(review.RequiresApproval);
        var selection = await client.SelectAsync(History(), Refs("a"));
        Assert.Equal(DecisionStatus.Unavailable, selection.Status);
        Assert.Empty(selection.Previews);
    }

    [Fact]
    public async Task ExceptionsStayPrivateAndRequestsAreNotRetried()
    {
        var model = new Model { Handler = (_, _) => throw new HttpRequestException("private transport diagnostics") };
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var review = await client.ReviewAsync(Write(), false);
        Assert.True(review.RequiresApproval);
        Assert.Equal(DecisionStatus.Unavailable, review.Status);
        Assert.DoesNotContain("private", review.Reason);
        Assert.Single(model.Requests);
        var selection = await client.SelectAsync(History(), Refs("a"));
        Assert.Equal(DecisionStatus.Unavailable, selection.Status);
        Assert.Empty(selection.Previews);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public void InvalidConfigurationFailsBeforeDispatch()
    {
        DecisionOptions[] cases =
        [
            Enabled with { Model = "" }, Enabled with { Model = "invalid\nmodel" }, Enabled with { Model = "bad?key" },
            Enabled with { KeyVariable = "raw-key" }, Enabled with { KeyVariable = "1invalid" },
            Enabled with { ReviewTimeoutSeconds = 0 }, Enabled with { ReviewTimeoutSeconds = 301 },
            Enabled with { ReviewTimeoutSeconds = double.NaN }, Enabled with { CompactionTimeoutSeconds = 0 },
            Enabled with { CompactionTimeoutSeconds = double.PositiveInfinity }, Enabled with { DropThreshold = -.1 },
            Enabled with { DropThreshold = 1.1 }, Enabled with { DropThreshold = double.NaN },
            Enabled with { PreviewChars = -1 }, Enabled with { PreserveRecentMessages = -1 },
            Enabled with { EvidenceChars = 0 }, Enabled with { EvidenceChars = 16001 }
        ];
        foreach (var options in cases)
        {
            Assert.Throws<ArgumentException>(() => options.Validate());
            Assert.Throws<ArgumentException>(() => new DecisionClient(options));
        }
    }
}
