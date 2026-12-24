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
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMappedEnum_IsWrittenAndRead_InEachTenantsDatabase(bool pooled)
    {
        var ct = TestContext.Current.CancellationToken;
        ServiceCollection collection = new();
        collection.AddTenantry<string>(tenant =>
        {
            tenant.UseInMemoryStore([_acme, _globex]);
            tenant.UseConnectionStrings(options =>
                options.GetConnectionString = t => fixture.WithDatabase($"tk_enum_{t.TenantId}_{_runId}_{pooled}".ToLowerInvariant()));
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
                await db.Database.EnsureCreatedAsync(ct);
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
                await scope.ServiceProvider.GetRequiredService<MoodContext>().Database.EnsureDeletedAsync(ct);
            }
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

    private sealed class MoodContext(DbContextOptions<MoodContext> options) : DbContext(options)
    {
        public DbSet<MoodEntry> Entries => Set<MoodEntry>();
    }
}
