using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Checkpoints;
using QwenPaw.Core;

namespace QwenPaw.ManagementApi;

public sealed partial class DesktopApi
{
    private void Checkpoints(RouteGroupBuilder group)
    {
        const string root = "/workspace/checkpoints";
        MapAsync(group, "GET", root + "/status", async call =>
        {
            var service = _host.Checkpoints(call.AgentId);
            var options = await service.GetOptionsAsync(call.Token);
            var head = await service.TimelineAsync(1, call.Token);
            return new
            {
                call.AgentId,
                auto_enabled = options.Automatic,
                options.DebounceSeconds,
                has_checkpoints = head.Count > 0
            };
        });
        MapAsync(group, "PATCH", root + "/auto", async call =>
        {
            call.Body.Only("enabled", "debounce_seconds", "confirm");
            var enabled = call.Body.Flag("enabled") ?? throw new Rejected(400, "Specify enabled.");
            if (enabled) call.Confirm();
            var service = _host.Checkpoints(call.AgentId);
            var prior = await service.GetOptionsAsync(call.Token);
            var updated = await service.SetOptionsAsync(prior with
            {
                Automatic = enabled,
                DebounceSeconds = call.Body.Real("debounce_seconds") ?? prior.DebounceSeconds
            }, call.Token);
            return new { auto_enabled = updated.Automatic, updated.DebounceSeconds };
        });
        MapAsync(group, "GET", root + "/graph", Graph);
        MapAsync(group, "POST", root + "/snapshot", Snapshot);
        MapAsync(group, "POST", root + "/restore/preview", call => Restore(call, false));
        MapAsync(group, "POST", root + "/restore", call => Restore(call, true));
        MapAsync(group, "POST", root + "/reopen", async call =>
        {
            call.Body.Only("commit", "confirm");
            call.Confirm();
            var copy = await _host.ReopenCheckpointAsync(call.AgentId, call.Body.Need("commit"), "local", call.Token);
            return new { chat_id = copy.Id, copy.ParentChatId };
        });

        MapAsync(group, "GET", root + "/gc/settings", call => Retention(call, false));
        MapAsync(group, "PATCH", root + "/gc/settings", call => Retention(call, true));
        MapAsync(group, "POST", root + "/gc/preview", call => Maintenance(call, false, false));
        MapAsync(group, "POST", root + "/gc", call => Maintenance(call, false, true));
        MapAsync(group, "POST", root + "/reset/preview", call => Maintenance(call, true, false));
        MapAsync(group, "DELETE", root, call => Maintenance(call, true, true));
    }

    private async Task<object?> Graph(Call call)
    {
        int limit = call.Query("limit") is { } raw ? int.Parse(raw, CultureInfo.InvariantCulture) : 200;
        if (limit is < 1 or > 1000) throw new Rejected(400, "Choose a limit from 1 to 1,000.");
        limit = Math.Min(limit, 200);
        var timeline = await _host.Checkpoints(call.AgentId).TimelineAsync(limit, call.Token);
        var nodes = timeline.Select(item =>
        {
            var chat = item.Conversation == null ? null : _host.Store.GetChat(item.Conversation.ChatId);
            if (chat?.AgentId != call.AgentId || chat.UserId != "local" || chat.Channel != "console" || chat.Source != "chat")
                chat = null;
            return new
            {
                commit = item.Id,
                sha = item.Id[..12],
                name = Display(item.Name),
                kind = item.Kind switch
                {
                    CheckpointKind.Manual => "snap",
                    CheckpointKind.Automatic => "auto",
                    _ => "pre-restore"
                },
                item.CreatedUtc,
                item.Index,
                item.Bytes,
                item.IsHead,
                item.ParentId,
                item.FileCount,
                chat_id = chat?.Id,
                session_id = chat?.SessionId
            };
        }).ToArray();
        return new
        {
            nodes,
            summary = new
            {
                total = nodes.Length,
                auto = nodes.Count(n => n.kind == "auto"),
                snapshots = nodes.Count(n => n.kind == "snap"),
                safety = nodes.Count(n => n.kind == "pre-restore"),
                heads = nodes.Count(n => n.IsHead)
            },
            truncated = nodes.Length == limit
        };
    }

    private ChatSpec? Anchor(Call call)
    {
        var user = call.Body.Text("user_id");
        if (user is not (null or "" or "local") || call.Body.Text("channel") is not (null or "console"))
            throw new Rejected(403, "Use a local conversation.");
        var session = call.Body.Text("session_id");
        if (call.Body.Text("chat_id") is { } id)
        {
            var chat = Chat(call, id);
            if (session != null && chat.SessionId != session) throw new KeyNotFoundException();
            return chat;
        }
        if (session == null) return null;
        var selected = _host.Store.FindChat(call.AgentId, session, "local", "console");
        return Chat(call, selected?.Id ?? throw new KeyNotFoundException());
    }

    private async Task<object?> Snapshot(Call call)
    {
        call.Body.Only("name", "chat_id", "session_id", "user_id", "channel");
        var chat = Anchor(call);
        var name = call.Body.Text("name", 200);
        if (string.IsNullOrWhiteSpace(name)) name = "Snapshot";
        if (Protected(name) || name.Any(char.IsControl)) throw new Rejected(400, "Invalid checkpoint name.");
        var item = await _host.SnapshotAsync(call.AgentId, name, chat?.Id, call.Token);
        return new { commit = item.Id, sha = item.Id[..12], item.FileCount, chat_id = item.Conversation?.ChatId };
    }

    private async Task<object?> Restore(Call call, bool apply)
    {
        var body = call.Body;
        body.Only("commit", "chat_id", "session_id", "user_id", "channel", "include_memory", "include_files",
            "files", "allow_deletes", "preview_token", "confirm");
        if (body.Flag("include_memory") == true || body.Flag("include_files") == false)
            throw new Rejected(400, "Use selected workspace files only. Reopen a conversation separately.");
        var chat = Anchor(call);
        if (apply) call.Confirm();
        var service = _host.Checkpoints(call.AgentId);
        var preview = await service.PreviewRestoreAsync(body.Need("commit"), call.Token);
        if (chat != null && preview.Target.Conversation?.ChatId != chat.Id) throw new KeyNotFoundException();
        var receipt = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            call.AgentId,
            preview.Target.Id,
            changes = preview.Changes.OrderBy(c => c.Path, StringComparer.Ordinal)
        })));
        if (!apply) return new
        {
            commit = preview.Target.Id,
            preview_token = receipt,
            files = preview.Changes.Select(file => new
            {
                file.Path,
                action = file.Before == null ? "delete" : file.After == null ? "create" : "replace",
                current_bytes = file.After?.Length,
                restored_bytes = file.Before?.Length
            })
        };
        if (receipt != body.Need("preview_token", 64))
            throw new Rejected(409, "The workspace changed. Review a new restore preview.");
        var files = body.Strings("files");
        var backup = await service.RestoreSelectedAsync(preview, files, body.Flag("allow_deletes") == true, call.Token);
        return new { restored = files.Length, commit = preview.Target.Id, pre_restore_commit = backup.Id };
    }

    private async Task<object?> Retention(Call call, bool update)
    {
        var service = _host.Checkpoints(call.AgentId);
        var options = await service.GetOptionsAsync(call.Token);
        if (update)
        {
            var body = call.Body;
            body.Only("gc_keep_count", "gc_keep_days", "pre_restore_retention_days", "max_automatic", "confirm");
            call.Confirm();
            options = await service.SetOptionsAsync(options with
            {
                KeepCount = body.Number("gc_keep_count") ?? options.KeepCount,
                KeepDays = body.Number("gc_keep_days") ?? options.KeepDays,
                PreRestoreDays = body.Number("pre_restore_retention_days") ?? options.PreRestoreDays,
                MaxAutomatic = body.Number("max_automatic") ?? options.MaxAutomatic
            }, call.Token);
        }
        return new
        {
            gc_keep_count = options.KeepCount,
            gc_keep_days = options.KeepDays,
            pre_restore_retention_days = options.PreRestoreDays,
            options.MaxAutomatic
        };
    }

    private async Task<object?> Maintenance(Call call, bool reset, bool apply)
    {
        var body = call.Body;
        body.Only("compact", "preview_token", "confirm");
        var compact = body.Flag("compact") == true;
        if (reset && compact) throw new Rejected(400, "Do not combine reset and compact.");
        var service = _host.Checkpoints(call.AgentId);
        if (apply)
        {
            call.Confirm();
            var token = body.Need("preview_token", 64);
            int removed = reset ? await service.ResetAsync(token, call.Token) :
                await service.ApplyCleanupAsync(token, compact, call.Token);
            return new { removed };
        }

        var plan = reset ? await service.PreviewResetAsync(call.Token) :
            await service.PreviewCleanupAsync(compact, call.Token);
        return new
        {
            preview_token = plan.Token,
            plan.IsReset,
            plan.Compact,
            plan.Kept,
            plan.Bytes,
            remove = plan.Remove.Select(item => new { commit = item.Id, name = Display(item.Name), item.Kind, item.Bytes })
        };
    }
}
