using System.Security.Cryptography;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Variables;
using QwenPaw.Web;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    public const string VariablesKeyName = "QWENPAW_VARIABLES_KEY";
    internal Func<string?> VariablesKey { get; init; } = () => Environment.GetEnvironmentVariable(VariablesKeyName);
    public bool VariablesConfigured => !string.IsNullOrWhiteSpace(VariablesKey());

    public VariableStore OpenVariables(string agentId)
    {
        var id = Agent(agentId).Id;
        Span<byte> key = stackalloc byte[32];
        try
        {
            if (!Convert.TryFromBase64String(VariablesKey() ?? "", key, out int size) || size != key.Length)
                throw new InvalidOperationException($"Set {VariablesKeyName} to a Base64-encoded 32-byte key outside the profile.");
            // A re-created agent with the same public name gets a new identity.
            var identity = Store.VariableScope(id);
            byte[] copy = key.ToArray();
            try { return new(Path.Combine(Root, "variables"), identity, copy); }
            finally { CryptographicOperations.ZeroMemory(copy); }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private async Task<ShellPreparation?> PrepareShellAsync(ChatSpec chat, CancellationToken token)
    {
        if (!VariablesConfigured || chat is not { Channel: "console", Source: "chat", UserId: "local" }) return null;
        using var variables = OpenVariables(chat.AgentId);
        var reviewed = await variables.ListAsync(token).ConfigureAwait(false);
        var names = reviewed.Variables.Where(v => v.AllowShell).Select(v => v.Name).ToArray();
        if (names.Length == 0) return null;
        var workspace = Workspace(chat.AgentId);
        return new("This command and its child processes can read " + string.Join(", ", names) +
            ". Only allow commands you trust with those values.", async (call, ct) =>
        {
            using var store = OpenVariables(chat.AgentId);
            using var selected = await store.ShellAsync(ct).ConfigureAwait(false);
            if (selected.Revision != reviewed.Revision || !selected.Names.SequenceEqual(names, StringComparer.Ordinal))
                return new(Role.Tool, "The variable selection changed. Review the command again.", IsError: true);
            return await workspace.ExecuteWithVariablesAsync(call, selected, ct).ConfigureAwait(false);
        });
    }

    public static string SearchKeyName(SearchProvider provider) => Enum.IsDefined(provider)
        ? provider.ToString().ToUpperInvariant() + "_API_KEY"
        : throw new ArgumentOutOfRangeException(nameof(provider));

    internal async Task<string?> ResolveSearchKeyAsync(ChatSpec chat, WebOptions options, string variable, CancellationToken token)
    {
        if (!options.PrivateSearchKey || variable != SearchKeyName(options.Provider) ||
            chat is not { Channel: "console", Source: "chat", UserId: "local" } ||
            !options.SearchEnabled || WebOptions(chat.AgentId) != options)
            throw new InvalidOperationException("The private search key is unavailable for this request.");
        using var variables = OpenVariables(chat.AgentId);
        string? value = await variables.ReadAsync(variable, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException($"Set {variable} in Workspace → Variables.");
        return value;
    }
}
