namespace QwenPaw.Variables;

/// <summary>Private per-agent variables. Supply a dedicated directory and an external 32-byte key.</summary>
public sealed class VariableStore(string directory, string agentId, byte[] key) : IDisposable
{
    private readonly VariableFile file = new(directory, agentId, key);

    public static bool IsNameAllowed(string? name) => VariablePolicy.Allowed(name);

    public Task<VariableSnapshot> ListAsync(CancellationToken cancellationToken = default) =>
        file.AccessAsync(null, s => s.Snapshot(), cancellationToken);

    /// <summary>Privileged host lookup for an explicitly authorized connector. Never return this to a model.</summary>
    public Task<string?> ReadAsync(string name, CancellationToken cancellationToken = default)
    {
        VariablePolicy.Name(name);
        return file.AccessAsync(null, s => s.Read(name), cancellationToken);
    }

    /// <summary>New names default to private. A null flag preserves an existing selection.</summary>
    public Task<VariableSnapshot> SetAsync(string name, string value, bool? allowShell = null,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        VariablePolicy.Name(name);
        return file.AccessAsync(expectedRevision, state =>
        {
            state.Set(name, value, allowShell);
            return state.Snapshot();
        }, cancellationToken);
    }

    /// <summary>Merge a batch atomically, retaining shell selections for existing names.</summary>
    public Task<VariableSnapshot> UpdateAsync(IReadOnlyDictionary<string, string> values,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        SaveBatchAsync(values, false, expectedRevision, cancellationToken);

    /// <summary>Replace the list explicitly against a reviewed revision. Omitted names are removed.</summary>
    public Task<VariableSnapshot> ReplaceAsync(IReadOnlyDictionary<string, string> values,
        long expectedRevision, CancellationToken cancellationToken = default) =>
        SaveBatchAsync(values, true, expectedRevision, cancellationToken);

    private Task<VariableSnapshot> SaveBatchAsync(IReadOnlyDictionary<string, string> values, bool replace,
        long? expectedRevision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        var items = values.Take(VariablePolicy.MaxCount + 1).ToArray();
        var names = VariablePolicy.Names(items.Select(p => p.Key), VariablePolicy.MaxCount);
        return file.AccessAsync(expectedRevision, state =>
        {
            if (replace)
                state.Delete(state.Snapshot().Variables.Select(v => v.Name).Where(name => !names.Contains(name)));
            foreach (var (name, value) in items) state.Set(name, value, null);
            return state.Snapshot();
        }, cancellationToken);
    }

    public Task<VariableSnapshot> DeleteAsync(string name, long? expectedRevision = null,
        CancellationToken cancellationToken = default) => DeleteManyAsync([name], expectedRevision, cancellationToken);

    public Task<VariableSnapshot> DeleteManyAsync(IEnumerable<string> names, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        var selected = VariablePolicy.Names(names, VariablePolicy.MaxCount);
        return file.AccessAsync(expectedRevision, state =>
        {
            state.Delete(selected);
            return state.Snapshot();
        }, cancellationToken);
    }

    /// <summary>Replace the shell allowlist. An empty selection revokes all future shell access.</summary>
    public Task<VariableSnapshot> SelectShellAsync(IEnumerable<string> names, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        var selected = VariablePolicy.Names(names, VariablePolicy.MaxSelected);
        return file.AccessAsync(expectedRevision, state =>
        {
            state.Select(selected);
            return state.Snapshot();
        }, cancellationToken);
    }

    public Task<ShellVariables> ShellAsync(CancellationToken cancellationToken = default) =>
        file.AccessAsync(null, s => s.Shell(null), cancellationToken);

    /// <summary>Constrain a run to an approved subset, such as a skill's declared requirements.</summary>
    public Task<ShellVariables> ShellForAsync(IEnumerable<string> names, CancellationToken cancellationToken = default)
    {
        var requested = VariablePolicy.Names(names, VariablePolicy.MaxSelected);
        return file.AccessAsync(null, s => s.Shell(requested), cancellationToken);
    }

    public void Dispose() => file.Dispose();
}
