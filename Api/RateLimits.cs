using LoggingWayMaster.Auth;
using Microsoft.AspNetCore.RateLimiting;
using System.Globalization;
using System.Threading.RateLimiting;

namespace LoggingWayMaster.Api;

// Sized so a normal plugin never sees a 429: uploads burst for a backlog flushed after an outage, reads cover
// polling jobs/{id} every second and the rankings card, auth covers login, enroll and the ~15 minute token refresh
public static class RateLimits
{
    public const string Auth = "auth";
    public const string Api = "api";
    public const string Uploads = "uploads";

    public static IServiceCollection AddLoggingwayRateLimiting(this IServiceCollection services) =>
        services.AddRateLimiter(o =>
        {
            // Unauthenticated, so per address
            o.AddPolicy(Auth, context => RateLimitPartition.GetFixedWindowLimiter(ClientAddress(context), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
            }));
            o.AddPolicy(Api, context => RateLimitPartition.GetTokenBucketLimiter(PartitionKey(context), _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 150,
                TokensPerPeriod = 2,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                QueueLimit = 10,
            }));
            // A pull takes far longer than 6s, live play never drains the bucket
            o.AddPolicy(Uploads, context => RateLimitPartition.GetTokenBucketLimiter(PartitionKey(context), _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 30,
                TokensPerPeriod = 1,
                ReplenishmentPeriod = TimeSpan.FromSeconds(6),
                QueueLimit = 2,
            }));

            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (context, ct) =>
            {
                var response = context.HttpContext.Response;
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                await ApiResults.Error(StatusCodes.Status429TooManyRequests, "Too many requests, slow down and try again shortly")
                    .ExecuteAsync(context.HttpContext);
            };
        });

    // Runs after authentication, so signed in clients share a budget across addresses
    private static string PartitionKey(HttpContext context) =>
        context.User.Identity?.IsAuthenticated == true ? $"user:{context.User.UserId()}" : ClientAddress(context);

    // Behind a reverse proxy this is the proxy unless forwarded headers are configured
    private static string ClientAddress(HttpContext context) =>
        $"ip:{context.Connection.RemoteIpAddress}";
}
