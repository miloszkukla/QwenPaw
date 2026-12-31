namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task PersonaAsync(string[] args)
    {
        var current = host.Persona(agentId);
        switch (args)
        {
            case ["list"]: Json(host.Workspace(agentId).ListPersonaFiles()); return;
            case ["preview"]: Print(await host.Workspace(agentId).BuildPersonaAsync(token)); return;
            case [] or ["show"]: Json(current); return;
        }
        var update = args switch
        {
            ["files", .. var files] => current with { Files = files },
            ["defaults"] => current with { Files = null },
            ["language", var code] => current with { Language = code },
            ["onboarding", var flag] => current with { Onboarding = On(flag) },
            ["memory", var flag] => current with { AutomaticMemory = On(flag) },
            _ => throw new ArgumentException("See qwenpaw help for persona commands.")
        };
        host.SavePersona(agentId, update);
        Json(host.Persona(agentId));
    }
}
