using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;
using QwenPaw.Host;

namespace QwenPaw.Diagnostics;

/// <summary>Local configuration and storage checks. Opening a host is never required.</summary>
public static class PawDoctor
{
    public static Task<DoctorReport> InspectAsync(string profileRoot, string? agentId = null, string? chatId = null,
        CancellationToken cancellationToken = default) =>
        InspectAsync(profileRoot, null, agentId, chatId, cancellationToken);

    public static Task<DoctorReport> InspectAsync(PawHost host, string? agentId = null, string? chatId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        return InspectAsync(host.Root, host, agentId, chatId, cancellationToken);
    }

    private static Task<DoctorReport> InspectAsync(string root, PawHost? host, string? agentId, string? chatId,
        CancellationToken token) => Task.Run(() => new Inspection(token).Run(root, host, agentId, chatId), token);
}

internal sealed partial class Inspection(CancellationToken token)
{
    internal static readonly JsonSerializerOptions Records = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private readonly List<DoctorFinding> _findings = [];
    private CancellationToken Token => token;

    private void Pass(string code, string area, string message) =>
        _findings.Add(new(code, area, DoctorStatus.Pass, message));

    private void Warn(string code, string area, string message, string action) =>
        _findings.Add(new(code, area, DoctorStatus.Warning, message, action));

    private void Error(string code, string area, string message, string action) =>
        _findings.Add(new(code, area, DoctorStatus.Error, message, action));

    private void Skip(string code, string area, string message, string? action = null) =>
        _findings.Add(new(code, area, DoctorStatus.Skipped, message, action));

    // Do not surface exceptions. Paths, serialized values and connector arguments can all contain secrets.
    private void Check(string code, string area, string message, string action, Action inspect)
    {
        Token.ThrowIfCancellationRequested();
        try { inspect(); }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or Snapshot.Busy))
        {
            Token.ThrowIfCancellationRequested();
            Error(code, area, message, action);
        }
    }

    internal DoctorReport Run(string path, PawHost? host, string? agentId, string? chatId)
    {
        Check("profile.directory", "Profile", "The local profile directory is missing, linked or inaccessible.",
            "Check the profile location or initialize a new profile.", () =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(path);
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                LocalFiles.RequireUnlinkedDirectory(root);
                CheckPermissions(root, "profile.permissions", "Profile");
                CheckDisk(root);
                CheckDatabase(root, inbox: true, null);
                CheckDatabase(root, inbox: false, db => InspectAgent(root, host, db, agentId, chatId));
            });
        Token.ThrowIfCancellationRequested();
        return new(_findings);
    }

    private void InspectAgent(string root, PawHost? host, Snapshot db, string? requestedId, string? chatId)
    {
        Check("agent.selection", "Agent", "The selected agent is missing or invalid.",
            "Choose an existing agent and check its model and step limit.", () =>
            {
                var id = requestedId ?? db.Setting("active-agent");
                if (requestedId == null && id != null && db.Read("SELECT id FROM agents WHERE id=$id", id) == null)
                {
                    Warn("agent.active", "Agent", "The saved selection is missing. The first available agent was used.",
                        "Select an existing agent to update the saved selection.");
                    id = null;
                }
                id ??= db.Read("SELECT id FROM agents ORDER BY rowid LIMIT 1");
                if (id == null) throw new InvalidDataException();
                PawHost.ValidateId(id);
                var agent = db.Record<AgentProfile>("SELECT payload FROM agents WHERE id = $id", id);
                if (agent.Id != id || string.IsNullOrWhiteSpace(agent.Name) || agent.MaxSteps is < 1 or > 100)
                    throw new InvalidDataException();
                Pass("agent.selection", "Agent", "The selected agent is available.");
                ChatSpec? chat = null;
                if (chatId != null)
                {
                    Check("chat.scope", "Chat", "The selected chat is unavailable to this agent.",
                        "Select a chat belonging to the current agent.", () =>
                        {
                            var candidate = db.Record<ChatSpec>("SELECT payload FROM chats WHERE id = $id AND agent_id = $agent",
                                chatId, id);
                            if (candidate.Id != chatId || candidate.AgentId != id) throw new InvalidDataException();
                            chat = candidate;
                            Pass("chat.scope", "Chat", "The selected chat belongs to this agent.");
                        });
                }
                CheckModels(root, host, db, agent, chat);
                CheckWorkspace(root, db, agent);
                CheckSchedules(root, db, id);
                CheckConnectors(db, id);
                CheckScroll(root, host, db, agent, chat);
            });
    }
}
