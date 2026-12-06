namespace ERP.Identity.Abstractions.Persistence;

/// <summary>
/// Unit of Work for the Master DB (identity, tenants, sessions, audit).
///
/// Why a SEPARATE UoW (not the existing IUnitOfWork)?
/// ===================================================
/// IUnitOfWork in ERP.Application.Abstractions wraps AppDbContext (per-tenant DB).
/// MasterDbContext is a different DbContext managing identity / tenant metadata.
/// A distinct interface keeps the two save scopes from being accidentally swapped
/// at the DI seam and makes call sites self-documenting about WHICH DB they target.
///
/// Use it from any Master-DB service (Auth, User, Role, Tenant management) to
/// commit changes staged through the corresponding repositories in a single
/// transactional Save.
/// </summary>
public interface IMasterUnitOfWork
{
    /// <summary>
    /// Persists all pending changes tracked by MasterDbContext as a single transaction.
    /// Returns the number of rows affected.
    /// </summary>
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// R2-DEV-03B — runs <paramref name="operation"/> inside ONE explicit Master DB transaction
    /// (READ COMMITTED) and commits it only when the operation returns a
    /// <see cref="MasterTransactionDecision{TResult}.Commit"/> decision.
    ///
    /// <para>Contract:</para>
    /// <list type="bullet">
    /// <item>The operation is executed <b>at most once</b>. It is never retried, even when the
    /// provider is configured with a retrying execution strategy — re-running a lock-protected
    /// operation after a partial or ambiguous attempt could duplicate or resurrect state.</item>
    /// <item>If the operation throws, or returns a rollback decision, the transaction is rolled
    /// back and nothing it wrote is committed. A thrown exception is re-raised unchanged.</item>
    /// <item>If the COMMIT itself fails, the outcome is unknown (the server may have committed
    /// before the connection broke). That is reported as
    /// <see cref="MasterCommitOutcomeUnknownException"/> so callers never treat it as success
    /// and never treat it as a confirmed rollback either.</item>
    /// <item>Row locks taken inside the operation (see the lock methods on
    /// <see cref="ITenantRepository"/>) are held until the transaction ends.</item>
    /// </list>
    /// </summary>
    Task<TResult> ExecuteInTransactionAsync<TResult>(
        Func<CancellationToken, Task<MasterTransactionDecision<TResult>>> operation,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// What an operation run by <see cref="IMasterUnitOfWork.ExecuteInTransactionAsync{TResult}"/>
/// asks for — commit or roll back — plus the value handed back to the caller either way.
/// </summary>
public readonly record struct MasterTransactionDecision<TResult>(TResult Result, bool ShouldCommit)
{
    /// <summary>Commit the transaction, then return <paramref name="result"/>.</summary>
    public static MasterTransactionDecision<TResult> Commit(TResult result) => new(result, true);

    /// <summary>Roll the transaction back, then return <paramref name="result"/>.</summary>
    public static MasterTransactionDecision<TResult> Rollback(TResult result) => new(result, false);
}

/// <summary>
/// R2-DEV-03B — the COMMIT of a Master DB transaction failed, so whether it was applied is
/// UNKNOWN. Callers must not report success and must not issue credentials on the strength of
/// it. Deliberately not an <see cref="InvalidOperationException"/>, so the global exception
/// handler answers it with a generic 500 rather than echoing its message as a 409.
/// </summary>
public sealed class MasterCommitOutcomeUnknownException : Exception
{
    public MasterCommitOutcomeUnknownException(Exception innerException)
        : base("The Master DB transaction commit did not complete; its outcome is unknown.", innerException)
    {
    }
}
