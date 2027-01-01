using Avalonia.Automation;
using Avalonia.Controls;
using QwenPaw.Core;
using QwenPaw.Harness;
using QwenPaw.Host;
using QwenPaw.Local;
using QwenPaw.Providers;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private Control ModelDownload(string title, long downloadBytes,
        Func<IProgress<LocalProgress>, CancellationToken, Task<LocalModelFiles>> installAsync)
    {
        CancellationTokenSource? active = null;
        var progress = new ProgressBar { IsVisible = false, Minimum = 0, Maximum = 1 };
        var indicator = Text($"{downloadBytes / 1e9:0.00} GB · Runs on this computer. The download includes llama.cpp.");
        var stop = ActionButton("Cancel download", () => active?.Cancel());
        stop.IsVisible = false;
        var install = ActionButton("Download model", async () =>
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
            active = source;
            progress.IsVisible = stop.IsVisible = true;
            try
            {
                var updates = new Progress<LocalProgress>(value =>
                {
                    if (active != source) return;
                    indicator.Text = $"{value.Stage} · {value.Fraction:P0}";
                    progress.Value = value.Fraction;
                });
                await installAsync(updates, source.Token);
                source.Token.ThrowIfCancellationRequested();
            }
            finally
            {
                active = null;
                progress.IsVisible = stop.IsVisible = false;
                if (source.IsCancellationRequested) indicator.Text = "Download stopped. You can resume it here.";
            }
            await ReloadAsync($"{title} installed.");
        }, "primary");
        var panel = Stack(Text(title, "section"), indicator, progress, Row(install, stop));
        panel.DetachedFromVisualTree += (_, _) => active?.Cancel();
        return panel;
    }

    private void Models()
    {
        switch (Tabs("Chat models", "Local files", "Context", "Embeddings", "Voice"))
        {
            case "Local files": LocalFiles(); return;
            case "Context": ContextSettings(); return;
            case "Embeddings": Embeddings(); return;
            case "Voice": Voice(); return;
        }
        var options = ModelRouter.Templates.Where(p => p.Id != ModelRouter.Local.Id).ToArray();
        var preset = Select(options.Select(p => p.Name), options[0].Name);
        var local = Host.Models;
        var installer = local.Installer;
        Add(Pair(Text("Model providers", "title"), ActionButton("Add provider", () => EditProviderAsync(null), "primary")));
        if (!local.IsReady)
            Add(Card(installer.IsSupported && !local.HasCustomFiles
                ? ModelDownload("QwenPaw-Flash 2B", installer.DownloadSize, installer.InstallAsync)
                : Text("Choose an existing llama-server executable and GGUF model for this platform.")));

        foreach (var p in Host.Store.Providers())
        {
            var chosen = _shell.Provider.Id == p.Id;
            var use = ActionButton(chosen ? "Selected" : "Use model", () =>
            {
                _shell.ChooseProviderCommand.Execute(p);
                if (!_shell.Error) _shell.Navigate("Chat");
            }, chosen ? "active" : null);
            bool ready = local.IsReadyFor(p);
            use.IsEnabled = !chosen && ready;
            var validation = Stack();
            validation.IsVisible = false;
            var check = ActionButton("Test model", () => TestModelAsync(p, validation), "flat");
            check.IsEnabled = ready;
            var actions = Row(use, check);
            var login = Text("");
            login.IsVisible = false;
            if (p.Kind == ProviderKind.Codex)
            {
                var button = ActionButton(Loc.Get("Codex.Check"), async () =>
                {
                    var token = Token;
                    login.Text = Loc.Get("Codex.Checking");
                    login.IsVisible = true;
                    var state = await _shell.CheckCodexLogin(token);
                    if (token.IsCancellationRequested) return;
                    login.Text = Loc.Get(state switch
                    {
                        CodexLoginStatus.ChatGpt => "Codex.ChatGpt",
                        CodexLoginStatus.ApiKey => "Codex.ApiKey",
                        CodexLoginStatus.SignedOut => "Codex.SignedOut",
                        CodexLoginStatus.MissingCli => "Codex.Missing",
                        _ => "Codex.Inconclusive"
                    });
                }, "flat");
                AutomationProperties.SetAutomationId(button, "CheckCodex-" + p.Id);
                AutomationProperties.SetAutomationId(login, "CodexStatus-" + p.Id);
                actions.Children.Add(button);
            }
            if (p.ManagedLocal)
                actions.Children.Add(ActionButton("CPU threads", async () =>
                {
                    var threads = Entry(Host.LocalThreads.ToString());
                    var panel = Stack(Field("Inference threads (0 for automatic)", threads),
                        Text($"Automatic would use {QwenPaw.Local.LocalModelServer.RecommendedThreads()} threads now. " +
                            "A lower count can help when other applications are busy.", "muted"));
                    if (local.RunningThreads is int active)
                        panel.Children.Add(Text($"Running with {active} threads. Restart the app to apply a change."));
                    if (!await WindowActions.DialogAsync(Owner, "Local model", panel, "Save")) return;
                    Host.SetLocalThreads(int.Parse(Value(threads)));
                    await ReloadAsync("CPU thread count saved for the next local model start.");
                }));
            var signed = Host.Accounts.Selected(_agentId, p.Id) != null;
            string info = p.Kind == ProviderKind.Codex
                ? "Uses the signed-in Codex CLI and its account allowance. Sends the selected chat context to Codex."
                : p.RegisteredGguf ? (ready ? "Local file · verified at launch" : "Check the reference and runtime in Local files")
                : p.Id == ModelRouter.Local.Id ? (local.IsReady ? "Local inference ready" : "Download required")
                : signed ? $"{p.Kind} · {p.BaseUrl} · OAuth"
                : $"{p.Kind} · {p.BaseUrl}" + (p.KeyVariable == null ? "" :
                    $" · {p.KeyVariable} " + (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(p.KeyVariable)) ? "missing" : "set"));
            if (!p.ManagedLocal)
            {
                if (AccountAccess.IsOpenRouter(p) || signed) AddLoginActions(actions, p.Id, null);
                actions.Children.Add(ActionButton("Edit", () => EditProviderAsync(p)));
                if (p.Kind != ProviderKind.Codex)
                    actions.Children.Add(ActionButton("Generation", () => EditGenerationAsync(p), "flat"));
                if (p.Kind != ProviderKind.Codex)
                    actions.Children.Add(ActionButton("Discover", async () =>
                    {
                        var models = await Host.Models.ListModelsAsync(_agentId, p, Token);
                        if (models.Count == 0) throw new InvalidOperationException("No models were returned.");
                        var choice = Select(models, models.Contains(p.Model) ? p.Model : models[0]);
                        if (await WindowActions.DialogAsync(Owner, p.Name, Field("Model", choice), "Save"))
                        {
                            Host.SaveProvider(p with { Model = (string)choice.SelectedItem! });
                            await ReloadAsync();
                        }
                    }, "flat"));
                if (p.Id != ModelRouter.Codex.Id)
                    actions.Children.Add(ActionButton("Remove", async () =>
                    {
                        if (!await _shell.Actions.ConfirmAsync("Remove provider?", p.Name, "Remove")) return;
                        Host.Store.DeleteProvider(p.Id);
                        await ReloadAsync();
                    }, "danger"));
            }
            Add(Card(Pair(Text(p.Name, "section"), Text(p.Model, "label")), Text(info), actions, login, validation));
        }
        Add(Card(Text("Provider catalog", "section"), Pair(preset, ActionButton("Set up", () =>
            EditProviderAsync(options.First(p => p.Name == (string)preset.SelectedItem!))))));
    }

    private async Task EditProviderAsync(ProviderProfile? original)
    {
        var known = original != null && Host.Store.Providers().Any(p => p.Id == original.Id);
        var current = original ?? new("", "", ProviderKind.OpenAI, "", "");
        bool codex = current.Kind == ProviderKind.Codex;
        var id = Entry(current.Id, "my-provider");
        id.IsReadOnly = known;
        var name = Entry(current.Name);
        var kind = Select(Enum.GetNames<ProviderKind>().Where(k => codex || k != "Codex"), current.Kind.ToString());
        var url = Entry(current.BaseUrl, "https://example.org/v1");
        var key = Entry(current.KeyVariable, "PROVIDER_API_KEY");
        var model = Entry(current.Model, "Model ID");
        var context = Entry(current.ContextSize.ToString());
        var output = Entry(current.MaxTokens.ToString());
        var effort = Entry(current.ReasoningEffort, "max");
        var tier = Entry(current.ServiceTier, "fast");
        var form = Stack(Columns(Field("ID", id), Field("Display name", name)), Field("Model", model));
        if (codex) form.Children.Add(Columns(Field("Reasoning", effort), Field("Service tier", tier)));
        else
        {
            form.Children.Add(Field("Protocol", kind));
            form.Children.Add(Field("Base URL", url));
            form.Children.Add(Field("Key environment variable", key));
            form.Children.Add(Text("Enter the variable name only. Keep the key in your environment."));
            if (ProviderCatalog.Models(current.Id) is { Count: > 0 } choices)
            {
                var picks = Select(choices, current.Model);
                picks.SelectionChanged += (_, _) => model.Text = picks.SelectedItem?.ToString();
                form.Children.Add(Field("Catalog models", picks));
            }
        }
        form.Children.Add(Columns(Field("Context tokens", context), Field("Output tokens", output)));
        if (!await WindowActions.DialogAsync(Owner, known ? "Edit provider" : "Add provider", form, "Save")) return;
        if (!known && Host.Store.Providers().Any(p => p.Id == Value(id)))
            throw new ArgumentException("This ID already exists. Edit the existing provider.");
        Host.SaveProvider(current with
        {
            Id = Value(id), Name = Value(name), Kind = Enum.Parse<ProviderKind>((string)kind.SelectedItem!),
            BaseUrl = Value(url), Model = Value(model), KeyVariable = Optional(key),
            ContextSize = int.Parse(Value(context)), MaxTokens = int.Parse(Value(output)),
            ReasoningEffort = Optional(effort), ServiceTier = Optional(tier)
        });
        await ReloadAsync("Provider saved.");
    }

    private void Agents()
    {
        Add(Pair(Text("Agents", "title"), ActionButton("New agent", () => EditAgentAsync(null), "primary")));
        foreach (var profile in Host.Store.Agents())
        {
            var current = profile.Id == _agentId;
            var select = ActionButton(current ? "Selected" : "Switch", () => _shell.SelectAgent(profile.Id),
                current ? "active" : null);
            select.IsEnabled = !current;
            var actions = Row(select, ActionButton("Edit", () => EditAgentAsync(profile)),
                ActionButton("Statistics", () => StatisticsAsync(profile)));
            if (!current && profile.Id != "default")
                actions.Children.Add(ActionButton("Delete", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Delete agent?",
                        $"Delete {profile.Name} and its chats? Schedules will pause and workspace files will stay on disk.", "Delete")) return;
                    await Host.DeleteAgentAsync(profile.Id);
                    await ReloadAsync();
                }, "danger"));
            Add(Card(Pair(Text(profile.Name, "section"), Text(profile.Id, "label")), Text(profile.Instructions),
                Text(Host.Provider(profile.ProviderId).Name + " · " + Host.Provider(profile.ProviderId).Model), actions));
        }
    }

    private async Task EditAgentAsync(AgentProfile? original)
    {
        var profile = original ?? new("", "", PawHost.DefaultInstructions, Agent.ProviderId);
        var name = Entry(profile.Name);
        var id = Entry(profile.Id, "research");
        id.IsReadOnly = original != null;
        var instructions = Entry(profile.Instructions, lines: 5);
        var options = Host.Store.Providers().Select(p => p.Id).ToArray();
        var model = Select(options, profile.ProviderId);
        var fallback = Select(["None", .. options], profile.FallbackProviderId ?? "None");
        var tools = Toggle("Enable tools, including Scroll recall", profile.ToolsEnabled);
        var teams = Toggle("Offer team tasks and scoped subagents", original != null && Host.TeamTools(original.Id));
        var shell = Toggle("Offer shell commands with approval", profile.ShellEnabled);
        var disabled = Entry(string.Join(", ", profile.DisabledTools ?? []), "Comma-separated tool IDs");
        var steps = Entry(profile.MaxSteps.ToString());
        var form = Stack(Columns(Field("ID", id), Field("Name", name)), Field("Instructions", instructions),
            Columns(Field("Provider", model), Field("Fallback", fallback)), Field("Model step limit", steps),
            tools, teams, shell, Text("Approved shell commands run with your OS permissions."), Field("Disabled tools", disabled));
        if (!await WindowActions.DialogAsync(Owner, original == null ? "Create agent" : "Edit agent", form, "Save")) return;
        Host.SaveAgent(profile with
        {
            Id = Value(id), Name = Value(name), Instructions = Value(instructions), ProviderId = (string)model.SelectedItem!,
            FallbackProviderId = fallback.SelectedIndex == 0 ? null : (string?)fallback.SelectedItem,
            ToolsEnabled = tools.IsChecked == true, ShellEnabled = shell.IsChecked == true, MaxSteps = int.Parse(Value(steps)),
            DisabledTools = Value(disabled).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        }, original == null);
        Host.SetTeamTools(Value(id), teams.IsChecked == true);
        await ReloadAsync("Agent saved.");
    }
}
