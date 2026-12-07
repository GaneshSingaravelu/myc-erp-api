using ERP.Application.Abstractions.MultiTenancy;
using ERP.Identity.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace ERP.Infrastructure.Tenant;

/// <summary>
/// TENANT MIDDLEWARE — Identifies the tenant for every incoming HTTP request.
///
/// WHAT IS MIDDLEWARE? (Very Common Interview Question!)
/// =====================================================
/// Middleware is code that runs in the ASP.NET Core request pipeline.
/// Every HTTP request passes through a chain of middleware components:
///
///   Request → [Logging] → [Auth] → [TenantMiddleware] → [Routing] → Controller
///   Response ← [Logging] ← [Auth] ← [TenantMiddleware] ← [Routing] ← Controller
///
/// Each middleware can:
/// - Process the request BEFORE passing it to the next middleware
/// - Process the response AFTER the next middleware returns
/// - SHORT-CIRCUIT the pipeline (return early without calling next)
///
/// WHAT THIS MIDDLEWARE DOES:
/// ==========================
/// 1. Reads the "X-Tenant-Id" header from the request
/// 2. Looks up the tenant in the master database (with caching!)
/// 3. Stores the tenant info in HttpContext.Items (available to all downstream code)
/// 4. If tenant not found → returns 400/404 (short-circuits the pipeline)
///
/// WHY CACHING?
/// =============
/// We cache tenant lookups in IMemoryCache for 30 minutes.
/// Without caching: Every request hits the master database = slow
/// With caching: Only the first request per tenant hits the DB, then it's instant
///
/// EXCEPTION — AUTHENTICATED REQUESTS (R2-DEV-02A):
/// A tenant's IsActive is a security decision, and a cached "active" can be up to 30 minutes
/// stale. So for an authenticated request the tenant is ALWAYS re-read from the master
/// database (one indexed lookup by Code), the cache entry is overwritten with what was read,
/// and a failed lookup refuses the request (503) instead of falling back to the cache.
/// Unauthenticated requests on non-skipped paths keep using the cache.
///
/// EXCEPTION — ANONYMOUS PASSWORD RECOVERY (R2-DEV-03C):
/// An anonymous POST to exactly /api/v1/auth/forgot-password or /api/v1/auth/reset-password is
/// passed through untouched (no header check, no cache, no lookup). AuthService resolves the
/// tenant from the Master DB and answers missing/unknown/inactive tenants with the same generic
/// response it gives an unknown account, so the middleware's tenant errors cannot disclose them.
///
/// EXCEPTION — ANONYMOUS DEVICE-SESSION REVOCATION (B1):
/// An anonymous POST to exactly /api/v1/auth/revoke-session is passed through the same way. That
/// endpoint takes its tenant ONLY from the signed access token in the body and ignores
/// X-Tenant-Id, and it answers every invalid proof with one uniform error, so the middleware's
/// tenant errors (and cache timing) must not answer first and disclose tenant existence/status.
///
/// REGISTRATION IN Program.cs:
/// ============================
///   app.UseMiddleware&lt;TenantMiddleware&gt;();  // Add to pipeline
///
/// ORDER MATTERS: Middleware runs in the ORDER it's registered.
/// TenantMiddleware must run AFTER authentication (so JWT is validated first)
/// but BEFORE routing (so the correct DB is connected before handlers run).
///
/// DESIGN PATTERN: Middleware Pattern / Chain of Responsibility
/// </summary>
public class TenantMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<TenantMiddleware> _logger;
    private const string TenantHeaderName = "X-Tenant-Id";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(30);

    public TenantMiddleware(RequestDelegate next, ILogger<TenantMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>
    /// Runs for every HTTP request. This is the middleware's main method.
    ///
    /// PARAMETER EXPLANATION:
    /// - HttpContext: Contains everything about the current request (headers, body, user, etc.)
    /// - ITenantStore: Injected PER REQUEST by DI (middleware supports method injection)
    /// - IMemoryCache: Singleton cache shared across all requests
    /// </summary>
    public async Task InvokeAsync(
        HttpContext context,
        ITenantStore tenantStore,
        IMemoryCache cache)
    {
        // Skip tenant resolution for certain paths (health checks, swagger, etc.)
        var path = context.Request.Path.Value?.ToLower() ?? "";
        if (ShouldSkipTenantResolution(path))
        {
            await _next(context);
            return;
        }

        // R2-DEV-03C: anonymous password recovery is answered uniformly by AuthService, which
        // resolves the tenant authoritatively from the Master DB itself. The middleware must not
        // answer first with TENANT_HEADER_MISSING / TENANT_NOT_FOUND / TENANT_INACTIVE — those
        // would tell an anonymous caller whether a tenant code exists and is active — and it
        // must not consult its cache either (a warm or cold entry is itself observable in
        // timing). So these requests pass straight through: no header check, no cache access,
        // no store lookup, nothing placed in HttpContext.Items. Authenticated identities never
        // take this branch and keep the full enforcement below (mismatch, fresh lookup, 404/403).
        // B1: the anonymous revocation-only endpoint is passed through for the same reason.
        if (IsAnonymousTenantUniformAuthRequest(context))
        {
            await _next(context);
            return;
        }

        // Step 1: Read tenant identifier from request header
        if (!context.Request.Headers.TryGetValue(TenantHeaderName, out var tenantIdentifier)
            || string.IsNullOrWhiteSpace(tenantIdentifier))
        {
            _logger.LogWarning("Request missing {Header} header from {IP}",
                TenantHeaderName, context.Connection.RemoteIpAddress);

            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Missing required header: {TenantHeaderName}",
                code = "TENANT_HEADER_MISSING"
            });
            return; // SHORT-CIRCUIT: Don't call _next, request stops here
        }

        var isAuthenticated = context.User.Identity?.IsAuthenticated == true;

        // Step 2: SECURITY — Cross-check tenant header against JWT tenant_id claim.
        // If the user is authenticated, their token contains a tenant_id claim set at login.
        // The X-Tenant-Id header MUST match. This prevents authenticated users from
        // pivoting to a different tenant's data by simply changing the header.
        //
        // R2-DEV-02A: this runs BEFORE the tenant lookup. The lookup below reads the tenant's
        // current status from the master database, so running it first would let a user of
        // tenant A learn, in real time, whether tenant B exists or is active, just by changing
        // the header. Rejecting the mismatch first means an authenticated caller only ever
        // learns the status of the tenant their own token names, and costs no database read.
        //
        // R2-DEV-02B-1: the tenant_id claim is MANDATORY for an authenticated request. Every
        // access token this API issues carries it (AuthService login and refresh), so a token
        // without it — or with an empty/whitespace value — is not one of ours to trust, and
        // must not let the X-Tenant-Id header alone choose the tenant. It gets the same
        // 403 TENANT_MISMATCH, decided before any cache access or database lookup.
        if (isAuthenticated)
        {
            var tokenTenantId = context.User.FindFirst("tenant_id")?.Value;
            if (string.IsNullOrWhiteSpace(tokenTenantId)
                || !string.Equals(tokenTenantId, tenantIdentifier.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "SECURITY: Tenant mismatch — header={HeaderTenant}, token={TokenTenant}, user={User}, IP={IP}",
                    tenantIdentifier.ToString(), tokenTenantId ?? "<missing>",
                    context.User.Identity!.Name, context.Connection.RemoteIpAddress);

                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "Tenant context mismatch. The X-Tenant-Id header does not match your authentication context.",
                    code = "TENANT_MISMATCH"
                });
                return;
            }
        }

        // Step 3: Look up tenant.
        //
        // The cache key uses the CANONICAL tenant code, not the raw header. Tenant resolution
        // is case-insensitive, so "ACME" and "acme" are the same tenant — keying the cache on
        // the raw header would give that one tenant an unbounded number of cache entries, one
        // per casing a client happens to send, and each new casing would miss the cache and
        // hit the master database. Normalizing here is the same canonicalization the store
        // applies, so the key and the lookup can no longer disagree.
        //
        // The header itself is deliberately left untouched below: the value passed to the
        // store, the values logged, and the JWT cross-check at Step 2 all still see exactly
        // what the client sent.
        var cacheKey = $"tenant:{TenantCode.Normalize(tenantIdentifier!)}";
        TenantInfo? tenant;

        if (isAuthenticated)
        {
            // R2-DEV-02A: an authenticated request NEVER trusts a cached status. A tenant
            // deactivated (or removed) after its entry was cached must be refused on the very
            // next authenticated request, not up to 30 minutes later. The store reads the
            // master database directly (no tracking, no cache of its own).
            try
            {
                tenant = await tenantStore.GetByIdentifierAsync(tenantIdentifier!);
            }
            catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
            {
                // FAIL CLOSED: if the authoritative status cannot be read, the request is
                // refused. Deliberately no fallback to a cached entry — a stale "active" is
                // exactly what this check exists to stop trusting.
                _logger.LogError(ex, "Tenant status lookup failed for {TenantId}; request denied", tenantIdentifier.ToString());
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "Tenant status could not be verified. Try again later.",
                    code = "TENANT_STATUS_UNAVAILABLE"
                });
                return;
            }

            // Keep the shared cache in step with what was just read, so unauthenticated
            // requests (which still use it) see the fresh status too.
            if (tenant is null)
                cache.Remove(cacheKey);
            else
                cache.Set(cacheKey, tenant, CacheDuration);
        }
        else if (!cache.TryGetValue(cacheKey, out tenant))
        {
            // Unauthenticated (anonymous endpoints such as refresh or forgot-password): the
            // existing 30-minute cache still applies. Cache miss — query the master database.
            tenant = await tenantStore.GetByIdentifierAsync(tenantIdentifier!);

            if (tenant is not null)
            {
                // Cache the tenant info for 30 minutes
                cache.Set(cacheKey, tenant, CacheDuration);
                _logger.LogDebug("Cached tenant {TenantId} for {Duration}", tenantIdentifier, CacheDuration);
            }
        }

        // Step 4: Validate tenant exists and is active
        if (tenant is null)
        {
            _logger.LogWarning("Tenant not found: {TenantId}", tenantIdentifier.ToString());
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Tenant '{tenantIdentifier}' not found",
                code = "TENANT_NOT_FOUND"
            });
            return;
        }

        if (!tenant.IsActive)
        {
            _logger.LogWarning("Inactive tenant attempted access: {TenantId}", tenantIdentifier.ToString());
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "Tenant account is inactive. Contact administrator.",
                code = "TENANT_INACTIVE"
            });
            return;
        }

        // Step 5: Store tenant info in HttpContext.Items for downstream use
        context.Items["CurrentTenant"] = tenant;

        _logger.LogDebug("Resolved tenant: {TenantName} ({TenantId})", tenant.Name, tenant.Identifier);

        // Step 6: Call the next middleware in the pipeline
        await _next(context);
    }

    /// <summary>
    /// R2-DEV-03C — true only for an ANONYMOUS <c>POST</c> to exactly
    /// <c>/api/v1/auth/forgot-password</c> or <c>/api/v1/auth/reset-password</c>
    /// (B1: or <c>/api/v1/auth/revoke-session</c>).
    /// <para>The path is compared whole and case-insensitively (routing is case-insensitive, so
    /// every casing reaches the same action), allowing only the single trailing <c>/</c> that
    /// routing also maps to the same action. Anything else — another method, a sub-path, a
    /// sibling such as <c>forgot-password-x</c> — gets ordinary tenant enforcement.</para>
    /// <para>An authenticated identity (a validated bearer token) is never exempt.</para>
    /// </summary>
    private static bool IsAnonymousTenantUniformAuthRequest(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated == true)
            return false;

        if (!HttpMethods.IsPost(context.Request.Method))
            return false;

        var path = context.Request.Path.Value;
        if (string.IsNullOrEmpty(path))
            return false;

        if (path.Length > 1 && path[^1] == '/')
            path = path[..^1];

        return string.Equals(path, ForgotPasswordPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, ResetPasswordPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, RevokeSessionPath, StringComparison.OrdinalIgnoreCase);
    }

    private const string ForgotPasswordPath = "/api/v1/auth/forgot-password";
    private const string ResetPasswordPath = "/api/v1/auth/reset-password";
    private const string RevokeSessionPath = "/api/v1/auth/revoke-session";

    /// <summary>
    /// Some endpoints don't need tenant resolution (public endpoints).
    /// </summary>
    private static bool ShouldSkipTenantResolution(string path)
    {
        return path.StartsWith("/health")
            || path.StartsWith("/swagger")
            || path.StartsWith("/api/v1/auth/login")
            || path.StartsWith("/hubs/");
    }
}
