using LoggingWayMaster.Auth;
using LoggingWayMaster.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace LoggingWayMaster.Web;

// What /settings posts to, the same way as AdminEndpoints: antiforgery checked form posts (they all bind [FromForm])
// that redirect back to their tab with a message. A new settings tab gets its own post here
public static class SettingsEndpoints
{
    public const string DeleteConfirmation = "DELETE";

    public static void MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var settings = app.MapGroup("web/settings").AddEndpointFilter(RequireUser);

        settings.MapPost("privacy", SavePrivacy);
        settings.MapPost("delete-account", DeleteAccount);
    }

    // Signed out (or banned) visitors land on the settings page, which asks them to sign in
    private static async ValueTask<object?> RequireUser(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var user = await context.HttpContext.RequestServices.GetRequiredService<WebSession>().GetUserAsync();
        return user is not null ? await next(context) : Results.Redirect("/settings");
    }

    // The filter already checked it is there
    private static async Task<WebUser> MeAsync(WebSession session) => (await session.GetUserAsync())!;

    private static async Task<IResult> SavePrivacy([FromForm] string? profile, [FromForm] string? parses, [FromForm] string? rankings,
        WebSession session, LoggingwayDbContext db, IMemoryCache cache, CancellationToken ct)
    {
        if (ParseVisibility(profile) is not { } p || ParseVisibility(parses) is not { } e || ParseVisibility(rankings) is not { } r)
            return FormResults.Redirect("/settings", "Pick who can see each of them.");
        var me = await MeAsync(session);
        var user = await db.Users.FirstAsync(u => u.Id == me.Id, ct);

        user.Settings.ProfileVisibility = p;
        user.Settings.ParsesVisibility = e;
        user.Settings.RankingsVisibility = r;
        await db.SaveChangesAsync(ct);
        // The home page lists names and reports, cached for everyone
        cache.Remove("web:home");
        return FormResults.Redirect("/settings", "Privacy settings saved.");
    }

    private static Visibility? ParseVisibility(string? value) =>
        Enum.TryParse<Visibility>(value, out var v) && Enum.IsDefined(v) ? v : null;

    // Encounters (with their stats and reports) and plugin sessions go with the user through the database cascades.
    // Their characters go too, unless an encounter someone else uploaded still points at one (a character the user took
    // over from a previous owner), which then stays unlinked like an admin deletion leaves it.
    // Signing in again later creates a new, empty account
    private static async Task<IResult> DeleteAccount([FromForm] string? confirm, HttpContext http, WebSession session,
        LoggingwayDbContext db, IMemoryCache cache, ILoggerFactory loggers, CancellationToken ct)
    {
        var me = await MeAsync(session);
        // Also keeps the last admin from leaving the panel without anyone to run it
        if (me.IsAdmin)
            return FormResults.Redirect("/settings/account", "Admins cannot delete their account.");
        if (!string.Equals(confirm?.Trim(), DeleteConfirmation, StringComparison.OrdinalIgnoreCase))
            return FormResults.Redirect("/settings/account", $"Type {DeleteConfirmation} to confirm.");

        var characterIds = me.Characters.Select(c => c.Id).ToList();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Users.Where(u => u.Id == me.Id).ExecuteDeleteAsync(ct);
            await db.Characters
                .Where(c => characterIds.Contains(c.Id) && c.UserId == null && !db.EncounterPlayerStats.Any(s => s.CharacterId == c.Id))
                .ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
        }

        loggers.CreateLogger(nameof(SettingsEndpoints)).LogInformation("User {UserId} deleted their account", me.Id);
        await http.SignOutAsync(WebAuth.Scheme);
        cache.Remove("web:home");
        return Results.Redirect("/?account=deleted");
    }
}
