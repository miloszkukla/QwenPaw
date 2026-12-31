using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.Scheduling;

// The scheduler serializes access. Publish the entire new snapshot before exposing
// it in memory so an I/O failure cannot advance a job past an unrecorded claim.
internal sealed class JobStore : IDisposable
{
    private sealed record Snapshot(int Version, StoredJob[] Jobs);

    private static readonly JsonSerializerOptions Options = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<JobTrigger>(), new JsonStringEnumConverter<JobStatus>() }
    };

    private readonly string _path;
    private readonly FileStream _lease;
    private Dictionary<string, StoredJob> _jobs = new();

    internal IEnumerable<StoredJob> Jobs => _jobs.Values;
    internal StoredJob? Find(string id) => _jobs.GetValueOrDefault(id);

    internal JobStore(string stateFile, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateFile);
        _path = Path.GetFullPath(stateFile);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _lease = File.Open(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (!File.Exists(_path))
                return;
            var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(_path), Options);
            if (snapshot?.Version != 1)
                throw new InvalidDataException("Unsupported scheduler state version.");

            bool recovered = false;
            foreach (var item in snapshot.Jobs)
            {
                if (item == null)
                    throw new InvalidDataException("Missing scheduler entry.");
                item.Job.Validate();
                var current = item;
                if (item.Running is { } interrupted)
                {
                    current = item.Append(interrupted with
                    {
                        Status = JobStatus.Cancelled,
                        Error = "Scheduler stopped before completion was recorded.",
                        FinishedAt = now
                    }) with { Running = null };
                    recovered = true;
                }
                _jobs.Add(item.Job.Id, current);
            }
            if (recovered)
                Save(_jobs);
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    internal void Update(StoredJob job) =>
        Save(new Dictionary<string, StoredJob>(_jobs) { [job.Job.Id] = job });

    internal void Delete(string id)
    {
        var next = new Dictionary<string, StoredJob>(_jobs);
        next.Remove(id);
        Save(next);
    }

    private void Save(Dictionary<string, StoredJob> next)
    {
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, new Snapshot(1, [.. next.Values]), Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            _jobs = next;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Dispose() => _lease.Dispose();
}
