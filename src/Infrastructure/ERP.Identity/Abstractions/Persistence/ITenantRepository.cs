using ERP.Identity.Entities;

namespace ERP.Identity.Abstractions.Persistence;

/// <summary>
/// Repository for Tenant (Master DB).
///
/// Exposes both the read-only lookups used by AuthService and the CRUD surface used
/// by TenantManagementService. Keeping both in one repository preserves the single
/// MasterDbContext per-request pattern — repositories stage changes, the service
/// calls IMasterUnitOfWork.SaveChangesAsync() once to commit.
/// </summary>
public interface ITenantRepository
{
    /// <summary>Find by GUID; returns null if not found.</summary>
    Task<Tenant?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Find by short Code (e.g., "ABC"); returns null if not found.</summary>
    Task<Tenant?> GetByCodeAsync(string code, CancellationToken cancellationToken = default);

    /// <summary>True if a tenant with this id exists.</summary>
    Task<bool> ExistsByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>True if any tenant already uses this code (uniqueness check for create).</summary>
    Task<bool> ExistsByCodeAsync(string code, CancellationToken cancellationToken = default);

    /// <summary>
    /// Find by id with the UserTenants collection eager-loaded. Used by the admin
    /// read/update flow to project a user-count into TenantResponse.
    /// </summary>
    Task<Tenant?> GetByIdWithUserTenantsAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>List all tenants ordered by Name (no related entities loaded).</summary>
    Task<IReadOnlyList<Tenant>> GetAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Stage a new tenant for insertion. Persisted on next IMasterUnitOfWork.SaveChangesAsync().</summary>
    Task AddAsync(Tenant tenant, CancellationToken cancellationToken = default);

    // ── R2-DEV-03B — tenant-status lock protocol ──────────────────────────────────────────
    //
    // Every operation that issues, rotates or bulk-revokes sessions for a tenant runs inside
    // IMasterUnitOfWork.ExecuteInTransactionAsync and takes the TENANT ROW lock FIRST, before
    // touching any UserSessions row:
    //
    //   login / refresh  →  SHARED lock on Tenants[id]   (LockActiveStatusForSessionAsync)
    //   deactivation     →  EXCLUSIVE lock on Tenants[id] (MarkInactiveAsync)
    //
    // Shared locks do not block each other, so logins and refreshes stay concurrent. The
    // exclusive lock waits for every in-flight login/refresh of that tenant to commit (their
    // sessions then exist and are revoked by the deactivation), and any login/refresh that
    // arrives later waits for the deactivation to commit and then reads IsActive = false.
    // Order is always Tenants → UserSessions, so the protocol cannot deadlock against itself.
    //
    // Both methods MUST be called inside an explicit transaction; the lock lasts until it ends.

    /// <summary>
    /// Takes a SHARED row lock on the tenant (held until the current transaction ends) and
    /// returns its CURRENT <see cref="Tenant.IsActive"/> as committed in the database — never a
    /// cached or change-tracked value. Returns null when no such tenant exists.
    /// <para>SQL Server: <c>WITH (HOLDLOCK, ROWLOCK)</c>. PostgreSQL: <c>FOR SHARE</c>.</para>
    /// </summary>
    Task<bool?> LockActiveStatusForSessionAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets <see cref="Tenant.IsActive"/> = false with a single UPDATE executed immediately in
    /// the current transaction. The UPDATE takes the EXCLUSIVE row lock that
    /// <see cref="LockActiveStatusForSessionAsync"/> conflicts with, held until the transaction
    /// ends. Returns false when no such tenant exists (nothing is written). Bypasses the change
    /// tracker. Relational providers only.
    /// </summary>
    Task<bool> MarkInactiveAsync(Guid tenantId, CancellationToken cancellationToken = default);
}
