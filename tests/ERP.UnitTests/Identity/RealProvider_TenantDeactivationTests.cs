using System.Diagnostics;
using ERP.Application.Abstractions.Email;
using ERP.Application.Abstractions.Identity.Contracts;
using ERP.Application.Abstractions.MultiTenancy;
using ERP.Identity.Abstractions.Persistence;
using ERP.Identity.Entities;
using ERP.Identity.Persistence;
using ERP.Identity.Services;
using ERP.Persistence.Context;
using ERP.SharedKernel.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit.Abstractions;

namespace ERP.UnitTests.Identity;

// ═════════════════════════════════════════════════════════════════════════════
// R2-DEV-03B — REAL-PROVIDER verification (SQL Server and PostgreSQL) of tenant deactivation
// versus login and refresh.
//
// Runs only when ERP_03A_SQLSERVER / ERP_03A_POSTGRESQL hold a server-level connection string
// (otherwise every test reports SKIPPED). Uses RealProviderHarness: each class migrates its own
// disposable erp_03a_tmp_<guid> database and drops only that database afterwards.
//
// Two kinds of evidence:
//  * CONTENDED rounds — N logins/refreshes and one deactivation released together by a barrier at
//    transaction entry, so they race for the tenant lock in an uncontrolled order. Invariant
//    checked every round: once the deactivation has committed, NO session of the tenant is
//    usable, whoever won.
//  * DETERMINISTIC orderings — one side is held INSIDE its transaction with its tenant lock
//    taken; the test proves the other side is BLOCKED (has not completed after a hold period),
//    then releases and checks the outcome. Both directions, for login and for refresh.
// ═════════════════════════════════════════════════════════════════════════════

public abstract class RealProviderTenantDeactivationScenarios(RealProvider provider, ITestOutputHelper output) : IAsyncLifetime
{
    protected RealProviderHarness H = null!;
    protected readonly ITestOutputHelper Output = output;
    private static readonly TimeSpan BlockedProbe = TimeSpan.FromMilliseconds(1500);

    public async Task InitializeAsync()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(RealProviderHarness.VariableFor(provider))))
            H = await RealProviderHarness.CreateAsync(provider);
    }

    public async Task DisposeAsync()
    {
        if (H is not null) await H.DisposeAsync();
    }

    // ── wiring ──────────────────────────────────────────────────────────────────

    protected sealed record AuthReq(AuthService Service, MasterDbContext Context, HookedTenantRepository Tenants) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    protected AuthReq NewAuth(Func<IMasterUnitOfWork, IMasterUnitOfWork>? wrap = null)
    {
        var ctx = H.NewContext();
        IMasterUnitOfWork uow = new MasterUnitOfWork(ctx);
        if (wrap is not null) uow = wrap(uow);
        var tenants = new HookedTenantRepository(new TenantRepository(ctx));
        var svc = new AuthService(new UserRepository(ctx), new UserSessionRepository(ctx), new UserPasswordHistoryRepository(ctx),
            tenants, uow, H.NewTokenService(), H.NewHasher(), new Mock<IEmailService>().Object,
            Options.Create(H.JwtSettings), Options.Create(H.RefreshSettings), NullLogger<AuthService>.Instance);
        return new AuthReq(svc, ctx, tenants);
    }

    protected sealed record TenantReq(TenantManagementService Service, MasterDbContext Context,
        HookedTenantRepository Tenants, HookedUserSessionRepository Sessions) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    protected TenantReq NewTenantService(Func<IMasterUnitOfWork, IMasterUnitOfWork>? wrap = null)
    {
        var ctx = H.NewContext();
        IMasterUnitOfWork uow = new MasterUnitOfWork(ctx);
        if (wrap is not null) uow = wrap(uow);
        var tenants = new HookedTenantRepository(new TenantRepository(ctx));
        var sessions = new HookedUserSessionRepository(new UserSessionRepository(ctx));
        var svc = new TenantManagementService(tenants, sessions, uow, new Mock<ITenantProvider>(MockBehavior.Strict).Object,
            NullLogger<TenantManagementService>.Instance);
        return new TenantReq(svc, ctx, tenants, sessions);
    }

    // ── seed + probes ──────────────────────────────────────────────────────────

    protected async Task<Tenant> SeedTenantAsync()
    {
        await using var ctx = H.NewContext();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var tenant = new Tenant
        {
            Code = TenantCode.Normalize("t" + suffix), Name = "T " + suffix, ConnectionString = "unused",
            DbProvider = "SqlServer", IsActive = true, CreatedAt = DateTime.UtcNow,
        };
        ctx.Add(tenant);
        await ctx.SaveChangesAsync();
        return tenant;
    }

    protected async Task<AppUser> SeedUserAsync(params Tenant[] memberOf)
    {
        await using var ctx = H.NewContext();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var user = new AppUser
        {
            UserName = "u" + suffix, NormalizedUserName = ("u" + suffix).ToUpperInvariant(),
            Email = $"u{suffix}@example.com", NormalizedEmail = $"U{suffix}@EXAMPLE.COM",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(RealProviderHarness.Password, workFactor: 4),
            FirstName = "R", LastName = "P", IsActive = true, SecurityStamp = Guid.NewGuid().ToString(),
        };
        ctx.Add(user);
        await ctx.SaveChangesAsync();
        foreach (var t in memberOf) ctx.Add(new UserTenant { UserId = user.Id, TenantId = t.Id, IsActive = true, JoinedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
        return user;
    }

    protected Task<LoginResponse> LoginAsync(AppUser user, Tenant tenant) => H.LoginAsync(user, tenant);

    protected async Task<Result<LoginResponse>> TryLoginAsync(AuthService svc, AppUser user, Tenant tenant)
        => await svc.LoginAsync(new LoginRequest(user.UserName, RealProviderHarness.Password), tenant.Code);

    protected async Task<Result<LoginResponse>> RefreshAsync(LoginResponse pair, Tenant tenant)
    {
        await using var req = NewAuth();
        return await req.Service.RefreshTokenAsync(new RefreshTokenRequest(pair.AccessToken, pair.RefreshToken), tenant.Code);
    }

    protected async Task<List<UserSession>> SessionsOfAsync(Guid tenantId)
    {
        await using var ctx = H.NewContext();
        return await ctx.Set<UserSession>().AsNoTracking().Where(s => s.TenantId == tenantId).ToListAsync();
    }

    protected async Task<bool> TenantActiveAsync(Guid id)
    {
        await using var ctx = H.NewContext();
        return (await ctx.Set<Tenant>().AsNoTracking().SingleAsync(t => t.Id == id)).IsActive;
    }

    protected async Task SetTenantActiveDirectlyAsync(Guid id, bool active)
    {
        await using var ctx = H.NewContext();
        await ctx.Set<Tenant>().Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, active));
    }

    protected Task<bool> AcceptedAsync(AppUser user, LoginResponse pair) => H.JtiActiveAsync(user.Id, RealProviderHarness.JtiOf(pair.AccessToken));

    protected async Task AssertNoUsableSessionAsync(Tenant tenant, IEnumerable<(AppUser User, LoginResponse Pair)> issued)
    {
        Assert.False(await TenantActiveAsync(tenant.Id));
        Assert.All(await SessionsOfAsync(tenant.Id), s => Assert.True(s.IsRevoked, $"session {s.Id} survived the deactivation"));
        foreach (var (user, pair) in issued)
        {
            Assert.False(await AcceptedAsync(user, pair));
            Assert.True((await RefreshAsync(pair, tenant)).IsFailure);
        }
    }

    private static (TaskCompletionSource Arrived, TaskCompletionSource Release, Func<Task> Hook) Gate()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (arrived, release, async () =>
        {
            arrived.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(60));
        });
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // CONTENDED: logins vs deactivation (03B-08)
    // ═══════════════════════════════════════════════════════════════════════════

    protected async Task Scenario_ConcurrentLogins_VersusDeactivation(int rounds, int logins)
    {
        int loginsWon = 0, loginsRefused = 0;
        for (var round = 1; round <= rounds; round++)
        {
            var tenant = await SeedTenantAsync();
            var users = new List<AppUser>();
            for (var i = 0; i < logins; i++) users.Add(i % 2 == 0 || users.Count == 0 ? await SeedUserAsync(tenant) : users[^1]); // some share a user (multi-device)

            using var barrier = new Barrier(logins + 1);
            var reqs = users.Select(_ => NewAuth(u => new BarrierTransactionUnitOfWork(u, barrier))).ToList();
            var deact = NewTenantService(u => new BarrierTransactionUnitOfWork(u, barrier));
            try
            {
                var loginTasks = reqs.Select((r, i) => Task.Run(() => TryLoginAsync(r.Service, users[i], tenant))).ToList();
                var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
                await Task.WhenAll(loginTasks.Cast<Task>().Append(deactTask)).WaitAsync(TimeSpan.FromSeconds(90));

                Assert.True(deactTask.Result.IsSuccess, deactTask.Result.IsFailure ? deactTask.Result.Error.Code : null);
                var issued = new List<(AppUser, LoginResponse)>();
                for (var i = 0; i < loginTasks.Count; i++)
                {
                    var r = loginTasks[i].Result;
                    if (r.IsSuccess) { loginsWon++; issued.Add((users[i], r.Value)); }
                    else { loginsRefused++; Assert.Equal("Auth.TenantInactive", r.Error.Code); }
                }
                Assert.Equal(issued.Count, (await SessionsOfAsync(tenant.Id)).Count); // refused logins minted nothing
                await AssertNoUsableSessionAsync(tenant, issued);
            }
            finally
            {
                foreach (var r in reqs) await r.DisposeAsync();
                await deact.DisposeAsync();
            }
        }

        Output.WriteLine($"{provider}: {rounds} rounds × ({logins} logins ‖ 1 deactivation): logins committed before deactivation {loginsWon}×, refused {loginsRefused}×; zero surviving sessions in every round.");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // CONTENDED: refreshes vs deactivation (03B-09)
    // ═══════════════════════════════════════════════════════════════════════════

    protected async Task Scenario_ConcurrentRefreshes_VersusDeactivation(int rounds, int sessions)
    {
        int rotated = 0, refused = 0;
        for (var round = 1; round <= rounds; round++)
        {
            var tenant = await SeedTenantAsync();
            var alice = await SeedUserAsync(tenant);
            var bob = await SeedUserAsync(tenant);
            var pairs = new List<(AppUser User, LoginResponse Pair)>();
            for (var i = 0; i < sessions; i++)
            {
                var u = i % 2 == 0 ? alice : bob;
                pairs.Add((u, await LoginAsync(u, tenant)));
            }

            using var barrier = new Barrier(sessions + 1);
            var reqs = pairs.Select(_ => NewAuth(u => new BarrierTransactionUnitOfWork(u, barrier))).ToList();
            var deact = NewTenantService(u => new BarrierTransactionUnitOfWork(u, barrier));
            try
            {
                var refreshTasks = reqs.Select((r, i) => Task.Run(() =>
                    r.Service.RefreshTokenAsync(new RefreshTokenRequest(pairs[i].Pair.AccessToken, pairs[i].Pair.RefreshToken), tenant.Code))).ToList();
                var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
                await Task.WhenAll(refreshTasks.Cast<Task>().Append(deactTask)).WaitAsync(TimeSpan.FromSeconds(90));

                Assert.True(deactTask.Result.IsSuccess, deactTask.Result.IsFailure ? deactTask.Result.Error.Code : null);
                var issued = new List<(AppUser, LoginResponse)>(pairs);
                for (var i = 0; i < refreshTasks.Count; i++)
                {
                    var r = refreshTasks[i].Result;
                    if (r.IsSuccess) { rotated++; issued.Add((pairs[i].User, r.Value)); }
                    else { refused++; Assert.Contains(r.Error.Code, new[] { "Auth.TenantInactive", "Auth.InvalidRefreshToken" }); }
                }
                Assert.Equal(sessions, (await SessionsOfAsync(tenant.Id)).Count);
                await AssertNoUsableSessionAsync(tenant, issued); // rotated AND original pairs all dead
            }
            finally
            {
                foreach (var r in reqs) await r.DisposeAsync();
                await deact.DisposeAsync();
            }
        }

        Output.WriteLine($"{provider}: {rounds} rounds × ({sessions} refreshes ‖ 1 deactivation): rotations committed before deactivation {rotated}×, refused {refused}×; zero usable sessions in every round.");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // DETERMINISTIC orderings (03B-08/09/10), both directions
    // ═══════════════════════════════════════════════════════════════════════════

    protected async Task Scenario_LoginHoldsLock_DeactivationWaits_ThenRevokesTheNewSession()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var (arrived, release, hook) = Gate();

        await using var login = NewAuth();
        login.Tenants.AfterSharedLock = hook;               // login: tx open, SHARED lock held
        var loginTask = Task.Run(() => TryLoginAsync(login.Service, user, tenant));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var deact = NewTenantService();
        var sw = Stopwatch.StartNew();
        var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
        await Task.Delay(BlockedProbe);
        Assert.False(deactTask.IsCompleted, "deactivation must wait for the in-flight login's shared lock");

        release.SetResult();
        var loginResult = await loginTask.WaitAsync(TimeSpan.FromSeconds(30));
        var deactResult = await deactTask.WaitAsync(TimeSpan.FromSeconds(30));
        sw.Stop();

        Assert.True(loginResult.IsSuccess);
        Assert.True(deactResult.IsSuccess);
        await AssertNoUsableSessionAsync(tenant, [(user, loginResult.Value)]);
        Output.WriteLine($"{provider}: deactivation blocked ≥{BlockedProbe.TotalMilliseconds:F0} ms behind login's shared lock (total {sw.ElapsedMilliseconds} ms); login committed first, then its session was revoked.");
    }

    protected async Task Scenario_DeactivationHoldsLock_LoginWaits_ThenIsRefused()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var (arrived, release, hook) = Gate();

        await using var deact = NewTenantService();
        deact.Sessions.BeforeRevokeAll = hook;              // deactivation: tenant UPDATEd, EXCLUSIVE lock held
        var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var login = NewAuth();
        var loginTask = Task.Run(() => TryLoginAsync(login.Service, user, tenant));
        await Task.Delay(BlockedProbe);
        Assert.False(loginTask.IsCompleted, "login must wait for the uncommitted deactivation");

        release.SetResult();
        var deactResult = await deactTask.WaitAsync(TimeSpan.FromSeconds(30));
        var loginResult = await loginTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(deactResult.IsSuccess);
        Assert.True(loginResult.IsFailure);
        Assert.Equal("Auth.TenantInactive", loginResult.Error.Code);
        Assert.Empty(await SessionsOfAsync(tenant.Id));
        Output.WriteLine($"{provider}: login blocked ≥{BlockedProbe.TotalMilliseconds:F0} ms behind the uncommitted deactivation, then refused (Auth.TenantInactive); no session created.");
    }

    protected async Task Scenario_RefreshHoldsLock_DeactivationWaits_ThenRevokesTheRotatedSession()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var pair = await LoginAsync(user, tenant);
        var (arrived, release, hook) = Gate();

        await using var refresh = NewAuth();
        refresh.Tenants.AfterSharedLock = hook;
        var refreshTask = Task.Run(() => refresh.Service.RefreshTokenAsync(new RefreshTokenRequest(pair.AccessToken, pair.RefreshToken), tenant.Code));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var deact = NewTenantService();
        var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
        await Task.Delay(BlockedProbe);
        Assert.False(deactTask.IsCompleted, "deactivation must wait for the in-flight rotation's shared lock");

        release.SetResult();
        var refreshResult = await refreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        var deactResult = await deactTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(refreshResult.IsSuccess);                 // rotation committed first…
        Assert.True(deactResult.IsSuccess);
        var row = Assert.Single(await SessionsOfAsync(tenant.Id));
        Assert.Equal(2, row.RotationVersion);                 // …then revoked on top of it (1 → 2)
        Assert.Equal("TenantDeactivated", row.RevokedReason);
        await AssertNoUsableSessionAsync(tenant, [(user, pair), (user, refreshResult.Value)]);
        Output.WriteLine($"{provider}: deactivation blocked ≥{BlockedProbe.TotalMilliseconds:F0} ms behind refresh's shared lock; rotation committed (v1) then revoked (v2); new pair dead on every instance.");
    }

    protected async Task Scenario_DeactivationHoldsLock_RefreshWaits_ThenIsRefused()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var pair = await LoginAsync(user, tenant);
        var (arrived, release, hook) = Gate();

        await using var deact = NewTenantService();
        deact.Sessions.BeforeRevokeAll = hook;
        var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var refresh = NewAuth();
        var refreshTask = Task.Run(() => refresh.Service.RefreshTokenAsync(new RefreshTokenRequest(pair.AccessToken, pair.RefreshToken), tenant.Code));
        await Task.Delay(BlockedProbe);
        Assert.False(refreshTask.IsCompleted, "refresh must wait for the uncommitted deactivation");

        release.SetResult();
        var deactResult = await deactTask.WaitAsync(TimeSpan.FromSeconds(30));
        var refreshResult = await refreshTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(deactResult.IsSuccess);
        Assert.True(refreshResult.IsFailure);
        Assert.Contains(refreshResult.Error.Code, new[] { "Auth.TenantInactive", "Auth.InvalidRefreshToken" });
        var row = Assert.Single(await SessionsOfAsync(tenant.Id));
        Assert.Equal(1, row.RotationVersion);                 // never rotated; revoked once
        Assert.Equal("TenantDeactivated", row.RevokedReason);
        await using (var ctx = H.NewContext())
            Assert.False(await ctx.Set<ConsumedRefreshToken>().AnyAsync(c => c.SessionId == row.Id));
        await AssertNoUsableSessionAsync(tenant, [(user, pair)]);
        Output.WriteLine($"{provider}: refresh blocked ≥{BlockedProbe.TotalMilliseconds:F0} ms behind the uncommitted deactivation, then refused ({refreshResult.Error.Code}); nothing rotated or consumed.");
    }

    protected async Task Scenario_SharedLocks_DoNotSerialiseLogins()
    {
        var tenant = await SeedTenantAsync();
        var a = await SeedUserAsync(tenant);
        var b = await SeedUserAsync(tenant);
        var (arrived, release, hook) = Gate();

        await using var holder = NewAuth();
        holder.Tenants.AfterSharedLock = hook;
        var holderTask = Task.Run(() => TryLoginAsync(holder.Service, a, tenant));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var other = NewAuth();
        var otherResult = await TryLoginAsync(other.Service, b, tenant).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(otherResult.IsSuccess);                   // completed while the first still holds its shared lock
        Assert.False(holderTask.IsCompleted);

        release.SetResult();
        Assert.True((await holderTask.WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);
        Output.WriteLine($"{provider}: a second login committed while the first held the tenant's shared lock — logins are not serialised.");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Isolation, reactivation, atomicity, ambiguity, multi-instance (03B-01..07, 12, 13)
    // ═══════════════════════════════════════════════════════════════════════════

    protected async Task Scenario_MultiUserMultiDevice_CrossTenantIsolation()
    {
        var a = await SeedTenantAsync();
        var b = await SeedTenantAsync();
        var alice = await SeedUserAsync(a, b);
        var bob = await SeedUserAsync(a);
        var carol = await SeedUserAsync(b);
        var inA = new List<(AppUser, LoginResponse)> { (alice, await LoginAsync(alice, a)), (alice, await LoginAsync(alice, a)), (bob, await LoginAsync(bob, a)) };
        var inB = new List<(AppUser U, LoginResponse P)> { (alice, await LoginAsync(alice, b)), (alice, await LoginAsync(alice, b)), (carol, await LoginAsync(carol, b)) };
        var bBefore = (await SessionsOfAsync(b.Id)).ToDictionary(s => s.Id);

        await using (var deact = NewTenantService())
            Assert.True((await deact.Service.DeactivateAsync(a.Id)).IsSuccess);

        await AssertNoUsableSessionAsync(a, inA);
        Assert.True(await TenantActiveAsync(b.Id));
        foreach (var s in await SessionsOfAsync(b.Id))
        {
            Assert.False(s.IsRevoked);
            Assert.Equal(bBefore[s.Id].RotationVersion, s.RotationVersion);
        }
        foreach (var (u, p) in inB)
        {
            Assert.True(await AcceptedAsync(u, p));
            Assert.True((await RefreshAsync(p, b)).IsSuccess);
        }
        Output.WriteLine($"{provider}: tenant A (2 users, 3 devices) fully revoked; tenant B (incl. the same user's 2 devices) untouched and refreshable.");
    }

    protected async Task Scenario_Reactivation_RequiresFreshLogin_RevokedNeverRevive()
    {
        var a = await SeedTenantAsync();
        var user = await SeedUserAsync(a);
        var old = await LoginAsync(user, a);
        await using (var d = NewTenantService()) Assert.True((await d.Service.DeactivateAsync(a.Id)).IsSuccess);
        var revoked = Assert.Single(await SessionsOfAsync(a.Id));

        await SetTenantActiveDirectlyAsync(a.Id, true);

        Assert.False(await AcceptedAsync(user, old));
        Assert.True((await RefreshAsync(old, a)).IsFailure);
        var stillRevoked = (await SessionsOfAsync(a.Id)).Single(s => s.Id == revoked.Id);
        Assert.True(stillRevoked.IsRevoked);
        Assert.Equal(revoked.RotationVersion, stillRevoked.RotationVersion);
        var fresh = await LoginAsync(user, a);
        Assert.True(await AcceptedAsync(user, fresh));
        Assert.True((await RefreshAsync(fresh, a)).IsSuccess);
        Output.WriteLine($"{provider}: after re-activation the revoked session stayed revoked; only a fresh login worked.");
    }

    protected async Task Scenario_AtomicRollback_And_AmbiguousCommit()
    {
        // (1) Both UPDATEs execute on the server, then the operation fails before COMMIT.
        var a = await SeedTenantAsync();
        var user = await SeedUserAsync(a);
        var pair = await LoginAsync(user, a);
        await using (var d = NewTenantService())
        {
            var inner = new UserSessionRepository(d.Context);
            d.Sessions.RevokeAllOverride = async () =>
            {
                var n = await inner.RevokeAllForTenantAsync(a.Id, "TenantDeactivated", DateTime.UtcNow);
                Assert.Equal(1, n); // really executed inside the transaction
                throw new DbUpdateException("simulated failure after both updates", new TimeoutException("simulated"));
            };
            var r = await d.Service.DeactivateAsync(a.Id);
            Assert.Equal("Tenant.DeactivationFailed", r.Error.Code);
        }
        Assert.True(await TenantActiveAsync(a.Id));
        Assert.False(Assert.Single(await SessionsOfAsync(a.Id)).IsRevoked);
        Assert.True(await AcceptedAsync(user, pair));

        // (2) Commit really happens, then the caller sees a failure: never reported as success.
        await using (var d = NewTenantService(u => new CommitThenThrowUnitOfWork(u)))
        {
            var r = await d.Service.DeactivateAsync(a.Id);
            Assert.Equal("Tenant.DeactivationOutcomeUnknown", r.Error.Code);
        }
        await AssertNoUsableSessionAsync(a, [(user, pair)]); // it did commit, atomically
        Output.WriteLine($"{provider}: failure after both UPDATEs rolled back status AND revocations; an ambiguous commit was reported as Tenant.DeactivationOutcomeUnknown.");
    }

    protected async Task Scenario_MultiInstance_AccessTokenInvalidation(int instances)
    {
        var a = await SeedTenantAsync();
        var users = new[] { await SeedUserAsync(a), await SeedUserAsync(a) };
        var pairs = new List<(AppUser U, LoginResponse P)>();
        foreach (var u in users) { pairs.Add((u, await LoginAsync(u, a))); pairs.Add((u, await LoginAsync(u, a))); }

        var contexts = Enumerable.Range(0, instances).Select(_ => H.NewContext()).ToList();
        try
        {
            foreach (var ctx in contexts)
            foreach (var (u, p) in pairs)
                Assert.True(await new UserSessionRepository(ctx).IsAccessTokenSessionActiveAsync(u.Id, RealProviderHarness.JtiOf(p.AccessToken), DateTime.UtcNow));

            await using (var d = NewTenantService()) Assert.True((await d.Service.DeactivateAsync(a.Id)).IsSuccess);

            foreach (var ctx in contexts)
            foreach (var (u, p) in pairs)
                Assert.False(await new UserSessionRepository(ctx).IsAccessTokenSessionActiveAsync(u.Id, RealProviderHarness.JtiOf(p.AccessToken), DateTime.UtcNow));
        }
        finally
        {
            foreach (var c in contexts) await c.DisposeAsync();
        }
        Output.WriteLine($"{provider}: {pairs.Count} access tokens accepted by {instances} independent instances before, rejected by all of them immediately after the deactivation commit.");
    }
}

public sealed class RealSqlServer_TenantDeactivationTests(ITestOutputHelper output)
    : RealProviderTenantDeactivationScenarios(RealProvider.SqlServer, output)
{
    [RealProviderFact(RealProvider.SqlServer)] public Task ConcurrentLogins_VersusDeactivation() => Scenario_ConcurrentLogins_VersusDeactivation(rounds: 25, logins: 4);
    [RealProviderFact(RealProvider.SqlServer)] public Task ConcurrentRefreshes_VersusDeactivation() => Scenario_ConcurrentRefreshes_VersusDeactivation(rounds: 25, sessions: 4);
    [RealProviderFact(RealProvider.SqlServer)] public Task LoginHoldsLock_DeactivationWaits() => Scenario_LoginHoldsLock_DeactivationWaits_ThenRevokesTheNewSession();
    [RealProviderFact(RealProvider.SqlServer)] public Task DeactivationHoldsLock_LoginWaits() => Scenario_DeactivationHoldsLock_LoginWaits_ThenIsRefused();
    [RealProviderFact(RealProvider.SqlServer)] public Task RefreshHoldsLock_DeactivationWaits() => Scenario_RefreshHoldsLock_DeactivationWaits_ThenRevokesTheRotatedSession();
    [RealProviderFact(RealProvider.SqlServer)] public Task DeactivationHoldsLock_RefreshWaits() => Scenario_DeactivationHoldsLock_RefreshWaits_ThenIsRefused();
    [RealProviderFact(RealProvider.SqlServer)] public Task SharedLocks_DoNotSerialiseLogins() => Scenario_SharedLocks_DoNotSerialiseLogins();
    [RealProviderFact(RealProvider.SqlServer)] public Task MultiUserMultiDevice_CrossTenantIsolation() => Scenario_MultiUserMultiDevice_CrossTenantIsolation();
    [RealProviderFact(RealProvider.SqlServer)] public Task Reactivation_RequiresFreshLogin() => Scenario_Reactivation_RequiresFreshLogin_RevokedNeverRevive();
    [RealProviderFact(RealProvider.SqlServer)] public Task AtomicRollback_And_AmbiguousCommit() => Scenario_AtomicRollback_And_AmbiguousCommit();
    [RealProviderFact(RealProvider.SqlServer)] public Task MultiInstance_AccessTokenInvalidation() => Scenario_MultiInstance_AccessTokenInvalidation(instances: 4);
}

public sealed class RealPostgreSql_TenantDeactivationTests(ITestOutputHelper output)
    : RealProviderTenantDeactivationScenarios(RealProvider.PostgreSql, output)
{
    [RealProviderFact(RealProvider.PostgreSql)] public Task ConcurrentLogins_VersusDeactivation() => Scenario_ConcurrentLogins_VersusDeactivation(rounds: 25, logins: 4);
    [RealProviderFact(RealProvider.PostgreSql)] public Task ConcurrentRefreshes_VersusDeactivation() => Scenario_ConcurrentRefreshes_VersusDeactivation(rounds: 25, sessions: 4);
    [RealProviderFact(RealProvider.PostgreSql)] public Task LoginHoldsLock_DeactivationWaits() => Scenario_LoginHoldsLock_DeactivationWaits_ThenRevokesTheNewSession();
    [RealProviderFact(RealProvider.PostgreSql)] public Task DeactivationHoldsLock_LoginWaits() => Scenario_DeactivationHoldsLock_LoginWaits_ThenIsRefused();
    [RealProviderFact(RealProvider.PostgreSql)] public Task RefreshHoldsLock_DeactivationWaits() => Scenario_RefreshHoldsLock_DeactivationWaits_ThenRevokesTheRotatedSession();
    [RealProviderFact(RealProvider.PostgreSql)] public Task DeactivationHoldsLock_RefreshWaits() => Scenario_DeactivationHoldsLock_RefreshWaits_ThenIsRefused();
    [RealProviderFact(RealProvider.PostgreSql)] public Task SharedLocks_DoNotSerialiseLogins() => Scenario_SharedLocks_DoNotSerialiseLogins();
    [RealProviderFact(RealProvider.PostgreSql)] public Task MultiUserMultiDevice_CrossTenantIsolation() => Scenario_MultiUserMultiDevice_CrossTenantIsolation();
    [RealProviderFact(RealProvider.PostgreSql)] public Task Reactivation_RequiresFreshLogin() => Scenario_Reactivation_RequiresFreshLogin_RevokedNeverRevive();
    [RealProviderFact(RealProvider.PostgreSql)] public Task AtomicRollback_And_AmbiguousCommit() => Scenario_AtomicRollback_And_AmbiguousCommit();
    [RealProviderFact(RealProvider.PostgreSql)] public Task MultiInstance_AccessTokenInvalidation() => Scenario_MultiInstance_AccessTokenInvalidation(instances: 4);
}
