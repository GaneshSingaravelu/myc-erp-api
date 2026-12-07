using ERP.Identity.Abstractions.Persistence;
using ERP.Identity.Entities;

namespace ERP.UnitTests.Identity;

// ═════════════════════════════════════════════════════════════════════════════
// R2-DEV-03B — test doubles shared by the SQLite unit tests and the real-provider suite.
// All of them DELEGATE to the real implementation; they only record calls (to prove the lock
// protocol order) or inject a hook (a gate, a barrier or a failure) at one chosen call.
// ═════════════════════════════════════════════════════════════════════════════

/// <summary>Thread-safe ordered call log shared by the recording decorators.</summary>
public sealed class CallLog
{
    private readonly List<string> _entries = [];
    public void Add(string entry) { lock (_entries) _entries.Add(entry); }
    public IReadOnlyList<string> Entries { get { lock (_entries) return _entries.ToList(); } }
}

/// <summary>Records transaction boundaries and saves; optional hook before a transaction begins.</summary>
public sealed class RecordingUnitOfWork(IMasterUnitOfWork inner, CallLog log, Func<Task>? beforeTransaction = null) : IMasterUnitOfWork
{
    private int _depth;

    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        log.Add(Volatile.Read(ref _depth) > 0 ? "tx:save" : "save");
        return await inner.SaveChangesAsync(cancellationToken);
    }

    public async Task<TResult> ExecuteInTransactionAsync<TResult>(
        Func<CancellationToken, Task<MasterTransactionDecision<TResult>>> operation, CancellationToken cancellationToken = default)
    {
        if (beforeTransaction is not null) await beforeTransaction();
        log.Add("tx:begin");
        Interlocked.Increment(ref _depth);
        try
        {
            var result = await inner.ExecuteInTransactionAsync(async ct =>
            {
                var decision = await operation(ct);
                log.Add(decision.ShouldCommit ? "tx:commit-requested" : "tx:rollback-requested");
                return decision;
            }, cancellationToken);
            log.Add("tx:end");
            return result;
        }
        catch
        {
            log.Add("tx:failed");
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _depth);
        }
    }
}

/// <summary>Holds the FIRST transaction of a request at a barrier so N requests enter their transactions together.</summary>
public sealed class BarrierTransactionUnitOfWork(IMasterUnitOfWork inner, Barrier barrier) : IMasterUnitOfWork
{
    private int _armed = 1;

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => inner.SaveChangesAsync(cancellationToken);

    public async Task<TResult> ExecuteInTransactionAsync<TResult>(
        Func<CancellationToken, Task<MasterTransactionDecision<TResult>>> operation, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _armed, 0) == 1)
        {
            await Task.Run(() =>
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(60)))
                    throw new TimeoutException("barrier not reached by the other requests");
            }, cancellationToken);
        }

        return await inner.ExecuteInTransactionAsync(operation, cancellationToken);
    }
}

/// <summary>Decorates ITenantRepository: records the lock calls and lets a test hook them.</summary>
public sealed class HookedTenantRepository(ITenantRepository inner, CallLog? log = null) : ITenantRepository
{
    /// <summary>Runs after the shared lock was ACQUIRED (the lock is held while it runs).</summary>
    public Func<Task>? AfterSharedLock { get; set; }
    /// <summary>Replaces the shared-lock call entirely (e.g. to throw a database failure).</summary>
    public Func<Task<bool?>>? SharedLockOverride { get; set; }
    /// <summary>Replaces MarkInactiveAsync entirely.</summary>
    public Func<Task<bool>>? MarkInactiveOverride { get; set; }
    /// <summary>Runs after MarkInactiveAsync took the exclusive lock (still held while it runs).</summary>
    public Func<Task>? AfterMarkInactive { get; set; }

    public Task<Tenant?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdAsync(id, cancellationToken);
    public Task<Tenant?> GetByCodeAsync(string code, CancellationToken cancellationToken = default) => inner.GetByCodeAsync(code, cancellationToken);
    public Task<bool> ExistsByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.ExistsByIdAsync(id, cancellationToken);
    public Task<bool> ExistsByCodeAsync(string code, CancellationToken cancellationToken = default) => inner.ExistsByCodeAsync(code, cancellationToken);
    public Task<Tenant?> GetByIdWithUserTenantsAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdWithUserTenantsAsync(id, cancellationToken);
    public Task<IReadOnlyList<Tenant>> GetAllAsync(CancellationToken cancellationToken = default) => inner.GetAllAsync(cancellationToken);
    public Task AddAsync(Tenant tenant, CancellationToken cancellationToken = default) => inner.AddAsync(tenant, cancellationToken);

    public async Task<bool?> LockActiveStatusForSessionAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        log?.Add("tenant:lock-shared");
        var result = SharedLockOverride is not null
            ? await SharedLockOverride()
            : await inner.LockActiveStatusForSessionAsync(tenantId, cancellationToken);
        if (AfterSharedLock is not null) await AfterSharedLock();
        return result;
    }

    public async Task<bool> MarkInactiveAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        log?.Add("tenant:lock-exclusive+mark-inactive");
        var result = MarkInactiveOverride is not null
            ? await MarkInactiveOverride()
            : await inner.MarkInactiveAsync(tenantId, cancellationToken);
        if (AfterMarkInactive is not null) await AfterMarkInactive();
        return result;
    }
}

/// <summary>Decorates IUserSessionRepository: records session writes and lets a test hook the bulk revocation.</summary>
public sealed class HookedUserSessionRepository(IUserSessionRepository inner, CallLog? log = null) : IUserSessionRepository
{
    /// <summary>Replaces RevokeAllForTenantAsync entirely (e.g. to throw a database failure).</summary>
    public Func<Task<int>>? RevokeAllOverride { get; set; }
    /// <summary>Runs before the bulk revocation (the tenant's exclusive lock is already held).</summary>
    public Func<Task>? BeforeRevokeAll { get; set; }

    public Task AddAsync(UserSession session, CancellationToken cancellationToken = default)
    {
        log?.Add("session:add");
        return inner.AddAsync(session, cancellationToken);
    }

    public Task<UserSession?> FindActiveByRefreshTokenHashAsync(Guid userId, string refreshTokenHash, DateTime nowUtc, CancellationToken cancellationToken = default)
        => inner.FindActiveByRefreshTokenHashAsync(userId, refreshTokenHash, nowUtc, cancellationToken);
    public Task<UserSession?> FindNonRevokedByRefreshTokenHashAsync(Guid userId, string refreshTokenHash, CancellationToken cancellationToken = default)
        => inner.FindNonRevokedByRefreshTokenHashAsync(userId, refreshTokenHash, cancellationToken);
    public Task<UserSession?> FindByRefreshTokenHashAsync(Guid userId, string refreshTokenHash, CancellationToken cancellationToken = default)
        => inner.FindByRefreshTokenHashAsync(userId, refreshTokenHash, cancellationToken);
    public Task<UserSession?> GetByIdAsync(Guid sessionId, CancellationToken cancellationToken = default) => inner.GetByIdAsync(sessionId, cancellationToken);
    public Task<List<UserSession>> GetActiveSessionsForUserAsync(Guid userId, CancellationToken cancellationToken = default) => inner.GetActiveSessionsForUserAsync(userId, cancellationToken);
    public Task ReloadAsync(IEnumerable<UserSession> sessions, CancellationToken cancellationToken = default) => inner.ReloadAsync(sessions, cancellationToken);

    public async Task<int> RevokeAllForTenantAsync(Guid tenantId, string reason, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        log?.Add("session:revoke-all-for-tenant");
        if (BeforeRevokeAll is not null) await BeforeRevokeAll();
        return RevokeAllOverride is not null
            ? await RevokeAllOverride()
            : await inner.RevokeAllForTenantAsync(tenantId, reason, nowUtc, cancellationToken);
    }

    public Task AddConsumedAsync(ConsumedRefreshToken consumed, CancellationToken cancellationToken = default)
    {
        log?.Add("session:add-consumed");
        return inner.AddConsumedAsync(consumed, cancellationToken);
    }

    public Task<ConsumedRefreshToken?> FindConsumedByHashAsync(string tokenHash, CancellationToken cancellationToken = default) => inner.FindConsumedByHashAsync(tokenHash, cancellationToken);
    public Task<bool> IsAccessTokenSessionActiveAsync(Guid userId, string jti, DateTime nowUtc, CancellationToken cancellationToken = default)
        => inner.IsAccessTokenSessionActiveAsync(userId, jti, nowUtc, cancellationToken);
    public Task<int> PurgeExpiredConsumedAsync(DateTime nowUtc, int batchSize, bool dryRun, CancellationToken cancellationToken = default)
        => inner.PurgeExpiredConsumedAsync(nowUtc, batchSize, dryRun, cancellationToken);
}
