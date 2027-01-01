namespace Tenantry.EfCore;

/// <summary>
/// What a context does when its model has tenant-owned entity types and also entity types that are neither
/// tenant-owned nor marked as shared across tenants. Set with
/// <see cref="EfCoreIsolationOptions.OnUnmarkedEntityType"/>.
/// </summary>
/// <remarks>
/// An entity type that is not tenant-owned is shared by every tenant, and the model alone does not say whether that is
/// meant. Marking each shared type finds a type left without <see cref="ITenantEntity{TKey}"/> by mistake. A context applies its behaviour whenever EF
/// Core compiles one of its queries, and on every save, before anything is read or written. Contexts with different
/// values never share a compiled query: each value has its own model, so a static compiled query
/// (<c>EF.CompileQuery</c>) used by contexts with different values throws EF Core's "executed with a different model"
/// error. Keep one per value. A model with no tenant-owned entity type, such as a database-per-tenant context's, is
/// never checked.
/// </remarks>
public enum UnmarkedEntityTypeBehavior
{
    /// <summary>
    /// Use the model as it is. Event 2009 is still logged for unmarked types that have a required foreign key to a
    /// tenant-owned one.
    /// </summary>
    Allow,

    /// <summary>
    /// Use the model, and log a structured warning naming the unmarked entity types (event 2006), once for each model EF
    /// Core builds. The default.
    /// </summary>
    /// <remarks>
    /// That is usually once per context type and set of options. EF Core builds a model again when it drops one from
    /// its cache, and the warning is then logged again.
    /// </remarks>
    Warn,

    /// <summary>
    /// Throw <see cref="TenantIsolationViolationException"/> of kind
    /// <see cref="TenantIsolationViolationKind.ModelConfiguration"/>, naming the unmarked entity types, before the first
    /// query or save. A value outside the enum does the same.
    /// </summary>
    Reject,
}
