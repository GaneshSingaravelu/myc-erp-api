using ERP.Persistence.Context;
using ERP.Application.Abstractions.Email;
using ERP.Application.Abstractions.Identity.Contracts;
using ERP.Application.Abstractions.MultiTenancy;
using ERP.Identity.Abstractions.Persistence;
using ERP.Identity.Entities;
using ERP.Identity.Persistence;
using ERP.Identity.Services;
using ERP.SharedKernel.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit.Abstractions;

namespace ERP.UnitTests.Identity;

// ═════════════════════════════════════════════════════════════════════════════
// R2-DEV-03C — REAL-PROVIDER verification (SQL Server and PostgreSQL) of password-reset token
// ISSUANCE and REDEMPTION versus tenant DEACTIVATION.
//
// Same harness and gating as R2-DEV-03A/03B: runs only when ERP_03A_SQLSERVER /
// ERP_03A_POSTGRESQL hold a server-level connection string (otherwise SKIPPED). Each class
// migrates its own disposable erp_03a_tmp_<guid> database and drops only that one.
//
//  * DETERMINISTIC orderings, both directions, for issuance and for redemption: one side is held
//    INSIDE its transaction with its tenant lock taken; the other is proven BLOCKED for a hold
//    period, then released and the outcome checked.
//  * CONTENDED rounds: forgot-password and reset-password requests plus one deactivation released
//    together at transaction entry. Every locked status read is stamped with a global sequence
//    number, as is the moment the deactivation holds its exclusive lock. Invariant every round:
//    each read that saw ACTIVE happened before the deactivation took its lock, each read that
//    saw INACTIVE happened after — i.e. no issuance or reset ever committed "around" it — and
//    outcomes match the reads exactly. Afterwards no outstanding token is redeemable.
// ═════════════════════════════════════════════════════════════════════════════

public abstract class RealProviderPasswordRecoveryScenarios(RealProvider provider, ITestOutputHelper output) : IAsyncLifetime
{
    protected RealProviderHarness H = null!;
    protected readonly ITestOutputHelper Output = output;
    private static readonly TimeSpan BlockedProbe = TimeSpan.FromMilliseconds(1500);
    private const string NewPassword = "NewPassword@456";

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

    /// <summary>Global order of lock events across all requests of a round.</summary>
    protected sealed class LockClock
    {
        private long _next;
        public long Tick() => Interlocked.Increment(ref _next);
    }

    /// <param name="LockReads">(sequence, status) of every locked status read this request made (only when a clock is given).</param>
    protected sealed record AuthReq(AuthService Service, MasterDbContext Context, HookedTenantRepository Tenants,
        List<(long Seq, bool? Active)> LockReads) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    protected AuthReq NewAuth(Func<IMasterUnitOfWork, IMasterUnitOfWork>? wrap = null, LockClock? clock = null)
    {
        var ctx = H.NewContext();
        IMasterUnitOfWork uow = new MasterUnitOfWork(ctx);
        if (wrap is not null) uow = wrap(uow);
        var reads = new List<(long, bool?)>();
        ITenantRepository repo = new TenantRepository(ctx);
        if (clock is not null) repo = new StampingTenantRepository(repo, clock, reads); // stamps while the lock is HELD
        var tenants = new HookedTenantRepository(repo);
        var svc = new AuthService(new UserRepository(ctx), new UserSessionRepository(ctx), new UserPasswordHistoryRepository(ctx),
            tenants, uow, H.NewTokenService(), H.NewHasher(), new Mock<IEmailService>().Object,
            Options.Create(H.JwtSettings), Options.Create(H.RefreshSettings), NullLogger<AuthService>.Instance);
        return new AuthReq(svc, ctx, tenants, reads);
    }

    /// <summary>Delegates to the real repository; records (sequence, status) right after the shared lock is acquired.</summary>
    private sealed class StampingTenantRepository(ITenantRepository inner, LockClock clock, List<(long, bool?)> reads) : ITenantRepository
    {
        public Task<Tenant?> GetByIdAsync(Guid id, CancellationToken ct = default) => inner.GetByIdAsync(id, ct);
        public Task<Tenant?> GetByCodeAsync(string code, CancellationToken ct = default) => inner.GetByCodeAsync(code, ct);
        public Task<bool> ExistsByIdAsync(Guid id, CancellationToken ct = default) => inner.ExistsByIdAsync(id, ct);
        public Task<bool> ExistsByCodeAsync(string code, CancellationToken ct = default) => inner.ExistsByCodeAsync(code, ct);
        public Task<Tenant?> GetByIdWithUserTenantsAsync(Guid id, CancellationToken ct = default) => inner.GetByIdWithUserTenantsAsync(id, ct);
        public Task<IReadOnlyList<Tenant>> GetAllAsync(CancellationToken ct = default) => inner.GetAllAsync(ct);
        public Task AddAsync(Tenant tenant, CancellationToken ct = default) => inner.AddAsync(tenant, ct);
        public Task<bool> MarkInactiveAsync(Guid tenantId, CancellationToken ct = default) => inner.MarkInactiveAsync(tenantId, ct);

        public async Task<bool?> LockActiveStatusForSessionAsync(Guid tenantId, CancellationToken ct = default)
        {
            var result = await inner.LockActiveStatusForSessionAsync(tenantId, ct);
            lock (reads) reads.Add((clock.Tick(), result));
            return result;
        }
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
            Email = $"u{suffix}@example.com", NormalizedEmail = $"u{suffix}@example.com".ToUpperInvariant(), // as registration stores it
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(RealProviderHarness.Password, workFactor: 4),
            FirstName = "R", LastName = "P", IsActive = true, SecurityStamp = Guid.NewGuid().ToString(),
        };
        ctx.Add(user);
        await ctx.SaveChangesAsync();
        foreach (var t in memberOf) ctx.Add(new UserTenant { UserId = user.Id, TenantId = t.Id, IsActive = true, JoinedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
        return user;
    }

    protected async Task<string> IssueAsync(AppUser user, Tenant tenant)
    {
        await using var req = NewAuth();
        var r = await req.Service.ForgotPasswordAsync(new ForgotPasswordRequest(user.Email), tenant.Code, exposeToken: true);
        return r.Value.ResetToken ?? throw new InvalidOperationException("no token issued");
    }

    protected async Task<Result> RedeemAsync(AppUser user, Tenant tenant, string token, string password = NewPassword)
    {
        await using var req = NewAuth();
        return await req.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, token, password), tenant.Code);
    }

    protected async Task<AppUser> ReloadAsync(Guid id)
    {
        await using var ctx = H.NewContext();
        return await ctx.Set<AppUser>().AsNoTracking().SingleAsync(u => u.Id == id);
    }

    protected async Task<int> HistoryCountAsync(Guid userId)
    {
        await using var ctx = H.NewContext();
        return await ctx.Set<UserPasswordHistory>().AsNoTracking().CountAsync(h => h.UserId == userId);
    }

    protected async Task<bool> TenantActiveAsync(Guid id)
    {
        await using var ctx = H.NewContext();
        return (await ctx.Set<Tenant>().AsNoTracking().SingleAsync(t => t.Id == id)).IsActive;
    }

    private static void AssertGenericInvalid(Result r)
    {
        Assert.True(r.IsFailure);
        Assert.Equal("Auth.InvalidResetToken", r.Error.Code);
    }

    private static bool HasPassword(AppUser u, string password) => BCrypt.Net.BCrypt.Verify(password, u.PasswordHash);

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
    // DETERMINISTIC — ISSUANCE vs DEACTIVATION
    // ═══════════════════════════════════════════════════════════════════════════

    protected async Task Scenario_IssuanceHoldsLock_DeactivationWaits_ThenTokenIsDeadOnArrival()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var (arrived, release, hook) = Gate();

        await using var forgot = NewAuth();
        forgot.Tenants.AfterSharedLock = hook;                 // issuance: tx open, SHARED lock held
        var forgotTask = Task.Run(() => forgot.Service.ForgotPasswordAsync(new ForgotPasswordRequest(user.Email), tenant.Code, exposeToken: true));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var deact = NewTenantService();
        var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
        await Task.Delay(BlockedProbe);
        Assert.False(deactTask.IsCompleted, "deactivation must wait for the in-flight issuance's shared lock");

        release.SetResult();
        var issued = await forgotTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True((await deactTask.WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);

        var token = issued.Value.ResetToken;
        Assert.NotNull(token);                                   // committed BEFORE the deactivation
        Assert.NotNull((await ReloadAsync(user.Id)).PasswordResetTokenHash);
        AssertGenericInvalid(await RedeemAsync(user, tenant, token!)); // …and unusable after it
        var after = await ReloadAsync(user.Id);
        Assert.True(HasPassword(after, RealProviderHarness.Password));
        Assert.Equal(0, await HistoryCountAsync(user.Id));
        Output.WriteLine($"{provider}: deactivation blocked ≥{BlockedProbe.TotalMilliseconds:F0} ms behind issuance; token committed first and was refused after the deactivation.");
    }

    protected async Task Scenario_DeactivationHoldsLock_IssuanceWaits_ThenNothingIssued()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var (arrived, release, hook) = Gate();

        await using var deact = NewTenantService();
        deact.Sessions.BeforeRevokeAll = hook;                  // tenant UPDATEd, EXCLUSIVE lock held, uncommitted
        var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var forgot = NewAuth();
        var forgotTask = Task.Run(() => forgot.Service.ForgotPasswordAsync(new ForgotPasswordRequest(user.Email), tenant.Code, exposeToken: true));
        await Task.Delay(BlockedProbe);
        Assert.False(forgotTask.IsCompleted, "issuance must wait for the uncommitted deactivation");

        release.SetResult();
        Assert.True((await deactTask.WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);
        var result = await forgotTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.IsSuccess);
        Assert.Null(result.Value.ResetToken);                    // generic, nothing issued
        Assert.Null((await ReloadAsync(user.Id)).PasswordResetTokenHash);
        Output.WriteLine($"{provider}: issuance blocked ≥{BlockedProbe.TotalMilliseconds:F0} ms behind the uncommitted deactivation, then issued nothing (generic response).");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // DETERMINISTIC — REDEMPTION vs DEACTIVATION
    // ═══════════════════════════════════════════════════════════════════════════

    protected async Task Scenario_ResetHoldsLock_DeactivationWaits_ResetCommittedFirst()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var pair = await H.LoginAsync(user, tenant);
        var token = await IssueAsync(user, tenant);
        var (arrived, release, hook) = Gate();

        await using var reset = NewAuth();
        reset.Tenants.AfterSharedLock = hook;                  // reset: tx open, SHARED lock held
        var resetTask = Task.Run(() => reset.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, token, NewPassword), tenant.Code));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var deact = NewTenantService();
        var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
        await Task.Delay(BlockedProbe);
        Assert.False(deactTask.IsCompleted, "deactivation must wait for the in-flight reset's shared lock");

        release.SetResult();
        Assert.True((await resetTask.WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);
        Assert.True((await deactTask.WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);

        var after = await ReloadAsync(user.Id);
        Assert.True(HasPassword(after, NewPassword));            // committed BEFORE the deactivation
        Assert.Null(after.PasswordResetTokenHash);               // consumed
        Assert.Equal(1, await HistoryCountAsync(user.Id));
        Assert.False(await H.JtiActiveAsync(user.Id, RealProviderHarness.JtiOf(pair.AccessToken))); // sessions revoked
        Assert.False(await TenantActiveAsync(tenant.Id));
        Output.WriteLine($"{provider}: deactivation blocked ≥{BlockedProbe.TotalMilliseconds:F0} ms behind reset's shared lock; reset committed first (password, history, token consumption, revocation), then the deactivation.");
    }

    protected async Task Scenario_DeactivationHoldsLock_ResetWaits_ThenRefused_NothingChanged()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var token = await IssueAsync(user, tenant);
        var hashBefore = (await ReloadAsync(user.Id)).PasswordResetTokenHash;
        var (arrived, release, hook) = Gate();

        await using var deact = NewTenantService();
        deact.Sessions.BeforeRevokeAll = hook;
        var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var reset = NewAuth();
        var resetTask = Task.Run(() => reset.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, token, NewPassword), tenant.Code));
        await Task.Delay(BlockedProbe);
        Assert.False(resetTask.IsCompleted, "reset must wait for the uncommitted deactivation");

        release.SetResult();
        Assert.True((await deactTask.WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);
        AssertGenericInvalid(await resetTask.WaitAsync(TimeSpan.FromSeconds(30)));

        var after = await ReloadAsync(user.Id);
        Assert.True(HasPassword(after, RealProviderHarness.Password));   // the reset never committed
        Assert.Equal(hashBefore, after.PasswordResetTokenHash);
        Assert.Equal(0, await HistoryCountAsync(user.Id));
        Output.WriteLine($"{provider}: reset blocked ≥{BlockedProbe.TotalMilliseconds:F0} ms behind the uncommitted deactivation, then refused (generic); password, history and token unchanged.");
    }

    /// <summary>
    /// The reset's pre-checks (outside the lock) all pass while the tenant is ACTIVE; the
    /// deactivation commits before the reset reaches its transaction. Only the locked re-read
    /// stands between them — a status check alone would have let the reset commit.
    /// </summary>
    protected async Task Scenario_DeactivationCommitsAfterPreChecks_LockedReReadRefusesReset()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var token = await IssueAsync(user, tenant);
        var (arrived, release, hook) = Gate();

        await using var reset = NewAuth(u => new GateBeforeTransactionUnitOfWork(u, hook));
        var resetTask = Task.Run(() => reset.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, token, NewPassword), tenant.Code));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));  // every pre-check passed against an ACTIVE tenant

        await using (var deact = NewTenantService())
            Assert.True((await deact.Service.DeactivateAsync(tenant.Id)).IsSuccess);

        release.SetResult();
        AssertGenericInvalid(await resetTask.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(HasPassword(await ReloadAsync(user.Id), RealProviderHarness.Password));
        Assert.Equal(0, await HistoryCountAsync(user.Id));

        // Same for issuance.
        var t2 = await SeedTenantAsync();
        var u2 = await SeedUserAsync(t2);
        var (arrived2, release2, hook2) = Gate();
        await using var forgot = NewAuth(u => new GateBeforeTransactionUnitOfWork(u, hook2));
        var forgotTask = Task.Run(() => forgot.Service.ForgotPasswordAsync(new ForgotPasswordRequest(u2.Email), t2.Code, exposeToken: true));
        await arrived2.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await using (var deact = NewTenantService())
            Assert.True((await deact.Service.DeactivateAsync(t2.Id)).IsSuccess);
        release2.SetResult();
        Assert.Null((await forgotTask.WaitAsync(TimeSpan.FromSeconds(30))).Value.ResetToken);
        Assert.Null((await ReloadAsync(u2.Id)).PasswordResetTokenHash);
        Output.WriteLine($"{provider}: deactivation committed after the pre-checks passed; the locked re-read refused both the reset and the issuance.");
    }

    /// <summary>Runs a hook right before the request's (first) transaction begins.</summary>
    private sealed class GateBeforeTransactionUnitOfWork(IMasterUnitOfWork inner, Func<Task> hook) : IMasterUnitOfWork
    {
        private int _armed = 1;
        public Task<int> SaveChangesAsync(CancellationToken ct = default) => inner.SaveChangesAsync(ct);

        public async Task<TResult> ExecuteInTransactionAsync<TResult>(
            Func<CancellationToken, Task<MasterTransactionDecision<TResult>>> operation, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1) await hook();
            return await inner.ExecuteInTransactionAsync(operation, ct);
        }
    }

    /// <summary>Random minMs..maxMs delay before the transaction begins — placed AFTER the barrier, so arrival order varies.</summary>
    private sealed class JitterUnitOfWork(IMasterUnitOfWork inner, int maxMs, int minMs = 0) : IMasterUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken ct = default) => inner.SaveChangesAsync(ct);

        public async Task<TResult> ExecuteInTransactionAsync<TResult>(
            Func<CancellationToken, Task<MasterTransactionDecision<TResult>>> operation, CancellationToken ct = default)
        {
            await Task.Delay(Random.Shared.Next(minMs, maxMs + 1), ct);
            return await inner.ExecuteInTransactionAsync(operation, ct);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // CONTENDED — issuance + redemption vs deactivation, serialisation proven by lock order
    // ═══════════════════════════════════════════════════════════════════════════

    protected async Task Scenario_Contended_RecoveryVersusDeactivation(int rounds, int forgots, int resets)
    {
        int issuedBefore = 0, issuanceRefused = 0, resetBefore = 0, resetRefused = 0;
        for (var round = 1; round <= rounds; round++)
        {
            var tenant = await SeedTenantAsync();
            var forgotUsers = new List<AppUser>();
            for (var i = 0; i < forgots; i++) forgotUsers.Add(await SeedUserAsync(tenant));
            var resetUsers = new List<(AppUser User, string Token)>();
            for (var i = 0; i < resets; i++)
            {
                var u = await SeedUserAsync(tenant);
                resetUsers.Add((u, await IssueAsync(u, tenant)));
            }

            var clock = new LockClock();
            long deactSeq = 0;
            using var barrier = new Barrier(forgots + resets + 1);
            // Both sides are jittered after the barrier, with the bias ALTERNATING by round (odd: the
            // deactivation tends to arrive late; even: the recovery requests do), so both orderings
            // occur on every engine instead of depending on its scheduling bias. The invariant
            // below does not depend on which side wins.
            var lateRecovery = round % 2 == 0;
            Func<IMasterUnitOfWork, IMasterUnitOfWork> recoveryWrap = u => new BarrierTransactionUnitOfWork(
                lateRecovery ? new JitterUnitOfWork(u, 45, 10) : new JitterUnitOfWork(u, 20), barrier);
            var forgotReqs = forgotUsers.Select(_ => NewAuth(recoveryWrap, clock)).ToList();
            var resetReqs = resetUsers.Select(_ => NewAuth(recoveryWrap, clock)).ToList();
            var deact = NewTenantService(u => new BarrierTransactionUnitOfWork(
                lateRecovery ? new JitterUnitOfWork(u, 20) : new JitterUnitOfWork(u, 45, 10), barrier));
            deact.Tenants.AfterMarkInactive = () => { deactSeq = clock.Tick(); return Task.CompletedTask; }; // EXCLUSIVE lock held
            try
            {
                var forgotTasks = forgotReqs.Select((r, i) => Task.Run(() =>
                    r.Service.ForgotPasswordAsync(new ForgotPasswordRequest(forgotUsers[i].Email), tenant.Code, exposeToken: true))).ToList();
                var resetTasks = resetReqs.Select((r, i) => Task.Run(() =>
                    r.Service.ResetPasswordAsync(new ResetPasswordRequest(resetUsers[i].User.Email, resetUsers[i].Token, NewPassword), tenant.Code))).ToList();
                var deactTask = Task.Run(() => deact.Service.DeactivateAsync(tenant.Id));
                await Task.WhenAll(forgotTasks.Cast<Task>().Concat(resetTasks).Append(deactTask)).WaitAsync(TimeSpan.FromSeconds(120));

                Assert.True(deactTask.Result.IsSuccess, deactTask.Result.IsFailure ? deactTask.Result.Error.Code : null);
                Assert.True(deactSeq > 0);

                for (var i = 0; i < forgotTasks.Count; i++)
                {
                    var (seq, active) = Assert.Single(forgotReqs[i].LockReads);
                    var token = forgotTasks[i].Result.Value.ResetToken;
                    if (active == true)
                    {
                        Assert.True(seq < deactSeq, $"issuance read ACTIVE at {seq} but the deactivation held its lock at {deactSeq}");
                        Assert.NotNull(token); issuedBefore++;
                        AssertGenericInvalid(await RedeemAsync(forgotUsers[i], tenant, token!)); // dead on arrival
                    }
                    else
                    {
                        Assert.True(seq > deactSeq, $"issuance read INACTIVE at {seq} before the deactivation at {deactSeq}");
                        Assert.Null(token); issuanceRefused++;
                        Assert.Null((await ReloadAsync(forgotUsers[i].Id)).PasswordResetTokenHash);
                    }
                }

                for (var i = 0; i < resetTasks.Count; i++)
                {
                    var (seq, active) = Assert.Single(resetReqs[i].LockReads);
                    var result = resetTasks[i].Result;
                    var stored = await ReloadAsync(resetUsers[i].User.Id);
                    if (active == true)
                    {
                        Assert.True(seq < deactSeq, $"reset read ACTIVE at {seq} but the deactivation held its lock at {deactSeq}");
                        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
                        Assert.True(HasPassword(stored, NewPassword));
                        Assert.Null(stored.PasswordResetTokenHash);
                        resetBefore++;
                    }
                    else
                    {
                        Assert.True(seq > deactSeq, $"reset read INACTIVE at {seq} before the deactivation at {deactSeq}");
                        AssertGenericInvalid(result);
                        Assert.True(HasPassword(stored, RealProviderHarness.Password)); // never committed after the deactivation
                        Assert.Equal(0, await HistoryCountAsync(stored.Id));
                        AssertGenericInvalid(await RedeemAsync(resetUsers[i].User, tenant, resetUsers[i].Token, "Third@789")); // still unusable
                        resetRefused++;
                    }
                }
            }
            finally
            {
                foreach (var r in forgotReqs.Concat(resetReqs)) await r.DisposeAsync();
                await deact.DisposeAsync();
            }
        }

        // Both orderings must actually have been exercised, or the invariant above proved half of it.
        Assert.True(issuedBefore + resetBefore > 0, "no recovery operation won the race against the deactivation");
        Assert.True(issuanceRefused + resetRefused > 0, "the deactivation never won the race against a recovery operation");
        Output.WriteLine($"{provider}: {rounds} rounds × ({forgots} issuances + {resets} resets ‖ 1 deactivation): issued before {issuedBefore}× / refused {issuanceRefused}×; reset before {resetBefore}× / refused {resetRefused}×. Every ACTIVE read preceded the exclusive lock, every INACTIVE read followed it; no deadlock; no token redeemable afterwards.");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // DOUBLE REDEMPTION — one token, concurrent resets: exactly one commits
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Runs a hook right AFTER the first SaveChanges made inside a transaction (row locks of that save are held).</summary>
    private sealed class GateAfterFirstTransactionalSaveUnitOfWork(IMasterUnitOfWork inner, Func<Task> hook) : IMasterUnitOfWork
    {
        private int _inTx, _armed = 1;

        public async Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            var n = await inner.SaveChangesAsync(ct);
            if (Volatile.Read(ref _inTx) > 0 && Interlocked.Exchange(ref _armed, 0) == 1) await hook();
            return n;
        }

        public async Task<TResult> ExecuteInTransactionAsync<TResult>(
            Func<CancellationToken, Task<MasterTransactionDecision<TResult>>> operation, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _inTx);
            try { return await inner.ExecuteInTransactionAsync(operation, ct); }
            finally { Interlocked.Decrement(ref _inTx); }
        }
    }

    private async Task<int> ActiveSessionCountAsync(Guid userId)
    {
        await using var ctx = H.NewContext();
        return await ctx.Set<UserSession>().AsNoTracking().CountAsync(s => s.UserId == userId && !s.IsRevoked);
    }

    /// <summary>
    /// B passes every pre-check with the token and is held at its transaction entrance. A then
    /// claims the user row (held, uncommitted). B is released and is proven BLOCKED on A's row
    /// lock; when A commits, B's conditional claim matches no row and B is refused. This drives B
    /// through the claim itself on both engines (not merely a pre-check that sees the token gone).
    /// </summary>
    protected async Task Scenario_DoubleRedemption_SecondClaimBlocksOnRowLock_ThenLoses()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        await H.LoginAsync(user, tenant);
        var token = await IssueAsync(user, tenant);

        var (bArrived, bRelease, bHook) = Gate();
        await using var b = NewAuth(u => new GateBeforeTransactionUnitOfWork(u, bHook));
        var bTask = Task.Run(() => b.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, token, "Second@5678"), tenant.Code));
        await bArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));                 // B: all pre-checks passed

        var (aArrived, aRelease, aHook) = Gate();
        await using var a = NewAuth(u => new GateAfterFirstTransactionalSaveUnitOfWork(u, aHook));
        var aTask = Task.Run(() => a.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, token, NewPassword), tenant.Code));
        await aArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));                 // A: row claimed, uncommitted

        bRelease.SetResult();                                                   // B enters its transaction and tries to claim
        await Task.Delay(BlockedProbe);
        Assert.False(bTask.IsCompleted, "the second redeemer must wait on the first redeemer's row lock");

        aRelease.SetResult();
        Assert.True((await aTask.WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);
        AssertGenericInvalid(await bTask.WaitAsync(TimeSpan.FromSeconds(30)));

        var stored = await ReloadAsync(user.Id);
        Assert.True(HasPassword(stored, NewPassword));                           // A's password, not B's
        Assert.Null(stored.PasswordResetTokenHash);
        Assert.Equal(1, await HistoryCountAsync(user.Id));                       // B's history insert rolled back
        Assert.Equal(0, await ActiveSessionCountAsync(user.Id));
        Output.WriteLine($"{provider}: second redeemer passed its pre-checks, blocked ≥{BlockedProbe.TotalMilliseconds:F0} ms on the first redeemer's claimed row, then lost the conditional claim; one password change, one history row.");
    }

    /// <summary>Same as above without blocking: B's claim runs after A has committed and must match no row.</summary>
    protected async Task Scenario_DoubleRedemption_StaleClaimAfterCommit_Loses()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var token = await IssueAsync(user, tenant);

        var (bArrived, bRelease, bHook) = Gate();
        await using var b = NewAuth(u => new GateBeforeTransactionUnitOfWork(u, bHook));
        var bTask = Task.Run(() => b.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, token, "Second@5678"), tenant.Code));
        await bArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True((await RedeemAsync(user, tenant, token)).IsSuccess);          // A commits completely
        bRelease.SetResult();
        AssertGenericInvalid(await bTask.WaitAsync(TimeSpan.FromSeconds(30)));

        var stored = await ReloadAsync(user.Id);
        Assert.True(HasPassword(stored, NewPassword));
        Assert.Equal(1, await HistoryCountAsync(user.Id));
        Output.WriteLine($"{provider}: a redeemer whose pre-checks passed before another redemption committed lost its claim afterwards (stale ConcurrencyStamp); nothing applied twice.");
    }

    protected async Task Scenario_DoubleRedemption_Contended(int rounds, int redeemers)
    {
        for (var round = 1; round <= rounds; round++)
        {
            var tenant = await SeedTenantAsync();
            var user = await SeedUserAsync(tenant);
            await H.LoginAsync(user, tenant);
            await H.LoginAsync(user, tenant);
            var token = await IssueAsync(user, tenant);

            using var barrier = new Barrier(redeemers);
            var reqs = Enumerable.Range(0, redeemers)
                .Select(_ => NewAuth(u => new BarrierTransactionUnitOfWork(new JitterUnitOfWork(u, 15), barrier))).ToList();
            try
            {
                var passwords = Enumerable.Range(0, redeemers).Select(i => $"Round{round}Pw{i}@x").ToList();
                var tasks = reqs.Select((r, i) => Task.Run(() =>
                    r.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, token, passwords[i]), tenant.Code))).ToList();
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(120));

                var winners = Enumerable.Range(0, redeemers).Where(i => tasks[i].Result.IsSuccess).ToList();
                var w = Assert.Single(winners);                                   // exactly one redemption commits
                foreach (var i in Enumerable.Range(0, redeemers).Where(i => i != w)) AssertGenericInvalid(tasks[i].Result);

                var stored = await ReloadAsync(user.Id);
                Assert.True(HasPassword(stored, passwords[w]));
                Assert.Null(stored.PasswordResetTokenHash);
                Assert.Equal(1, await HistoryCountAsync(user.Id));
                Assert.Equal(0, await ActiveSessionCountAsync(user.Id));
                AssertGenericInvalid(await RedeemAsync(user, tenant, token, "Replay@9999"));
            }
            finally
            {
                foreach (var r in reqs) await r.DisposeAsync();
            }
        }

        Output.WriteLine($"{provider}: {rounds} rounds × {redeemers} concurrent redemptions of one token: exactly one committed every round (one password, one history row, all sessions revoked); every other attempt and a later replay got the generic error; no deadlock.");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Shared locks: recovery does not serialise against login/refresh of the same tenant
    // ═══════════════════════════════════════════════════════════════════════════

    protected async Task Scenario_RecoveryHoldsSharedLock_LoginStillProceeds()
    {
        var tenant = await SeedTenantAsync();
        var user = await SeedUserAsync(tenant);
        var other = await SeedUserAsync(tenant);
        var token = await IssueAsync(user, tenant);
        var (arrived, release, hook) = Gate();

        await using var reset = NewAuth();
        reset.Tenants.AfterSharedLock = hook;
        var resetTask = Task.Run(() => reset.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, token, NewPassword), tenant.Code));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var login = await H.LoginAsync(other, tenant).WaitAsync(TimeSpan.FromSeconds(15)); // shared + shared: no wait
        Assert.False(string.IsNullOrEmpty(login.AccessToken));

        release.SetResult();
        Assert.True((await resetTask.WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);
        Output.WriteLine($"{provider}: a login of the same tenant completed while a reset held the tenant's shared lock.");
    }
}

public sealed class RealSqlServer_PasswordRecoveryConcurrencyTests(ITestOutputHelper output)
    : RealProviderPasswordRecoveryScenarios(RealProvider.SqlServer, output)
{
    [RealProviderFact(RealProvider.SqlServer)] public Task IssuanceHoldsLock_DeactivationWaits() => Scenario_IssuanceHoldsLock_DeactivationWaits_ThenTokenIsDeadOnArrival();
    [RealProviderFact(RealProvider.SqlServer)] public Task DeactivationHoldsLock_IssuanceWaits() => Scenario_DeactivationHoldsLock_IssuanceWaits_ThenNothingIssued();
    [RealProviderFact(RealProvider.SqlServer)] public Task ResetHoldsLock_DeactivationWaits() => Scenario_ResetHoldsLock_DeactivationWaits_ResetCommittedFirst();
    [RealProviderFact(RealProvider.SqlServer)] public Task DeactivationHoldsLock_ResetWaits() => Scenario_DeactivationHoldsLock_ResetWaits_ThenRefused_NothingChanged();
    [RealProviderFact(RealProvider.SqlServer)] public Task DeactivationAfterPreChecks_LockedReReadRefuses() => Scenario_DeactivationCommitsAfterPreChecks_LockedReReadRefusesReset();
    [RealProviderFact(RealProvider.SqlServer)] public Task Contended_RecoveryVersusDeactivation() => Scenario_Contended_RecoveryVersusDeactivation(rounds: 25, forgots: 3, resets: 3);
    [RealProviderFact(RealProvider.SqlServer)] public Task RecoveryHoldsSharedLock_LoginStillProceeds() => Scenario_RecoveryHoldsSharedLock_LoginStillProceeds();
    [RealProviderFact(RealProvider.SqlServer)] public Task DoubleRedemption_SecondClaimBlocksThenLoses() => Scenario_DoubleRedemption_SecondClaimBlocksOnRowLock_ThenLoses();
    [RealProviderFact(RealProvider.SqlServer)] public Task DoubleRedemption_StaleClaimAfterCommit_Loses() => Scenario_DoubleRedemption_StaleClaimAfterCommit_Loses();
    [RealProviderFact(RealProvider.SqlServer)] public Task DoubleRedemption_Contended() => Scenario_DoubleRedemption_Contended(rounds: 25, redeemers: 4);
}

public sealed class RealPostgreSql_PasswordRecoveryConcurrencyTests(ITestOutputHelper output)
    : RealProviderPasswordRecoveryScenarios(RealProvider.PostgreSql, output)
{
    [RealProviderFact(RealProvider.PostgreSql)] public Task IssuanceHoldsLock_DeactivationWaits() => Scenario_IssuanceHoldsLock_DeactivationWaits_ThenTokenIsDeadOnArrival();
    [RealProviderFact(RealProvider.PostgreSql)] public Task DeactivationHoldsLock_IssuanceWaits() => Scenario_DeactivationHoldsLock_IssuanceWaits_ThenNothingIssued();
    [RealProviderFact(RealProvider.PostgreSql)] public Task ResetHoldsLock_DeactivationWaits() => Scenario_ResetHoldsLock_DeactivationWaits_ResetCommittedFirst();
    [RealProviderFact(RealProvider.PostgreSql)] public Task DeactivationHoldsLock_ResetWaits() => Scenario_DeactivationHoldsLock_ResetWaits_ThenRefused_NothingChanged();
    [RealProviderFact(RealProvider.PostgreSql)] public Task DeactivationAfterPreChecks_LockedReReadRefuses() => Scenario_DeactivationCommitsAfterPreChecks_LockedReReadRefusesReset();
    [RealProviderFact(RealProvider.PostgreSql)] public Task Contended_RecoveryVersusDeactivation() => Scenario_Contended_RecoveryVersusDeactivation(rounds: 25, forgots: 3, resets: 3);
    [RealProviderFact(RealProvider.PostgreSql)] public Task RecoveryHoldsSharedLock_LoginStillProceeds() => Scenario_RecoveryHoldsSharedLock_LoginStillProceeds();
    [RealProviderFact(RealProvider.PostgreSql)] public Task DoubleRedemption_SecondClaimBlocksThenLoses() => Scenario_DoubleRedemption_SecondClaimBlocksOnRowLock_ThenLoses();
    [RealProviderFact(RealProvider.PostgreSql)] public Task DoubleRedemption_StaleClaimAfterCommit_Loses() => Scenario_DoubleRedemption_StaleClaimAfterCommit_Loses();
    [RealProviderFact(RealProvider.PostgreSql)] public Task DoubleRedemption_Contended() => Scenario_DoubleRedemption_Contended(rounds: 25, redeemers: 4);
}
