using QwenPaw.Host;
using QwenPaw.Market;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task SkillPoolAsync(List<string> args)
    {
        var apply = Option(args, "--apply");
        var expected = Option(args, "--replace");
        var pool = host.SharedSkills;
        void Require(string fingerprint)
        {
            if (apply != fingerprint) throw new InvalidOperationException("The review changed. Preview the operation again.");
        }
        if (apply == null && expected == null)
        {
            switch (args)
            {
                case ["list", .. var filter]:
                    Json(pool.List(string.Join(' ', filter)));
                    return;
                case ["show", var name]:
                    Json(pool.Inspect(name));
                    return;
                case ["history", var name]:
                    Json(pool.History(name));
                    return;
                case ["builtins"] or ["builtins", _]:
                    Json(pool.ListBuiltIns(args.Count == 2 ? args[1] : "en"));
                    return;
            }
        }
        if (args is ["sync", var skill, .. var targets] && expected == null)
        {
            var sync = host.ReviewDistribution(skill, targets, token);
            if (apply == null) Json(sync);
            else
            {
                Require(sync.Fingerprint);
                Json(host.Distribute(sync, token));
            }
            return;
        }
        if (args is ["remove", var removed] && expected == null)
        {
            var current = pool.Inspect(removed);
            if (apply == null) Json(new { action = "remove", current.Fingerprint, Skill = current });
            else
            {
                Require(current.Fingerprint);
                pool.Remove(current);
                Print("Removed from the pool. Agent copies are unchanged.");
            }
            return;
        }
        var preview = args switch
        {
            ["save", var file] => await PawHost.ReadPoolFileAsync(pool, file, expected, token),
            ["upload", var local] => pool.PreviewUpload(new(agentId, host.Workspace(agentId)), local, expected),
            ["builtin", var builtIn] => pool.PreviewBuiltIn(builtIn, "en", expected),
            ["builtin", var builtIn, var language] => pool.PreviewBuiltIn(builtIn, language, expected),
            ["rollback", var restored, var revision] => pool.PreviewRollback(restored, revision, expected),
            _ => throw new ArgumentException("See skills pool in qwenpaw help.")
        };
        if (apply == null) Json(preview);
        else
        {
            Require(preview.Fingerprint);
            Json(pool.Save(preview));
        }
    }
}
