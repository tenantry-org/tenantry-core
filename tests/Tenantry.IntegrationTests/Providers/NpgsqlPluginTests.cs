using System.ComponentModel.DataAnnotations;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Tenantry.IntegrationTests.Providers;

/// <summary>
/// Npgsql reads and writes mapped enums, NodaTime types and dynamic JSON through a data source it builds from the context's
/// options, so <c>AddDbContextPerTenantDatabase</c> must give it one for each tenant's database.
/// </summary>
public sealed class NpgsqlPluginTests(PostgreSqlFixture fixture)
{
    private readonly string _runId = Guid.NewGuid().ToString("N")[..8];
    private readonly TenantDescriptor<string> _acme = new() { TenantId = "acme", Name = "Acme" };
    private readonly TenantDescriptor<string> _globex = new() { TenantId = "globex", Name = "Globex" };

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AMappedEnum_IsWrittenAndRead_InEachTenantsDatabase(bool pooled, bool asyncOnly)
    {
        var ct = TestContext.Current.CancellationToken;
        ServiceCollection collection = new();
        collection.AddTenantry<string>(tenant =>
        {
            tenant.UseInMemoryStore([_acme, _globex]);
            tenant.UseConnectionStrings(options =>
            {
                string ConnectionString(ITenantDescriptor<string> t) =>
                    fixture.WithDatabase($"tk_enum_{t.TenantId}_{_runId}_{pooled}_{asyncOnly}".ToLowerInvariant());

                // Then the injected context has no connection string until it opens a connection.
                if (asyncOnly)
                {
                    options.GetConnectionStringAsync = (t, _) => ValueTask.FromResult(ConnectionString(t));
                }
                else
                {
                    options.GetConnectionString = ConnectionString;
                }
            });
            tenant.AddDbContextPerTenantDatabase<MoodContext>(
                (_, options) => options.UseNpgsql(npgsql => npgsql.MapEnum<Mood>("mood")),
                contexts => contexts.Pooled = pooled);
        });
        await using var services = collection.BuildServiceProvider();
        var scopes = services.GetRequiredService<ITenantScopeFactory<string>>();

        HashSet<object> internalServices = [];

        try
        {
            foreach (var (tenant, mood) in new[] { (_acme, Mood.Happy), (_globex, Mood.Sad), (_acme, Mood.Happy) })
            {
                await using var scope = scopes.CreateScope(tenant);
                var db = scope.ServiceProvider.GetRequiredService<MoodContext>();
                internalServices.Add(db.GetService<IModelSource>());
                await CreateDatabaseAsync(scope.ServiceProvider, asyncOnly);
                db.Entries.Add(new MoodEntry { Mood = mood });
                await db.SaveChangesAsync(ct);

                (await db.Entries.AsNoTracking().Select(e => e.Mood).Distinct().ToListAsync(ct)).Should().Equal(mood);
            }

            internalServices.Should().ContainSingle("the tenants' databases share EF Core's internal services");
        }
        finally
        {
            foreach (var tenant in new[] { _acme, _globex })
            {
                await using var scope = scopes.CreateScope(tenant);
                await using var db = await ContextAsync(scope.ServiceProvider);
                await db.Database.EnsureDeletedAsync(ct);
            }
        }

        // A data source's connections do not say their password, which creating a database needs, so a context that reads its
        // connection string when it connects cannot create one. One whose string was read first can.
        static async Task CreateDatabaseAsync(IServiceProvider services, bool readFirst)
        {
            await using var db = readFirst ? await ContextAsync(services) : null;
            await (db ?? services.GetRequiredService<MoodContext>()).Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        }

        static Task<MoodContext> ContextAsync(IServiceProvider services) =>
            services.GetRequiredService<IDbContextFactory<MoodContext>>().CreateDbContextAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInjectedContext_CreatesAndUsesItsDatabase_WhenConnectionStringsAreReadAsynchronously(bool pooled)
    {
        var ct = TestContext.Current.CancellationToken;
        ServiceCollection collection = new();
        collection.AddTenantry<string>(tenant =>
        {
            tenant.UseInMemoryStore([_acme, _globex]);
            tenant.UseConnectionStrings(options => options.GetConnectionStringAsync = (t, _) =>
                ValueTask.FromResult(fixture.WithDatabase($"tk_async_{t.TenantId}_{_runId}_{pooled}".ToLowerInvariant())));
            tenant.AddDbContextPerTenantDatabase<PlainContext>(
                (_, options) => options.UseNpgsql(), contexts => contexts.Pooled = pooled);
        });
        await using var services = collection.BuildServiceProvider();
        var scopes = services.GetRequiredService<ITenantScopeFactory<string>>();

        foreach (var (tenant, mood) in new[] { (_acme, Mood.Happy), (_globex, Mood.Sad), (_acme, Mood.Happy) })
        {
            await using var scope = scopes.CreateScope(tenant);
            var db = scope.ServiceProvider.GetRequiredService<PlainContext>();
            await db.Database.EnsureCreatedAsync(ct);
            db.Entries.Add(new MoodEntry { Mood = mood });
            await db.SaveChangesAsync(ct);
            (await db.Entries.AsNoTracking().Select(e => e.Mood).Distinct().ToListAsync(ct)).Should().Equal(mood);
        }

        foreach (var tenant in new[] { _acme, _globex })
        {
            await using var scope = scopes.CreateScope(tenant);
            await scope.ServiceProvider.GetRequiredService<PlainContext>().Database.EnsureDeletedAsync(ct);
        }
    }

    public enum Mood
    {
        Happy,
        Sad,
    }

    public sealed class MoodEntry : ITenantEntity<string>
    {
        public int Id { get; set; }

        [MaxLength(64)]
        public string TenantId { get; set; } = string.Empty;

        public Mood Mood { get; set; }
    }

    private sealed class PlainContext(DbContextOptions<PlainContext> options) : DbContext(options)
    {
        public DbSet<MoodEntry> Entries => Set<MoodEntry>();
    }

    private sealed class MoodContext(DbContextOptions<MoodContext> options) : DbContext(options)
    {
        public DbSet<MoodEntry> Entries => Set<MoodEntry>();
    }
}
