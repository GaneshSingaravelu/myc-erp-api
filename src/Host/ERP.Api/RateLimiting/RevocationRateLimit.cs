using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

namespace ERP.Api.RateLimiting;

/// <summary>
/// B1 — abuse control for the anonymous revocation-only endpoint
/// (POST /api/v1/auth/revoke-session).
///
/// <para>Fixed window per client address: <see cref="PermitLimit"/> requests per
/// <see cref="Window"/>, no queue. A rejected request gets 429 with one fixed body before the
/// controller runs, so the response reveals nothing about the proof, the user, the tenant or the
/// session. Uses the framework's built-in limiter (Microsoft.AspNetCore.RateLimiting, part of
/// the ASP.NET Core shared framework — no new package).</para>
///
/// <para>LIMITATIONS: counters are per instance (N instances allow up to N × the limit), and
/// without a configured forwarded-headers policy every client behind one reverse proxy shares
/// the proxy's address — and therefore one bucket. Most of the cost of an invalid request is
/// stateless anyway: a bad signature is rejected before any database access.</para>
/// </summary>
public static class RevocationRateLimit
{
    public const string PolicyName = "auth-revoke-session";

    public const int PermitLimit = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public static IServiceCollection AddRevocationRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new { error = "Too many requests. Retry later." }, cancellationToken);
            };

            options.AddPolicy(PolicyName, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = PermitLimit,
                        Window = Window,
                        QueueLimit = 0,
                        AutoReplenishment = true,
                    }));
        });

        return services;
    }
}
