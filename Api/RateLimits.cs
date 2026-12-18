using LoggingWayMaster.Auth;
using Microsoft.AspNetCore.RateLimiting;
using System.Globalization;
using System.Threading.RateLimiting;

namespace LoggingWayMaster.Api;

// Limits are sized around how the plugin behaves, so a normal client never sees a 429:
// - its upload queue sends one pull at a time, but flushes a whole backlog back to back after an outage.
//   Uploads get a burst for that backlog, then queue for a token rather than fail, since the plugin answers
//   a 429 with a chat error and a 30s+ backoff
// - it polls jobs/{id} every second after a clear, and the rankings card fetches the stats of every listed encounter
// - it only goes through auth when logging in, enrolling, or refreshing its access token every ~15 minutes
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
