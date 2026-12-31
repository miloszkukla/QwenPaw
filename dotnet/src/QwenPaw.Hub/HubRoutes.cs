using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

namespace QwenPaw.Hub;

public sealed partial class PawHub
{
    private sealed record Credentials(string Username, string Password, HubScope Scope = HubScope.All);
    private sealed record Registration(string Username, string Password, string InviteCode);
    private sealed record CreateUser(string Username, string Password, string Role = "user");
    private sealed record ChangeUser(string? Role = null, bool? Disabled = null);
    private sealed record Password(string NewPassword);
    private sealed record Invite(int Count = 1, int LifetimeHours = 24);
    private sealed record Budget(long? TokenLimit, bool Inherit = false);

    private static void LimitControlBody(HttpContext context)
    {
        const int limit = 16 * 1024;
        if (context.Request.ContentLength > limit)
            throw new HubException(413, "body_too_large");
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = limit;
    }

    private static bool IsAdmin(string role) => role switch
    {
        "admin" => true,
        "user" => false,
        _ => throw new HubException(400, "unknown_role")
    };

    private void MapRoutes(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/hub/healthz", () => new { status = "ok" }).WithMetadata(new Access(Gate.Public));
        var auth = endpoints.MapGroup("/api/auth");
        auth.MapGet("/status", () => new { initialized = Accounts.HasUsers(), registration_mode = "invite" })
            .WithMetadata(new Access(Gate.Public));
        auth.MapPost("/register", (Registration body) =>
            TypedResults.Json(Accounts.Register(body.Username, body.Password, body.InviteCode), statusCode: 201))
            .WithMetadata(new Access(Gate.Credentials));
        auth.MapPost("/login", (Credentials body) => Accounts.Login(body.Username, body.Password, body.Scope))
            .WithMetadata(new Access(Gate.Credentials));
        auth.MapGet("/verify", (HttpContext context) => Session(context).User).WithMetadata(new Access(Gate.Session));
        auth.MapPost("/logout", (HttpContext context) =>
        {
            Accounts.Logout(Token(context));
            return TypedResults.NoContent();
        }).WithMetadata(new Access(Gate.Session));

        var me = endpoints.MapGroup("/api/hub/me").WithMetadata(new Access(Gate.Member));
        me.MapGet("", (HttpContext context) => Session(context).User);
        me.MapPost("/password", (HttpContext context, Password body) =>
        {
            Accounts.ResetPassword(Session(context).User.UserId, body.NewPassword);
            return TypedResults.NoContent();
        });
        me.MapGet("/usage", (HttpContext context) =>
        {
            var summary = Budgets.Summary(Session(context).User.UserId);
            return new { summary.Member, summary.TimeZone, organization_blocked = summary.Organization.Remaining == 0 };
        });
        me.MapGet("/runtime", (HttpContext context) => Profiles.Get(Session(context).User.UserId));
        me.MapPost("/runtime/{operation}", (HttpContext context, string operation) =>
            ManageAsync(context, Session(context).User.UserId, operation, false));

        var admin = endpoints.MapGroup("/api/hub/admin").WithMetadata(new Access(Gate.Admin));
        admin.MapGet("/users", () => Accounts.ListUsers());
        admin.MapPost("/users", (HttpContext context, CreateUser body) =>
        {
            Session(context);
            var user = Accounts.CreateUser(body.Username, body.Password, IsAdmin(body.Role));
            return TypedResults.Json(user, statusCode: 201);
        });
        admin.MapPatch("/users/{userId}", async (HttpContext context, string userId, ChangeUser body) =>
        {
            if (Session(context).User.UserId == userId)
                throw new HubException(403, "self_authorization_change");
            return await UpdateUserAsync(userId, body.Role is null ? null : IsAdmin(body.Role), body.Disabled);
        });
        admin.MapPost("/users/{userId}/password", (HttpContext context, string userId, Password body) =>
        {
            Session(context);
            Accounts.ResetPassword(userId, body.NewPassword);
            return TypedResults.NoContent();
        });
        admin.MapPost("/users/{userId}/revoke", (HttpContext context, string userId) =>
        {
            Session(context);
            Accounts.RevokeSessions(userId);
            return TypedResults.NoContent();
        });
        admin.MapGet("/invite-batches", () => Accounts.ListInvitations());
        admin.MapPost("/invite-batches", (HttpContext context, Invite body) =>
        {
            Session(context);
            if (body.LifetimeHours is < 1 or > 2160)
                throw new HubException(400, "invalid_invite_lifetime");
            return Accounts.CreateInvitations(body.Count, TimeSpan.FromHours(body.LifetimeHours));
        });
        admin.MapPost("/invite-batches/{batchId}/revoke", (HttpContext context, string batchId) =>
        {
            Session(context);
            Accounts.RevokeInvitationBatch(batchId);
            return TypedResults.NoContent();
        });
        admin.MapPut("/budgets/{subject}", (HttpContext context, string subject, Budget body) =>
        {
            Session(context);
            Budgets.SetLimit(subject, body.TokenLimit, body.Inherit);
            return TypedResults.NoContent();
        });
        admin.MapGet("/usage", () => Budgets.Report());
        admin.MapPost("/users/{userId}/runtime/{operation}", (HttpContext context, string userId, string operation) =>
            ManageAsync(context, userId, operation, true));

        endpoints.MapGet("/api/hub/runtimes", (HttpContext context) =>
        {
            var user = Session(context).User;
            return user.IsAdmin ? Profiles.List() : [Profiles.Get(user.UserId)];
        }).WithMetadata(new Access(Gate.Member));
        endpoints.MapGet("/api/hub/runtimes/{runtimeId}", (HttpContext context, string runtimeId) =>
            VisibleProfile(context, runtimeId)).WithMetadata(new Access(Gate.Member));
        endpoints.MapPost("/api/hub/runtimes/{runtimeId}/{operation}", (HttpContext context, string runtimeId, string operation) =>
            ManageAsync(context, VisibleProfile(context, runtimeId).UserId, operation, Session(context).User.IsAdmin))
            .WithMetadata(new Access(Gate.Member));
        endpoints.MapMethods("/api/{**path}", ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE"], ProxyAsync)
            .WithMetadata(new Access(Gate.Proxy));
    }

    private HubProfile VisibleProfile(HttpContext context, string runtimeId)
    {
        var user = Session(context).User;
        return Profiles.List().SingleOrDefault(p => p.ProfileId == runtimeId && (p.UserId == user.UserId || user.IsAdmin))
            ?? throw new HubException(404, "unknown_profile");
    }

    /// <summary>Use this from the trusted host to revoke sessions and stop a disabled user's runtime.</summary>
    public async Task<HubUser> UpdateUserAsync(string userId, bool? isAdmin = null, bool? disabled = null)
    {
        var user = Accounts.UpdateUser(userId, isAdmin, disabled);
        // Once disabled, finish stopping the generation even if the administrator disconnects.
        if (user.Disabled) await Profiles.StopAsync(userId);
        return user;
    }

    private async Task<HubProfile> ManageAsync(HttpContext context, string userId, string operation, bool admin)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            Session(context).Revoked, context.RequestAborted);
        var token = lifetime.Token;
        return operation switch
        {
            "start" => await Profiles.StartAsync(userId, token),
            "stop" => await Profiles.StopAsync(userId, token),
            "restart" => await Profiles.RestartAsync(userId, token),
            "disable" when admin => await Profiles.DisableAsync(userId, token),
            "enable" when admin => await Profiles.EnableAsync(userId, token),
            _ => throw new HubException(404, "unknown_operation")
        };
    }
}
