using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Tenantry.IntegrationTests.Providers;

public sealed class SqlServerPooledDatabasePerTenantTests(SqlServerFixture fixture) : ProviderPooledDatabasePerTenantTests(fixture);

public sealed class PostgreSqlPooledDatabasePerTenantTests(PostgreSqlFixture fixture) : ProviderPooledDatabasePerTenantTests(fixture);

/// <summary>
/// <c>AddDbContextPerTenantDatabase</c> with a pool against each real provider: pooled context instances leased across two
/// tenant databases read and write only the current tenant's database. The pool is configured with the
/// fixture's shared connection string, so every lease must override it.
/// </summary>
public abstract class ProviderPooledDatabasePerTenantTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly string _runId = Guid.NewGuid().ToString("N")[..8];
    private readonly TenantDescriptor<string> _acme = new() { TenantId = "acme", Name = "Acme" };
    private readonly TenantDescriptor<string> _globex = new() { TenantId = "globex", Name = "Globex" };
    private ServiceProvider _services = null!;

    protected ProviderPooledDatabasePerTenantTests(DatabaseFixture fixture) => _fixture = fixture;

    private ITenantScopeFactory<string> Scopes => _services.GetRequiredService<ITenantScopeFactory<string>>();

    public async ValueTask InitializeAsync()
    {
        _services = Build(poolSize: 4);

        foreach (var tenant in new[] { _acme, _globex })
        {
            await using var scope = Scopes.CreateScope(tenant);
            await scope.ServiceProvider.GetRequiredService<ProviderOrdersContext>().Database.EnsureCreatedAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        // A fresh pool drops the databases: through a pool whose context had a connection opened explicitly, SQL
        // Server takes about 3 seconds to drop each.
        await _services.DisposeAsync();
        _services = Build(poolSize: 4);

        foreach (var tenant in new[] { _acme, _globex })
        {
            await using var scope = Scopes.CreateScope(tenant);
            await scope.ServiceProvider.GetRequiredService<ProviderOrdersContext>().Database.EnsureDeletedAsync();
        }

        await _services.DisposeAsync();
    }

    [Fact]
    public async Task PooledContext_ReusedAcrossTenantDatabases_ReadsAndWritesOnlyTheCurrentTenants()
    {
        HashSet<Guid> instances = [];
        HashSet<object> internalServices = [];
        List<string> seen = [];

        foreach (var tenant in new[] { _acme, _globex, _acme, _globex, _acme })
        {
            await using var scope = Scopes.CreateScope(tenant);
            var db = scope.ServiceProvider.GetRequiredService<ProviderOrdersContext>();
            instances.Add(db.ContextId.InstanceId);
            internalServices.Add(db.GetService<IModelSource>());

            db.Orders.Add(new ProviderOrder { Description = $"{tenant.TenantId} {seen.Count}" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            seen.Add($"{tenant.TenantId}:{await db.Orders.CountAsync(cancellationToken: TestContext.Current.CancellationToken)}");
        }

        instances.Should().HaveCount(2, "each tenant's database has a pool of its own");
        internalServices.Should().ContainSingle("the tenants' databases share EF Core's internal services");
        seen.Should().Equal("acme:1", "globex:1", "acme:2", "globex:2", "acme:3");
        (await StoredTenantIdsAsync(_acme)).Should().Equal("acme", "acme", "acme");
        (await StoredTenantIdsAsync(_globex)).Should().Equal("globex", "globex");
    }

    [Fact]
    public async Task ConcurrentLeases_EachWriteOnlyToTheirOwnTenantsDatabase()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Scopes.RunInScopeAsync(
            i % 2 == 0 ? "acme" : "globex",
            async (scope, ct) =>
            {
                var db = scope.ServiceProvider.GetRequiredService<ProviderOrdersContext>();
                db.Orders.Add(new ProviderOrder { Description = $"concurrent {i}" });
                await db.SaveChangesAsync(ct);
            })));

        (await StoredTenantIdsAsync(_acme)).Should().HaveCount(10).And.OnlyContain(id => id == "acme");
        (await StoredTenantIdsAsync(_globex)).Should().HaveCount(10).And.OnlyContain(id => id == "globex");
    }

    // The documentation's loop over the tenants' databases, with connection strings that can only be read asynchronously.
    // Not every provider's CanConnect and migrator open the context's own connection, so the context needs its string first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFactoryContext_WithAnAsynchronousConnectionString_ChecksAndCreatesItsDatabase(bool pooled)
    {
        ServiceCollection collection = new();
        collection.AddTenantry<string>(tenant =>
        {
            tenant.UseInMemoryStore([_acme]);
            tenant.UseConnectionStrings(options => options.GetConnectionStringAsync = async (t, _) =>
            {
                await Task.Yield();
                return _fixture.WithDatabase($"tk_async_{t.TenantId}_{_runId}_{pooled}".ToLowerInvariant());
            });
            tenant.AddDbContextPerTenantDatabase<ProviderOrdersContext>(
                (_, options) => _fixture.UseProvider(options),
                contexts => contexts.Pooled = pooled);
        });
        await using var services = collection.BuildServiceProvider();
        using var _ = services.GetRequiredService<ITenantContextSetter<string>>().MakeCurrent(_acme);
        var ct = TestContext.Current.CancellationToken;
        await using var db = await services.GetRequiredService<IDbContextFactory<ProviderOrdersContext>>().CreateDbContextAsync(ct);

        (await db.Database.CanConnectAsync(ct)).Should().BeFalse();
        (await db.Database.EnsureCreatedAsync(ct)).Should().BeTrue();

        try
        {
            (await db.Database.CanConnectAsync(ct)).Should().BeTrue();
            (await db.Orders.CountAsync(ct)).Should().Be(0);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync(ct);
        }
    }

    // EF Core raises ConnectionOpening only when it opens a closed connection, so a connection opened as Acme
    // and still open when the context is used as Globex must be caught when commands run.
    [Theory]
    [InlineData("OpenConnection")]
    [InlineData("BeginTransaction")]
    public async Task ContextWithAnOpenConnection_UsedAfterTheTenantChanges_RefusesToRunCommands(string openedBy)
    {
        var ambient = _services.GetRequiredService<ITenantContextSetter<string>>();
        ProviderOrdersContext db;

        using (ambient.MakeCurrent(_acme))
        {
            db = await _services.GetRequiredService<IDbContextFactory<ProviderOrdersContext>>().CreateDbContextAsync(TestContext.Current.CancellationToken);

            if (openedBy == "BeginTransaction")
            {
                await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            }
            else
            {
                await db.Database.OpenConnectionAsync(cancellationToken: TestContext.Current.CancellationToken);
            }
        }

        await using (db)
        using (ambient.MakeCurrent(_globex))
        {
            db.Orders.Add(new ProviderOrder { Description = "globex order in acme's database" });
            var save = () => db.SaveChangesAsync();
            var read = () => db.Orders.IgnoreQueryFilters().CountAsync();
            var sql = () => db.Database.ExecuteSqlRawAsync("SELECT 1");

            (await save.Should().ThrowAsync<TenantIsolationViolationException>())
                .WithMessage("*tenant 'acme'*current tenant is 'globex'*");
            (await read.Should().ThrowAsync<TenantIsolationViolationException>())
                .WithMessage("*tenant 'acme'*current tenant is 'globex'*");
            (await sql.Should().ThrowAsync<TenantIsolationViolationException>())
                .WithMessage("*tenant 'acme'*current tenant is 'globex'*");
        }

        (await StoredTenantIdsAsync(_acme)).Should().BeEmpty();
        (await StoredTenantIdsAsync(_globex)).Should().BeEmpty();
    }

    private ServiceProvider Build(int poolSize)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddTenantry<string>(tenant =>
        {
            tenant.UseInMemoryStore([_acme, _globex]);
            tenant.UseConnectionStrings(options =>
                options.GetConnectionString = t => _fixture.WithDatabase($"tk_pool_{t.TenantId}_{_runId}"));
            tenant.AddDbContextPerTenantDatabase<ProviderOrdersContext>(
                (_, options) => _fixture.UseProvider(options),
                contexts => (contexts.Pooled, contexts.PoolSize) = (true, poolSize));
        });

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    // Every row physically stored in the tenant's database, read through a lease connected to it with the
    // tenant filter removed, so rows written to the wrong database would show up here.
    private Task<List<string>> StoredTenantIdsAsync(TenantDescriptor<string> tenant) =>
        Scopes.RunInScopeAsync(tenant.TenantId, (scope, ct) =>
            scope.ServiceProvider.GetRequiredService<ProviderOrdersContext>().Orders
                .IgnoreQueryFilters()
                .OrderBy(order => order.Id)
                .Select(order => order.TenantId)
                .ToListAsync(ct));
}
