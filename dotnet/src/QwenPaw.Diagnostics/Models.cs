using System.Text.Json;
using QwenPaw.Authorization;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Local;
using QwenPaw.Providers;

namespace QwenPaw.Diagnostics;

internal sealed partial class Inspection
{
    private sealed record Login(OAuthOptions Options, bool Encrypted);

    private void CheckModels(string root, PawHost? host, Snapshot db, AgentProfile agent, ChatSpec? chat)
    {
        string selected = chat?.ProviderId ?? agent.ProviderId;
        var active = CheckProvider(root, host, db, agent.Id, selected, "model.active", "Model");
        if (agent.FallbackProviderId is { } id && id != selected && chat?.Source != "mobile")
        {
            var fallback = CheckProvider(root, host, db, agent.Id, id, "model.fallback", "Fallback model");
            if (fallback?.Kind == ProviderKind.Codex || active?.Kind == ProviderKind.Codex)
                Error("model.pair", "Model", "Codex cannot participate in automatic fallback.",
                    "Disable fallback or select two HTTP providers.");
        }
    }

    private ProviderProfile? CheckProvider(string root, PawHost? host, Snapshot db, string agentId, string id,
        string code, string area)
    {
        ProviderProfile? provider = null;
        Check(code, area, "The provider is missing or its model, endpoint, login or token limits are invalid.",
            "Review the model and login in Providers. Use a credential-free URL and reserve space for input.", () =>
            {
                PawHost.ValidateId(id);
                var p = db.Record<ProviderProfile>("SELECT payload FROM providers WHERE id=$id", id);
                if (p.Id != id || string.IsNullOrWhiteSpace(p.Name) || string.IsNullOrWhiteSpace(p.Model) ||
                    p.Model.StartsWith('-') || p.Model.Any(char.IsControl) ||
                    p.ContextSize is < 512 or > 32_000_000 || p.MaxTokens < 1 || p.MaxTokens >= p.ContextSize ||
                    p.Temperature is < 0 or > 2 || !Enum.IsDefined(p.Kind))
                    throw new InvalidDataException();
                ProviderGeneration.Validate(p);
                provider = p;
                if (p.RegisteredGguf)
                {
                    using var offline = new HttpClient(new OfflineHandler());
                    var library = host?.Models.Library ?? new LocalModelLibrary(new(Path.Combine(root, "models"), offline));
                    var entry = library.List().FirstOrDefault(model => model.Alias == p.Model);
                    if (entry == null || ModelRouter.GgufProfile(entry) != p || !library.IsRuntimeInstalled ||
                        LocalFiles.FileAt(entry.ModelPath)?.Length != entry.Size)
                        Warn(code, area, "The selected local file, registration or runtime is unavailable.",
                            "Review Local files in Models. Restore the original reference or choose another model.");
                    else
                        Pass(code, area, "The registered GGUF and runtime are present. Launch verifies their contents.");
                    return;
                }
                if (id == ModelRouter.Local.Id)
                {
                    if (p != ModelRouter.Local) throw new InvalidDataException();
                    if (LocalModelReady(root, host))
                        Pass(code, area, "Local model and server files are present.");
                    else
                        Warn(code, area, "The managed local model or server is unavailable.",
                            "Install the local model for this platform or select another provider.");
                    return;
                }
                if (p.Kind == ProviderKind.Codex)
                {
                    if (p.KeyVariable != null || p.BaseUrl != ModelRouter.Codex.BaseUrl)
                        throw new InvalidDataException();
                    if (Environment.GetEnvironmentVariable("CODEX_BINARY") is { Length: > 0 } path &&
                        Path.IsPathFullyQualified(path) && !LocalFiles.Executable(path))
                        Warn(code, area, "The configured Codex executable is unavailable.",
                            "Check the Codex installation and executable setting.");
                    else
                        Skip(code, area, "Codex configuration is valid. Executable startup and sign-in were not tested.");
                    return;
                }

                var endpoint = new Uri(p.BaseUrl, UriKind.Absolute);
                if (endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo != "" ||
                    endpoint.Fragment != "" || endpoint.Query != "" ||
                    endpoint.Scheme == "http" && !endpoint.IsLoopback && p.KeyVariable != null)
                    throw new InvalidDataException();
                if (HasLogin(db, agentId, p.Id, endpoint, false))
                {
                    if (p.Kind is not (ProviderKind.OpenAI or ProviderKind.Responses)) throw new InvalidDataException();
                    Skip(code, area, "The saved login matches this endpoint. Sign-in was not tested.");
                }
                else if (p.KeyVariable is { } variable && !CredentialPresent(variable, false))
                    Warn(code, area, "The model’s credential variable is missing or empty.",
                        "Set the configured variable for this process or choose another login.");
                else if (endpoint.Scheme == "http" && !endpoint.IsLoopback)
                    Warn(code, area, "The remote model uses unencrypted HTTP.", "Choose HTTPS or a loopback endpoint.");
                else
                    Pass(code, area, "Model configuration and token limits are valid.");
            });
        return provider;
    }

    private static bool CredentialPresent(string name, bool header)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 256 || char.IsAsciiDigit(name[0]) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') || ConnectorEnvironment.IsReserved(name))
            throw new InvalidDataException();
        var value = ConnectorEnvironment.Read(name);
        return !string.IsNullOrWhiteSpace(value) && (!header || value.All(c => c is >= ' ' and <= '~'));
    }

    private static bool HasLogin(Snapshot db, string agent, string source, Uri endpoint, bool connector)
    {
        var key = $"login:{agent}:{(connector ? "mcp" : "provider")}:{source}";
        if (db.Setting(key) is not { } json) return false;
        var login = JsonSerializer.Deserialize<Login>(json, PawHost.Json)?.Options?.Key;
        if (login == null || login.AgentId != agent || login.SourceId != source || !Enum.IsDefined(login.Purpose) ||
            (login.Purpose == OAuthPurpose.Mcp) != connector ||
            (connector ? login.Resource.AbsoluteUri != endpoint.AbsoluteUri :
                login.Resource.AbsoluteUri.TrimEnd('/') != endpoint.AbsoluteUri.TrimEnd('/')))
            throw new InvalidDataException();
        return true;
    }

    private static bool LocalModelReady(string root, PawHost? host)
    {
        if (host?.Models.HasCustomFiles == true) return host.Models.IsReady;
        if (host == null && Environment.GetEnvironmentVariable("QWENPAW_LLAMA_SERVER") is { Length: > 0 } server &&
            Environment.GetEnvironmentVariable("QWENPAW_GGUF") is { Length: > 0 } model)
            return LocalFiles.Executable(Path.GetFullPath(server)) && LocalFiles.FileAt(Path.GetFullPath(model)) is { Length: > 0 };

        string models = Path.Combine(root, "models");
        if (!LocalFiles.DirectoryExists(models)) return false;
        // The installer resolves the pinned release and file sizes. Only its metadata properties are read.
        using var offline = new HttpClient(new OfflineHandler());
        var installer = new LocalModelInstaller(models, offline);
        return installer.IsSupported && LocalFiles.DirectoryExists(Path.GetDirectoryName(installer.Location.ServerPath)!) &&
            LocalFiles.Executable(installer.Location.ServerPath) && installer.IsInstalled;
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
