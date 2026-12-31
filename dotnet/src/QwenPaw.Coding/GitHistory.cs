using System.Globalization;

namespace QwenPaw.Coding;

public sealed partial class GitProject
{
    public Task<IReadOnlyList<BranchInfo>> BranchesAsync(CancellationToken cancellationToken = default) =>
        InProjectAsync<IReadOnlyList<BranchInfo>>(cancellationToken, async () =>
        {
            string output = await GitAsync(["for-each-ref", "--sort=refname",
                "--format=%(refname)%00%(HEAD)%00%(symref)", "refs/heads", "refs/remotes"],
                cancellationToken).ConfigureAwait(false);
            var results = new List<BranchInfo>();
            foreach (string row in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] fields = row.TrimEnd('\r').Split('\0');
                if (fields.Length != 3 || fields[2].Length != 0)
                    continue;
                bool remote = fields[0].StartsWith("refs/remotes/", StringComparison.Ordinal);
                string name = fields[0][(remote ? "refs/remotes/".Length : "refs/heads/".Length)..];
                results.Add(new(name, fields[1] == "*", remote));
            }
            return results;
        });

    public Task<IReadOnlyList<CommitInfo>> HistoryAsync(int limit = 20, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(limit));
        return InProjectAsync(cancellationToken, () => ReadHistoryAsync(limit, cancellationToken));
    }

    private async Task<IReadOnlyList<CommitInfo>> ReadHistoryAsync(int limit, CancellationToken token)
    {
        string head = await HeadAsync(token).ConfigureAwait(false);
        if (head.Length == 0)
            return [];
        string output = await GitAsync(["log", "-z", "--no-show-signature", "--encoding=UTF-8",
            "--format=%H%x00%an%x00%aI%x00%s", $"-n{limit}", head, "--"], token).ConfigureAwait(false);
        string[] fields = output.Split('\0');
        var result = new List<CommitInfo>();
        for (int i = 0; i + 3 < fields.Length; i += 4)
        {
            if (!DateTimeOffset.TryParse(fields[i + 2], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new InvalidDataException("A commit has an invalid timestamp.");
            result.Add(new(fields[i], fields[i + 1], date, fields[i + 3]));
        }
        return result;
    }

    private static readonly string[] DiffOptions =
        ["--no-ext-diff", "--no-textconv", "--no-color", "--ignore-submodules=dirty"];

    public Task<string> DiffAsync(string? path = null, bool staged = false, bool untracked = false,
        CancellationToken cancellationToken = default) =>
        InProjectAsync(cancellationToken, async () =>
        {
            if (path != null)
                ProjectPaths.FilePath(Root, path);
            if (untracked)
            {
                if (path == null || staged)
                    throw new ArgumentException("Select one untracked file for the new-file diff.");
                var status = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
                if (!status.Changes.Any(x => x.Path == path && x.Status == "?"))
                    throw new InvalidOperationException("The selected file is no longer untracked.");
                return await GitAsync(["diff", "--no-index", .. DiffOptions, "--", GitRunner.NullDevice, $"./{path}"],
                    cancellationToken, allowOne: true).ConfigureAwait(false);
            }
            var args = new List<string> { "diff" };
            args.AddRange(DiffOptions);
            if (staged)
                args.Add("--cached");
            args.Add("--");
            if (path != null)
                args.Add(path);
            return await GitAsync(args.ToArray(), cancellationToken).ConfigureAwait(false);
        });

    public Task<string> CommitDiffAsync(string hash, CancellationToken cancellationToken = default)
    {
        if (hash.Length is < 7 or > 64 || !hash.All(char.IsAsciiHexDigit))
            throw new ArgumentException("A commit hash requires 7 to 64 hexadecimal characters.", nameof(hash));
        return InProjectAsync(cancellationToken, () => GitAsync(
            ["show", "--format=", "--no-show-signature", .. DiffOptions, $"{hash}^{{commit}}", "--"], cancellationToken));
    }
}
