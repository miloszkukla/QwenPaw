using System.Globalization;
using Avalonia.Controls;
using Avalonia.Threading;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.ModelChecks;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task TestModelAsync(ProviderProfile selected, StackPanel result)
    {
        var tools = Toggle("Tool calls with a simulated tool", false);
        var image = Toggle("Image recognition with a small color swatch", false);
        var video = Toggle("Video recognition with a short silent color clip", false);
        if (!ModelChecker.CanSendVideo(selected))
        {
            video.Content = "Video recognition unavailable on this adapter";
            video.IsEnabled = false;
        }
        if (selected.TextOnlyTransport)
        {
            image.Content = "Image recognition unavailable on this text-only adapter";
            image.IsEnabled = false;
        }
        var structured = Toggle("Structured JSON answer", false);
        var timeout = Entry("120");
        int seconds = 0;
        var route = selected.Kind == ProviderKind.Codex
            ? "Uses the signed-in Codex CLI and its account allowance."
            : selected.ManagedLocal ? "Starts the local CPU model if necessary."
            : $"Sends test requests to {selected.BaseUrl} using this provider’s account. Usage charges may apply.";
        var body = Stack(Text($"{selected.Name} · {selected.Model}", "section"), Text(route),
            Text("Check a short text reply first. Each optional check uses one additional request. " +
                "Only synthetic prompts are used. No chat, files, real tools or fallback model are included."),
            tools, image, video, structured, Field("Seconds per request (1–600)", timeout));
        if (!await WindowActions.DialogAsync(Owner, "Test model", body, "Run checks", validate: () =>
        {
            if (!int.TryParse(Value(timeout), NumberStyles.None, CultureInfo.InvariantCulture, out seconds)
                || seconds is < 1 or > 600) throw new ArgumentException("Choose 1 to 600 seconds.");
        }, token: Token)) return;

        var probes = ModelProbe.Text;
        if (tools.IsChecked == true) probes |= ModelProbe.Tools;
        if (image.IsChecked == true) probes |= ModelProbe.Image;
        if (video.IsEnabled && video.IsChecked == true) probes |= ModelProbe.Video;
        if (structured.IsChecked == true) probes |= ModelProbe.Structured;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var status = Text("Checking text…", "label");
        var cancel = ActionButton("Stop test", () => stop.Cancel());
        result.Children.Clear();
        result.Children.Add(Pair(status, cancel));
        result.IsVisible = true;
        int completed = 0;
        void Update(ModelObservation item) => Dispatcher.UIThread.Post(() =>
        {
            if (!cancel.IsVisible || stop.IsCancellationRequested) return;
            status.Text = $"Checked {++completed} · {item.Probe} · {item.Status}";
        });
        try
        {
            var report = await Host.CheckModelAsync(_agentId, selected, probes, seconds, Update, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (!report.Matches(Host.Provider(selected.Id), _agentId))
            {
                status.Text = "Model changed. Run a fresh check for the new settings.";
                return;
            }
            status.Text = $"{report.Availability.Status} · {report.ElapsedMilliseconds / 1000d:0.##} s";
            foreach (var item in report.Results)
            {
                var latency = item.FirstOutputMilliseconds is { } time ? $" · first output {time:N0} ms" : "";
                result.Children.Add(Stack(Text($"{item.Probe} · {item.Status} · {item.ElapsedMilliseconds:N0} ms{latency}", "label"),
                    Text(item.Message)));
            }
            if (report.Usage is { } usage)
                result.Children.Add(Text($"Reported tokens · {usage.InputTokens:N0} input · {usage.OutputTokens:N0} output · " +
                    $"{usage.CachedTokens:N0} cached"));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { status.Text = "Test stopped."; }
        catch { status.Text = "Test could not finish."; throw; }
        finally { cancel.IsVisible = false; }
    }
}
