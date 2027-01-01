using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tenantry.EfCore.Internal;

/// <summary>
/// The EF Core isolation's log messages, under the category <c>Tenantry.EfCore</c>. Their event ids are stable: the
/// documentation lists them, so applications can alert on them (2001, an isolation violation, above all).
/// </summary>
internal static partial class TenantIsolationLog
{
    private const string Category = "Tenantry.EfCore";

    public static ILogger? Find(IServiceProvider? services) =>
        services?.GetService<ILoggerFactory>()?.CreateLogger(Category);

    [LoggerMessage(2001, LogLevel.Error,
        "Tenant isolation violation: entity '{EntityType}' belongs to tenant '{OffendingTenantId}' but the current " +
        "tenant is '{ExpectedTenantId}'. Aborting SaveChanges",
        EventName = "TenantIsolationViolation")]
    public static partial void IsolationViolation(ILogger logger, string entityType, string? offendingTenantId, string? expectedTenantId);

    [LoggerMessage(2002, LogLevel.Warning,
        "SaveChanges is writing tenant-owned entities ({EntityTypes}) without a resolved tenant. Updates and deletes " +
        "are not tenant-checked (EfCoreIsolationOptions.OnMissingTenant = Warn)",
        EventName = "WriteWithoutTenant")]
    public static partial void WriteWithoutTenant(ILogger logger, string entityTypes);

    [LoggerMessage(2003, LogLevel.Warning,
        "A {State} of tenant-owned entity '{EntityType}' in tenant '{TenantId}' matched no row. The row does not " +
        "exist, belongs to another tenant, or was changed concurrently",
        EventName = "WriteMatchedNoRow")]
    public static partial void WriteMatchedNoRow(ILogger logger, string state, string entityType, string? tenantId);

    [LoggerMessage(2004, LogLevel.Error,
        "A SaveChanges failed, or never ended, after sending statements in a transaction EF Core could not undo it in " +
        "(no savepoint, or an ambient transaction), and a save in it wrote rows that rely on another of its statements' " +
        "tenant check: the transaction was rolled back, not committed. {EntityType} is the entity whose check failed, " +
        "or the context's type when the failure was not a check. Catching a failed SaveChanges and going on in the " +
        "same transaction causes this; a transaction with savepoints avoids it",
        EventName = "TransactionNotCommitted")]
    public static partial void TransactionNotCommitted(ILogger logger, string entityType);

    [LoggerMessage(2005, LogLevel.Debug,
        "SaveChanges writes rows whose tenant is checked by another of its statements, so it runs in a transaction " +
        "although Database.AutoTransactionBehavior is Never (EfCoreIsolationOptions.OnSaveWithoutTransaction = UseTransaction)",
        EventName = "SaveInTransaction")]
    public static partial void SaveInTransaction(ILogger logger);

    [LoggerMessage(2006, LogLevel.Warning,
        "'{Context}' has entity types that are neither tenant-owned nor marked as shared across tenants: {EntityTypes} " +
        "(EfCoreIsolationOptions.OnUnmarkedEntityType = Warn). Logged once for each model EF Core builds",
        EventName = "UnmarkedEntityTypes")]
    public static partial void UnmarkedEntityTypes(ILogger logger, string context, string entityTypes);

    [LoggerMessage(2007, LogLevel.Warning,
        "'{Context}' has string tenant ids in tables whose TenantId column has no collation: {Tables}. The database " +
        "compares them under its own collation, which by default on SQL Server and MySQL ignores case, so " +
        "tenants whose ids differ only in case, such as acme and ACME, read and change each other's rows. Give " +
        "tenants ids the collation cannot confuse, kept unique by a store keyed by the id under the same collation; " +
        "or set a binary collation on TenantId; or use Guid or int ids. When the ids cannot collide, ignore this " +
        "warning with IgnoreWarnings(TenantryWarnings.StringTenantIdCollation). Logged once for each model EF Core " +
        "builds",
        EventName = "StringTenantIdCollation")]
    public static partial void StringTenantIdCollation(ILogger logger, string context, string tables);

    [LoggerMessage(2009, LogLevel.Warning,
        "'{Context}' lets every tenant read and change the rows of entity types that belong to a tenant's row: " +
        "{EntityTypes}. Each has a required foreign key to a tenant-owned entity type and is not tenant-owned itself. " +
        "Implement ITenantEntity on it, or mark it with [SharedAcrossTenants] or IsSharedAcrossTenants() if every tenant " +
        "may see its rows. Logged once for each model EF Core builds",
        EventName = "DependentsNotIsolated")]
    public static partial void DependentsNotIsolated(ILogger logger, string context, string entityTypes);

    [LoggerMessage(2010, LogLevel.Warning,
        "In '{Context}', deleting a shared row also deletes every tenant's rows that reference it: {Relationships}. " +
        "Configure them with OnDelete(DeleteBehavior.Restrict), or, if this is meant, ignore this warning with " +
        "IgnoreWarnings(TenantryWarnings.SharedRowCascade). Logged once for each model EF Core builds",
        EventName = "SharedRowCascade")]
    public static partial void SharedRowCascade(ILogger logger, string context, string relationships);

    [LoggerMessage(2011, LogLevel.Warning,
        "SaveChanges refused a {State} '{EntityType}' without a TenantId in tenant '{TenantId}': the application built it " +
        "instead of loading it",
        EventName = "ChangeWithoutTenantId")]
    public static partial void ChangeWithoutTenantId(ILogger logger, string state, string entityType, string tenantId);

    [LoggerMessage(2012, LogLevel.Warning,
        "'{Context}' queried tenant-owned entities with no current tenant, so the query matched no rows. In a background " +
        "job or a message handler, run the work in a tenant's scope (ITenantScopeFactory); on a request, check that " +
        "app.UseTenantry() runs before this code and that the endpoint requires a tenant. To read every tenant's rows, " +
        "use IgnoreQueryFilters(). If this is meant, ignore this warning with " +
        "IgnoreWarnings(TenantryWarnings.ReadWithoutTenant). Logged once for each context type",
        EventName = "ReadWithoutTenant")]
    public static partial void ReadWithoutTenant(ILogger logger, string context);
}
