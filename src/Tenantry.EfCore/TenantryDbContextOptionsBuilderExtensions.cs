using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tenantry;
using Tenantry.EfCore;
using Tenantry.EfCore.Internal;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Extension methods for wiring Tenantry into <see cref="DbContextOptionsBuilder"/>.
/// </summary>
public static class TenantryDbContextOptionsBuilderExtensions
{
    /// <summary>
    /// Isolates the context's tenant-owned entities (those implementing <see cref="ITenantEntity{TKey}"/>) by the
    /// current tenant: queries return only the current tenant's rows, new entities are saved for the current tenant,
    /// saving a change to another tenant's entity throws, and <c>ExecuteUpdate</c> cannot set <c>TenantId</c>.
    /// </summary>
    /// <param name="optionsBuilder">The options builder for the application's <see cref="DbContext"/>.</param>
    /// <returns>The same <paramref name="optionsBuilder"/> for chaining.</returns>
    /// <remarks>
    /// <para>
    /// Any <see cref="DbContext"/> works, pooled or not, with no base class or interface. The tenant query filter is
    /// added after <c>OnModelCreating</c>, so your configuration can come in any order, and is combined with your own
    /// filters: it is named <see cref="TenantryQueryFilters.Tenant"/>, and an unnamed filter of yours beside it is
    /// named <see cref="TenantryQueryFilters.Application"/>. Each tenant-owned entity's <c>TenantId</c> becomes a concurrency token, so every
    /// <c>UPDATE</c> and <c>DELETE</c> matches only a row stored under the tenant the entity was loaded as.
    /// </para>
    /// <para>
    /// The current tenant is read from the context's application service provider, which <c>AddDbContext</c>,
    /// <c>AddDbContextPool</c>, <c>AddDbContextFactory</c> and <c>AddPooledDbContextFactory</c> supply, so register
    /// Tenantry there with <c>AddTenantry</c> for your entities' key type. A context built by hand without
    /// <c>UseApplicationServiceProvider</c> builds its model, for design-time tools, but throws on its first query or
    /// save.
    /// </para>
    /// <para>
    /// Every <see cref="ITenantDbContextOptionsContributor"/> registered in the application service provider
    /// configures the options here, and every <see cref="ITenantModelContributor"/> the model; without an application
    /// service provider, none runs. The application's <see cref="EfCoreIsolationOptions"/> are read here too, so set
    /// the application service provider first: otherwise a context whose application sets
    /// <see cref="EfCoreIsolationOptions.OnUnmarkedEntityType"/> to <c>Warn</c> or <c>Reject</c> throws
    /// <see cref="InvalidOperationException"/> on its first query, save or command. Calling this again changes nothing.
    /// </para>
    /// <para>
    /// It installs Tenantry's own EF Core model customizer, so the options must not also replace
    /// <c>IModelCustomizer</c>; creating such a context throws. Move that configuration into <c>OnModelCreating</c> or
    /// an <see cref="ITenantModelContributor"/>. Creating a context with <c>UseInternalServiceProvider</c> throws too,
    /// as EF Core adds no extension's services to a provider you build. A compiled model
    /// (<c>dotnet ef dbcontext optimize</c>) is not supported: EF Core compiles no model with query filters.
    /// </para>
    /// <para>
    /// An <c>ExecuteUpdate</c> that sets <c>TenantId</c>, or the foreign key by which an owned row or a many-to-many join
    /// row belongs to a tenant-owned row, throws <see cref="TenantIsolationViolationException"/> of kind
    /// <see cref="TenantIsolationViolationKind.BulkUpdate"/> when EF Core compiles the query. The guard follows each
    /// setter through member access and <c>EF.Property</c>, casts, and <c>Select</c>, <c>Join</c> and
    /// <c>SelectMany</c> projections. It fails closed: a setter it cannot resolve throws too, such as one through
    /// <c>GroupBy</c>, an <c>EF.Property</c> name it cannot read, or a form a new EF Core version could bring. It does
    /// not see a second property mapped to the <c>TenantId</c> column.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddDbContext&lt;AppDbContext&gt;(options =&gt; options
    ///     .UseSqlServer(connectionString)
    ///     .UseTenantry());
    /// </code>
    /// </example>
    [RequiresUnreferencedCode(EfCoreRequirements.UnreferencedCode)]
    [RequiresDynamicCode(EfCoreRequirements.DynamicCode)]
    public static DbContextOptionsBuilder UseTenantry(this DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        if (optionsBuilder.Options.FindExtension<TenantryOptionsExtension>() is not null)
        {
            return optionsBuilder;
        }

        // The application's options, read now, so that contexts of applications with other options never share EF
        // Core's caches (TenantryOptionsExtension).
        var services = ApplicationServices.Find(optionsBuilder.Options);
        var isolation = services is null
            ? null
            : services.GetService<IOptions<EfCoreIsolationOptions>>()?.Value.Clone() ?? new EfCoreIsolationOptions();
        Add(optionsBuilder, new TenantryOptionsExtension(isolation));

        if (isolation is null)
        {
            optionsBuilder.AddInterceptors(UncapturedIsolationGuard.Instance);
        }

        return optionsBuilder;
    }

    /// <summary>
    /// Isolates the context's tenant-owned entities as <see cref="UseTenantry(DbContextOptionsBuilder)"/> does, with
    /// isolation options of the context's own in place of the application's (<c>ConfigureEfCoreIsolation</c>).
    /// </summary>
    /// <param name="optionsBuilder">The options builder for the application's <see cref="DbContext"/>.</param>
    /// <param name="configure">
    /// Sets the context's options, starting from the application's. Use it to relax a policy on a context kept for
    /// maintenance code, so the rest of the application keeps the strict defaults.
    /// </param>
    /// <returns>The same <paramref name="optionsBuilder"/> for chaining.</returns>
    /// <remarks>Calling it again sets the options again, starting from the application's.</remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddDbContext&lt;MaintenanceDbContext&gt;(options =&gt; options
    ///     .UseSqlServer(connectionString)
    ///     .UseTenantry(o =&gt; o.OnMissingTenant = MissingTenantBehavior.Allow));
    /// </code>
    /// </example>
    [RequiresUnreferencedCode(EfCoreRequirements.UnreferencedCode)]
    [RequiresDynamicCode(EfCoreRequirements.DynamicCode)]
    public static DbContextOptionsBuilder UseTenantry(
        this DbContextOptionsBuilder optionsBuilder,
        Action<EfCoreIsolationOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(configure);

        var services = ApplicationServices.Find(optionsBuilder.Options);
        var isolation = services?.GetService<IOptions<EfCoreIsolationOptions>>()?.Value.Clone() ?? new EfCoreIsolationOptions();
        configure(isolation);

        if (optionsBuilder.Options.FindExtension<TenantryOptionsExtension>() is not null)
        {
            ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(new TenantryOptionsExtension(isolation));
            return optionsBuilder;
        }

        return Add(optionsBuilder, new TenantryOptionsExtension(isolation));
    }

    /// <inheritdoc cref="UseTenantry(DbContextOptionsBuilder)"/>
    /// <typeparam name="TContext">The type of context being configured.</typeparam>
    [RequiresUnreferencedCode(EfCoreRequirements.UnreferencedCode)]
    [RequiresDynamicCode(EfCoreRequirements.DynamicCode)]
    public static DbContextOptionsBuilder<TContext> UseTenantry<TContext>(this DbContextOptionsBuilder<TContext> optionsBuilder)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseTenantry((DbContextOptionsBuilder)optionsBuilder);

    /// <inheritdoc cref="UseTenantry(DbContextOptionsBuilder, Action{EfCoreIsolationOptions})"/>
    /// <typeparam name="TContext">The type of context being configured.</typeparam>
    [RequiresUnreferencedCode(EfCoreRequirements.UnreferencedCode)]
    [RequiresDynamicCode(EfCoreRequirements.DynamicCode)]
    public static DbContextOptionsBuilder<TContext> UseTenantry<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        Action<EfCoreIsolationOptions> configure)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseTenantry((DbContextOptionsBuilder)optionsBuilder, configure);

    private static DbContextOptionsBuilder Add(DbContextOptionsBuilder optionsBuilder, TenantryOptionsExtension extension)
    {
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension);
        optionsBuilder.AddInterceptors(TenantSaveChangesInterceptor.Instance, TenantQueryInterceptor.Instance);

        if (ApplicationServices.Find(optionsBuilder.Options) is { } services)
        {
            foreach (var contributor in services.GetServices<ITenantDbContextOptionsContributor>())
            {
                contributor.Configure(optionsBuilder);
            }
        }

        return optionsBuilder;
    }
}
