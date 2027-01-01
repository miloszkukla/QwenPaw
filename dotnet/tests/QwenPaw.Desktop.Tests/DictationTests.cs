using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Host;
using QwenPaw.Media;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private sealed class TestRecording : IMicrophoneRecording
    {
        private readonly TaskCompletionSource<byte[]> _audio = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public byte[] Bytes { get; } = [42, 17, 26, 83];
        public Task<byte[]> Completion => _audio.Task;
        public TimeSpan Duration => TimeSpan.FromSeconds(7);
        public bool Disposed { get; private set; }
        public bool Cancelled { get; private set; }
        public int Stops { get; private set; }
        public void Fail() => _audio.TrySetException(new MediaException("Device unavailable"));
        public void Finish() => _audio.TrySetResult(Bytes);
        public Task<byte[]> StopAsync()
        {
            Stops++;
            Finish();
            return Completion;
        }
        public void Cancel()
        {
            Cancelled = true;
            _audio.TrySetCanceled();
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("discard")]
    [InlineData("switch-during-recording")]
    [InlineData("discard-after-stop")]
    [InlineData("switch")]
    [InlineData("profile-change")]
    [InlineData("transcribe")]
    [InlineData("auto-stop")]
    [InlineData("cancel-upload")]
    [InlineData("device-error")]
    public async Task DictationNeedsBothGesturesAndLeavesOwnershipWithTheOriginalDraft(string action)
    {
        await WithWindowAsync(async (window, host) =>
        {
            var profile = new VoiceProfile(Remote: new("https://speech.invalid", "transcribe-this"));
            var model = window.Model;
            host.SaveVoice("default", profile);
            var chat = host.CreateChat("default", "Voice notes");
            model.SelectChat(chat);
            model.Draft = "Existing notes";
            Assert.True(Element<Button>(window, "VoiceInput").IsVisible);
            var actions = Assert.IsType<WindowActions>(model.Actions);
            var recording = new TestRecording();
            int starts = 0, requests = 0;
            actions.StartRecording = token =>
            {
                starts++;
                token.ThrowIfCancellationRequested();
                return Task.FromResult<IMicrophoneRecording>(recording);
            };
            actions.TranscribeRecording = async (target, bytes, token) =>
            {
                Assert.True(recording.Disposed);
                Assert.Equal(profile, target);
                Assert.Equal(new byte[] { 42, 17, 26, 83 }, bytes);
                requests++;
                if (action == "cancel-upload") await Task.Delay(Timeout.Infinite, token);
                return "Check train times.";
            };
            var command = model.DictateCommand.ExecuteAsync(null);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            var discard = Element<Button>(dialog, "DiscardAudio");
            var primary = Element<Button>(dialog, "RecordingAction");
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, starts);
            Assert.Equal("Start recording", primary.Content);
            Assert.Contains(dialog.GetVisualDescendants().OfType<SelectableTextBlock>(), t =>
                t.Text?.Contains("https://speech.invalid") == true && t.Text.Contains("transcribe-this"));
            if (action == "decline") Click(discard);
            else
            {
                Click(primary);
                await UntilAsync(() => primary.Content as string == "Stop recording");
                Assert.Equal(1, starts);
                Assert.Equal(0, requests);
                if (action == "discard") dialog.Close();
                else if (action == "switch-during-recording")
                {
                    model.SelectChat(host.CreateChat("default", "Different draft"));
                    model.Draft = "Different conversation";
                }
                else if (action == "device-error") recording.Fail();
                else
                {
                    if (action == "auto-stop") recording.Finish();
                    else Click(primary);
                    await UntilAsync(() => primary.Content as string == "Upload and transcribe");
                    Assert.True(recording.Disposed);
                    Assert.Equal(action == "auto-stop" ? 0 : 1, recording.Stops);
                    Assert.Equal(0, requests);
                    Assert.Equal("Existing notes", model.Draft);
                    if (action == "transcribe") await DrawAsync(dialog, "voice-review");
                    if (action == "profile-change") host.SaveVoice("default", null);
                    if (action == "switch")
                    {
                        model.SelectChat(host.CreateChat("default", "Changed target"));
                        model.Draft = "Different conversation";
                    }
                    Click(action == "discard-after-stop" ? discard : primary);
                    if (action == "cancel-upload")
                    {
                        await UntilAsync(() => requests == 1);
                        Click(discard);
                    }
                }
            }
            await command.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Empty(window.OwnedWindows);
            Assert.Equal(action == "decline" ? 0 : 1, starts);
            Assert.Equal(action is "transcribe" or "auto-stop" or "cancel-upload" ? 1 : 0, requests);
            if (action is "discard" or "switch-during-recording") Assert.True(recording.Cancelled);
            if (action != "decline") Assert.True(recording.Disposed);
            if (action == "device-error") Assert.Contains("Device unavailable", model.Notice);
            else Assert.False(model.Error, model.Notice);
            if (recording.Completion.IsCompletedSuccessfully) Assert.All(recording.Bytes, b => Assert.Equal(0, b));
            Assert.Equal(action switch
            {
                "switch" or "switch-during-recording" => "Different conversation",
                "transcribe" or "auto-stop" => "Existing notes\nCheck train times.",
                _ => "Existing notes"
            }, model.Draft);
            Assert.Empty(model.Attachments);
            Assert.Empty(host.Store.History(chat.Id));
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task DictationDoesNotOpenAnyDeviceWithoutConfiguredVoiceOrAnEligibleConversation()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            var actions = Assert.IsType<WindowActions>(model.Actions);
            actions.StartRecording = _ => throw new InvalidOperationException("The recorder must not run");
            Assert.False(model.CanDictate);
            await model.DictateCommand.ExecuteAsync(null);
            host.SaveVoice("default", new(Remote: new("https://speech.invalid", "transcribe-this")));
            var chat = QwenPaw.Core.ChatSpec.Create("default", channel: "bridge", userId: "visitor");
            host.Store.SaveChat(chat);
            model.SelectChat(chat);
            Assert.False(model.CanDictate);
            await model.DictateCommand.ExecuteAsync(null);
            Assert.Empty(window.OwnedWindows);
            Assert.False(model.Error, model.Notice);
        });
    }
}
