using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Diagnostics.Tests;

public sealed partial class DoctorTests
{
    [Theory]
    [InlineData(.8, .8)]
    [InlineData(.97, .2)]
    [InlineData(.5, -.1)]
    public async Task BrokenContextThresholdsUseTheRuntimeValidator(double trigger, double reserve)
    {
        await using var host = Ready();
        var options = new ScrollOptions(TriggerRatio: trigger, ReserveRatio: reserve);
        host.Store.SetSetting("scroll-options:default", JsonSerializer.Serialize(options));

        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);

        Status(report, "scroll.options", DoctorStatus.Error);
        Redacted(report);
    }

    [Fact]
    public async Task DisabledRecallAndDisabledScrollAreDistinguished()
    {
        await using var host = Ready();
        host.SaveAgent(host.CurrentAgent with { DisabledTools = [RecallHistory.Definition.Name] });
        var unavailable = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(unavailable, "scroll.options", DoctorStatus.Warning);
        new ScrollOptions(Enabled: false).Save(host.Store, "default");
        var disabled = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(disabled, "scroll.options", DoctorStatus.Skipped);
    }

    [Theory]
    [InlineData("fresh", DoctorStatus.Pass)]
    [InlineData("foreign-boundary", DoctorStatus.Warning)]
    [InlineData("foreign-ack", DoctorStatus.Warning)]
    [InlineData("partial", DoctorStatus.Warning)]
    [InlineData("synthetic", DoctorStatus.Warning)]
    [InlineData("bad-tier", DoctorStatus.Warning)]
    [InlineData("bad-summary", DoctorStatus.Warning)]
    [InlineData("bad-json", DoctorStatus.Error)]
    public async Task ContextChecksUseRealChatBoundariesAndNeverRepairStoredHistory(string scenario, DoctorStatus expected)
    {
        await using var host = Ready();
        var chat = host.CreateChat("default", Secret);
        var other = host.CreateChat("default", Secret);
        var db = host.Store;
        db.Append(chat.Id, new ChatMessage(Role.User, Secret));
        db.Append(chat.Id, new ChatMessage(Role.Assistant, "⟦" + Secret + "⟧\n" + Secret));
        db.Append(other.Id, new ChatMessage(Role.Assistant, Secret));
        var old = db.Rows(chat.Id);
        long foreign = Assert.Single(db.Rows(other.Id)).Seq;
        var state = new ScrollState { Through = old[^1].Seq, EvictedRows = old.Count };
        state.Index.Add(old);
        db.Append(chat.Id, new ChatMessage(Role.User, Secret, IsPartial: scenario == "partial")
        {
            ContextTag = scenario == "synthetic" ? "task_notification" : null
        });
        switch (scenario)
        {
            case "foreign-boundary":
                state.Through = foreign;
                state.Index.Add(db.Rows(other.Id));
                break;
            case "foreign-ack": state.AcknowledgedThrough = foreign; break;
            case "bad-tier": state.Index.Tiers.Add([]); break;
            case "bad-summary": state.Summary = new(old[0].Seq, old[^1].Seq, Secret); break;
        }
        db.SetSetting("scroll:" + chat.Id, scenario == "bad-json" ? "{" + Secret : JsonSerializer.Serialize(state));
        var before = Fingerprint();

        var report = await PawDoctor.InspectAsync(host, chatId: chat.Id, cancellationToken: Token);

        Status(report, "scroll.history", expected);
        Assert.Equal(before, Fingerprint());
        Redacted(report);
    }
}
