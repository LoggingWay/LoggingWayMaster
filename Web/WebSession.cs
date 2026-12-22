using LoggingWayMaster.Auth;
using LoggingWayMaster.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace LoggingWayMaster.Web;

public sealed record WebUser(Guid Id, bool IsAdmin, UserSettings Settings, IReadOnlyList<Character> Characters)
{
    public bool Owns(long? characterId) => characterId is { } id && Characters.Any(c => c.Id == id);
}

// The signed in visitor, read once per request. Banned users are treated as signed out.
// Uses its own DbContext: the layout asks for the user while the page is running its own queries
public sealed class WebSession(IHttpContextAccessor accessor, IServiceScopeFactory scopes)
{
    private Task<WebUser?>? _user;

    public Task<WebUser?> GetUserAsync() => _user ??= LoadAsync();

    private async Task<WebUser?> LoadAsync()
    {
        if (accessor.HttpContext is not { } context)
            return null;
        var result = await context.AuthenticateAsync(WebAuth.Scheme);
        if (!result.Succeeded || !Guid.TryParse(result.Principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return null;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LoggingwayDbContext>();
        var user = await db.Users.AsNoTracking().Include(u => u.Characters).FirstOrDefaultAsync(u => u.Id == userId, context.RequestAborted);
        if (user is null || user.Banned)
            return null;
        return new WebUser(user.Id, user.IsAdmin, user.Settings, user.Characters.OrderBy(c => c.Name).ToList());
    }
}
