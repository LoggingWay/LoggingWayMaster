using LoggingWayMaster.Data;
using Lumina;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace LoggingWayMaster.Web.Admin;

public static class AdminLog
{
    public static void Add(LoggingwayDbContext db, Guid adminId, string action, string? target, string? details = null) =>
        db.AdminLog.Add(new AdminLogEntry { AdminId = adminId, Action = action, Target = target, Details = details });
}

// What the admin pages post to. Every action is a plain form post (antiforgery checked, since they all bind [FromForm])
// that redirects back to the page it came from with a message, so the pages stay static SSR without any script.
// Anyone who is not a signed in admin gets a 404, the panel does not advertise itself
public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("web/admin").AddEndpointFilter(RequireAdmin);

        admin.MapPost("users/{id:guid}/ban", Ban);
        admin.MapPost("users/{id:guid}/unban", Unban);
        admin.MapPost("users/{id:guid}/grant-admin", GrantAdmin);
        admin.MapPost("users/{id:guid}/revoke-admin", RevokeAdmin);
        admin.MapPost("users/{id:guid}/revoke-sessions", RevokeSessions);
        admin.MapPost("users/{id:guid}/delete", DeleteUser);
        admin.MapPost("characters/{id:long}/unlink", UnlinkCharacter);

        admin.MapGet("encounters/{id:long}/payload", DownloadPayload);
        admin.MapPost("encounters/{id:long}/reprocess", ReprocessEncounter);
        admin.MapPost("encounters/{id:long}/delete", DeleteEncounter);

        admin.MapPost("maintenance/reprocess", StartReprocess);
        admin.MapPost("maintenance/reprocess/cancel", CancelReprocess);
        admin.MapPost("maintenance/purge-sessions", PurgeSessions);
        admin.MapPost("maintenance/clear-cache", ClearCache);
    }

    private static async ValueTask<object?> RequireAdmin(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var user = await context.HttpContext.RequestServices.GetRequiredService<WebSession>().GetUserAsync();
        return user is { IsAdmin: true } ? await next(context) : Results.NotFound();
    }

    // The filter already checked it is there
    private static async Task<Guid> AdminIdAsync(WebSession session) => (await session.GetUserAsync())!.Id;

    private static async Task<IResult> Ban(Guid id, [FromForm(Name = "return")] string? returnUrl, [FromForm] string? reason,
        WebSession session, LoggingwayDbContext db, CancellationToken ct)
    {
        var adminId = await AdminIdAsync(session);
        if (id == adminId)
            return Back(returnUrl, "You cannot ban yourself.");
        var user = await db.Users.FindAsync([id], ct);
        if (user is null)
            return Back(returnUrl, "No such user.");

        user.Banned = true;
        // Bearer tokens of banned users are already refused, dropping them also ends any refresh attempt
        await db.Sessions.Where(s => s.UserId == id).ExecuteDeleteAsync(ct);
        AdminLog.Add(db, adminId, "user.ban", id.ToString(), string.IsNullOrWhiteSpace(reason) ? null : reason.Trim());
        await db.SaveChangesAsync(ct);
        return Back(returnUrl, "User banned, their sessions were revoked and their parses left the rankings.");
    }

    private static async Task<IResult> Unban(Guid id, [FromForm(Name = "return")] string? returnUrl, WebSession session, LoggingwayDbContext db, CancellationToken ct)
    {
        var user = await db.Users.FindAsync([id], ct);
        if (user is null)
            return Back(returnUrl, "No such user.");
        user.Banned = false;
        AdminLog.Add(db, await AdminIdAsync(session), "user.unban", id.ToString());
        await db.SaveChangesAsync(ct);
        return Back(returnUrl, "User unbanned.");
    }

    private static async Task<IResult> GrantAdmin(Guid id, [FromForm(Name = "return")] string? returnUrl, WebSession session, LoggingwayDbContext db, CancellationToken ct)
    {
        var user = await db.Users.FindAsync([id], ct);
        if (user is null)
            return Back(returnUrl, "No such user.");
        if (user.Banned)
            return Back(returnUrl, "Unban this user before making them an admin.");
        user.IsAdmin = true;
        AdminLog.Add(db, await AdminIdAsync(session), "user.grant-admin", id.ToString());
        await db.SaveChangesAsync(ct);
        return Back(returnUrl, "User is now an admin.");
    }

    private static async Task<IResult> RevokeAdmin(Guid id, [FromForm(Name = "return")] string? returnUrl, WebSession session, LoggingwayDbContext db, CancellationToken ct)
    {
        var adminId = await AdminIdAsync(session);
        // Also guarantees there is always one admin left
        if (id == adminId)
            return Back(returnUrl, "You cannot remove your own admin role.");
        var user = await db.Users.FindAsync([id], ct);
        if (user is null)
            return Back(returnUrl, "No such user.");
        user.IsAdmin = false;
        AdminLog.Add(db, adminId, "user.revoke-admin", id.ToString());
        await db.SaveChangesAsync(ct);
        return Back(returnUrl, "Admin role removed.");
    }

    // Signs the plugin out. Website cookies cannot be revoked one by one, banning covers those
    private static async Task<IResult> RevokeSessions(Guid id, [FromForm(Name = "return")] string? returnUrl, WebSession session, LoggingwayDbContext db, CancellationToken ct)
    {
        var count = await db.Sessions.Where(s => s.UserId == id).ExecuteDeleteAsync(ct);
        AdminLog.Add(db, await AdminIdAsync(session), "user.revoke-sessions", id.ToString(), $"{count} sessions");
        await db.SaveChangesAsync(ct);
        return Back(returnUrl, $"{count} plugin {(count == 1 ? "session" : "sessions")} revoked.");
    }

    // Takes their encounters and sessions with them. Their characters stay (unlinked) so other uploads keep their names.
    // They can sign in again and start over, ban them instead to keep them out
    private static async Task<IResult> DeleteUser(Guid id, [FromForm(Name = "return")] string? returnUrl, [FromForm] string? confirm,
        WebSession session, LoggingwayDbContext db, IMemoryCache cache, CancellationToken ct)
    {
        var adminId = await AdminIdAsync(session);
        if (confirm != "yes")
            return Back(returnUrl, "Tick the confirmation box to delete.");
        if (id == adminId)
            return Back(returnUrl, "You cannot delete yourself.");
        var user = await db.Users.FindAsync([id], ct);
        if (user is null)
            return Back(returnUrl, "No such user.");

        var encounters = await db.Encounters.CountAsync(e => e.UploadedBy == id, ct);
        db.Users.Remove(user);
        AdminLog.Add(db, adminId, "user.delete", id.ToString(), $"{encounters} encounters");
        await db.SaveChangesAsync(ct);
        cache.Remove("web:home");
        return Redirect("/admin/users", $"User deleted with their {encounters} encounters.");
    }

    // The character goes back to unclaimed, the next XivAuth sign in of whoever owns it claims it again
    private static async Task<IResult> UnlinkCharacter(long id, [FromForm(Name = "return")] string? returnUrl, WebSession session, LoggingwayDbContext db, CancellationToken ct)
    {
        var character = await db.Characters.FindAsync([id], ct);
        if (character is null)
            return Back(returnUrl, "No such character.");
        var owner = character.UserId;
        character.UserId = null;
        AdminLog.Add(db, await AdminIdAsync(session), "character.unlink", owner?.ToString(), $"{character.Name} ({character.HomeWorld}), character {id}");
        await db.SaveChangesAsync(ct);
        return Back(returnUrl, $"{character.Name} unlinked.");
    }

    private static async Task<IResult> DownloadPayload(long id, LoggingwayDbContext db, CancellationToken ct)
    {
        var payload = await db.Encounters.Where(e => e.Id == id).Select(e => e.Payload).FirstOrDefaultAsync(ct);
        return payload is null ? Results.NotFound() : Results.File(payload, "application/octet-stream", $"encounter-{id}.msgpack");
    }

    private static async Task<IResult> ReprocessEncounter(long id, [FromForm(Name = "return")] string? returnUrl,
        WebSession session, LoggingwayDbContext db, GameData gameData, IMemoryCache cache, CancellationToken ct)
    {
        var encounter = await db.Encounters.Include(e => e.PlayerStats).FirstOrDefaultAsync(e => e.Id == id, ct);
        if (encounter is null)
            return Back(returnUrl, "No such encounter.");

        var before = encounter.PlayerStats.OrderBy(s => s.Id).FirstOrDefault()?.PScore;
        var result = ReprocessJob.Reprocess(encounter, gameData);
        var after = encounter.PlayerStats.OrderBy(s => s.Id).FirstOrDefault()?.PScore;
        var message = result switch
        {
            ReprocessJob.ReprocessResult.Unsupported => $"Encounter {id} predates the current upload format, nothing to reprocess.",
            ReprocessJob.ReprocessResult.Failed => $"Encounter {id} could not be reprocessed, see the server log.",
            ReprocessJob.ReprocessResult.Unchanged => $"Encounter {id} reprocessed, nothing changed.",
            _ => $"Encounter {id} reprocessed, PScore {Score(before)} → {Score(after)}.",
        };
        AdminLog.Add(db, await AdminIdAsync(session), "encounter.reprocess", id.ToString(), result.ToString());
        await db.SaveChangesAsync(ct);
        cache.Remove($"web:analysis:{id}");
        cache.Remove("web:home");
        return Back(returnUrl, message);
    }

    private static async Task<IResult> DeleteEncounter(long id, [FromForm(Name = "return")] string? returnUrl, [FromForm] string? confirm,
        WebSession session, LoggingwayDbContext db, IMemoryCache cache, CancellationToken ct)
    {
        if (confirm != "yes")
            return Back(returnUrl, "Tick the confirmation box to delete.");
        var encounter = await db.Encounters.Where(e => e.Id == id).Select(e => new { e.UploadedBy, e.CfcId }).FirstOrDefaultAsync(ct);
        if (encounter is null)
            return Back(returnUrl, "No such encounter.");

        await db.Encounters.Where(e => e.Id == id).ExecuteDeleteAsync(ct);
        AdminLog.Add(db, await AdminIdAsync(session), "encounter.delete", id.ToString(), $"uploaded by {encounter.UploadedBy}, duty {encounter.CfcId}");
        await db.SaveChangesAsync(ct);
        cache.Remove($"web:analysis:{id}");
        cache.Remove("web:home");
        // Coming from the encounter itself there is nothing to go back to
        return Back(returnUrl is not null && returnUrl.StartsWith($"/encounters/{id}") ? "/admin/encounters" : returnUrl, $"Encounter {id} deleted.");
    }

    // cfc is a string: browsers send the empty duty field as "", which int? refuses to bind
    private static async Task<IResult> StartReprocess([FromForm(Name = "return")] string? returnUrl, [FromForm] string? cfc,
        WebSession session, LoggingwayDbContext db, ReprocessJob job, IMemoryCache cache, CancellationToken ct)
    {
        var adminId = await AdminIdAsync(session);
        int? cfcId = int.TryParse(cfc, out var id) && id > 0 ? id : null;
        if (!job.TryStart(cfcId, adminId))
            return Back(returnUrl, "A reprocess is already running.");
        AdminLog.Add(db, adminId, "reprocess.start", cfcId?.ToString());
        await db.SaveChangesAsync(ct);
        cache.Remove("web:home");
        return Back(returnUrl, "Reprocess started, refresh this page to follow it.");
    }

    private static async Task<IResult> CancelReprocess([FromForm(Name = "return")] string? returnUrl, WebSession session, LoggingwayDbContext db, ReprocessJob job, CancellationToken ct)
    {
        job.Cancel();
        AdminLog.Add(db, await AdminIdAsync(session), "reprocess.cancel", null);
        await db.SaveChangesAsync(ct);
        return Back(returnUrl, "Cancelling, the current batch finishes first.");
    }

    // Expired sessions are otherwise only swept when someone signs in
    private static async Task<IResult> PurgeSessions([FromForm(Name = "return")] string? returnUrl, WebSession session, LoggingwayDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var count = await db.Sessions.Where(s => s.RefreshExpiresAt <= now).ExecuteDeleteAsync(ct);
        AdminLog.Add(db, await AdminIdAsync(session), "sessions.purge", null, $"{count} sessions");
        await db.SaveChangesAsync(ct);
        return Back(returnUrl, $"{count} expired {(count == 1 ? "session" : "sessions")} deleted.");
    }

    // Home page data, report analyses, game icons... Also drops sign ins in progress, those visitors have to start again
    private static async Task<IResult> ClearCache([FromForm(Name = "return")] string? returnUrl, WebSession session, LoggingwayDbContext db, IMemoryCache cache, CancellationToken ct)
    {
        if (cache is MemoryCache memory)
            memory.Clear();
        AdminLog.Add(db, await AdminIdAsync(session), "cache.clear", null);
        await db.SaveChangesAsync(ct);
        return Back(returnUrl, "In-memory cache cleared.");
    }

    private static string Score(double? score) => score is { } s ? Fmt.N1(s) : "none";

    private static IResult Back(string? returnUrl, string message) => Redirect(LocalPath(returnUrl), message);

    // Any previous message is replaced rather than piled up
    private static IResult Redirect(string path, string message)
    {
        var q = path.IndexOf('?');
        var basePath = q >= 0 ? path[..q] : path;
        var query = q >= 0 ? QueryHelpers.ParseQuery(path[q..]) : [];
        var kept = query.Where(p => p.Key != "msg").SelectMany(p => p.Value.Select(v => KeyValuePair.Create(p.Key, v)));
        return Results.Redirect(QueryHelpers.AddQueryString(basePath, kept.Append(KeyValuePair.Create("msg", (string?)message))));
    }

    // Only ever bounce back to a path on this site, same rule as the sign in return url
    private static string LocalPath(string? url) =>
        url is { Length: > 0 } u && u.StartsWith('/') && !u.StartsWith("//") && !u.StartsWith("/\\") ? u : "/admin";
}
