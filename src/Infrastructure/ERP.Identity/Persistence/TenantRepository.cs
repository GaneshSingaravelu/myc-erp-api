using ERP.Identity.Abstractions.Persistence;
using ERP.Identity.Entities;
using ERP.Persistence.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace ERP.Identity.Persistence;

/// <summary>
/// EF Core implementation of <see cref="ITenantRepository"/> over MasterDbContext.
/// Covers the read-only lookups used by AuthService and the CRUD surface used by
/// TenantManagementService.
/// </summary>
public sealed class TenantRepository : ITenantRepository
{
    private readonly MasterDbContext _context;

    public TenantRepository(MasterDbContext context) => _context = context;

    public Task<Tenant?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => _context.Set<Tenant>().FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    /// <summary>
    /// Looks up a tenant by code. The supplied value is canonicalized HERE — inside the
    /// repository — so no caller can bypass the invariant by passing a raw value. Stored
    /// codes are canonical too, so the comparison never depends on database collation.
    /// </summary>
    public Task<Tenant?> GetByCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        var normalized = TenantCode.Normalize(code);
        return _context.Set<Tenant>().FirstOrDefaultAsync(t => t.Code == normalized, cancellationToken);
    }

    public Task<bool> ExistsByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => _context.Set<Tenant>().AnyAsync(t => t.Id == id, cancellationToken);

    /// <summary>
    /// Existence check by code, canonicalized on the same terms as <see cref="GetByCodeAsync"/>.
    /// This is what makes the duplicate-code check case-insensitive: an incoming <c>ACME</c>
    /// is compared as <c>acme</c> and therefore collides with a stored <c>acme</c>.
    /// </summary>
    public Task<bool> ExistsByCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        var normalized = TenantCode.Normalize(code);
        return _context.Set<Tenant>().AnyAsync(t => t.Code == normalized, cancellationToken);
    }

    public Task<Tenant?> GetByIdWithUserTenantsAsync(Guid id, CancellationToken cancellationToken = default)
        => _context.Set<Tenant>()
            .Include(t => t.UserTenants)
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Tenant>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        var tenants = await _context.Set<Tenant>()
            .OrderBy(t => t.Name)
            .ToListAsync(cancellationToken);

        return tenants;
    }

    public async Task AddAsync(Tenant tenant, CancellationToken cancellationToken = default)
        => await _context.Set<Tenant>().AddAsync(tenant, cancellationToken);

    private const string SqlServerProviderName = "Microsoft.EntityFrameworkCore.SqlServer";
    private const string PostgreSqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string SqliteProviderName = "Microsoft.EntityFrameworkCore.Sqlite";

    /// <inheritdoc />
    public async Task<bool?> LockActiveStatusForSessionAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var provider = _context.Database.ProviderName;

        if (provider is SqlServerProviderName or PostgreSqlProviderName)
        {
            if (_context.Database.CurrentTransaction is null)
                throw new InvalidOperationException("The tenant session lock must be taken inside a Master DB transaction.");

            var entity = _context.Model.FindEntityType(typeof(Tenant))
                ?? throw new InvalidOperationException("Tenant is not mapped in MasterDbContext.");
            var tableName = entity.GetTableName()!;
            var table = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
            var sql = _context.GetService<ISqlGenerationHelper>();
            var tableSql = sql.DelimitIdentifier(tableName, entity.GetSchema());
            var idSql = sql.DelimitIdentifier(entity.FindProperty(nameof(Tenant.Id))!.GetColumnName(table)!);
            var activeSql = sql.DelimitIdentifier(entity.FindProperty(nameof(Tenant.IsActive))!.GetColumnName(table)!);
            var valueSql = sql.DelimitIdentifier("Value");

            // SQL Server: HOLDLOCK makes this a locking (serializable) read even under
            // READ_COMMITTED_SNAPSHOT — it waits for an uncommitted deactivation and keeps the S
            // lock to the end of the transaction. PostgreSQL: FOR SHARE conflicts with the row
            // lock taken by the deactivating UPDATE and re-reads the latest committed version.
            var query = provider == SqlServerProviderName
                ? $"SELECT {activeSql} AS {valueSql} FROM {tableSql} WITH (HOLDLOCK, ROWLOCK) WHERE {idSql} = {{0}}"
                : $"SELECT {activeSql} AS {valueSql} FROM {tableSql} WHERE {idSql} = {{0}} FOR SHARE";

            // ToListAsync (not FirstOrDefault) so EF sends the statement as written instead of
            // composing it into a subquery.
            var rows = await _context.Database.SqlQueryRaw<bool>(query, tenantId).ToListAsync(cancellationToken);
            return rows.Count == 0 ? null : rows[0];
        }

        // Test-only providers. Production resolves the Master provider through
        // DatabaseProviderResolver, which accepts SQL Server and PostgreSQL only. SQLite
        // serialises writers at database level; EF InMemory has no concurrency at all. A fresh,
        // untracked read still guarantees the value is not a stale change-tracked copy.
        if (provider is SqliteProviderName or MasterUnitOfWork.InMemoryProviderName)
        {
            var active = await _context.Set<Tenant>()
                .AsNoTracking()
                .Where(t => t.Id == tenantId)
                .Select(t => (bool?)t.IsActive)
                .ToListAsync(cancellationToken);
            return active.Count == 0 ? null : active[0];
        }

        // Unknown provider: refuse rather than proceed without the lock (fail closed).
        throw new NotSupportedException($"Tenant status locking is not implemented for provider '{provider}'.");
    }

    /// <inheritdoc />
    public async Task<bool> MarkInactiveAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (_context.Database.ProviderName is SqlServerProviderName or PostgreSqlProviderName
            && _context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Tenant deactivation must run inside a Master DB transaction.");

        // Executed immediately (not staged): the UPDATE is what takes the exclusive row lock,
        // and it must be held BEFORE any session is revoked. Already-inactive tenants are still
        // matched, so the call is idempotent and still serialises against logins/refreshes.
        var affected = await _context.Set<Tenant>()
            .Where(t => t.Id == tenantId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false), cancellationToken);

        return affected > 0;
    }
}
