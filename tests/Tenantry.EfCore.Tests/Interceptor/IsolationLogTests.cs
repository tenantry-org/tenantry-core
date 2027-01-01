using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tenantry.EfCore.Tests.Interceptor;

/// <summary>
/// The isolation's log messages have stable event ids under the category <c>Tenantry.EfCore</c>, so applications can
/// alert on them: an isolation violation above all.
/// </summary>
public sealed class IsolationLogTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = DbContextFactory.CreateSharedConnection();
    // The test tenant is per async flow, so each test sets it in its own.
    private readonly TestTenantContext _tenant = TestTenantContext.Empty();
    private readonly Recorder _logs = new();

    [Fact]
    public async Task AnIsolationViolation_IsLoggedAsEvent2001()
    {
        _tenant.As("acme");
        await using var db = await CreateAsync();
        db.Orders.Add(new Order { Description = "Acme order" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var id = (await db.Orders.SingleAsync(TestContext.Current.CancellationToken)).Id;
        db.ChangeTracker.Clear();

        _tenant.As("globex");
        Order forged = new() { Id = id, TenantId = "acme", Description = "Forged" };
        db.Orders.Attach(forged);
        db.Entry(forged).State = EntityState.Modified;

        await db.Invoking(d => d.SaveChangesAsync()).Should().ThrowAsync<TenantIsolationViolationException>();

        var entry = _logs.Entries.Should().ContainSingle(e => e.EventId.Id == 2001).Subject;
        entry.LoggerName.Should().Be("Tenantry.EfCore");
        entry.Level.Should().Be(LogLevel.Error);
        entry.EventId.Name.Should().Be("TenantIsolationViolation");
        entry.Message.Should().Contain("'acme'").And.Contain("'globex'");
    }

    [Fact]
    public async Task AWriteWithoutATenant_UnderWarn_IsLoggedAsEvent2002()
    {
        _tenant.As("acme");
        await using var db = await CreateAsync(new EfCoreIsolationOptions { OnMissingTenant = MissingTenantBehavior.Warn });
        Order order = new() { Description = "Acme order" };
        db.Orders.Add(order);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        _tenant.AsNone();
        order.Description = "Changed";
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        _logs.Entries.Should().ContainSingle(e => e.EventId.Id == 2002)
            .Which.Should().BeEquivalentTo(new { LoggerName = "Tenantry.EfCore", Level = LogLevel.Warning });
    }

    [Fact]
    public async Task AWriteThatMatchesNoRow_IsLoggedAsEvent2003()
    {
        _tenant.As("acme");
        await using var db = await CreateAsync();
        Order missing = new() { Id = 404, TenantId = "acme", Description = "Not there" };
        db.Orders.Attach(missing);
        db.Entry(missing).State = EntityState.Modified;

        await db.Invoking(d => d.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();

        _logs.Entries.Should().ContainSingle(e => e.EventId.Id == 2003)
            .Which.Should().BeEquivalentTo(new { LoggerName = "Tenantry.EfCore", Level = LogLevel.Warning });
    }

    [Fact]
    public async Task UnmarkedEntityTypes_UnderWarn_AreLoggedAsEvent2006_OncePerModel()
    {
        _tenant.As("acme");
        var services = DbContextFactory.Services(
            _tenant,
            new EfCoreIsolationOptions { OnUnmarkedEntityType = UnmarkedEntityTypeBehavior.Warn },
            collection => collection.AddLogging(logging => logging.AddProvider(_logs)));

        var options = TestDbOptions.For<UnmarkedContext>()
            .UseSqlite(_connection)
            .UseApplicationServiceProvider(services)
            .UseTenantry()
            .Options;
        HashSet<object> models = [];

        for (var i = 0; i < 2; i++)
        {
            await using UnmarkedContext db = new(options);
            await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            (await db.Invoices.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
            models.Add(db.Model);
        }

        // Once for each model EF Core built: it can drop a model from its cache under the other tests' load and build
        // it again, as it can in an application.
        var entries = _logs.Entries.Where(e => e.EventId.Id == 2006).ToList();
        entries.Should().HaveCount(models.Count);
        var entry = entries[0];
        entry.Should().BeEquivalentTo(new { LoggerName = "Tenantry.EfCore", Level = LogLevel.Warning });
        entry.EventId.Name.Should().Be("UnmarkedEntityTypes");
        entry.Message.Should().Contain("Invoice").And.Contain("UnmarkedContext");
    }

    [Fact]
    public async Task StringTenantIdsOnSqlite_AreNotLoggedAsEvent2007()
    {
        // SQLite's default collation, BINARY, compares ids exactly. The context type is this test's own, so its model is
        // built here.
        _tenant.As("acme");
        await using SqliteOrdersContext db = new(TestDbOptions.For<SqliteOrdersContext>()
            .UseSqlite(_connection)
            .UseApplicationServiceProvider(DbContextFactory.Services(
                _tenant, configure: collection => collection.AddLogging(logging => logging.AddProvider(_logs))))
            .UseTenantry()
            .Options);

        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        (await db.Orders.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
        _logs.Entries.Should().NotContain(e => e.EventId.Id == 2007);
    }

    [Fact]
    public async Task AChildWithoutITenantEntity_IsLoggedAsEvent2009_WhenUnmarkedTypesAreAllowed()
    {
        await UseModelAsync<ShopContext>(Allow);

        var entry = _logs.Entries.Where(e => e.EventId.Id == 2009).Should().ContainSingle().Subject;
        entry.Should().BeEquivalentTo(new { LoggerName = "Tenantry.EfCore", Level = LogLevel.Warning });
        entry.EventId.Name.Should().Be("DependentsNotIsolated");
        entry.Message.Should().Contain("ShopContext").And.Contain("ProductNote")
            .And.NotContain("Category,").And.NotContain("Rating", "it is marked as shared").And.NotContain("Audit", "its key is optional");
    }

    [Fact]
    public async Task UnmarkedEntityTypes_AreLoggedByDefault()
    {
        await UseModelAsync<ShopContext>();

        _logs.Entries.Should().ContainSingle(e => e.EventId.Id == 2006)
            .Which.Message.Should().Contain("ProductNote").And.Contain("Category").And.NotContain("Rating", "it is marked as shared");
        _logs.Entries.Should().NotContain(e => e.EventId.Id == 2009, "2006 names the same types");
    }

    [Fact]
    public async Task AReadWithoutATenant_IsLoggedAsEvent2012_OncePerContextType()
    {
        _tenant.AsNone();
        await using var db = await CreateAsync();
        await using TestDbContext other = new((DbContextOptions<TestDbContext>)db.GetService<IDbContextOptions>());
        (await db.Orders.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
        (await other.Orders.ToListAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();

        _logs.Entries.Should().ContainSingle(e => e.EventId.Id == 2012)
            .Which.Should().BeEquivalentTo(new { LoggerName = "Tenantry.EfCore", Level = LogLevel.Warning })
            .And.Subject.As<Recorder.Entry>().Message.Should().Contain("TestDbContext").And.Contain("ITenantScopeFactory");
    }

    [Fact]
    public async Task ReadsOfEveryTenantsRows_OrAsATenant_AreNotLoggedAsEvent2012()
    {
        _tenant.AsNone();
        await using var db = await CreateAsync();
        (await db.Orders.IgnoreQueryFilters().CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
        _tenant.As("acme");
        (await db.Orders.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);

        _logs.Entries.Should().NotContain(e => e.EventId.Id == 2012);
    }

    [Fact]
    public async Task AReadWithoutATenantTheApplicationMeans_IsNotLogged()
    {
        _tenant.AsNone();
        await using var db = await CreateAsync(configure: services => services.AddTenantry<string>(tenant =>
            tenant.IgnoreWarnings(TenantryWarnings.ReadWithoutTenant)));
        (await db.Orders.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);

        _logs.Entries.Should().NotContain(e => e.EventId.Id == 2012);
    }

    [Fact]
    public async Task ACascadeFromASharedRow_IsLoggedAsEvent2010_NamingEachRelationship()
    {
        await UseModelAsync<ShopContext>();

        var entry = _logs.Entries.Where(e => e.EventId.Id == 2010).Should().ContainSingle().Subject;
        entry.Should().BeEquivalentTo(new { LoggerName = "Tenantry.EfCore", Level = LogLevel.Warning });
        entry.EventId.Name.Should().Be("SharedRowCascade");
        entry.Message.Should().Contain("Product (with Category)").And.Contain("ProductLabel").And.Contain("(with Label)")
            .And.NotContain("Supplier", "it is configured with Restrict").And.NotContain("Company", "its key is TenantId");
    }

    [Fact]
    public async Task ACascadeTheApplicationMeans_IsNotLogged()
    {
        await UseModelAsync<QuietShopContext>(services => services.AddTenantry<string>(tenant =>
            tenant.IgnoreWarnings(TenantryWarnings.SharedRowCascade)));

        _logs.Entries.Should().NotContain(e => e.EventId.Id == 2010);
        _logs.Entries.Should().Contain(e => e.EventId.Id == 2006);
    }

    [Theory]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public async Task AChangeToAnEntityTheApplicationBuilt_SaysToLoadIt_AndIsLoggedAsEvent2011(EntityState state)
    {
        _tenant.As("acme");
        await using var db = await CreateAsync();
        db.Entry(new Order { Id = 7, Description = "From a request" }).State = state;

        var refused = (await db.Invoking(d => d.SaveChangesAsync()).Should().ThrowAsync<TenantIsolationViolationException>()).Which;

        refused.Kind.Should().Be(TenantIsolationViolationKind.EntityWrite);
        refused.OffendingTenantId.Should().BeNull();
        refused.ExpectedTenantId.Should().Be("acme");
        refused.Message.Should().Contain("has no TenantId").And.Contain("Load it with a query").And.NotContain("belongs to");
        _logs.Entries.Should().ContainSingle(e => e.EventId.Id == 2011).Which.EventId.Name.Should().Be("ChangeWithoutTenantId");
        _logs.Entries.Should().NotContain(e => e.EventId.Id == 2001, "an alert on violations must not fire for it");
    }

    private static void Allow(IServiceCollection services) => services.AddTenantry<string>(tenant =>
        tenant.ConfigureEfCoreIsolation(options => options.OnUnmarkedEntityType = UnmarkedEntityTypeBehavior.Allow));

    // Two contexts of one model, so a warning logged for each would show. Each test has a context type of its own, as
    // EF Core keeps a model for the context type.
    private async Task UseModelAsync<TContext>(Action<IServiceCollection>? configure = null)
        where TContext : DbContext
    {
        _tenant.As("acme");
        var services = DbContextFactory.Services(_tenant, configure: collection =>
        {
            configure?.Invoke(collection);
            collection.AddLogging(logging => logging.AddProvider(_logs));
        });
        // Not cached across tests, so each builds the model and logs for it.
        var options = TestDbOptions.For<TContext>()
            .UseSqlite(_connection)
            .UseApplicationServiceProvider(services)
            .EnableServiceProviderCaching(false)
            .UseMemoryCache(new MemoryCache(new MemoryCacheOptions()))
            .UseTenantry()
            .Options;

        for (var i = 0; i < 2; i++)
        {
            await using var db = (TContext)Activator.CreateInstance(typeof(TContext), options)!;
            await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            (await db.Set<Product>().CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
        }
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private async Task<TestDbContext> CreateAsync(EfCoreIsolationOptions? isolation = null, Action<IServiceCollection>? configure = null)
    {
        var services = DbContextFactory.Services(
            _tenant,
            isolation,
            collection =>
            {
                configure?.Invoke(collection);
                collection.AddLogging(logging => logging.AddProvider(_logs));
            });
        TestDbContext db = new(TestDbOptions.For<TestDbContext>()
            .UseSqlite(_connection)
            .UseApplicationServiceProvider(services)
            .UseTenantry()
            .Options);
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    public sealed class Invoice
    {
        public int Id { get; set; }
    }

    private sealed class UnmarkedContext(DbContextOptions<UnmarkedContext> options) : DbContext(options)
    {
        // EF Core reads the DbSet property to find the entity type.
        // ReSharper disable once UnusedMember.Local
        public DbSet<Order> Orders => Set<Order>();

        public DbSet<Invoice> Invoices => Set<Invoice>();
    }

    private sealed class SqliteOrdersContext(DbContextOptions<SqliteOrdersContext> options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();
    }

    public class Product : ITenantEntity<string>
    {
        public int Id { get; set; }

        [MaxLength(64)]
        public string TenantId { get; set; } = string.Empty;

        public required Category Category { get; set; }

        public required Supplier Supplier { get; set; }

        public List<Label> Labels { get; } = [];
    }

    public sealed class Category
    {
        public int Id { get; set; }
    }

    public sealed class Supplier
    {
        public int Id { get; set; }
    }

    public sealed class Label
    {
        public int Id { get; set; }
    }

    public sealed class Company
    {
        [MaxLength(64)]
        public string Id { get; set; } = string.Empty;
    }

    public sealed class ProductNote
    {
        public int Id { get; set; }

        public int ProductId { get; set; }
    }

    public sealed class Rating
    {
        public int Id { get; set; }

        public int ProductId { get; set; }
    }

    public sealed class Audit
    {
        public int Id { get; set; }

        public int? ProductId { get; set; }
    }

    private class ShopContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Product>(product =>
            {
                product.HasOne(p => p.Category).WithMany();
                product.HasOne(p => p.Supplier).WithMany().OnDelete(DeleteBehavior.Restrict);
                product.HasMany(p => p.Labels).WithMany().UsingEntity("ProductLabel");
                product.HasOne<Company>().WithMany().HasForeignKey(p => p.TenantId);
            });
            modelBuilder.Entity<ProductNote>().HasOne<Product>().WithMany().HasForeignKey(note => note.ProductId);
            modelBuilder.Entity<Rating>().IsSharedAcrossTenants().HasOne<Product>().WithMany().HasForeignKey(rating => rating.ProductId);
            modelBuilder.Entity<Audit>().HasOne<Product>().WithMany().HasForeignKey(audit => audit.ProductId);
        }
    }

    private sealed class QuietShopContext(DbContextOptions options) : ShopContext(options);

    private sealed class Recorder : ILoggerProvider
    {
        public ConcurrentQueue<Entry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        public sealed record Entry(string LoggerName, EventId EventId, LogLevel Level, string Message);

        private sealed class Logger(Recorder recorder, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                recorder.Entries.Enqueue(new Entry(category, eventId, logLevel, formatter(state, exception)));
        }
    }
}
