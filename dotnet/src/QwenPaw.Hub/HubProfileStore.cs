namespace QwenPaw.Hub;

/// <summary>Only stable identities and administrator policy survive process restarts.</summary>
internal sealed class HubProfileStore : IDisposable
{
    private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly HubDatabase _db;
    private readonly string _parent;
    private readonly FileStream _owner;

    internal HubProfileStore(HubDatabase db)
    {
        _db = db;
        _parent = Path.Combine(db.Root, "profiles");
        EnsurePrivate(_parent, create: true);
        var owner = new FileInfo(Path.Combine(_parent, "profiles.lock"));
        RejectLink(owner);
        _owner = owner.Open(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal IEnumerable<HubProfile> Load()
    {
        using var db = _db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS hub_profiles (
                user_id TEXT PRIMARY KEY NOT NULL REFERENCES hub_users(user_id),
                profile_id TEXT UNIQUE NOT NULL,
                disabled INTEGER NOT NULL DEFAULT 0 CHECK (disabled IN (0, 1))
            );
            SELECT user_id, profile_id, disabled FROM hub_profiles;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string id = reader.GetString(1);
            if (!Guid.TryParseExact(id, "N", out var guid) || guid.ToString("N") != id)
                throw new HubException(500, "unsafe_profile_id");
            bool disabled = reader.GetBoolean(2);
            yield return new HubProfile(reader.GetString(0), id, disabled, disabled ? "disabled" : "stopped", 0);
        }
    }

    internal HubProfile Create(string userId)
    {
        string id = Guid.NewGuid().ToString("N");
        using var db = _db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO hub_profiles (user_id, profile_id) VALUES ($user, $id)";
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        return new HubProfile(userId, id, false, "stopped", 0);
    }

    internal void SetDisabled(HubProfile profile, bool disabled)
    {
        using var db = _db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE hub_profiles SET disabled = $disabled
            WHERE user_id = $user AND profile_id = $id
            """;
        command.Parameters.AddWithValue("$disabled", disabled);
        command.Parameters.AddWithValue("$user", profile.UserId);
        command.Parameters.AddWithValue("$id", profile.ProfileId);
        if (command.ExecuteNonQuery() != 1)
            throw new HubException(500, "missing_profile");
    }

    internal string Root(string profileId, bool create)
    {
        // The trusted host owns all ancestors. The runtime receives only this
        // generated child path, never a path component supplied by the user.
        for (DirectoryInfo? ancestor = new(_db.Root); ancestor != null; ancestor = ancestor.Parent)
            RejectLink(ancestor);
        EnsurePrivate(_parent, create: false);
        string root = Path.Combine(_parent, profileId);
        EnsurePrivate(root, create);
        return root;
    }

    private static void EnsurePrivate(string path, bool create)
    {
        RejectLink(new DirectoryInfo(path));
        if (create)
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(path);
            else
                Directory.CreateDirectory(path, Owner);
        }
        var dir = new DirectoryInfo(path);
        RejectLink(dir);
        if (!dir.Exists || !OperatingSystem.IsWindows() && File.GetUnixFileMode(path) != Owner)
            throw new HubException(503, "unsafe_profile_directory");
    }

    private static void RejectLink(FileSystemInfo path)
    {
        if (path.LinkTarget != null || path.Exists && path.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new HubException(503, "unsafe_profile_directory");
    }

    public void Dispose() => _owner.Dispose();
}
