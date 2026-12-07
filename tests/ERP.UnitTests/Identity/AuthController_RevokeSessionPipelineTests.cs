using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using ERP.Api.Controllers.v1;
using ERP.Api.RateLimiting;
using ERP.Application.Abstractions.Email;
using ERP.Application.Abstractions.Identity;
using ERP.Application.Abstractions.Identity.Contracts;
using ERP.Application.Abstractions.MultiTenancy;
using ERP.Identity.Abstractions;
using ERP.Identity.Abstractions.Persistence;
using ERP.Identity.Configuration;
using ERP.Identity.Entities;
using ERP.Identity.Persistence;
using ERP.Identity.Services;
using ERP.Infrastructure.Tenant;
using ERP.Persistence.Context;
using ERP.Persistence.Interceptors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using TenantEntity = ERP.Identity.Entities.Tenant;

namespace ERP.UnitTests.Identity;

/// <summary>
/// B1 — POST /api/v1/auth/revoke-session through the HTTP PIPELINE (in-process): real routing,
/// the real rate limiter policy, the real TenantMiddleware, the real AuthController and
/// AuthService, real TokenService (genuinely signed JWTs), EF Core InMemory.
/// NOT covered: Kestrel, UseAuthentication (the route is anonymous; the bearer handler is
/// replaced by setting HttpContext.User where a test needs an authenticated identity).
/// </summary>
public class AuthController_RevokeSessionPipelineTests : IDisposable
{
    private const string Path = "/api/v1/auth/revoke-session";
    private const string UniformBody = "{\"error\":\"Invalid revocation proof.\"}";

    private readonly ServiceProvider _root;
    private readonly RequestDelegate _app;

    public AuthController_RevokeSessionPipelineTests() : this(null) { }

    private AuthController_RevokeSessionPipelineTests(Func<IServiceProvider, IMasterUnitOfWork>? uow)
    {
        RuntimeHelpers.RunClassConstructor(typeof(AuthServiceTestBase).TypeHandle);

        var dbName = Guid.NewGuid().ToString();
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(c => c.UserId).Returns(Guid.NewGuid().ToString());

        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns(Environments.Production);
        env.SetupGet(e => e.ApplicationName).Returns("ERP.Api");
        env.SetupGet(e => e.ContentRootPath).Returns(AppContext.BaseDirectory);
        env.SetupGet(e => e.ContentRootFileProvider).Returns(new NullFileProvider());
        env.SetupGet(e => e.WebRootFileProvider).Returns(new NullFileProvider());

        var jwt = new JwtSettings
        {
            SecretKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48)),
            Issuer = "b1-tests", Audience = "b1-tests", AccessTokenExpirationMinutes = 60, RefreshTokenExpirationDays = 7,
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddSingleton(new DiagnosticListener("ERP.UnitTests"));
        services.AddSingleton<DiagnosticSource>(sp => sp.GetRequiredService<DiagnosticListener>());
        services.AddSingleton(env.Object);
        services.AddSingleton<IHostEnvironment>(env.Object);
        services.AddRouting();
        services.AddControllers().AddApplicationPart(typeof(AuthController).Assembly);
        services.AddRevocationRateLimiting(); // the production policy

        services.AddDbContext<MasterDbContext>(o => o
            .UseInMemoryDatabase(dbName)
            .AddInterceptors(new AuditableEntityInterceptor(currentUser.Object)));
        services.AddScoped<ITenantStore, MasterDbTenantStore>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IUserSessionRepository, UserSessionRepository>();
        services.AddScoped<IUserPasswordHistoryRepository, UserPasswordHistoryRepository>();
        services.AddScoped<ITenantRepository, TenantRepository>();
        if (uow is null) services.AddScoped<IMasterUnitOfWork, MasterUnitOfWork>();
        else services.AddScoped(uow);
        services.AddSingleton(Options.Create(jwt));
        services.AddSingleton<ITokenService, TokenService>();
        services.AddSingleton(new Mock<IEmailService>().Object);
        services.AddSingleton(Options.Create(new RefreshTokenSettings
        {
            HmacKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48)),
        }));
        services.AddSingleton<IRefreshTokenHasher, RefreshTokenHasher>();
        services.AddScoped<IAuthService, AuthService>();

        _root = services.BuildServiceProvider();

        var app = new ApplicationBuilder(_root);
        app.UseRouting();
        app.UseRateLimiter();
        app.UseMiddleware<TenantMiddleware>();
        app.UseEndpoints(e => e.MapControllers());
        _app = app.Build();
    }

    public void Dispose() => _root.Dispose();

    private sealed record Response(int Status, string Body);

    private async Task<Response> PostAsync(string path, object body, string? tenantHeader = null, string ip = "203.0.113.10",
        ClaimsPrincipal? user = null, string method = "POST")
    {
        using var scope = _root.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        if (user is not null) context.User = user;
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        if (tenantHeader is not null) context.Request.Headers["X-Tenant-Id"] = tenantHeader;
        context.Response.Body = new MemoryStream();

        await _app(context);

        context.Response.Body.Position = 0;
        return new Response(context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    private Task<Response> RevokeAsync(string access, string refresh, string? tenantHeader = null, string ip = "203.0.113.10") =>
        PostAsync(Path, new { accessToken = access, refreshToken = refresh }, tenantHeader, ip);

    private async Task<(LoginResponse Pair, Guid UserId)> SeedAndLoginAsync(string code = "acme", bool alsoInactiveTenant = true)
    {
        var user = new AppUser
        {
            UserName = "dev", NormalizedUserName = "DEV", Email = "dev@example.com", NormalizedEmail = "DEV@EXAMPLE.COM",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Password@123", workFactor: 4), FirstName = "D", LastName = "V",
            IsActive = true, SecurityStamp = Guid.NewGuid().ToString(),
        };
        var tenant = new TenantEntity { Code = TenantCode.Normalize(code), Name = code, ConnectionString = "x", DbProvider = "SqlServer", IsActive = true, CreatedAt = DateTime.UtcNow };
        using (var scope = _root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MasterDbContext>();
            db.AddRange(user, tenant);
            if (alsoInactiveTenant)
                db.Add(new TenantEntity { Code = TenantCode.Normalize("dormant"), Name = "dormant", ConnectionString = "x", DbProvider = "SqlServer", IsActive = false, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            db.Add(new UserTenant { UserId = user.Id, TenantId = tenant.Id, IsActive = true });
            await db.SaveChangesAsync();
        }

        using (var scope = _root.CreateScope())
        {
            var login = await scope.ServiceProvider.GetRequiredService<IAuthService>().LoginAsync(new LoginRequest("dev", "Password@123"), code);
            Assert.True(login.IsSuccess);
            return (login.Value, user.Id);
        }
    }

    private async Task<bool> RevokedAsync()
    {
        using var scope = _root.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<MasterDbContext>().Set<UserSession>().AsNoTracking().SingleAsync()).IsRevoked;
    }

    // ── contract ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ValidPair_NoTenantHeader_204_EmptyBody_NoCredentials()
    {
        var (pair, _) = await SeedAndLoginAsync();

        var r = await RevokeAsync(pair.AccessToken, pair.RefreshToken);

        Assert.Equal(204, r.Status);
        Assert.Equal(string.Empty, r.Body);
        Assert.True(await RevokedAsync());
    }

    [Fact]
    public async Task ValidPair_RepeatedRevocation_204Again()
    {
        var (pair, _) = await SeedAndLoginAsync();

        Assert.Equal(204, (await RevokeAsync(pair.AccessToken, pair.RefreshToken)).Status);
        Assert.Equal(204, (await RevokeAsync(pair.AccessToken, pair.RefreshToken)).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("acme")]
    [InlineData("dormant")]
    [InlineData("no-such-tenant")]
    public async Task ValidPair_AnyTenantHeader_IsIgnored_204(string? header)
    {
        var (pair, _) = await SeedAndLoginAsync();

        Assert.Equal(204, (await RevokeAsync(pair.AccessToken, pair.RefreshToken, header)).Status);
    }

    [Fact]
    public async Task InvalidProofs_AreIndistinguishable_WhateverTheTenantHeader()
    {
        var (pair, _) = await SeedAndLoginAsync();
        var randomRefresh = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));
        var probes = new (string Access, string Refresh)[]
        {
            (pair.AccessToken, randomRefresh),        // valid JWT, unknown refresh token
            ("not.a.jwt", pair.RefreshToken),         // garbage JWT
            ("a.b.c", "zzz"),                         // structurally JWT-like, unsigned junk
        };

        var answers = new List<Response>();
        var ip = 0;
        foreach (var header in new string?[] { null, "acme", "dormant", "no-such-tenant" })
        foreach (var (a, rt) in probes)
            answers.Add(await RevokeAsync(a, rt, header, ip: $"198.51.100.{++ip}"));

        Assert.All(answers, r =>
        {
            Assert.Equal(401, r.Status);
            Assert.Equal(UniformBody, r.Body);
            Assert.DoesNotContain("TENANT", r.Body, StringComparison.OrdinalIgnoreCase);
        });
        Assert.False(await RevokedAsync());
    }

    [Fact]
    public async Task NullBody_IsInvalidProof_401()
    {
        await SeedAndLoginAsync();
        var r = await PostAsync(Path, new { }, ip: "198.51.100.200");
        Assert.True(r.Status is 401 or 400, $"status {r.Status}"); // model validation may answer 400 for a missing body
        Assert.False(await RevokedAsync());
    }

    // ── abuse control ───────────────────────────────────────────────────────

    [Fact]
    public async Task RateLimit_PerClientAddress_UniformTooManyRequests()
    {
        var (pair, _) = await SeedAndLoginAsync();
        const string attacker = "192.0.2.66";

        for (var i = 0; i < RevocationRateLimit.PermitLimit; i++)
            Assert.Equal(401, (await RevokeAsync("not.a.jwt", "x", ip: attacker)).Status);

        var limitedInvalid = await RevokeAsync("not.a.jwt", "x", ip: attacker);
        var limitedValid = await RevokeAsync(pair.AccessToken, pair.RefreshToken, ip: attacker);
        Assert.Equal(429, limitedInvalid.Status);
        Assert.Equal(429, limitedValid.Status);
        Assert.Equal(limitedInvalid.Body, limitedValid.Body); // nothing about the proof leaks
        Assert.False(await RevokedAsync());                   // limited before the controller ran

        // Another client address is unaffected.
        Assert.Equal(204, (await RevokeAsync(pair.AccessToken, pair.RefreshToken, ip: "192.0.2.77")).Status);
    }

    // ── middleware exemption is exact and anonymous-only ────────────────────

    [Theory]
    [InlineData("/api/v1/auth/revoke-session-x", "POST")]
    [InlineData("/api/v1/auth/revoke-session/extra", "POST")]
    [InlineData("/api/v1/auth/revoke-session", "GET")]
    public async Task NonExactPathOrMethod_GetsOrdinaryTenantEnforcement(string path, string method)
    {
        var r = await PostAsync(path, new { }, method: method, ip: "198.51.100.150");
        Assert.Equal(400, r.Status);
        Assert.Contains("TENANT_HEADER_MISSING", r.Body);
    }

    [Fact]
    public async Task AuthenticatedCaller_IsNotExempt_FromTenantEnforcement()
    {
        var (pair, userId) = await SeedAndLoginAsync();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim("tenant_id", "acme")], "Bearer"));

        var r = await PostAsync(Path, new { accessToken = pair.AccessToken, refreshToken = pair.RefreshToken }, tenantHeader: null, user: user, ip: "198.51.100.151");

        Assert.Equal(400, r.Status);
        Assert.Contains("TENANT_HEADER_MISSING", r.Body);
    }

    // ── outcomes ────────────────────────────────────────────────────────────

    [Fact]
    public async Task CommitOutcomeUnknown_503_RevocationUnconfirmed()
    {
        var armed = new StrongBox<bool>(false); // seed and login normally; arm only for the revocation
        using var t = new AuthController_RevokeSessionPipelineTests(sp =>
        {
            IMasterUnitOfWork real = new MasterUnitOfWork(sp.GetRequiredService<MasterDbContext>());
            return armed.Value ? new CommitThenThrowUnitOfWork(real) : real;
        });
        var (pair, _) = await t.SeedAndLoginAsync();
        armed.Value = true;

        var r = await t.RevokeAsync(pair.AccessToken, pair.RefreshToken);

        Assert.Equal(503, r.Status);
        Assert.Contains("REVOCATION_UNCONFIRMED", r.Body);
        Assert.True(await t.RevokedAsync()); // it did commit; the caller was told UNCONFIRMED, not success
        armed.Value = false;
        Assert.Equal(204, (await t.RevokeAsync(pair.AccessToken, pair.RefreshToken)).Status); // retry confirms
    }

    [Fact]
    public async Task FailureBeforeCommit_503_RevocationNotApplied()
    {
        var armed = new StrongBox<bool>(false);
        using var t = new AuthController_RevokeSessionPipelineTests(sp =>
            armed.Value ? new FailBeforeCommitUnitOfWork() : new MasterUnitOfWork(sp.GetRequiredService<MasterDbContext>()));
        var (pair, _) = await t.SeedAndLoginAsync();
        armed.Value = true;

        var r = await t.RevokeAsync(pair.AccessToken, pair.RefreshToken);

        Assert.Equal(503, r.Status);
        Assert.Contains("REVOCATION_NOT_APPLIED", r.Body);
        Assert.False(await t.RevokedAsync());
    }


    // ── existing /auth/logout contract is unchanged ─────────────────────────

    [Fact]
    public void Logout_Contract_Unchanged_And_RevokeSession_IsAnonymousAndRateLimited()
    {
        var logout = typeof(AuthController).GetMethod(nameof(AuthController.Logout))!;
        Assert.Equal("logout", logout.GetCustomAttribute<HttpPostAttribute>()!.Template);
        Assert.NotNull(logout.GetCustomAttribute<AuthorizeAttribute>());
        Assert.Null(logout.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Null(logout.GetCustomAttribute<EnableRateLimitingAttribute>());
        Assert.Equal([typeof(LogoutRequest)], logout.GetParameters().Select(p => p.ParameterType));

        var revoke = typeof(AuthController).GetMethod(nameof(AuthController.RevokeSession))!;
        Assert.Equal("revoke-session", revoke.GetCustomAttribute<HttpPostAttribute>()!.Template);
        Assert.NotNull(revoke.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Equal(RevocationRateLimit.PolicyName, revoke.GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName);
    }
}
