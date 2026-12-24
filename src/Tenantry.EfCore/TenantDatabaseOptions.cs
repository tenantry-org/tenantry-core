namespace Tenantry.EfCore;

/// <summary>
/// How <c>AddDbContextPerTenantDatabase</c> creates its contexts.
/// </summary>
public sealed class TenantDatabaseOptions
{
    /// <summary>
    /// Whether contexts are pooled, as with <c>AddDbContextPool</c>. Defaults to <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// A pooled context needs a constructor that takes only its options, and must keep no state of its own between
    /// leases. Each tenant database has a pool of its own.
    /// </remarks>
    public bool Pooled { get; set; }

    /// <summary>The most contexts the pool of one tenant database keeps for reuse. Defaults to 1024.</summary>
    public int PoolSize { get; set; } = 1024;

    /// <summary>
    /// The most tenant databases whose options and pool are kept for reuse. Beyond it, the ones used longest ago are let
    /// go, and made again if their tenant returns. Defaults to 1000.
    /// </summary>
    /// <remarks>It bounds memory only. It does not limit how many tenants or connections there can be.</remarks>
    public int MaxCachedDatabases { get; set; } = 1000;
}
