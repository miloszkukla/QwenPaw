using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Local;
using QwenPaw.Providers;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task AgentsAsync(string[] args)
    {
        switch (args)
        {
            case [] or ["list"]:
                Json(Store.Agents());
                return;
            case ["use", var id]:
                host.SelectAgent(id);
                Json(host.CurrentAgent);
                return;
            case ["add", var id, var name, var provider, .. var words]:
                host.SaveAgent(new(id, name, words.Length > 0 ? string.Join(" ", words) : PawHost.DefaultInstructions,
                    provider), create: true);
                Json(host.Agent(id));
                return;
            case ["model", var id]:
                host.SaveAgent(Agent with { ProviderId = id, FallbackProviderId = null });
                Json(Agent);
                return;
            case ["shell", var value]:
                host.SaveAgent(Agent with { ShellEnabled = On(value) });
                Json(Agent);
                return;
            case ["tools", var value]:
                host.SaveAgent(Agent with { ToolsEnabled = On(value) });
                Json(Agent);
                return;
            case ["delete", var id, "--confirm"] when id != "default" && Store.Agents().Count > 1:
                await host.DeleteAgentAsync(id);
                return;
            default: throw new ArgumentException("See qwenpaw help for agent management.");
        }
    }

    private async Task ProvidersAsync(string[] args)
    {
        switch (args)
        {
            case [] or ["list"]:
                Json(Store.Providers());
                return;
            case ["catalog"]:
                Json(ModelRouter.Templates.Select(p => new { p.Id, p.Name, p.Kind, p.Model, models = ProviderCatalog.Models(p.Id) }));
                return;
            case ["install"]:
                var files = await host.Models.Installer.InstallAsync(new InstallProgress(), token);
                Json(files);
                return;
            case ["local", .. var local]:
                await LocalLibraryAsync(local);
                return;
            case ["threads"] or ["threads", _]:
                if (args.Length == 2) host.SetLocalThreads(args[1] == "auto" ? 0 : int.Parse(args[1]));
                Json(new { automatic = host.LocalThreads == 0, configured = host.LocalThreads,
                    recommended = LocalModelServer.RecommendedThreads(), running = host.Models.RunningThreads });
                return;
            case ["test", var id, .. var checks]:
                await CheckModelAsync(id, [.. checks]);
                return;
            case ["discover", var id]:
                Json(await host.Models.ListModelsAsync(Agent.Id, host.Provider(id), token));
                return;
            case ["parameters", var id, .. var patch] when patch.Length <= 1:
                var provider = host.Provider(id);
                if (patch.Length == 1) host.SaveProvider(GenerationParameters.Apply(provider, patch[0]));
                Print(GenerationParameters.Describe(host.Provider(id)));
                return;
            case ["use", var id]:
                await AgentsAsync(["model", id]);
                return;
            case ["preset", var id, .. var model] when model.Length <= 1:
                var preset = ModelRouter.Templates.FirstOrDefault(p => p.Id == id)
                    ?? throw new ArgumentException("Unknown preset. See models catalog.");
                host.SaveProvider(preset with { Model = model.FirstOrDefault() ?? preset.Model });
                Json(host.Provider(id));
                return;
            case ["add", var id, var kind, var url, var model, .. var key] when key.Length <= 1:
                if (!Enum.TryParse<ProviderKind>(kind, true, out var type) || !Enum.IsDefined(type))
                    throw new ArgumentException("Choose OpenAI, Responses, Anthropic, Gemini, Ollama or Codex.");
                host.SaveProvider(new(id, id, type, url, model, key.FirstOrDefault()));
                Json(host.Provider(id));
                return;
            default: throw new ArgumentException("See qwenpaw help for providers.");
        }
    }

    private async Task LocalLibraryAsync(string[] args)
    {
        var library = host.Models.Library;
        switch (args)
        {
            case [] or ["list"]:
                Json(new { runtimeInstalled = library.IsRuntimeInstalled,
                    models = library.List().Select(entry => new { providerId = ModelRouter.GgufProfile(entry).Id, entry }) });
                return;
            case ["add", var alias, var path, .. var rest]:
                var digest = rest switch
                {
                    [] => null,
                    ["--sha256", var hash] => hash,
                    _ => throw new ArgumentException("Supply an optional --sha256 digest for the selected file.")
                };
                Json(await host.RegisterGgufAsync(alias, Path.GetFullPath(path), digest, new InstallProgress(), token));
                return;
            case ["validate", var alias]:
                Json(await library.ValidateAsync(alias, new InstallProgress(), token));
                return;
            case ["install-runtime", var alias]:
                await library.InstallRuntimeAsync(alias, new InstallProgress(), token);
                Json(new { runtimeInstalled = library.IsRuntimeInstalled });
                return;
            case ["forget", var alias, "--confirm"]:
                await host.ForgetGgufAsync(alias, library.Get(alias).Revision, token);
                Print("Removed the reference. The original model file is unchanged.");
                return;
            default:
                throw new ArgumentException("Use models local list, add, validate, install-runtime or forget <alias> --confirm.");
        }
    }

    private sealed class InstallProgress : IProgress<LocalProgress>
    {
        private string _last = "";

        public void Report(LocalProgress value)
        {
            string label = $"{value.Stage} · {(int)(value.Fraction * 100)}%";
            if (_last != label) Console.Error.WriteLine(_last = label);
        }
    }
}
