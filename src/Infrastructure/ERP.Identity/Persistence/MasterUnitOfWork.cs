using System.Data;
using System.Runtime.ExceptionServices;
using ERP.Identity.Abstractions.Persistence;
using ERP.Persistence.Context;
using Microsoft.EntityFrameworkCore;

namespace ERP.Identity.Persistence;

/// <summary>
/// Thin wrapper over MasterDbContext.SaveChangesAsync() — implements <see cref="IMasterUnitOfWork"/>.
///
/// Why so small? Because EF Core's DbContext IS already a Unit of Work; we only need
/// the interface seam so services can depend on the abstraction (testability + intent).
///
/// R2-DEV-03B adds <see cref="ExecuteInTransactionAsync{TResult}"/>: one explicit transaction
/// that login, refresh and tenant deactivation use so that the tenant row lock they take is
/// held until their writes are committed (see <see cref="ITenantRepository"/>).
/// </summary>
public sealed class MasterUnitOfWork : IMasterUnitOfWork
{
    /// <summary>EF InMemory — used only by the unit-test suite; has no transactions or locks.</summary>
    internal const string InMemoryProviderName = "Microsoft.EntityFrameworkCore.InMemory";

    private readonly MasterDbContext _context;

    public MasterUnitOfWork(MasterDbContext context) => _context = context;

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        => _context.SaveChangesAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<TResult> ExecuteInTransactionAsync<TResult>(
        Func<CancellationToken, Task<MasterTransactionDecision<TResult>>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        // One transaction per unit of work. Nesting would silently join (or fail to join) the
        // outer transaction and break the "commit decides" contract, so it is refused.
        if (_context.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("A Master DB transaction is already in progress on this unit of work.");

        if (!_context.Database.IsRelational())
        {
            // The EF InMemory provider has no transactions (BeginTransaction is a configured
            // error) and no locks. It is only ever used by unit tests: production resolves the
            // Master provider through DatabaseProviderResolver, which accepts SQL Server and
            // PostgreSQL only. Anything else that is not relational is refused (fail closed).
            if (_context.Database.ProviderName != InMemoryProviderName)
                throw new NotSupportedException(
                    $"Master DB provider '{_context.Database.ProviderName}' does not support transactions.");

            return (await operation(cancellationToken)).Result;
        }

        // A retrying execution strategy (EnableRetryOnFailure) refuses user-initiated
        // transactions unless they run inside strategy.ExecuteAsync. The delegate below catches
        // EVERY exception and hands it out through `failure`, so the strategy never sees one
        // and therefore never re-runs the operation: it executes at most once.
        var strategy = _context.Database.CreateExecutionStrategy();
        var attempts = 0;
        ExceptionDispatchInfo? failure = null;
        TResult result = default!;

        await strategy.ExecuteAsync(async ct =>
        {
            if (Interlocked.Increment(ref attempts) > 1)
                return; // unreachable (nothing escapes the delegate); defence in depth only

            Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
            try
            {
                transaction = await _context.Database
                    .BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

                MasterTransactionDecision<TResult> decision;
                try
                {
                    decision = await operation(ct);
                }
                catch
                {
                    await TryRollbackAsync(transaction);
                    throw;
                }

                if (!decision.ShouldCommit)
                {
                    await TryRollbackAsync(transaction);
                    result = decision.Result;
                    return;
                }

                try
                {
                    await transaction.CommitAsync(ct);
                }
                catch (Exception ex)
                {
                    // The server may have committed before the failure reached us.
                    throw new MasterCommitOutcomeUnknownException(ex);
                }

                result = decision.Result;
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                // Disposal must never replace the real outcome: a dispose that throws on a broken
                // connection would otherwise turn MasterCommitOutcomeUnknownException into an
                // ordinary database failure, which callers read as "rolled back".
                if (transaction is not null)
                {
                    try { await transaction.DisposeAsync(); }
                    catch { /* outcome already decided above; see comment */ }
                }
            }
        }, cancellationToken);

        failure?.Throw();
        return result;
    }

    /// <summary>
    /// Best-effort explicit rollback. If it fails (typically the connection is already broken)
    /// the server discards the uncommitted transaction anyway, and disposal rolls back too; the
    /// ORIGINAL failure or decision is what the caller must see, so this never throws.
    /// </summary>
    private static async Task TryRollbackAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch
        {
            // Intentionally swallowed — see summary.
        }
    }
}
