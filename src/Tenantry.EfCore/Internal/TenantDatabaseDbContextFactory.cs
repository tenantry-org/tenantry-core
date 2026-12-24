using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Tenantry.EfCore.Internal;

/// <summary>
/// Creates the contexts <c>AddDbContextPerTenantDatabase</c> registers, pooled or not, and connects each one to the
/// current tenant's database.
/// </summary>
internal sealed class TenantDatabaseContexts<
    [DynamicallyAccessedMembers(TenantryEfCoreTenantBuilderExtensions.ContextMembers)] TContext, TKey>
    where TContext : DbContext
    where TKey : IEquatable<TKey>, IParsable<TKey>
{
    private readonly ITenantConnectionStringProvider<TKey> _connectionStrings;
    private readonly ITenantContext<TKey> _tenantContext;
    private readonly DbContextOptions<TContext> _options;
    private readonly TenantDatabaseOptions _contexts;
    private readonly ObjectFactory<TContext>? _activator;
    private readonly RecentlyUsed<Database> _databases;

    // Contexts created without a connection string, which TenantDatabaseGuard reads when they open a connection.
    private readonly Lazy<Database> _unconnected;

    [RequiresUnreferencedCode(EfCoreRequirements.UnreferencedCode)]
    [RequiresDynamicCode(EfCoreRequirements.DynamicCode)]
    public TenantDatabaseContexts(
        IServiceProvider services,
        Action<IServiceProvider, DbContextOptionsBuilder> configure,
        TenantDatabaseOptions contexts)
    {
        _connectionStrings = services.GetRequiredService<ITenantConnectionStringProvider<TKey>>();
        _tenantContext = services.GetRequiredService<ITenantContext<TKey>>();

        DbContextOptionsBuilder<TContext> builder = new();
        builder.UseApplicationServiceProvider(services);

        // The guard goes first, so a context used under the wrong tenant is rejected before any other interceptor
        // acts on it (for example, stamping pending inserts with the current tenant). Tenantry's own interceptors come
        // next, so the application's, such as an audit log, see new entities already stamped.
        builder.AddInterceptors(new TenantDatabaseGuard<TKey>(_tenantContext, _connectionStrings));
        builder.UseTenantry();

        // What services.ConfigureDbContext<TContext>() and AddDbContext-based libraries registered, then the callback, in
        // the order AddDbContext applies them.
        foreach (var configuration in services.GetServices<IDbContextOptionsConfiguration<TContext>>())
        {
            configuration.Configure(services, builder);
        }

        configure(services, builder);
        _options = builder.Options;
        _contexts = contexts;

        if (!contexts.Pooled)
        {
            _activator = ActivatorUtilities.CreateFactory<TContext>([typeof(DbContextOptions<TContext>)]);
        }

        _databases = new RecentlyUsed<Database>(contexts.MaxCachedDatabases, connectionString => DatabaseWith(OptionsFor(connectionString)));
        _unconnected = new Lazy<Database>(() => DatabaseWith(_options));

        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "This constructor carries the annotation.")]
        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "This constructor carries the annotation.")]
        Database DatabaseWith(DbContextOptions<TContext> options) =>
            new(options, _contexts.Pooled ? new PooledDbContextFactory<TContext>(options, _contexts.PoolSize) : null);
    }

    // The connection string is part of the options, as if the application had passed it to UseNpgsql: a provider that
    // builds its data source from the options, as Npgsql does for NodaTime and mapped enums, then builds it for this
    // database. Set on the context afterwards, the string would open a connection without them.
    private DbContextOptions<TContext> OptionsFor(string connectionString)
    {
        DbContextOptionsBuilder<TContext> builder = new(_options);
        ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(
            RelationalOptionsExtension.Extract(_options).WithConnectionString(connectionString));
        return builder.Options;
    }

    private Database DatabaseFor(string? connectionString) =>
        connectionString is null ? _unconnected.Value : _databases.Get(connectionString);

    /// <summary>The options for one tenant database, and its pool when contexts are pooled.</summary>
    private sealed record Database(DbContextOptions<TContext> Options, PooledDbContextFactory<TContext>? Pool);

    /// <summary>A context connected to the current tenant's database.</summary>
    /// <param name="services">
    /// For a context that is not pooled, the services it takes in its constructor and its application service
    /// provider, as with <c>AddDbContext</c>: the scope it is created in, or the root for the factory.
    /// </param>
    public TContext Create(IServiceProvider services)
    {
        // The tenant and connection string first: without either this throws before a context is created.
        var tenant = CurrentTenant();

        // A provider that reads connection strings only asynchronously is asked when the context first opens a
        // connection (TenantDatabaseGuard), so a scoped context can be injected; only asynchronous calls work on it.
        var connectionString = _connectionStrings.CanGetSynchronously ? _connectionStrings.Get(tenant) : null;
        var database = DatabaseFor(connectionString);
        return Connect(database.Pool?.CreateDbContext() ?? New(services, database.Options), tenant, connectionString);
    }

    /// <inheritdoc cref="Create"/>
    public async Task<TContext> CreateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var tenant = CurrentTenant();
        var connectionString = await _connectionStrings.GetAsync(tenant, cancellationToken).ConfigureAwait(false);
        var database = DatabaseFor(connectionString);
        var context = database.Pool is null
            ? New(services, database.Options)
            : await database.Pool.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return Connect(context, tenant, connectionString);
    }

    // The application service provider is not part of EF Core's internal service provider key, so this reuses the
    // internal services of the options built above.
    private TContext New(IServiceProvider services, DbContextOptions<TContext> options) =>
        _activator!(services, [new DbContextOptionsBuilder<TContext>(options).UseApplicationServiceProvider(services).Options]);

    private ITenantDescriptor<TKey> CurrentTenant() =>
        _tenantContext.CurrentTenant
        ?? throw new TenantNotResolvedException(
            $"No tenant is current, so there is no tenant database to connect this '{typeof(TContext).Name}' to. " +
            "Create it during a request (after app.UseTenantry()) or inside a scope from ITenantScopeFactory. " +
            "If your tenant store takes this context, give it one of its own: tenants are found before one is current.");

    // A null connection string is read later, when the context opens a connection.
    private static TContext Connect(TContext context, ITenantDescriptor<TKey> tenant, string? connectionString)
    {
        try
        {
            // The options have the string otherwise. Pooled, such a context may keep the one its previous lease read.
            if (connectionString is null)
            {
                context.Database.SetConnectionString(null);
            }

            TenantDatabaseLeases.Record(context, context.ContextId.Lease, tenant.TenantId, connectionString is null ? tenant : null);
            return context;
        }
        catch
        {
            context.Dispose();
            throw;
        }
    }
}

/// <summary>
/// The <see cref="IDbContextFactory{TContext}"/> <c>AddDbContextPerTenantDatabase</c> registers: it creates contexts
/// connected to the current tenant's database.
/// </summary>
internal sealed class TenantDatabaseDbContextFactory<
    [DynamicallyAccessedMembers(TenantryEfCoreTenantBuilderExtensions.ContextMembers)] TContext, TKey>(
    TenantDatabaseContexts<TContext, TKey> contexts,
    IServiceProvider services)
    : IDbContextFactory<TContext>
    where TContext : DbContext
    where TKey : IEquatable<TKey>, IParsable<TKey>
{
    public TContext CreateDbContext() => contexts.Create(services);

    public Task<TContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
        contexts.CreateAsync(services, cancellationToken);
}
