using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using QwenPaw.Host;
using QwenPaw.Media;

namespace QwenPaw.Desktop;

public sealed partial class WindowActions
{
    internal Func<CancellationToken, Task<IMicrophoneRecording>> StartRecording { get; set; } =
        async token => await MicrophoneRecorder.StartAsync(token, TimeSpan.FromMinutes(1));

    internal Func<VoiceProfile, byte[], CancellationToken, Task<string>> TranscribeRecording { get; set; } =
        (voice, wav, token) => voice.CreateClient().TranscribeWavAsync(wav, token);

    public async Task<string?> DictateAsync(VoiceProfile profile, Func<bool> current, CancellationToken token)
    {
        if (!current()) return null;
        static string Label(string key) => Loc.Get("Dictation." + key);
        var status = new TextBlock { Text = Label("Ready"), Classes = { "section" }, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var clock = new TextBlock { Text = "00:00", FontSize = 34, HorizontalAlignment = HorizontalAlignment.Center };
        var progress = new ProgressBar { Height = 5, Minimum = 0, Maximum = 60 };
        AutomationProperties.SetName(progress, Label("Seconds"));
        var details = new TextBlock { Text = Label("Instructions"), TextWrapping = TextWrapping.Wrap };
        var endpoint = new SelectableTextBlock
        {
            Text = profile.Remote is { } remote
                ? Loc.Format("Dictation.Remote", remote.Model, remote.BaseUrl) : Label("Local"),
            TextWrapping = TextWrapping.Wrap, Classes = { "muted" }
        };
        var cancel = new Button { Content = Label("Discard"), IsCancel = true };
        var action = new Button { Classes = { "primary" } };
        AutomationProperties.SetAutomationId(cancel, "DiscardAudio");
        AutomationProperties.SetAutomationId(action, "RecordingAction");
        var buttons = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 10, LineSpacing = 8, Children = { cancel, action }
        };
        var dialog = new Window
        {
            Title = Label("Title"), Width = 460, MinWidth = 350, MaxHeight = Math.Max(360, owner.Bounds.Height - 54),
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Icon = owner.Icon,
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Margin = new Thickness(24), Spacing = 16,
                    Children = { status, clock, progress, details, endpoint, buttons }
                }
            }
        };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stop = lifetime.Token;
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closed += (_, _) => lifetime.Cancel();
        TaskCompletionSource? pressed = null;
        action.Click += (_, _) => pressed?.TrySetResult();
        async Task<bool> WaitForActionAsync(string label, Task? completed = null)
        {
            pressed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            action.Content = Label(label);
            action.IsEnabled = true;
            try
            {
                if (completed == null) await pressed.Task.WaitAsync(stop);
                else await Task.WhenAny(pressed.Task, completed).WaitAsync(stop);
                stop.ThrowIfCancellationRequested();
                return pressed.Task.IsCompletedSuccessfully;
            }
            finally
            {
                pressed = null;
                action.IsEnabled = false;
            }
        }

        void ShowTime(TimeSpan duration)
        {
            clock.Text = duration.ToString(@"mm\:ss");
            progress.Value = duration.TotalSeconds;
        }

        byte[]? audio = null;
        var closed = dialog.ShowDialog(owner);
        try
        {
            await WaitForActionAsync("Start");
            if (!current()) return null;
            status.Text = Label("Opening");
            await using (var recording = await StartRecording(stop))
            {
                status.Text = Label("Active");
                details.Text = Label("Limit");
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
                timer.Tick += (_, _) => ShowTime(recording.Duration);
                timer.Start();
                try
                {
                    bool requested = await WaitForActionAsync("Stop", recording.Completion);
                    status.Text = Label("Stopping");
                    audio = await (requested ? recording.StopAsync() : recording.Completion);
                    ShowTime(recording.Duration);
                }
                finally
                {
                    timer.Stop();
                    if (audio == null) recording.Cancel();
                }
            }
            stop.ThrowIfCancellationRequested();
            if (!current()) return null;
            status.Text = Label("Recorded");
            details.Text = Label("Review");
            await WaitForActionAsync(profile.Remote != null ? "Upload" : "Transcribe");
            if (!current()) return null;
            status.Text = Label("Transcribing");
            progress.IsIndeterminate = true;
            action.IsVisible = false;
            cancel.Content = Label("Cancel");
            var transcript = await TranscribeRecording(profile, audio, stop);
            stop.ThrowIfCancellationRequested();
            return current() ? transcript : null;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        finally
        {
            if (audio != null) CryptographicOperations.ZeroMemory(audio);
            if (dialog.IsVisible) dialog.Close();
            await closed;
        }
    }
}
