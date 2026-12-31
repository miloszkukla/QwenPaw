using System.Text.Json;

namespace QwenPaw.Mailbox;

internal sealed class StateFile<T>(string directory, string name) where T : class, new()
{
    private static readonly Lock[] Locks = Enumerable.Range(0, 32).Select(_ => new Lock()).ToArray();
    private const int MaximumBytes = 32 * 1024 * 1024;
    private readonly string _path = Path.Combine(directory, name + ".json");

    internal T Read()
    {
        if (!File.Exists(_path))
            return new();
        using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length > MaximumBytes)
            throw new MailboxException("Mailbox state exceeds the size limit.");
        return JsonSerializer.Deserialize<T>(input) ?? throw new MailboxException("Mailbox state is unreadable.");
    }

    internal void Update(Action<T> update)
    {
        lock (Locks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(_path) % Locks.Length])
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(directory);
            else
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var lease = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            T current = Read();
            update(current);
            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var output = new FileStream(temp, options))
                {
                    JsonSerializer.Serialize(output, current);
                    if (output.Length > MaximumBytes)
                        throw new MailboxException("Mailbox state exceeds the size limit.");
                    output.Flush(flushToDisk: true);
                }
                File.Move(temp, _path, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
    }
}
