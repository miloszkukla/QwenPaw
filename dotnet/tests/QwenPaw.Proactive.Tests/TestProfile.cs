using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Proactive.Tests;

public abstract class TestProfile : IDisposable
{
    protected sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(int minutes) => _now = _now.AddMinutes(minutes);
    }

    protected static CancellationToken Token => TestContext.Current.CancellationToken;
    protected string Root { get; } = Directory.CreateTempSubdirectory("paw-proactive-").FullName;
    protected ManualClock Clock { get; } = new();
    protected PawStore Store { get; }
    protected ChatSpec Chat { get; }
    protected List<ProactivePrompt> Prompts { get; } = [];
    protected List<ProactiveSuggestion> Delivered { get; } = [];
    protected ProactiveService Service { get; }

    protected TestProfile()
    {
        Store = new PawStore(Root);
        Store.SaveProvider(new("p", "Local", ProviderKind.OpenAI, "https://offline.invalid", "fake", "TEST_KEY"));
        Store.SaveAgent(new("main", "Main", "Private persona", "p"));
        Store.SaveAgent(new("other", "Other", "Another persona", "p"));
        Chat = ChatSpec.Create("main");
        Store.SaveChat(Chat);
        Service = Open();
    }

    protected ProactiveService Open(PawStore? store = null,
        Func<ProactivePrompt, CancellationToken, Task<string?>>? generate = null,
        Func<ProactiveSuggestion, CancellationToken, Task>? deliver = null) =>
        new(store ?? Store, generate ?? ((prompt, _) =>
        {
            Prompts.Add(prompt);
            return Task.FromResult<string?>("Would you like an outline?");
        }), deliver ?? ((item, _) =>
        {
            Delivered.Add(item);
            return Task.CompletedTask;
        }), Clock);

    protected void Add(string text, Role role = Role.User, ChatSpec? chat = null) =>
        Store.Append((chat ?? Chat).Id, new ChatMessage(role, text) { CreatedAt = Clock.GetUtcNow() });

    protected void Ready()
    {
        Add("Could you help plan my paper?");
        Service.Configure("main", Chat.Id, true, 1);
        Clock.Advance(1);
    }

    public void Dispose()
    {
        Store.Dispose();
        Directory.Delete(Root, true);
    }
}
