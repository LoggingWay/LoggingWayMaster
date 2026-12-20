using LoggingWayMaster.Auth;
using LoggingWayMaster.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace LoggingWayMaster.Api;

// Login flow, the plugin never talks to XivAuth directly:
// 1. plugin opens GET auth/xivauth/authorize with its loopback redirect_uri, state and PKCE challenge
// 2. we redirect to XivAuth, which comes back to GET auth/xivauth/callback with its code
// 3. we exchange that code, then redirect to the plugin's loopback with our own one-time code
// 4. plugin redeems our code with its PKCE verifier on POST auth/token (or me/characters/enroll)
// The website goes through the same XivAuth callback (GET web/login starts it) and ends up with a cookie instead of tokens
public static class AuthEndpoints
{
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GrantLifetime = TimeSpan.FromMinutes(2);

    private record PendingAuthorization(string RedirectUri, string ClientState, string CodeChallenge);
    private record PendingWebLogin(string ReturnUrl);
    private record AuthorizationGrant(string RedirectUri, string CodeChallenge, Guid XivAuthUserId, List<XivAuthCharacter>? Characters);

    public record TokenRequest(string? GrantType, string? Code, string? CodeVerifier, string? RedirectUri);
    public record RefreshRequest(string? RefreshToken);
    public record EnrollRequest(string? Code, string? CodeVerifier, string? RedirectUri);

    public static void MapAuthEndpoints(this IEndpointRouteBuilder api)
    {
        var auth = api.MapGroup("auth").RequireRateLimiting(RateLimits.Auth);
        auth.MapGet("xivauth/authorize", Authorize);
        auth.MapGet("xivauth/callback", Callback);
        auth.MapPost("token", Token);
        auth.MapPost("refresh", Refresh);
        auth.MapPost("logout", Logout);

        api.MapPost("me/characters/enroll", Enroll).RequireAuthorization().RequireRateLimiting(RateLimits.Api);
    }

    public static void MapWebAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var web = app.MapGroup("web").RequireRateLimiting(RateLimits.Auth);
        web.MapGet("login", WebLogin);
        // No antiforgery token needed: the cookie is SameSite=Lax, so a form on another site cannot send it
        web.MapPost("logout", (Delegate)WebLogout);
    }

    // purpose (login/enroll) is accepted but not needed: both flows produce the same grant
    private static IResult Authorize(
        [FromQuery(Name = "redirect_uri")] string? redirectUri,
        [FromQuery(Name = "state")] string? state,
        [FromQuery(Name = "code_challenge")] string? codeChallenge,
        [FromQuery(Name = "code_challenge_method")] string? codeChallengeMethod,
        IMemoryCache cache, XivAuthClient xivAuth)
    {
        if (!IsLoopbackUri(redirectUri))
            return ApiResults.Error(400, "redirect_uri must be a http loopback address");
        if (string.IsNullOrEmpty(state) || string.IsNullOrEmpty(codeChallenge) || codeChallengeMethod != "S256")
            return ApiResults.Error(400, "state, code_challenge and code_challenge_method=S256 are required");

        var serverState = SessionService.RandomToken();
        cache.Set(PendingKey(serverState), new PendingAuthorization(redirectUri!, state, codeChallenge), PendingLifetime);
        return Results.Redirect(xivAuth.BuildAuthorizeUri(serverState));
    }

    private static async Task<IResult> Callback(
        string? code, string? state, string? error, HttpContext http,
        IMemoryCache cache, XivAuthClient xivAuth, LoggingwayDbContext db, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(state) && cache.TryGetValue(WebPendingKey(state), out PendingWebLogin? web))
        {
            cache.Remove(WebPendingKey(state));
            return await WebCallback(code, error, web!, http, xivAuth, db, loggers, ct);
        }
        if (string.IsNullOrEmpty(state) || !cache.TryGetValue(PendingKey(state), out PendingAuthorization? pending))
            return Results.Text("This login link has expired, please start again from the plugin.", statusCode: 400);
        cache.Remove(PendingKey(state));

        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
            return RedirectToClient(pending!, new() { ["error"] = error ?? "invalid_request" });

        Guid userId;
        List<XivAuthCharacter>? characters;
        try
        {
            (var user, characters) = await xivAuth.GetUserInfoFromCode(code, ct);
            userId = Guid.Parse(user.Id);
        }
        catch (Exception ex) when (ex is HttpRequestException or FormatException)
        {
            loggers.CreateLogger(nameof(AuthEndpoints)).LogError(ex, "XivAuth code exchange failed");
            return RedirectToClient(pending!, new() { ["error"] = "server_error", ["error_description"] = "XivAuth code exchange failed" });
        }

        var grantCode = SessionService.RandomToken();
        cache.Set(GrantKey(grantCode), new AuthorizationGrant(pending!.RedirectUri, pending.CodeChallenge, userId, characters), GrantLifetime);
        return RedirectToClient(pending, new() { ["code"] = grantCode });
    }

    private static async Task<IResult> Token(TokenRequest body, IMemoryCache cache, LoggingwayDbContext db, SessionService sessions, CancellationToken ct)
    {
        if (body.GrantType != "authorization_code")
            return ApiResults.Error(400, "Unsupported grant_type");
        var grant = RedeemGrant(cache, body.Code, body.CodeVerifier, body.RedirectUri);
        if (grant is null)
            return ApiResults.Error(400, "Invalid or expired authorization code");

        var user = await SignInUserAsync(db, grant.XivAuthUserId, grant.Characters, ct);
        if (user is null)
            return ApiResults.Error(403, "This account is banned");

        return Results.Json(await sessions.CreateAsync(user.Id, ct));
    }

    // Creates the user on first login and resyncs their characters when XivAuth sent them. Null when the account is banned
    private static async Task<User?> SignInUserAsync(LoggingwayDbContext db, Guid userId, List<XivAuthCharacter>? characters, CancellationToken ct)
    {
        var user = await db.Users.FindAsync([userId], ct);
        if (user is null)
        {
            user = new User { Id = userId };
            db.Users.Add(user);
        }
        else if (user.Banned)
        {
            return null;
        }

        if (characters is not null)
            await SyncCharactersAsync(db, user.Id, characters, ct);
        await db.SaveChangesAsync(ct);
        return user;
    }

    private static IResult WebLogin([FromQuery(Name = "return")] string? returnUrl, IMemoryCache cache, XivAuthClient xivAuth)
    {
        var serverState = SessionService.RandomToken();
        cache.Set(WebPendingKey(serverState), new PendingWebLogin(LocalPath(returnUrl)), PendingLifetime);
        return Results.Redirect(xivAuth.BuildAuthorizeUri(serverState));
    }

    private static async Task<IResult> WebCallback(
        string? code, string? error, PendingWebLogin pending, HttpContext http,
        XivAuthClient xivAuth, LoggingwayDbContext db, ILoggerFactory loggers, CancellationToken ct)
    {
        // The home page explains what went wrong
        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
            return Results.Redirect("/?login=cancelled");

        User? user;
        try
        {
            var (xivAuthUser, characters) = await xivAuth.GetUserInfoFromCode(code, ct);
            user = await SignInUserAsync(db, Guid.Parse(xivAuthUser.Id), characters, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or FormatException)
        {
            loggers.CreateLogger(nameof(AuthEndpoints)).LogError(ex, "XivAuth code exchange failed");
            return Results.Redirect("/?login=failed");
        }
        if (user is null)
            return Results.Redirect("/?login=banned");

        await http.SignInAsync(WebAuth.Scheme, WebAuth.Principal(user.Id), new AuthenticationProperties { IsPersistent = true });
        return Results.Redirect(pending.ReturnUrl);
    }

    private static async Task<IResult> WebLogout(HttpContext http)
    {
        await http.SignOutAsync(WebAuth.Scheme);
        return Results.Redirect("/");
    }

    // Only ever bounce back to a path on this site
    private static string LocalPath(string? url) =>
        url is { Length: > 0 } u && u.StartsWith('/') && !u.StartsWith("//") && !u.StartsWith("/\\") ? u : "/";

    private static async Task<IResult> Refresh(RefreshRequest body, SessionService sessions, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(body.RefreshToken))
            return ApiResults.Error(400, "refresh_token is required");
        var tokens = await sessions.RefreshAsync(body.RefreshToken, ct);
        return tokens is null ? ApiResults.Error(401, "Invalid or expired refresh token") : Results.Json(tokens);
    }

    private static async Task<IResult> Logout(RefreshRequest body, SessionService sessions, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(body.RefreshToken))
            await sessions.RevokeAsync(body.RefreshToken, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Enroll(EnrollRequest body, ClaimsPrincipal principal, IMemoryCache cache, LoggingwayDbContext db, CancellationToken ct)
    {
        var grant = RedeemGrant(cache, body.Code, body.CodeVerifier, body.RedirectUri);
        if (grant is null)
            return ApiResults.Error(400, "Invalid or expired authorization code");
        if (grant.XivAuthUserId != principal.UserId())
            return ApiResults.Error(403, "This XivAuth account is not the one you are logged in with, log out and back in to switch accounts");
        if (grant.Characters is null)
            return ApiResults.Error(400, "The character:all scope was not granted on XivAuth");

        await SyncCharactersAsync(db, principal.UserId(), grant.Characters, ct);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    // Makes the user's claims match XivAuth: new characters are claimed (or taken over from a previous owner),
    // existing ones are refreshed, and ones no longer on XivAuth are unlinked rather than deleted
    private static async Task SyncCharactersAsync(LoggingwayDbContext db, Guid userId, List<XivAuthCharacter> fresh, CancellationToken ct)
    {
        var freshKeys = fresh.Select(c => c.PersistentKey).ToList();
        var known = await db.Characters.Where(c => c.UserId == userId || freshKeys.Contains(c.XivAuthKey)).ToListAsync(ct);

        foreach (var stale in known.Where(c => !freshKeys.Contains(c.XivAuthKey)))
            stale.UserId = null;

        foreach (var f in fresh)
        {
            var character = known.FirstOrDefault(c => c.XivAuthKey == f.PersistentKey);
            if (character is null)
            {
                character = new Character { XivAuthKey = f.PersistentKey };
                db.Characters.Add(character);
            }
            character.UserId = userId;
            character.Name = f.Name;
            character.HomeWorld = f.HomeWorld;
            character.DataCenter = f.DataCenter;
            character.LodestoneId = f.LodestoneId;
            character.AvatarUrl = f.AvatarUrl;
            character.PortraitUrl = f.PortraitUrl;
            character.UpdatedAt = DateTime.UtcNow;
        }
    }

    private static AuthorizationGrant? RedeemGrant(IMemoryCache cache, string? code, string? codeVerifier, string? redirectUri)
    {
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(codeVerifier))
            return null;
        if (!cache.TryGetValue(GrantKey(code), out AuthorizationGrant? grant))
            return null;
        cache.Remove(GrantKey(code)); // single use, even when verification fails

        var challenge = SessionService.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        var challengeMatches = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(challenge), Encoding.ASCII.GetBytes(grant!.CodeChallenge));
        return challengeMatches && grant.RedirectUri == redirectUri ? grant : null;
    }

    private static IResult RedirectToClient(PendingAuthorization pending, Dictionary<string, string?> query)
    {
        query["state"] = pending.ClientState;
        return Results.Redirect(QueryHelpers.AddQueryString(pending.RedirectUri, query));
    }

    // Codes are only ever handed to a listener on the user's own machine
    private static bool IsLoopbackUri(string? uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback;

    private static string PendingKey(string state) => $"auth:pending:{state}";
    private static string GrantKey(string code) => $"auth:grant:{code}";
    private static string WebPendingKey(string state) => $"auth:web:{state}";
}
