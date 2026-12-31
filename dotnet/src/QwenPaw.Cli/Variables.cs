using QwenPaw.Host;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task VariablesAsync(string[] args)
    {
        if (args is ["status"])
        {
            Json(new { configured = host.VariablesConfigured, key_variable = PawHost.VariablesKeyName });
            return;
        }
        using var store = host.OpenVariables(Agent.Id);
        var current = await store.ListAsync(token);
        switch (args)
        {
            case [] or ["list"]:
                Json(current);
                return;
            case ["set", var name, .. var rest] when rest is [] or ["--stdin"]:
                if (args.Length == 2 && Console.IsInputRedirected)
                    throw new ArgumentException("Pass --stdin to read one secret line from redirected input.");
                if (!Variables.VariableStore.IsNameAllowed(name)) throw new ArgumentException("Choose a valid variable name.");
                string value = SecretInput.Read("New value for " + name, args.Length == 3, token, variable: true);
                Json(await store.SetAsync(name, value, expectedRevision: current.Revision, cancellationToken: token));
                return;
            case ["delete", .. var names] when names.Length > 0:
                Json(await store.DeleteManyAsync(names, current.Revision, token));
                return;
            case ["shell", "clear"]:
                Json(await store.SelectShellAsync([], current.Revision, token));
                return;
            case ["shell", "allow", .. var selected] when selected.Length > 0:
                Json(await store.SelectShellAsync(selected, current.Revision, token));
                return;
            default:
                throw new ArgumentException("Use env status, list, set NAME [--stdin], delete NAME…, shell allow NAME… or shell clear.");
        }
    }
}
