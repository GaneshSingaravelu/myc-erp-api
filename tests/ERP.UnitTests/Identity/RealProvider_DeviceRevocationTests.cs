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
using Moq;
using Xunit.Abstractions;

namespace ERP.UnitTests.Identity;

// ═════════════════════════════════════════════════════════════════════════════
// B1 — REAL-PROVIDER verification (SQL Server and PostgreSQL) of the revocation-only endpoint.
//
// Runs only when ERP_03A_SQLSERVER / ERP_03A_POSTGRESQL hold a server-level connection string
// (otherwise every test reports SKIPPED, never "passed"). Uses RealProviderHarness: each class
// migrates its own disposable erp_03a_tmp_<guid> database and drops only that database.
//
// Each "request" or "instance" is its own DbContext/connection. Contended rounds release both
// sides together (Barrier at the first SaveChanges, i.e. after every check, inside the
// transaction); deterministic orderings hold one side with a gate while the other commits.
// No concurrency here is mocked.
// ═════════════════════════════════════════════════════════════════════════════

public abstract class RealProviderDeviceRevocationScenarios(RealProvider provider, ITestOutputHelper output) : IAsyncLifetime
{
    protected RealProviderHarness H = null!;
    protected readonly ITestOutputHelper Output = output;

    public async Task InitializeAsync()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(RealProviderHarness.VariableFor(provider))))
            H = await RealProviderHarness.CreateAsync(provider);
    }

    public async Task DisposeAsync()
    {
        if (H is not null) await H.DisposeAsync();
    }

    private async Task<Result> RevokeAsync(LoginResponse pair, Func<IMasterUnitOfWork, IMasterUnitOfWork>? wrap = null)
    {
        var (svc, ctx) = H.NewRequest(wrap);
        await using (ctx) return await svc.RevokeDeviceSessionAsync(new RevokeSessionRequest(pair.AccessToken, pair.RefreshToken));
    }

    private async Task<Result<LoginResponse>> RefreshAsync(LoginResponse pair, Tenant tenant, Func<IMasterUnitOfWork, IMasterUnitOfWork>? wrap = null)
    {
        var (svc, ctx) = H.NewRequest(wrap);
        await using (ctx) return await svc.RefreshTokenAsync(new RefreshTokenRequest(pair.AccessToken, pair.RefreshToken), tenant.Code);
    }

    private Task<bool> AcceptedAsync(AppUser user, LoginResponse pair) => H.JtiActiveAsync(user.Id, RealProviderHarness.JtiOf(pair.AccessToken));

    // ── B1-R1: current pair, versioned write, multi-instance ───────────────────

    protected async Task Scenario_CurrentPair_Revokes_EveryInstanceRejectsImmediately(int instances)
    {
        var (user, tenant) = await H.SeedUserAsync();
        var target = await H.LoginAsync(user, tenant);
        var other = await H.LoginAsync(user, tenant);
        var before = await H.SessionByRefreshAsync(target.RefreshToken);

        var contexts = Enumerable.Range(0, instances).Select(_ => H.NewContext()).ToList();
        try
        {
            var jti = RealProviderHarness.JtiOf(target.AccessToken);
            foreach (var c in contexts)
                Assert.True(await new UserSessionRepository(c).IsAccessTokenSessionActiveAsync(user.Id, jti, DateTime.UtcNow));

            Assert.True((await RevokeAsync(target)).IsSuccess);

            foreach (var c in contexts)
                Assert.False(await new UserSessionRepository(c).IsAccessTokenSessionActiveAsync(user.Id, jti, DateTime.UtcNow));
        }
        finally
        {
            foreach (var c in contexts) await c.DisposeAsync();
        }

        var after = await H.SessionAsync(before.Id);
        Assert.True(after.IsRevoked);
        Assert.Equal(AuthService.DeviceRevokedReason, after.RevokedReason);
        Assert.Equal(before.RotationVersion + 1, after.RotationVersion);
        Assert.Equal(before.RefreshTokenHash, after.RefreshTokenHash);
        Assert.True((await RefreshAsync(target, tenant)).IsFailure);
        Assert.True(await AcceptedAsync(user, other));
        Assert.True((await RevokeAsync(target)).IsSuccess); // idempotent
        Assert.Equal(after.RotationVersion, (await H.SessionAsync(before.Id)).RotationVersion);
        Output.WriteLine($"{provider}: revocation committed once; {instances} independent instances rejected the access token immediately; other device unaffected.");
    }

    // ── B1-R2: rotation racing revocation (contended) ──────────────────────────

    protected async Task Scenario_RotationRacingRevocation_RevocationAlwaysWins(int rounds)
    {
        var (user, tenant) = await H.SeedUserAsync();
        int refreshWon = 0, refreshLost = 0;
        for (var round = 1; round <= rounds; round++)
        {
            var pair = await H.LoginAsync(user, tenant);
            var family = (await H.SessionByRefreshAsync(pair.RefreshToken)).Id;
            using var barrier = new Barrier(2);

            var results = await Task.WhenAll(
                Task.Run<object>(async () => await RefreshAsync(pair, tenant, u => new BarrierUnitOfWork(u, barrier))),
                Task.Run<object>(async () => await RevokeAsync(pair, u => new BarrierUnitOfWork(u, barrier))));
            var refresh = (Result<LoginResponse>)results[0];
            var revoke = (Result)results[1];

            Assert.True(revoke.IsSuccess, revoke.IsFailure ? revoke.Error.Code : null);
            var s = await H.SessionAsync(family);
            Assert.True(s.IsRevoked, $"round {round}: family survived a revocation");
            Assert.False(await AcceptedAsync(user, pair));
            if (refresh.IsSuccess)
            {
                refreshWon++;
                // The rotated pair is dead on arrival everywhere.
                Assert.False(await AcceptedAsync(user, refresh.Value));
                Assert.True((await RefreshAsync(refresh.Value, tenant)).IsFailure);
            }
            else
            {
                refreshLost++;
            }
        }

        Output.WriteLine($"{provider}: {rounds} contended rounds — revocation always committed; refresh won the row first {refreshWon}×, lost {refreshLost}×; no rotated pair survived.");
    }

    // ── B1-R3: deterministic orderings ─────────────────────────────────────────

    protected async Task Scenario_RevocationLoadsThenRotationCommits_ConflictReappliesRevocation()
    {
        var (user, tenant) = await H.SeedUserAsync();
        var pair = await H.LoginAsync(user, tenant);
        var family = (await H.SessionByRefreshAsync(pair.RefreshToken)).Id;
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var revokeTask = Task.Run(() => RevokeAsync(pair, u => new GateUnitOfWork(u, arrived, release.Task)));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30)); // revocation has read v0 and is about to save
        var rotated = await RefreshAsync(pair, tenant);         // rotation commits v1
        Assert.True(rotated.IsSuccess);
        release.SetResult();

        Assert.True((await revokeTask).IsSuccess);              // stale write conflicted, re-read, re-applied
        var s = await H.SessionAsync(family);
        Assert.True(s.IsRevoked);
        Assert.Equal(2, s.RotationVersion);                     // rotation (1) + revocation (2)
        Assert.False(await AcceptedAsync(user, rotated.Value));
        Output.WriteLine($"{provider}: revocation that read before a rotation committed still revoked the rotated family (version 2).");
    }

    protected async Task Scenario_RotationCommitsFirst_OldPairIsConsumedProof()
    {
        var (user, tenant) = await H.SeedUserAsync();
        var pair = await H.LoginAsync(user, tenant);
        var family = (await H.SessionByRefreshAsync(pair.RefreshToken)).Id;
        var rotated = await RefreshAsync(pair, tenant);
        Assert.True(rotated.IsSuccess);

        Assert.True((await RevokeAsync(pair)).IsSuccess);       // consumed pair, inside the window
        Assert.True((await H.SessionAsync(family)).IsRevoked);
        Assert.False(await AcceptedAsync(user, rotated.Value));

        // Beyond the window the same kind of proof is refused and revokes nothing.
        var pair2 = await H.LoginAsync(user, tenant);
        var rotated2 = (await RefreshAsync(pair2, tenant)).Value;
        await H.AgeConsumptionAsync(pair2.RefreshToken, TimeSpan.FromMinutes(H.RefreshSettings.ConsumedProofWindowMinutes + 1));
        Assert.Equal("Auth.InvalidRevocationProof", (await RevokeAsync(pair2)).Error.Code);
        Assert.True(await AcceptedAsync(user, rotated2));
        Output.WriteLine($"{provider}: consumed pair accepted inside the window, refused beyond it.");
    }

    // ── B1-R4: duplicate concurrent revocations bump the version exactly once ──

    protected async Task Scenario_ConcurrentDuplicateRevocations_SingleBump(int rounds)
    {
        var (user, tenant) = await H.SeedUserAsync();
        for (var round = 0; round < rounds; round++)
        {
            var pair = await H.LoginAsync(user, tenant);
            var family = (await H.SessionByRefreshAsync(pair.RefreshToken)).Id;
            using var barrier = new Barrier(2);
            var results = await Task.WhenAll(
                Task.Run(() => RevokeAsync(pair, u => new BarrierUnitOfWork(u, barrier))),
                Task.Run(() => RevokeAsync(pair, u => new BarrierUnitOfWork(u, barrier))));

            Assert.All(results, r => Assert.True(r.IsSuccess));
            var s = await H.SessionAsync(family);
            Assert.True(s.IsRevoked);
            Assert.Equal(1, s.RotationVersion);
        }
        Output.WriteLine($"{provider}: {rounds} rounds of two simultaneous identical revocations — both answered success, version bumped exactly once.");
    }

    // ── B1-R5: tenant deactivation racing revocation ───────────────────────────

    private TenantManagementService NewTenantService(MasterDbContext ctx, HookedTenantRepository tenants) =>
        new(tenants, new UserSessionRepository(ctx), new MasterUnitOfWork(ctx),
            new Mock<ITenantProvider>(MockBehavior.Strict).Object, NullLogger<TenantManagementService>.Instance);

    protected async Task Scenario_DeactivationRacingRevocation(int rounds)
    {
        int deviceFirst = 0, tenantFirst = 0;
        for (var round = 0; round < rounds; round++)
        {
            var (user, tenant) = await H.SeedUserAsync();
            var target = await H.LoginAsync(user, tenant);
            var other = await H.LoginAsync(user, tenant);
            var family = (await H.SessionByRefreshAsync(target.RefreshToken)).Id;

            await using var dctx = H.NewContext();
            var deact = NewTenantService(dctx, new HookedTenantRepository(new TenantRepository(dctx)));
            using var start = new Barrier(2);
            var results = await Task.WhenAll(
                Task.Run<object>(async () => { start.SignalAndWait(); return await deact.DeactivateAsync(tenant.Id); }),
                Task.Run<object>(async () => { start.SignalAndWait(); return await RevokeAsync(target); }));

            Assert.True(((Result)results[0]).IsSuccess);
            var revoke = (Result)results[1];
            Assert.True(revoke.IsSuccess, revoke.IsFailure ? revoke.Error.Code : null);
            var s = await H.SessionAsync(family);
            Assert.True(s.IsRevoked);
            if (s.RevokedReason == AuthService.DeviceRevokedReason) deviceFirst++; else tenantFirst++;
            Assert.False(await AcceptedAsync(user, target));
            Assert.False(await AcceptedAsync(user, other)); // the deactivation still revoked the rest
            Assert.True((await RevokeAsync(target)).IsSuccess); // idempotent after both
        }
        Output.WriteLine($"{provider}: {rounds} rounds of deactivation vs revocation — both always succeeded, no session survived; revocation reason first {deviceFirst}×, deactivation first {tenantFirst}×.");
    }

    protected async Task Scenario_DeactivationHoldsExclusiveLock_RevocationCompletesAfterwards()
    {
        var (user, tenant) = await H.SeedUserAsync();
        var pair = await H.LoginAsync(user, tenant);
        var family = (await H.SessionByRefreshAsync(pair.RefreshToken)).Id;
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var dctx = H.NewContext();
        var tenants = new HookedTenantRepository(new TenantRepository(dctx))
        {
            AfterMarkInactive = async () => { arrived.TrySetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(60)); },
        };
        var deactTask = Task.Run(() => NewTenantService(dctx, tenants).DeactivateAsync(tenant.Id));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30)); // exclusive tenant lock held

        var revokeTask = Task.Run(() => RevokeAsync(pair));
        var finishedWhileLocked = await Task.WhenAny(revokeTask, Task.Delay(1500)) == revokeTask;
        release.SetResult();

        Assert.True((await deactTask).IsSuccess);
        Assert.True((await revokeTask).IsSuccess);
        var s = await H.SessionAsync(family);
        Assert.True(s.IsRevoked);
        Assert.False(await AcceptedAsync(user, pair));
        Output.WriteLine($"{provider}: with the tenant exclusively locked by a deactivation, revocation {(finishedWhileLocked ? "completed without waiting" : "waited for the deactivation")} and succeeded; final reason {s.RevokedReason}. No deadlock.");
    }

    // ── B1-R6: outcomes on a real provider ─────────────────────────────────────

    protected async Task Scenario_UncertainCommit_And_RollBack()
    {
        var (user, tenant) = await H.SeedUserAsync();

        var a = await H.LoginAsync(user, tenant);
        var unconfirmed = await RevokeAsync(a, u => new CommitThenThrowUnitOfWork(u));
        Assert.Equal("Auth.RevocationUnconfirmed", unconfirmed.Error.Code);
        Assert.True((await H.SessionByRefreshAsync(a.RefreshToken)).IsRevoked); // it did commit
        Assert.True((await RevokeAsync(a)).IsSuccess);                         // retry confirms

        var b = await H.LoginAsync(user, tenant);
        var notApplied = await RevokeAsync(b, _ => new FailBeforeCommitUnitOfWork());
        Assert.Equal("Auth.RevocationNotApplied", notApplied.Error.Code);
        Assert.False((await H.SessionByRefreshAsync(b.RefreshToken)).IsRevoked);
        Assert.True(await AcceptedAsync(user, b));
        Output.WriteLine($"{provider}: ambiguous commit reported UNCONFIRMED (and was in fact applied); pre-commit failure reported NOT_APPLIED with nothing changed.");
    }

    // ── B1-R7: cross-user / cross-tenant isolation with real data ──────────────

    protected async Task Scenario_CrossUserCrossTenant_Isolation()
    {
        var (u1, t1) = await H.SeedUserAsync();
        var (u2, t2) = await H.SeedUserAsync();
        var p1 = await H.LoginAsync(u1, t1);
        var p2 = await H.LoginAsync(u2, t2);

        var (svc, ctx) = H.NewRequest();
        await using (ctx)
        {
            Assert.Equal("Auth.InvalidRevocationProof",
                (await svc.RevokeDeviceSessionAsync(new RevokeSessionRequest(p2.AccessToken, p1.RefreshToken))).Error.Code);
            Assert.Equal("Auth.InvalidRevocationProof",
                (await svc.RevokeDeviceSessionAsync(new RevokeSessionRequest(p1.AccessToken, p2.RefreshToken))).Error.Code);
        }
        Assert.True(await AcceptedAsync(u1, p1));
        Assert.True(await AcceptedAsync(u2, p2));
        Output.WriteLine($"{provider}: mixed pairs across users and tenants revoked nothing.");
    }
}

public sealed class RealSqlServer_DeviceRevocationTests(ITestOutputHelper output)
    : RealProviderDeviceRevocationScenarios(RealProvider.SqlServer, output)
{
    [RealProviderFact(RealProvider.SqlServer)] public Task CurrentPair_MultiInstance() => Scenario_CurrentPair_Revokes_EveryInstanceRejectsImmediately(instances: 4);
    [RealProviderFact(RealProvider.SqlServer)] public Task RotationRacingRevocation() => Scenario_RotationRacingRevocation_RevocationAlwaysWins(rounds: 25);
    [RealProviderFact(RealProvider.SqlServer)] public Task RevocationLoadsThenRotationCommits() => Scenario_RevocationLoadsThenRotationCommits_ConflictReappliesRevocation();
    [RealProviderFact(RealProvider.SqlServer)] public Task RotationCommitsFirst_ConsumedProof() => Scenario_RotationCommitsFirst_OldPairIsConsumedProof();
    [RealProviderFact(RealProvider.SqlServer)] public Task ConcurrentDuplicateRevocations() => Scenario_ConcurrentDuplicateRevocations_SingleBump(rounds: 15);
    [RealProviderFact(RealProvider.SqlServer)] public Task DeactivationRacingRevocation() => Scenario_DeactivationRacingRevocation(rounds: 15);
    [RealProviderFact(RealProvider.SqlServer)] public Task DeactivationHoldsLock_RevocationAfter() => Scenario_DeactivationHoldsExclusiveLock_RevocationCompletesAfterwards();
    [RealProviderFact(RealProvider.SqlServer)] public Task UncertainCommit_And_RollBack() => Scenario_UncertainCommit_And_RollBack();
    [RealProviderFact(RealProvider.SqlServer)] public Task CrossUserCrossTenant_Isolation() => Scenario_CrossUserCrossTenant_Isolation();
}

public sealed class RealPostgreSql_DeviceRevocationTests(ITestOutputHelper output)
    : RealProviderDeviceRevocationScenarios(RealProvider.PostgreSql, output)
{
    [RealProviderFact(RealProvider.PostgreSql)] public Task CurrentPair_MultiInstance() => Scenario_CurrentPair_Revokes_EveryInstanceRejectsImmediately(instances: 4);
    [RealProviderFact(RealProvider.PostgreSql)] public Task RotationRacingRevocation() => Scenario_RotationRacingRevocation_RevocationAlwaysWins(rounds: 25);
    [RealProviderFact(RealProvider.PostgreSql)] public Task RevocationLoadsThenRotationCommits() => Scenario_RevocationLoadsThenRotationCommits_ConflictReappliesRevocation();
    [RealProviderFact(RealProvider.PostgreSql)] public Task RotationCommitsFirst_ConsumedProof() => Scenario_RotationCommitsFirst_OldPairIsConsumedProof();
    [RealProviderFact(RealProvider.PostgreSql)] public Task ConcurrentDuplicateRevocations() => Scenario_ConcurrentDuplicateRevocations_SingleBump(rounds: 15);
    [RealProviderFact(RealProvider.PostgreSql)] public Task DeactivationRacingRevocation() => Scenario_DeactivationRacingRevocation(rounds: 15);
    [RealProviderFact(RealProvider.PostgreSql)] public Task DeactivationHoldsLock_RevocationAfter() => Scenario_DeactivationHoldsExclusiveLock_RevocationCompletesAfterwards();
    [RealProviderFact(RealProvider.PostgreSql)] public Task UncertainCommit_And_RollBack() => Scenario_UncertainCommit_And_RollBack();
    [RealProviderFact(RealProvider.PostgreSql)] public Task CrossUserCrossTenant_Isolation() => Scenario_CrossUserCrossTenant_Isolation();
}
