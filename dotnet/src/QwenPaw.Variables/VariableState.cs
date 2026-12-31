using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Variables;

public sealed record VariableInfo(string Name, bool AllowShell);
public sealed record VariableSnapshot(long Revision, IReadOnlyList<VariableInfo> Variables);

/// <summary>One revision of the private catalog. Plaintext buffers live only for this operation.</summary>
internal sealed class VariableState(long revision) : IDisposable
{
    internal sealed record Entry(string Name, byte[] Value, bool AllowShell);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    internal bool Changed { get; private set; }
    internal long Revision => Changed ? checked(revision + 1) : revision;

    internal VariableSnapshot Snapshot()
    {
        var visible = Ordered().Select(e => new VariableInfo(e.Name, e.AllowShell)).ToArray();
        return new(Revision, Array.AsReadOnly(visible));
    }

    private IOrderedEnumerable<Entry> Ordered() =>
        entries.Values.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase);

    internal string? Read(string name) =>
        entries.TryGetValue(name, out var item) ? Encoding.UTF8.GetString(item.Value) : null;

    internal void Set(string name, string value, bool? allowShell)
    {
        entries.TryGetValue(name, out var existing);
        if (existing != null && existing.Name != name)
            throw new ArgumentException("The variable name conflicts with the spelling of an existing name.", nameof(name));
        if (existing == null && entries.Count >= VariablePolicy.MaxCount)
            throw new ArgumentException("An agent may store up to 128 variables.");
        bool selected = allowShell ?? existing?.AllowShell ?? false;
        byte[] bytes = VariablePolicy.Encode(value);
        if (existing != null)
        {
            if (selected == existing.AllowShell && CryptographicOperations.FixedTimeEquals(existing.Value, bytes))
            {
                CryptographicOperations.ZeroMemory(bytes);
                return;
            }
            CryptographicOperations.ZeroMemory(existing.Value);
        }
        entries[name] = new(name, bytes, selected);
        Changed = true;
    }

    internal void Delete(IEnumerable<string> names)
    {
        foreach (string name in names)
            if (entries.Remove(name, out var old))
            {
                CryptographicOperations.ZeroMemory(old.Value);
                Changed = true;
            }
    }

    internal void Select(HashSet<string> names)
    {
        if (names.Any(n => !entries.ContainsKey(n)))
            throw new ArgumentException("A selected variable is unavailable.", nameof(names));
        foreach (var item in entries.Values.ToArray())
        {
            bool selected = names.Contains(item.Name);
            if (selected == item.AllowShell) continue;
            entries[item.Name] = item with { AllowShell = selected };
            Changed = true;
        }
    }

    internal ShellVariables Shell(HashSet<string>? requested)
    {
        if (requested != null && requested.Any(n => !entries.TryGetValue(n, out var entry) || !entry.AllowShell))
            throw new UnauthorizedAccessException("A requested shell variable is unavailable or has not been selected.");
        return new ShellVariables(Revision, Ordered().Where(e => e.AllowShell &&
            (requested == null || requested.Contains(e.Name))));
    }

    private int PayloadSize()
    {
        int bytes = 10, selected = 0, shellBytes = 0;
        foreach (var e in entries.Values)
        {
            bytes += 4 + e.Name.Length + e.Value.Length;
            if (e.AllowShell)
            {
                selected++;
                shellBytes += e.Name.Length + e.Value.Length + 2;
            }
        }
        if (bytes > VariablePolicy.MaxStoredBytes)
            throw new ArgumentException("The variable catalog exceeds 256 KiB.");
        if (selected > VariablePolicy.MaxSelected || shellBytes > VariablePolicy.MaxShellBytes)
            throw new ArgumentException("Select at most 32 shell variables totalling up to 24 KiB.");
        return bytes;
    }

    internal byte[] Encode()
    {
        byte[] plaintext = new byte[PayloadSize()];
        Span<byte> data = plaintext;
        BinaryPrimitives.WriteInt64LittleEndian(data, Revision);
        BinaryPrimitives.WriteUInt16LittleEndian(data[8..], (ushort)entries.Count);
        data = data[10..];
        foreach (var entry in Ordered())
        {
            data[0] = (byte)entry.Name.Length;
            data[1] = entry.AllowShell ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(data[2..], (ushort)entry.Value.Length);
            Encoding.ASCII.GetBytes(entry.Name, data[4..]);
            entry.Value.CopyTo(data[(4 + entry.Name.Length)..]);
            data = data[(4 + entry.Name.Length + entry.Value.Length)..];
        }
        return plaintext;
    }

    internal static VariableState Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10) throw new InvalidDataException();
        long revision = BinaryPrimitives.ReadInt64LittleEndian(data);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
        if (revision <= 0 || count > VariablePolicy.MaxCount) throw new InvalidDataException();
        data = data[10..];
        var state = new VariableState(revision);
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (data.Length < 4 || data[1] > 1) throw new InvalidDataException();
                int length = data[0], size = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
                bool selected = data[1] == 1;
                data = data[4..];
                if (length + size > data.Length) throw new InvalidDataException();
                string name = Encoding.ASCII.GetString(data[..length]);
                if (!VariablePolicy.Allowed(name) || state.entries.ContainsKey(name))
                    throw new InvalidDataException();
                byte[] value = data.Slice(length, size).ToArray();
                state.entries.Add(name, new(name, value, selected));
                if (!VariablePolicy.ValidBytes(value)) throw new InvalidDataException();
                data = data[(length + size)..];
            }
            if (!data.IsEmpty) throw new InvalidDataException();
            state.PayloadSize();
            return state;
        }
        catch
        {
            state.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var entry in entries.Values) CryptographicOperations.ZeroMemory(entry.Value);
        entries.Clear();
    }
}
