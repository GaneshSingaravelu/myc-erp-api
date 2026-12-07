using System.IdentityModel.Tokens.Jwt;
using System.Runtime.CompilerServices;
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
using ERP.Persistence.Context;
using ERP.Persistence.Interceptors;
using ERP.SharedKernel.Results;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace ERP.UnitTests.Identity;

/// <summary>
/// R2-DEV-03B — tenant deactivation revokes every session of the tenant, atomically, and no
/// login or refresh can create or keep a usable session around it.
///
/// <para>These run on SQLite (relational: real transactions, real rollback, set-based UPDATEs)
/// with a real <see cref="TokenService"/>, so tokens, JTIs and HMAC digests are genuine. SQLite
/// is single-writer and the tests share one connection, so the "races" here are DETERMINISTIC
/// interleavings driven by hooks; true concurrency and the row-lock protocol are proven against
/// real SQL Server and PostgreSQL in <c>RealProvider_TenantDeactivationTests</c>.</para>
///
/// <para>Acceptance-criterion ids (03B-xx) are in each test name.</para>
/// </summary>
public sealed class TenantDeactivationRevocationTests : IDisposable
{
    private const string Password = "Password@123";

    private readonly SqliteConnection _connection;
    private readonly ICurrentUserService _currentUser;

    private readonly JwtSettings _jwt = new()
    {
        SecretKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48)),
        Issuer = "erp-03b-tests", Audience = "erp-03b-tests",
        AccessTokenExpirationMinutes = 60, RefreshTokenExpirationDays = 7,
    };

    private readonly RefreshTokenSettings _refresh = new()
    {
        HmacKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48)),
        DuplicateWindowSeconds = 10,
    };

    public TenantDeactivationRevocationTests()
    {
        RuntimeHelpers.RunClassConstructor(typeof(AuthServiceTestBase).TypeHandle); // Identity entity configs, once
        var cu = new Mock<ICurrentUserService>();
        cu.SetupGet(c => c.UserId).Returns(Guid.NewGuid().ToString());
        _currentUser = cu.Object;
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        using var ctx = NewContext();
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    // ── factories ──────────────────────────────────────────────────────────────

    private MasterDbContext NewContext() => new(new DbContextOptionsBuilder<MasterDbContext>()
        .UseSqlite(_connection)
        .AddInterceptors(new AuditableEntityInterceptor(_currentUser))
        .Options);

    private IRefreshTokenHasher Hasher => new RefreshTokenHasher(Options.Create(_refresh));

    private sealed class HookedTokenService(ITokenService inner) : ITokenService
    {
        public Action? OnGenerateAccessToken { get; set; }
        public Action? OnGenerateRefreshToken { get; set; }

        public string GenerateAccessToken(AppUser user, IList<string> roles, IList<string> permissions, string tenantId, string jti)
        {
            OnGenerateAccessToken?.Invoke();
            return inner.GenerateAccessToken(user, roles, permissions, tenantId, jti);
        }

        public string GenerateRefreshToken()
        {
            OnGenerateRefreshToken?.Invoke();
            return inner.GenerateRefreshToken();
        }

        public System.Security.Claims.ClaimsPrincipal? GetPrincipalFromExpiredToken(string token) => inner.GetPrincipalFromExpiredToken(token);
        public System.Security.Claims.ClaimsPrincipal? ValidateRevocationProofToken(string token) => inner.ValidateRevocationProofToken(token);
    }

    private sealed record AuthRequest(AuthService Service, MasterDbContext Context, HookedTokenService Tokens,
        HookedTenantRepository Tenants, HookedUserSessionRepository Sessions) : IDisposable
    {
        public void Dispose() => Context.Dispose();
    }

    private AuthRequest NewAuth(Func<IMasterUnitOfWork, IMasterUnitOfWork>? wrapUow = null, CallLog? log = null)
    {
        var ctx = NewContext();
        IMasterUnitOfWork uow = new MasterUnitOfWork(ctx);
        if (wrapUow is not null) uow = wrapUow(uow);
        var tokens = new HookedTokenService(new TokenService(Options.Create(_jwt)));
        var tenants = new HookedTenantRepository(new TenantRepository(ctx), log);
        var sessions = new HookedUserSessionRepository(new UserSessionRepository(ctx), log);
        var svc = new AuthService(new UserRepository(ctx), sessions, new UserPasswordHistoryRepository(ctx), tenants, uow,
            tokens, Hasher, new Mock<IEmailService>().Object, Options.Create(_jwt), Options.Create(_refresh),
            NullLogger<AuthService>.Instance);
        return new AuthRequest(svc, ctx, tokens, tenants, sessions);
    }

    private sealed record TenantRequest(TenantManagementService Service, MasterDbContext Context,
        HookedTenantRepository Tenants, HookedUserSessionRepository Sessions) : IDisposable
    {
        public void Dispose() => Context.Dispose();
    }

    private TenantRequest NewTenantService(Func<IMasterUnitOfWork, IMasterUnitOfWork>? wrapUow = null, CallLog? log = null)
    {
        var ctx = NewContext();
        IMasterUnitOfWork uow = new MasterUnitOfWork(ctx);
        if (wrapUow is not null) uow = wrapUow(uow);
        var tenants = new HookedTenantRepository(new TenantRepository(ctx), log);
        var sessions = new HookedUserSessionRepository(new UserSessionRepository(ctx), log);
        var provider = new Mock<ITenantProvider>(MockBehavior.Strict); // DeactivateAsync must not consult it
        var svc = new TenantManagementService(tenants, sessions, uow, provider.Object, NullLogger<TenantManagementService>.Instance);
        return new TenantRequest(svc, ctx, tenants, sessions);
    }

    private async Task<Result> DeactivateAsync(Guid tenantId, Func<IMasterUnitOfWork, IMasterUnitOfWork>? wrapUow = null,
        Action<TenantRequest>? configure = null)
    {
        using var req = NewTenantService(wrapUow);
        configure?.Invoke(req);
        return await req.Service.DeactivateAsync(tenantId);
    }

    // ── seed + helpers ─────────────────────────────────────────────────────────

    private async Task<Tenant> SeedTenantAsync(string code)
    {
        using var ctx = NewContext();
        var tenant = new Tenant
        {
            Code = TenantCode.Normalize(code), Name = code + " Mfg", ConnectionString = "unused",
            DbProvider = "SqlServer", IsActive = true, CreatedAt = DateTime.UtcNow,
        };
        ctx.Add(tenant);
        await ctx.SaveChangesAsync();
        return tenant;
    }

    private async Task<AppUser> SeedUserAsync(string name, params Tenant[] memberOf)
    {
        using var ctx = NewContext();
        var user = new AppUser
        {
            UserName = name, NormalizedUserName = name.ToUpperInvariant(),
            Email = $"{name}@example.com", NormalizedEmail = $"{name}@EXAMPLE.COM".ToUpperInvariant(),
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, workFactor: 4),
            FirstName = "T", LastName = "U", IsActive = true, SecurityStamp = Guid.NewGuid().ToString(),
        };
        ctx.Add(user);
        await ctx.SaveChangesAsync();
        foreach (var t in memberOf)
            ctx.Add(new UserTenant { UserId = user.Id, TenantId = t.Id, IsActive = true, JoinedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
        return user;
    }

    private async Task<LoginResponse> LoginAsync(AppUser user, Tenant tenant)
    {
        using var req = NewAuth();
        var r = await req.Service.LoginAsync(new LoginRequest(user.UserName, Password), tenant.Code);
        Assert.True(r.IsSuccess, r.IsFailure ? r.Error.Code : null);
        return r.Value;
    }

    private async Task<Result<LoginResponse>> RefreshAsync(LoginResponse pair, Tenant tenant)
    {
        using var req = NewAuth();
        return await req.Service.RefreshTokenAsync(new RefreshTokenRequest(pair.AccessToken, pair.RefreshToken), tenant.Code);
    }

    private async Task<List<UserSession>> SessionsOfTenantAsync(Guid tenantId)
    {
        using var ctx = NewContext();
        return await ctx.Set<UserSession>().AsNoTracking().Where(s => s.TenantId == tenantId).ToListAsync();
    }

    private async Task<UserSession> SessionByJtiAsync(string accessToken)
    {
        var jti = JtiOf(accessToken);
        using var ctx = NewContext();
        return await ctx.Set<UserSession>().AsNoTracking().SingleAsync(s => s.AccessTokenJti == jti);
    }

    /// <summary>"Another instance": a brand-new context and repository, the same DB check OnTokenValidated runs.</summary>
    private async Task<bool> AccessTokenAcceptedAsync(AppUser user, LoginResponse pair)
    {
        using var ctx = NewContext();
        return await new UserSessionRepository(ctx).IsAccessTokenSessionActiveAsync(user.Id, JtiOf(pair.AccessToken), DateTime.UtcNow);
    }

    private async Task<bool> TenantActiveAsync(Guid id)
    {
        using var ctx = NewContext();
        return (await ctx.Set<Tenant>().AsNoTracking().SingleAsync(t => t.Id == id)).IsActive;
    }

    private async Task SetTenantActiveDirectlyAsync(Guid id, bool active)
    {
        // Out-of-band status change (no reactivation API exists, by design).
        using var ctx = NewContext();
        var t = await ctx.Set<Tenant>().SingleAsync(x => x.Id == id);
        t.IsActive = active;
        await ctx.SaveChangesAsync();
    }

    private static string JtiOf(string accessToken) => new JwtSecurityTokenHandler().ReadJwtToken(accessToken).Id;

    private static DbUpdateException DbFailure() => new("simulated database failure", new TimeoutException("simulated"));

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-01 — all sessions of the tenant, across users and devices
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B01_Deactivation_RevokesEverySessionOfTheTenant_AcrossUsersAndDevices()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var bob = await SeedUserAsync("bob", a);
        var aliceLaptop = await LoginAsync(alice, a);
        var alicePhone = await LoginAsync(alice, a);
        var bobLaptop = await LoginAsync(bob, a);
        var rotated = (await RefreshAsync(bobLaptop, a)).Value; // a rotated session (version 1)
        var versionsBefore = (await SessionsOfTenantAsync(a.Id)).ToDictionary(s => s.Id, s => s.RotationVersion);

        var result = await DeactivateAsync(a.Id);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.False(await TenantActiveAsync(a.Id));
        var after = await SessionsOfTenantAsync(a.Id);
        Assert.Equal(3, after.Count);
        Assert.All(after, s =>
        {
            Assert.True(s.IsRevoked);
            Assert.Equal("TenantDeactivated", s.RevokedReason);
            Assert.NotNull(s.RevokedAt);
            Assert.Equal(versionsBefore[s.Id] + 1, s.RotationVersion); // 03A concurrency token bumped
        });
        foreach (var (user, pair) in new[] { (alice, aliceLaptop), (alice, alicePhone), (bob, rotated) })
            Assert.False(await AccessTokenAcceptedAsync(user, pair));
    }

    [Fact]
    public async Task B01_AlreadyRevokedSessions_KeepTheirOriginalReasonAndVersion()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var loggedOut = await LoginAsync(alice, a);
        var live = await LoginAsync(alice, a);
        using (var req = NewAuth())
            Assert.True((await req.Service.LogoutAsync(alice.Id, loggedOut.RefreshToken)).IsSuccess);
        var before = await SessionByJtiAsync(loggedOut.AccessToken);

        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);

        var stillLogout = await SessionByJtiAsync(loggedOut.AccessToken);
        Assert.Equal("Logout", stillLogout.RevokedReason);
        Assert.Equal(before.RotationVersion, stillLogout.RotationVersion);
        Assert.Equal(before.RevokedAt, stillLogout.RevokedAt);
        Assert.Equal("TenantDeactivated", (await SessionByJtiAsync(live.AccessToken)).RevokedReason);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-02 — other tenants unaffected (including the same user's sessions there)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B02_OtherTenants_AreUntouched_IncludingTheSameUsersSessions()
    {
        var a = await SeedTenantAsync("acme");
        var b = await SeedTenantAsync("bolt");
        var alice = await SeedUserAsync("alice", a, b);
        var carol = await SeedUserAsync("carol", b);
        var aliceInA = await LoginAsync(alice, a);
        var aliceInB = await LoginAsync(alice, b);
        var carolInB = await LoginAsync(carol, b);
        var bBefore = await SessionsOfTenantAsync(b.Id);

        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);

        Assert.True(await TenantActiveAsync(b.Id));
        var bAfter = await SessionsOfTenantAsync(b.Id);
        Assert.Equal(bBefore.Count, bAfter.Count);
        foreach (var s in bAfter)
        {
            var was = bBefore.Single(x => x.Id == s.Id);
            Assert.False(s.IsRevoked);
            Assert.Equal(was.RotationVersion, s.RotationVersion);
            Assert.Equal(was.RefreshTokenHash, s.RefreshTokenHash);
        }
        Assert.False(await AccessTokenAcceptedAsync(alice, aliceInA));
        Assert.True(await AccessTokenAcceptedAsync(alice, aliceInB));
        Assert.True(await AccessTokenAcceptedAsync(carol, carolInB));
        Assert.True((await RefreshAsync(aliceInB, b)).IsSuccess);
        Assert.True((await RefreshAsync(carolInB, b)).IsSuccess);
        Assert.True((await DeactivateAsync(b.Id)).IsSuccess); // and B can still be deactivated on its own
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-03 — access tokens rejected on every instance; 03B-04 — refresh and login refused
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B03_AccessTokens_AreRejectedByEveryInstance_ImmediatelyAfterCommit()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);

        // Three "instances", each with its own context, all reading before and after.
        var instances = Enumerable.Range(0, 3).Select(_ => NewContext()).ToList();
        try
        {
            foreach (var ctx in instances)
                Assert.True(await new UserSessionRepository(ctx).IsAccessTokenSessionActiveAsync(alice.Id, JtiOf(pair.AccessToken), DateTime.UtcNow));

            Assert.True((await DeactivateAsync(a.Id)).IsSuccess);

            foreach (var ctx in instances)
                Assert.False(await new UserSessionRepository(ctx).IsAccessTokenSessionActiveAsync(alice.Id, JtiOf(pair.AccessToken), DateTime.UtcNow));
        }
        finally
        {
            instances.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task B04_AfterDeactivation_RefreshAndLogin_IssueNothing()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);
        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);

        var refresh = await RefreshAsync(pair, a);
        Assert.True(refresh.IsFailure);
        Assert.Equal("Auth.InvalidRefreshToken", refresh.Error.Code); // revoked → not a live session

        using var req = NewAuth();
        var login = await req.Service.LoginAsync(new LoginRequest(alice.UserName, Password), a.Code);
        Assert.True(login.IsFailure);
        Assert.Equal("Auth.TenantInactive", login.Error.Code);
        Assert.Single(await SessionsOfTenantAsync(a.Id)); // nothing new minted
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-05 — reactivation requires a fresh login; 03B-06 — revoked never valid again
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B05_Reactivation_RequiresFreshLogin()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var old = await LoginAsync(alice, a);
        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);

        await SetTenantActiveDirectlyAsync(a.Id, true);

        Assert.False(await AccessTokenAcceptedAsync(alice, old));
        Assert.True((await RefreshAsync(old, a)).IsFailure);
        var fresh = await LoginAsync(alice, a);
        Assert.True(await AccessTokenAcceptedAsync(alice, fresh));
        Assert.True((await RefreshAsync(fresh, a)).IsSuccess);
    }

    [Fact]
    public async Task B06_PreviouslyRevokedSessions_NeverBecomeValidAgain_AcrossRepeatedCycles()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var first = await LoginAsync(alice, a);
        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);
        var revokedRow = await SessionByJtiAsync(first.AccessToken);

        for (var cycle = 0; cycle < 3; cycle++)
        {
            await SetTenantActiveDirectlyAsync(a.Id, true);
            Assert.False(await AccessTokenAcceptedAsync(alice, first));
            Assert.True((await RefreshAsync(first, a)).IsFailure);
            Assert.True((await DeactivateAsync(a.Id)).IsSuccess); // idempotent; must not touch revoked rows
            var row = await SessionByJtiAsync(first.AccessToken);
            Assert.True(row.IsRevoked);
            Assert.Equal(revokedRow.RotationVersion, row.RotationVersion);
            Assert.Equal(revokedRow.RevokedAt, row.RevokedAt);
        }
    }

    [Fact]
    public async Task B06_DeactivatingAnAlreadyInactiveTenant_StillRevokesLeftoverSessions()
    {
        // e.g. a tenant made inactive out-of-band before 03B: its sessions were never revoked.
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);
        await SetTenantActiveDirectlyAsync(a.Id, false);
        Assert.True(await AccessTokenAcceptedAsync(alice, pair)); // the pre-03B gap

        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);

        Assert.False(await AccessTokenAcceptedAsync(alice, pair));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-07 — status change and revocation commit atomically
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B07_RevocationFailure_RollsBackTheStatusChange()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);
        var before = await SessionByJtiAsync(pair.AccessToken);

        // The tenant UPDATE has executed inside the transaction when the session UPDATE fails.
        var result = await DeactivateAsync(a.Id, configure: r => r.Sessions.RevokeAllOverride = () => throw DbFailure());

        Assert.True(result.IsFailure);
        Assert.Equal("Tenant.DeactivationFailed", result.Error.Code);
        Assert.True(await TenantActiveAsync(a.Id));                      // status change rolled back
        var after = await SessionByJtiAsync(pair.AccessToken);
        Assert.False(after.IsRevoked);
        Assert.Equal(before.RotationVersion, after.RotationVersion);
        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);           // a retry then succeeds
        Assert.False(await AccessTokenAcceptedAsync(alice, pair));
    }

    [Fact]
    public async Task B07_FailureAfterBothUpdates_BeforeCommit_RollsBackBoth()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);

        // Both UPDATEs run for real, then the operation throws before the commit.
        var result = await DeactivateAsync(a.Id, configure: r =>
        {
            var inner = new UserSessionRepository(r.Context);
            r.Sessions.RevokeAllOverride = async () =>
            {
                await inner.RevokeAllForTenantAsync(a.Id, "TenantDeactivated", DateTime.UtcNow);
                throw DbFailure();
            };
        });

        Assert.Equal("Tenant.DeactivationFailed", result.Error.Code);
        Assert.True(await TenantActiveAsync(a.Id));
        Assert.False((await SessionByJtiAsync(pair.AccessToken)).IsRevoked);
        Assert.True(await AccessTokenAcceptedAsync(alice, pair));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-08 — login racing deactivation; 03B-09 — refresh racing deactivation
    // (deterministic interleavings; real concurrency is in the real-provider suite)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B08_DeactivationCommittingAfterLoginsStatusCheck_LoginIssuesNothing()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);

        using var req = NewAuth();
        // Login has passed credential, membership and the step-4c status check; the deactivation
        // commits while it is generating tokens — before it opens its transaction.
        req.Tokens.OnGenerateAccessToken = () => Assert.True(DeactivateAsync(a.Id).GetAwaiter().GetResult().IsSuccess);

        var login = await req.Service.LoginAsync(new LoginRequest(alice.UserName, Password), a.Code);

        Assert.True(login.IsFailure);
        Assert.Equal("Auth.TenantInactive", login.Error.Code);
        Assert.Empty(await SessionsOfTenantAsync(a.Id)); // no surviving session
    }

    [Fact]
    public async Task B08_LoginCommittingBeforeDeactivation_SessionIsRevokedByIt()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);       // login wins the lock, commits

        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);

        Assert.False(await AccessTokenAcceptedAsync(alice, pair));
        Assert.True((await RefreshAsync(pair, a)).IsFailure);
    }

    [Fact]
    public async Task B09_DeactivationCommittingDuringRefresh_RotationIsRefused_SessionStaysRevoked()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);
        var before = await SessionByJtiAsync(pair.AccessToken);

        using var req = NewAuth();
        // Refresh has passed every check (including the fast-path tenant check) and loaded the
        // session at version 0; the deactivation commits while it generates the new pair.
        req.Tokens.OnGenerateRefreshToken = () => Assert.True(DeactivateAsync(a.Id).GetAwaiter().GetResult().IsSuccess);

        var refresh = await req.Service.RefreshTokenAsync(new RefreshTokenRequest(pair.AccessToken, pair.RefreshToken), a.Code);

        Assert.True(refresh.IsFailure);
        Assert.Equal("Auth.TenantInactive", refresh.Error.Code);
        var after = await SessionByJtiAsync(pair.AccessToken);   // JTI unchanged → never rotated
        Assert.True(after.IsRevoked);
        Assert.Equal("TenantDeactivated", after.RevokedReason);  // the deactivation's revocation stands
        Assert.Equal(before.RefreshTokenHash, after.RefreshTokenHash);
        using var ctx = NewContext();
        Assert.Empty(await ctx.Set<ConsumedRefreshToken>().AsNoTracking().Where(c => c.SessionId == before.Id).ToListAsync());
    }

    [Fact]
    public async Task B09_RefreshCommittingBeforeDeactivation_RotatedPairIsDeadAfterwards()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);
        var rotated = await RefreshAsync(pair, a);
        Assert.True(rotated.IsSuccess);

        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);

        Assert.False(await AccessTokenAcceptedAsync(alice, rotated.Value));
        Assert.True((await RefreshAsync(rotated.Value, a)).IsFailure);
        Assert.True((await RefreshAsync(pair, a)).IsFailure);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-10 — one lock protocol: transaction → tenant lock → session writes → commit
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B10_Login_TakesTheSharedTenantLock_BeforeInsertingTheSession_InsideOneTransaction()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var log = new CallLog();
        using var req = NewAuth(u => new RecordingUnitOfWork(u, log), log);

        Assert.True((await req.Service.LoginAsync(new LoginRequest(alice.UserName, Password), a.Code)).IsSuccess);

        Assert.Equal(["tx:begin", "tenant:lock-shared", "session:add", "tx:save", "tx:commit-requested", "tx:end"], log.Entries);
    }

    [Fact]
    public async Task B10_Refresh_TakesTheSharedTenantLock_BeforeStagingTheRotation_InsideOneTransaction()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);
        var log = new CallLog();
        using var req = NewAuth(u => new RecordingUnitOfWork(u, log), log);

        Assert.True((await req.Service.RefreshTokenAsync(new RefreshTokenRequest(pair.AccessToken, pair.RefreshToken), a.Code)).IsSuccess);

        Assert.Equal(["tx:begin", "tenant:lock-shared", "session:add-consumed", "tx:save", "tx:commit-requested", "tx:end"], log.Entries);
    }

    [Fact]
    public async Task B10_Deactivation_TakesTheExclusiveTenantLock_BeforeRevokingSessions_InsideOneTransaction()
    {
        var a = await SeedTenantAsync("acme");
        var log = new CallLog();
        using var req = NewTenantService(u => new RecordingUnitOfWork(u, log), log);

        Assert.True((await req.Service.DeactivateAsync(a.Id)).IsSuccess);

        Assert.Equal(["tx:begin", "tenant:lock-exclusive+mark-inactive", "session:revoke-all-for-tenant", "tx:commit-requested", "tx:end"], log.Entries);
    }

    [Fact]
    public async Task B10_LockMethods_RefuseToRunOutsideATransaction_OnRealProviders()
    {
        // Real providers would otherwise take a lock that is released at once. Verified via the
        // provider check: SQL Server/PostgreSQL contexts without a transaction must throw.
        var options = new DbContextOptionsBuilder<MasterDbContext>()
            .UseSqlServer("Server=127.0.0.1,1;Database=never_opened;User Id=x;Password=x;TrustServerCertificate=True")
            .Options;
        using var ctx = new MasterDbContext(options);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new TenantRepository(ctx).LockActiveStatusForSessionAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new TenantRepository(ctx).MarkInactiveAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new UserSessionRepository(ctx).RevokeAllForTenantAsync(Guid.NewGuid(), "r", DateTime.UtcNow));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-11 — R2-DEV-03A guarantees preserved
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B11_HmacDigests_And_ConsumedHistory_ArePreservedByDeactivation()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);
        var rotated = (await RefreshAsync(pair, a)).Value;
        using (var ctx = NewContext())
        {
            var history = await ctx.Set<ConsumedRefreshToken>().AsNoTracking().SingleAsync();
            Assert.Equal(Hasher.Hash(pair.RefreshToken), history.TokenHash);
        }

        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);

        var session = await SessionByJtiAsync(rotated.AccessToken);
        Assert.Equal(Hasher.Hash(rotated.RefreshToken), session.RefreshTokenHash); // digest kept, never plaintext
        Assert.NotEqual(rotated.RefreshToken, session.RefreshTokenHash);
        Assert.Equal(2, session.RotationVersion);                                   // 1 rotation + 1 revocation
        using (var ctx = NewContext())
        {
            var history = await ctx.Set<ConsumedRefreshToken>().AsNoTracking().SingleAsync();
            Assert.Equal(Hasher.Hash(pair.RefreshToken), history.TokenHash);        // untouched
        }
        // A stale rotation of version 1 can no longer commit against the revoked row (version 2).
        Assert.True((await RefreshAsync(rotated, a)).IsFailure);
    }

    [Fact]
    public async Task B11_RefreshReuseDetection_StillRevokesOnlyThatFamily_WhenTenantIsActive()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var victim = await LoginAsync(alice, a);
        var other = await LoginAsync(alice, a);
        var rotated = (await RefreshAsync(victim, a)).Value;
        using (var ctx = NewContext())
        {
            var c = await ctx.Set<ConsumedRefreshToken>().SingleAsync();
            c.ConsumedAt = DateTime.UtcNow.AddMinutes(-1); // outside the duplicate window
            await ctx.SaveChangesAsync();
        }

        Assert.True((await RefreshAsync(victim, a)).IsFailure); // reuse

        Assert.Equal("RefreshTokenReuse", (await SessionByJtiAsync(rotated.AccessToken)).RevokedReason);
        Assert.True(await AccessTokenAcceptedAsync(alice, other));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-12 — database failures fail closed
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B12_Deactivation_LockFailure_ReportsFailure_AndChangesNothing()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);

        var result = await DeactivateAsync(a.Id, configure: r => r.Tenants.MarkInactiveOverride = () => throw DbFailure());

        Assert.Equal("Tenant.DeactivationFailed", result.Error.Code);
        Assert.True(await TenantActiveAsync(a.Id));
        Assert.True(await AccessTokenAcceptedAsync(alice, pair));
    }

    [Fact]
    public async Task B12_Deactivation_TransactionCannotBegin_ReportsFailure()
    {
        var a = await SeedTenantAsync("acme");
        var result = await DeactivateAsync(a.Id, _ => new FailBeforeCommitUnitOfWork());
        Assert.Equal("Tenant.DeactivationFailed", result.Error.Code);
        Assert.True(await TenantActiveAsync(a.Id));
    }

    [Fact]
    public async Task B12_Deactivation_NonDatabaseBug_IsNotAbsorbed()
    {
        var a = await SeedTenantAsync("acme");
        await Assert.ThrowsAsync<NullReferenceException>(() =>
            DeactivateAsync(a.Id, configure: r => r.Sessions.RevokeAllOverride = () => throw new NullReferenceException()));
        Assert.True(await TenantActiveAsync(a.Id)); // and it still rolled back
    }

    [Fact]
    public async Task B12_Login_LockFailure_PropagatesAndIssuesNoSession()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        using var req = NewAuth();
        req.Tenants.SharedLockOverride = () => throw DbFailure();

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            req.Service.LoginAsync(new LoginRequest(alice.UserName, Password), a.Code));

        Assert.Empty(await SessionsOfTenantAsync(a.Id));
    }

    [Fact]
    public async Task B12_Login_SessionInsertFailure_RollsBack_NoSessionSurvives()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        using var req = NewAuth();
        req.Tenants.AfterSharedLock = () => throw DbFailure(); // lock held, then the insert path fails

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            req.Service.LoginAsync(new LoginRequest(alice.UserName, Password), a.Code));

        Assert.Empty(await SessionsOfTenantAsync(a.Id));
    }

    [Fact]
    public async Task B12_Refresh_LockFailure_IssuesNothing_AndLeavesTheOldPairUsable()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);
        var before = await SessionByJtiAsync(pair.AccessToken);

        using (var req = NewAuth())
        {
            req.Tenants.SharedLockOverride = () => throw DbFailure();
            var r = await req.Service.RefreshTokenAsync(new RefreshTokenRequest(pair.AccessToken, pair.RefreshToken), a.Code);
            Assert.True(r.IsFailure);
            Assert.Equal("Auth.InvalidRefreshToken", r.Error.Code);
        }

        var after = await SessionByJtiAsync(pair.AccessToken);
        Assert.Equal(before.RotationVersion, after.RotationVersion);
        Assert.False(after.IsRevoked);
        Assert.True((await RefreshAsync(pair, a)).IsSuccess); // fail closed, not destructive
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-13 — an unknown commit outcome is never reported as success
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B13_Deactivation_AmbiguousCommit_IsNotReportedAsSuccess()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);

        var result = await DeactivateAsync(a.Id, u => new CommitThenThrowUnitOfWork(u));

        Assert.True(result.IsFailure);
        Assert.Equal("Tenant.DeactivationOutcomeUnknown", result.Error.Code);
        // It DID commit (the worst case of ambiguity) — and it committed atomically.
        Assert.False(await TenantActiveAsync(a.Id));
        Assert.False(await AccessTokenAcceptedAsync(alice, pair));
        Assert.True((await DeactivateAsync(a.Id)).IsSuccess); // re-check by retrying: idempotent
    }

    [Fact]
    public async Task B13_Login_AmbiguousCommit_ReturnsNoTokens()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        using var req = NewAuth(u => new CommitThenThrowUnitOfWork(u));

        await Assert.ThrowsAsync<MasterCommitOutcomeUnknownException>(() =>
            req.Service.LoginAsync(new LoginRequest(alice.UserName, Password), a.Code));
        // A session row may exist (it committed) but nobody holds its refresh token.
    }

    [Fact]
    public async Task B13_Refresh_AmbiguousCommit_ReturnsNoTokens()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);
        using var req = NewAuth(u => new CommitThenThrowUnitOfWork(u));

        var r = await req.Service.RefreshTokenAsync(new RefreshTokenRequest(pair.AccessToken, pair.RefreshToken), a.Code);

        Assert.True(r.IsFailure);
        Assert.Equal("Auth.InvalidRefreshToken", r.Error.Code);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 03B-14 — no cross-tenant modification, no new public surface
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task B14_UnknownTenant_ReturnsNotFound_AndWritesNothing()
    {
        var a = await SeedTenantAsync("acme");
        var alice = await SeedUserAsync("alice", a);
        var pair = await LoginAsync(alice, a);
        var log = new CallLog();
        using var req = NewTenantService(u => new RecordingUnitOfWork(u, log), log);

        var result = await req.Service.DeactivateAsync(Guid.NewGuid());

        Assert.Equal("Tenant.NotFound", result.Error.Code);
        Assert.Contains("tx:rollback-requested", log.Entries);
        Assert.DoesNotContain("session:revoke-all-for-tenant", log.Entries);
        Assert.True(await TenantActiveAsync(a.Id));
        Assert.True(await AccessTokenAcceptedAsync(alice, pair));
    }

    [Fact]
    public async Task B14_Deactivation_ChangesOnlyTheTargetTenantRow()
    {
        var a = await SeedTenantAsync("acme");
        var b = await SeedTenantAsync("bolt");
        var c = await SeedTenantAsync("core");
        await SetTenantActiveDirectlyAsync(c.Id, false);

        Assert.True((await DeactivateAsync(a.Id)).IsSuccess);

        Assert.False(await TenantActiveAsync(a.Id));
        Assert.True(await TenantActiveAsync(b.Id));
        Assert.False(await TenantActiveAsync(c.Id)); // unchanged (was already inactive)
        using var ctx = NewContext();
        var names = await ctx.Set<Tenant>().AsNoTracking().OrderBy(t => t.Code).Select(t => t.Name).ToListAsync();
        Assert.Equal(["acme Mfg", "bolt Mfg", "core Mfg"], names);
    }

    [Fact]
    public void B14_DeactivateAsync_HasNoCallerInProductionCode()
    {
        // The DELETE route keeps its fixed 405 (TenantsController_WithdrawalTests, strict mocks).
        // This pins the other half: nothing in src/ calls DeactivateAsync, so the internal
        // primitive is not reachable through any endpoint, hub, job or seeder.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ERP.slnx"))) root = root.Parent;
        Assert.NotNull(root);

        var callers = Directory.EnumerateFiles(Path.Combine(root!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllText(f).Contains("DeactivateAsync("))
            .Select(f => Path.GetFileName(f))
            .OrderBy(n => n)
            .ToList();

        // Only the declaration (interface) and the implementation mention it.
        Assert.Equal(["ITenantManagementService.cs", "TenantManagementService.cs"], callers);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // MasterUnitOfWork.ExecuteInTransactionAsync contract (relational)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Uow_RollbackDecision_DiscardsWrites()
    {
        var a = await SeedTenantAsync("acme");
        using var ctx = NewContext();
        var uow = new MasterUnitOfWork(ctx);

        var r = await uow.ExecuteInTransactionAsync(async ct =>
        {
            await new TenantRepository(ctx).MarkInactiveAsync(a.Id, ct);
            return MasterTransactionDecision<int>.Rollback(7);
        });

        Assert.Equal(7, r);
        Assert.True(await TenantActiveAsync(a.Id));
        Assert.Null(ctx.Database.CurrentTransaction);
    }

    [Fact]
    public async Task Uow_Exception_RollsBack_AndIsRethrownUnchanged()
    {
        var a = await SeedTenantAsync("acme");
        using var ctx = NewContext();
        var uow = new MasterUnitOfWork(ctx);
        var thrown = new InvalidTimeZoneException("boom");

        var caught = await Assert.ThrowsAsync<InvalidTimeZoneException>(() => uow.ExecuteInTransactionAsync<int>(async ct =>
        {
            await new TenantRepository(ctx).MarkInactiveAsync(a.Id, ct);
            throw thrown;
        }));

        Assert.Same(thrown, caught);
        Assert.True(await TenantActiveAsync(a.Id));
        Assert.Null(ctx.Database.CurrentTransaction);
    }

    [Fact]
    public async Task Uow_CommitDecision_Persists_AndOperationRunsExactlyOnce()
    {
        var a = await SeedTenantAsync("acme");
        using var ctx = NewContext();
        var calls = 0;

        await new MasterUnitOfWork(ctx).ExecuteInTransactionAsync(async ct =>
        {
            calls++;
            await new TenantRepository(ctx).MarkInactiveAsync(a.Id, ct);
            return MasterTransactionDecision<bool>.Commit(true);
        });

        Assert.Equal(1, calls);
        Assert.False(await TenantActiveAsync(a.Id));
    }

    [Fact]
    public async Task Uow_NestedTransaction_IsRefused()
    {
        using var ctx = NewContext();
        var uow = new MasterUnitOfWork(ctx);
        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInTransactionAsync(async _ =>
        {
            await uow.ExecuteInTransactionAsync(_ => Task.FromResult(MasterTransactionDecision<int>.Commit(1)));
            return MasterTransactionDecision<int>.Commit(0);
        }));
    }

    [Fact]
    public void MasterCommitOutcomeUnknownException_IsNotAnInvalidOperationException()
    {
        // GlobalExceptionMiddleware maps InvalidOperationException to 409 + message; this must be a generic 500.
        Assert.False(typeof(InvalidOperationException).IsAssignableFrom(typeof(MasterCommitOutcomeUnknownException)));
    }
}
