using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    [Theory]
    [InlineData("chat", 20, 1)]
    [InlineData("agent", 39, 2)]
    public async Task OwnerTokenUsageQueriesProjectOnlyTheChosenAgentAndModel(string scope, int expected, int runs)
    {
        _host.SetTimeZone("Asia/Tokyo");
        _host.SaveAgent(new("isolated", "Isolated", "", "codex"), create: true);
        var chat = _host.CreateChat("default", "Private notes");
        var sibling = _host.CreateChat("default", "Private sibling");
        var stranger = _host.CreateChat("isolated", "Other session");
        var now = DateTimeOffset.UtcNow;
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _host.TimeZone).DateTime);

        void Charge(ChatSpec owner, int input)
        {
            _host.Store.SaveRun(new RunInfo(Guid.NewGuid().ToString("N"), owner.Id, "measured", "main",
                RunState.Completed, now.AddMinutes(-1), now)
            {
                UsageSlices =
                [
                    new("measured", "main", "chat", new(input, 3, 2), now),
                    new("measured", "main", "scroll", new(4, 1), now),
                    new("measured", "other", "chat", new(1500), now),
                    new("another", "main", "chat", new(2700), now)
                ]
            });
        }
        Charge(chat, 16);
        Charge(sibling, 15);
        Charge(stranger, 9999);

        _loop.Call = new("report", "get_token_usage", JsonSerializer.Serialize(new
        {
            scope, provider_id = "measured", model_name = "main", days = 2
        }));
        await _host.StartTurn(chat.Id, "Read usage.").Completion.WaitAsync(Token);
        var result = _loop.Result!;
        Assert.False(result.IsError, result.Text);
        Assert.DoesNotContain("Private", result.Text);
        Assert.DoesNotContain(stranger.Id, result.Text);
        Assert.DoesNotContain(sibling.Id, result.Text);
        Assert.DoesNotContain(chat.Id, result.Text);
        var body = JsonElement.Parse(result.Text);
        Assert.Equal(scope, body.GetProperty("scope").GetString());
        Assert.Equal("Asia/Tokyo", body.GetProperty("timezone").GetString());
        Assert.Equal(expected, body.GetProperty("input").GetInt32());
        Assert.Equal(runs * 4, body.GetProperty("output").GetInt32());
        Assert.Equal(runs * 2, body.GetProperty("cached").GetInt32());
        Assert.Equal(runs, body.GetProperty("runs").GetInt32());
        Assert.Equal(expected + runs * 4, body.GetProperty("total").GetInt32());
        var day = Assert.Single(body.GetProperty("by_date").EnumerateArray());
        Assert.Equal(date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), day.GetProperty("date").GetString());
    }
}
