using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.Checkpoints;

public sealed partial class WorkspaceCheckpoints
{
    private const string StateFile = ".native-checkpoints-v1.json";
    private const string AutoLabel = "Auto checkpoint after response";
    private const int StateLimit = 8 * 1024 * 1024;

    private sealed record History(int Version, string Scope, CheckpointOptions Options, string? HeadId,
        Dictionary<string, string> Parents, HashSet<string> AutomaticIds, string? Pending = null,
        [property: JsonIgnore] string? Revision = null);

    private static readonly JsonSerializerOptions SettingsJson = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    private static void ValidateOptions(CheckpointOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.KeepCount is < 0 or > 1_000_000 || options.KeepDays is < 0 or > 36_500 ||
            options.PreRestoreDays is < 0 or > 36_500 || options.MaxAutomatic is < 1 or > 10_000 ||
            !double.IsFinite(options.DebounceSeconds) || options.DebounceSeconds is < 0 or > 300)
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid automatic checkpoint retention or debounce period.");
    }

    private History EmptyHistory() => new(1, scope, new(), null, new(StringComparer.Ordinal), new(StringComparer.Ordinal));

    private async Task<History> ReadHistoryAsync(CheckpointLease mutex, CancellationToken token)
    {
        var path = Path.Combine(mutex.Directory, StateFile);
        if (!WorkspaceFiles.CheckFile(path)) return EmptyHistory();
        await using var file = WorkspaceFiles.OpenRead(path);
        if (file.Length is < 1 or > StateLimit) throw new InvalidDataException("Invalid checkpoint settings length.");
        byte[] bytes = new byte[file.Length];
        await file.ReadExactlyAsync(bytes, token);
        if (file.ReadByte() != -1) throw new InvalidDataException("Checkpoint settings changed while being read.");
        try
        {
            var state = JsonSerializer.Deserialize<History>(bytes, SettingsJson);
            if (state is not { Version: 1 } || state.Scope != scope ||
                (state.HeadId != null && !CheckpointArchive.IsDigest(state.HeadId)) ||
                (state.Pending != null && !Guid.TryParseExact(state.Pending, "N", out _)) ||
                state.Parents.Any(p => !CheckpointArchive.IsDigest(p.Key) || !CheckpointArchive.IsDigest(p.Value) || p.Key == p.Value) ||
                state.AutomaticIds.Count > 10_000 || state.AutomaticIds.Any(id => !CheckpointArchive.IsDigest(id)))
                throw new InvalidDataException("Invalid checkpoint settings or session.");
            ValidateOptions(state.Options);
            return state with { Revision = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Invalid checkpoint settings.", ex);
        }
    }

    private async Task WriteHistoryAsync(CheckpointLease mutex, History state, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        mutex.VerifyLocation();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state, SettingsJson);
        if (bytes.Length > StateLimit) throw new InvalidOperationException("Checkpoint history metadata is full.");
        string destination = Path.Combine(mutex.Directory, StateFile);
        string temporary = Path.Combine(mutex.Directory, $"{Guid.NewGuid():N}.tmp");
        var output = WorkspaceFiles.CreatePrivateFile(temporary);
        try
        {
            await using (output)
            {
                await output.WriteAsync(bytes, token);
                output.Flush(flushToDisk: true);
            }
            if ((await ReadHistoryAsync(mutex, token)).Revision != state.Revision)
                throw new InvalidOperationException("Checkpoint settings changed. Refresh and retry.");
            token.ThrowIfCancellationRequested();
            mutex.VerifyLocation();
            File.Move(temporary, destination, overwrite: state.Revision != null);
        }
        finally { File.Delete(temporary); }
    }

    private static History Register(History state, CheckpointInfo checkpoint, bool automatic = false)
    {
        if (state.HeadId != null) state.Parents[checkpoint.Id] = state.HeadId;
        if (automatic) state.AutomaticIds.Add(checkpoint.Id);
        return state with { HeadId = checkpoint.Id, Pending = null };
    }

    public async Task<CheckpointOptions> GetOptionsAsync(CancellationToken cancellationToken = default)
    {
        await using var mutex = Acquire(cancellationToken);
        return (await ReadHistoryAsync(mutex, cancellationToken)).Options;
    }

    public async Task<CheckpointOptions> SetOptionsAsync(CheckpointOptions options,
        CancellationToken cancellationToken = default)
    {
        ValidateOptions(options);
        await using var mutex = Acquire(cancellationToken);
        var state = await ReadHistoryAsync(mutex, cancellationToken);
        await WriteHistoryAsync(mutex, state with { Options = options, Pending = null }, cancellationToken);
        return options;
    }
}
