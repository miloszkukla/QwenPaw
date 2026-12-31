using QwenPaw.Core;

namespace QwenPaw.Modes;

/// <summary>The named handle marks a runner as present without holding a thread-affine lock across awaits.</summary>
internal sealed class ModeRunner : IDisposable
{
    private const string Prefix = "QwenPaw.Modes.Run.";
    private readonly Mutex _presence;

    internal ModeRunner()
    {
        _presence = new Mutex(false, Prefix + Id, ProfileSynchronization.Scope);
    }

    internal string Id { get; } = Guid.NewGuid().ToString("N");

    internal static bool Alive(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return false;
        if (!Mutex.TryOpenExisting(Prefix + id, ProfileSynchronization.Scope, out var presence)) return false;
        presence.Dispose();
        return true;
    }

    public void Dispose() => _presence.Dispose();
}
