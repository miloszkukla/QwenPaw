namespace QwenPaw.Advisor;

/// <summary>Conversation state belongs to one explicitly selected chat. Start a fresh run for each worker turn.</summary>
public sealed class AdvisorSession
{
    private readonly Lock _gate = new();
    private readonly Queue<AdvisorExchange> _entries = new();
    private CancellationTokenSource _lifetime = new();
    private string _plan = "";
    private int _consults;
    private int _characters;
    private bool _writeFailed;

    internal SemaphoreSlim Serial { get; } = new(1, 1);
    internal TimeProvider Clock { get; }
    public string AgentId { get; }
    public string ChatId { get; }
    public string? TranscriptPath { get; }
    public bool TranscriptWriteFailed { get { lock (_gate) return _writeFailed; } }
    public string Plan { get { lock (_gate) return _plan; } }
    public int ConsultsUsed { get { lock (_gate) return _consults; } }
    public AdvisorTranscript Transcript { get { lock (_gate) return Snapshot(); } }

    public AdvisorSession(string agentId, string chatId, string? transcriptRoot = null, TimeProvider? clock = null)
    {
        static bool Valid(string? id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(char.IsControl))
                return false;
            for (int i = 0; i < id.Length; i++)
            {
                if (!char.IsSurrogate(id[i]))
                    continue;
                if (!char.IsSurrogatePair(id, i))
                    return false;
                i++;
            }
            return true;
        }


        if (!Valid(agentId) || !Valid(chatId))
            throw new ArgumentException("Supply both an agent ID and a chat ID for the Advisor session.");
        AgentId = agentId;
        ChatId = chatId;
        Clock = clock ?? TimeProvider.System;
        if (transcriptRoot != null)
            TranscriptPath = TranscriptStore.PathFor(transcriptRoot, agentId, chatId);
    }

    public AdvisorRun StartRun(AdvisorOptions options, AdvisorModel ask, string? workspace = null, string? guidance = null,
        Action<AdvisorSignal>? observer = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(ask);
        lock (_gate)
            return new(this, options.Validate(), ask, workspace, guidance, observer, _lifetime.Token);
    }

    /// <summary>Forget the plan and allowance, stop outstanding calls and clear the optional scoped transcript.</summary>
    public void Reset() => Clear(delete: false);

    /// <summary>Erase this chat's transcript instead of recording a reset.</summary>
    public void Forget() => Clear(delete: true);

    private void Clear(bool delete)
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            if (delete && TranscriptPath != null) TranscriptStore.Delete(TranscriptPath);
            old = _lifetime;
            _lifetime = new();
            _entries.Clear();
            _plan = "";
            _consults = _characters = 0;
            _writeFailed = !delete && TranscriptPath != null && !TranscriptStore.TryWrite(TranscriptPath, Snapshot());
        }
        _ = EndAsync(old);
    }

    private static async Task EndAsync(CancellationTokenSource old)
    {
        try { await old.CancelAsync().ConfigureAwait(false); }
        catch (Exception) { }
        finally { old.Dispose(); }
    }

    internal void EnsureCurrent(CancellationToken lifetime)
    {
        lock (_gate)
            if (_lifetime.Token != lifetime)
                throw new OperationCanceledException("The Advisor session ended.", lifetime);
    }

    internal int ReserveConsult(int maximum, CancellationToken lifetime)
    {
        lock (_gate)
        {
            EnsureCurrent(lifetime);
            return _consults >= maximum ? 0 : ++_consults;
        }
    }

    internal void Record(AdvisorDecision decision, string prompt, string? question, CancellationToken lifetime)
    {
        var entry = new AdvisorExchange(Clock.GetUtcNow(), decision.Purpose, decision.Verdict,
            AdvisorPrompts.Clean(prompt, 4096), AdvisorPrompts.Clean(decision.Text, 8192), decision.Attempts,
            decision.Model == null ? null : AdvisorPrompts.Clean(decision.Model, 128), decision.Usage,
            question == null ? null : AdvisorPrompts.Clean(question, 2048), decision.Trigger);
        lock (_gate)
        {
            EnsureCurrent(lifetime);
            if (decision.Purpose == AdvisorPurpose.Plan && decision.Inject)
                _plan = decision.Text;
            _entries.Enqueue(entry);
            _characters += Size(entry);
            while (_entries.Count > 64 || _characters > 128 * 1024)
                _characters -= Size(_entries.Dequeue());
            _writeFailed = TranscriptPath != null && !TranscriptStore.TryWrite(TranscriptPath, Snapshot());
        }
    }

    private AdvisorTranscript Snapshot() => new(AgentId, ChatId, _plan, _consults, Array.AsReadOnly(_entries.ToArray()));

    private static int Size(AdvisorExchange entry) => entry.Prompt.Length + entry.Text.Length +
        (entry.Model?.Length ?? 0) + (entry.Question?.Length ?? 0);
}
