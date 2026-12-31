using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Runtime;

internal static class RunLease
{
    // A lock file remains on disk so two processes can never lock different inodes for
    // one chat. OS handle ownership, not the file's existence, indicates a live writer.
    public static FileStream? TryAcquire(string profile, string chatId)
    {
        var path = Path.Combine(profile, "locks");
        Directory.CreateDirectory(path);
        string name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(chatId)));
        try
        {
            return File.Open(Path.Combine(path, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }
}

/// <summary>Allow concurrent runs and block checkpoint restoration while they use an agent's files.</summary>
public static class WorkspaceLease
{
    public static FileStream Acquire(string profile, string agentId, bool exclusive = false)
    {
        var path = Path.Combine(profile, "locks");
        Directory.CreateDirectory(path);
        string name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(agentId)));
        try
        {
            return File.Open(Path.Combine(path, "workspace-" + name), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, exclusive ? FileShare.None : FileShare.ReadWrite);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("The workspace is busy. Wait for the active operation to finish.", ex);
        }
    }
}
