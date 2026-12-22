using LoggingWayMaster.Data;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace LoggingWayMaster.Auth;

public record TokenResponse(string AccessToken, string RefreshToken, long ExpiresIn, long RefreshExpiresIn);

public class SessionService(LoggingwayDbContext db)
{
    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(30);

    public async Task<TokenResponse> CreateAsync(Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await db.Sessions.Where(s => s.RefreshExpiresAt < now).ExecuteDeleteAsync(ct);

        var session = new Session { UserId = userId };
        db.Sessions.Add(session);
        var tokens = Rotate(session);
        await db.SaveChangesAsync(ct);
        return tokens;
    }

    // Refresh tokens are single use, every refresh hands out a new pair and invalidates the old one
    public async Task<TokenResponse?> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        var hash = Hash(refreshToken);
        var session = await db.Sessions.Include(s => s.User).FirstOrDefaultAsync(s => s.RefreshTokenHash == hash, ct);
        if (session is null || session.RefreshExpiresAt <= DateTime.UtcNow || session.User.Banned)
            return null;

        var tokens = Rotate(session);
        await db.SaveChangesAsync(ct);
        return tokens;
    }

    public Task RevokeAsync(string refreshToken, CancellationToken ct)
    {
        var hash = Hash(refreshToken);
        return db.Sessions.Where(s => s.RefreshTokenHash == hash).ExecuteDeleteAsync(ct);
    }

    public async Task<Guid?> ValidateAccessTokenAsync(string accessToken, CancellationToken ct)
    {
        var hash = Hash(accessToken);
        var now = DateTime.UtcNow;
        return await db.Sessions
            .Where(s => s.AccessTokenHash == hash && s.AccessExpiresAt > now && !s.User.Banned)
            .Select(s => (Guid?)s.UserId)
            .FirstOrDefaultAsync(ct);
    }

    private static TokenResponse Rotate(Session session)
    {
        var now = DateTime.UtcNow;
        var accessToken = RandomToken();
        var refreshToken = RandomToken();
        session.AccessTokenHash = Hash(accessToken);
        session.AccessExpiresAt = now + AccessTokenLifetime;
        session.RefreshTokenHash = Hash(refreshToken);
        session.RefreshExpiresAt = now + RefreshTokenLifetime;
        return new TokenResponse(accessToken, refreshToken, (long)AccessTokenLifetime.TotalSeconds, (long)RefreshTokenLifetime.TotalSeconds);
    }

    public static string RandomToken(int bytes = 32) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
