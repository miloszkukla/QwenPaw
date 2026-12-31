using System.Globalization;
using QwenPaw.Core;
using QwenPaw.Proactive;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    public ProactiveService Proactive { get; }
    private Task? _suggestions;
    public string? SuggestionError { get; private set; }

    public void StartSuggestions()
    {
        if (_suggestions != null) return;
        _suggestions = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            do
            {
                try
                {
                    await Proactive.TickAsync(cancellationToken: _stop.Token).ConfigureAwait(false);
                    SuggestionError = null;
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested)
                {
                    SuggestionError = ex.GetType().Name;
                }
            }
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false));
        });
    }

    private string ProactiveCommand(ChatSpec requested, string? argument)
    {
        var chat = LocalChat(requested);
        var status = argument switch
        {
            "status" => Proactive.Status(chat.AgentId, chat.Id),
            "off" => Proactive.Configure(chat.AgentId, chat.Id, false),
            null or "on" => Proactive.Configure(chat.AgentId, chat.Id, true),
            _ when int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) =>
                Proactive.Configure(chat.AgentId, chat.Id, true, minutes),
            _ => throw new ArgumentException("Use /proactive on, off, status or an idle interval of 1–1,440 minutes.")
        };
        return status.Enabled
            ? $"Proactive suggestions on · {status.IdleMinutes} {(status.IdleMinutes == 1 ? "minute" : "minutes")} of inactivity. " +
                "The desktop or service sends recent chat text to the selected model and delivers one suggestion to Inbox." +
                (SuggestionError == null ? "" : "\nLast background check failed · " + SuggestionError)
            : "Proactive suggestions are off for this chat.";
    }

    private async Task<string?> GenerateSuggestionAsync(ProactivePrompt input, CancellationToken token)
    {
        var chat = Chat(input.ChatId);
        if (chat.AgentId != input.AgentId || chat.UserId != "local" || chat.Channel != "console" ||
            chat.Source != "chat" || chat.Archived || Runtime.Find(chat.Id) != null) return null;
        var selected = Provider(chat.ProviderId ?? Agent(chat.AgentId).ProviderId);
        var start = DateTimeOffset.UtcNow;
        return await Runtime.GenerateTextAsync(selected with { MaxTokens = Math.Min(512, selected.MaxTokens) },
            input.UserPrompt, token, cost =>
            {
                var now = DateTimeOffset.UtcNow;
                Store.SaveRun(new RunInfo(Guid.NewGuid().ToString("N"), chat.Id, selected.Id, selected.Model,
                    RunState.Completed, start, now, cost)
                {
                    UsageSlices = [new(selected.Id, selected.Model, "proactive", cost, now)]
                });
            }, chat.AgentId, input.SystemPrompt).ConfigureAwait(false);
    }

    private Task PublishSuggestionAsync(ProactiveSuggestion suggestion, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var chat = Chat(suggestion.ChatId);
        if (chat.AgentId != suggestion.AgentId || chat.Archived) return Task.CompletedTask;
        Inbox.PublishOnce(new(chat.AgentId, "proactive", suggestion.Id, "suggestion", "success",
            "Follow up · " + chat.Name, suggestion.Text, SessionId: chat.SessionId));
        return Task.CompletedTask;
    }
}
