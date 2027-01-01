using System.ComponentModel.DataAnnotations;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Tenantry.EfCore.Internal;

namespace Tenantry.EfCore.Tests.Pooling;

public sealed class PooledNote : ITenantEntity<string>
{
    public int Id { get; set; }

    [MaxLength(64)]
    public string TenantId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string Text { get; set; } = string.Empty;
}

/// <summary>A pool-compatible context: its only constructor takes the options.</summary>
public sealed class PooledNotesContext(DbContextOptions<PooledNotesContext> options) : DbContext(options)
{
    public DbSet<PooledNote> Notes => Set<PooledNote>();
}

/// <summary>
///     <c>AddDbContextPerTenantDatabase</c> with a pool: a context reused across two tenant databases must only ever
///     read and write the database of the tenant that is current. EF Core keeps a pooled context's connection string
///     between leases, so these tests fail if any lease reuses the previous tenant's connection.
/// </summary>
public sealed class PooledDatabasePerTenantTests() : DatabasePerTenantTests(pooled: true);

/// <summary>
///     <c>AddDbContextPerTenantDatabase</c> without a pool: every context is new, and must still use only the
///     database of the tenant it was created for.
/// </summary>
public sealed class NonPooledDatabasePerTenantTests() : DatabasePerTenantTests(pooled: false)
{
    [Fact]
    public async Task Context_TakesOtherServicesInItsConstructor_FromItsScope()
    {
        await using var services = Build(configure: collection => collection.AddScoped<NotesSession>(), context: false);
        var scopes = services.GetRequiredService<ITenantScopeFactory<string>>();

        await using var scope = scopes.CreateScope(Acme);
        var db = scope.ServiceProvider.GetRequiredService<SessionNotesContext>();

        db.Session.Should().BeSameAs(scope.ServiceProvider.GetRequiredService<NotesSession>());
        (await db.Notes.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).Should().Be(0);
    }

    public sealed class NotesSession;

    public sealed class SessionNotesContext(DbContextOptions<SessionNotesContext> options, NotesSession session) : DbContext(options)
    {
        public NotesSession Session { get; } = session;

        public DbSet<PooledNote> Notes => Set<PooledNote>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<PooledNote>().ToTable("Notes");
    }
}

/// <summary>
///     A context registered with <c>AddDbContextPerTenantDatabase</c> must only ever read and write the database of
///     the tenant that is current.
/// </summary>
public abstract class DatabasePerTenantTests(bool pooled) : IAsyncLifetime
{
    protected static readonly TenantDescriptor<string> Acme = new() { TenantId = "acme", Name = "Acme" };
    private static readonly TenantDescriptor<string> Globex = new() { TenantId = "globex", Name = "Globex" };

    private readonly Dictionary<string, SqliteConnection> _databases = new()
    {
        ["acme"] = new SqliteConnection($"DataSource=pool-acme-{Guid.NewGuid():N};Mode=Memory;Cache=Shared"),
        ["globex"] = new SqliteConnection($"DataSource=pool-globex-{Guid.NewGuid():N};Mode=Memory;Cache=Shared")
    };

    public async ValueTask InitializeAsync()
    {
        foreach (var database in _databases.Values)
        {
            database.Open(); // keeps each shared in-memory database alive
        }

        await using var services = Build();

        foreach (var tenant in new[] { Acme, Globex })
        {
            await using var scope = services.GetRequiredService<ITenantScopeFactory<string>>().CreateScope(tenant);
            await scope.ServiceProvider.GetRequiredService<PooledNotesContext>().Database.EnsureCreatedAsync();
        }
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        foreach (var database in _databases.Values)
        {
            database.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ScopedContext_ReusedAcrossTenants_ReadsAndWritesOnlyTheCurrentTenantsDatabase()
    {
        await using var services = Build();
        var scopes = services.GetRequiredService<ITenantScopeFactory<string>>();
        HashSet<Guid> instances = [];
        List<string> seen = [];

        foreach (var tenant in new[] { Acme, Globex, Acme })
        {
            await using var scope = scopes.CreateScope(tenant);
            var db = scope.ServiceProvider.GetRequiredService<PooledNotesContext>();
            instances.Add(db.ContextId.InstanceId);

            db.Notes.Add(new PooledNote { Text = $"{tenant.TenantId} note" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            seen.Add($"{tenant.TenantId}:{await db.Notes.CountAsync(cancellationToken: TestContext.Current.CancellationToken)}");
        }

        instances.Should().HaveCount(pooled ? 2 : 3, pooled ? "each tenant database has a pool of its own" : "every scope has its own");
        seen.Should().Equal("acme:1", "globex:1", "acme:2");
        RowsIn("acme").Should().Equal("acme:acme note", "acme:acme note");
        RowsIn("globex").Should().Equal("globex:globex note");
    }

    [Fact]
    public async Task Factory_ConnectsEachContextToTheCurrentTenantsDatabase()
    {
        await using var services = Build();
        var factory = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>();
        var ambient = services.GetRequiredService<ITenantContextSetter<string>>();

        using (ambient.MakeCurrent(Globex))
        {
            await using var db = factory.CreateDbContext();
            db.Notes.Add(new PooledNote { Text = "sync lease" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using (ambient.MakeCurrent(Acme))
        {
            await using var db = await factory.CreateDbContextAsync(TestContext.Current.CancellationToken);
            db.Notes.Add(new PooledNote { Text = "async lease" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        RowsIn("globex").Should().Equal("globex:sync lease");
        RowsIn("acme").Should().Equal("acme:async lease");
    }

    [Fact]
    public async Task ConcurrentLeases_EachWriteOnlyToTheirOwnTenantsDatabase()
    {
        await using var services = Build(poolSize: 2);
        var scopes = services.GetRequiredService<ITenantScopeFactory<string>>();

        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => scopes.RunInScopeAsync(
            i % 2 == 0 ? "acme" : "globex",
            async (scope, ct) =>
            {
                var db = scope.ServiceProvider.GetRequiredService<PooledNotesContext>();
                db.Notes.Add(new PooledNote { Text = $"write {i}" });
                await Task.Yield();
                await db.SaveChangesAsync(ct);
            })));

        RowsIn("acme").Should().HaveCount(8).And.OnlyContain(row => row.StartsWith("acme:"));
        RowsIn("globex").Should().HaveCount(8).And.OnlyContain(row => row.StartsWith("globex:"));
    }

    [Fact]
    public async Task CreatingAContext_WithoutACurrentTenant_Throws()
    {
        await using var services = Build();
        await using var scope = services.CreateAsyncScope();

        // A store that takes the per-tenant context gets this error on the first request, so it says what to do.
        scope.ServiceProvider.Invoking(sp => sp.GetRequiredService<PooledNotesContext>())
            .Should().Throw<TenantNotResolvedException>().WithMessage("*If your tenant store takes this context, give it one of its own*");
    }

    [Fact]
    public async Task ContextUsedAfterTheTenantChanges_RefusesToOpenAConnection()
    {
        await using var services = Build();
        var ambient = services.GetRequiredService<ITenantContextSetter<string>>();
        PooledNotesContext db;

        using (ambient.MakeCurrent(Acme))
        {
            db = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();
        }

        await using (db)
        using (ambient.MakeCurrent(Globex))
        {
            db.Notes.Add(new PooledNote { Text = "globex row in acme's database" });
            var act = () => db.SaveChangesAsync();

            var thrown = (await act.Should().ThrowAsync<TenantIsolationViolationException>())
                .WithMessage("*tenant 'acme'*current tenant is 'globex'*").Which;
            thrown.Kind.Should().Be(TenantIsolationViolationKind.TenantDatabaseMismatch);
            thrown.TypeName.Should().Be(nameof(PooledNotesContext));
            thrown.OffendingTenantId.Should().Be("acme", "the database belongs to acme");
            thrown.ExpectedTenantId.Should().Be("globex");
        }

        RowsIn("acme").Should().BeEmpty();
        RowsIn("globex").Should().BeEmpty();
    }

    public static TheoryData<string, string> OpenConnectionCases()
    {
        TheoryData<string, string> cases = [];

        foreach (var openedBy in new[] { "OpenConnection", "BeginTransaction" })
            foreach (var command in new[] { "SaveChangesAsync", "SaveChanges", "CountAsync", "Count", "ExecuteSqlRaw", "ExecuteDelete" })
            {
                cases.Add(openedBy, command);
            }

        return cases;
    }

    // EF Core raises ConnectionOpening only when it opens a closed connection, so a connection opened while
    // Acme was current stays open, unchecked, when the same context is used as Globex. Every command must be
    // checked, or a Globex-stamped row lands in Acme's database.
    [Theory]
    [MemberData(nameof(OpenConnectionCases))]
    public async Task ContextWithAnOpenConnection_UsedAfterTheTenantChanges_RefusesToRunCommands(
        string openedBy,
        string command)
    {
        await using var services = Build();
        var ambient = services.GetRequiredService<ITenantContextSetter<string>>();
        var factory = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>();
        PooledNotesContext db;

        using (ambient.MakeCurrent(Acme))
        {
            await using (var seed = factory.CreateDbContext())
            {
                seed.Notes.Add(new PooledNote { Text = "acme's own note" });
                await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            }

            db = factory.CreateDbContext();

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
        using (ambient.MakeCurrent(Globex))
        {
            db.Notes.Add(new PooledNote { Text = "globex row in acme's database" });

            Func<Task> act = command switch
            {
                "SaveChangesAsync" => () => db.SaveChangesAsync(),
                "SaveChanges" => () => Task.FromResult(db.SaveChanges()),
                "CountAsync" => () => db.Notes.IgnoreQueryFilters().CountAsync(),
                "Count" => () => Task.FromResult(db.Notes.IgnoreQueryFilters().Count()),
                "ExecuteSqlRaw" => () => db.Database.ExecuteSqlRawAsync("DELETE FROM Notes"),
                "ExecuteDelete" => () => db.Notes.IgnoreQueryFilters().ExecuteDeleteAsync(),
                _ => throw new ArgumentOutOfRangeException(nameof(command))
            };

            (await act.Should().ThrowAsync<TenantIsolationViolationException>())
                .WithMessage("*tenant 'acme'*current tenant is 'globex'*");
        }

        RowsIn("acme").Should().Equal("acme:acme's own note");
        RowsIn("globex").Should().BeEmpty();
    }

    // The guard runs before Tenantry's own SaveChanges interceptor, so a rejected save does not stamp the wrong
    // tenant onto pending inserts; otherwise spoof detection would then reject the owning tenant's own save.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedSave_LeavesPendingInsertsUnstamped_SoTheOwningTenantCanStillSave(bool openConnection)
    {
        await using var services = Build();
        var ambient = services.GetRequiredService<ITenantContextSetter<string>>();

        using (ambient.MakeCurrent(Acme))
        {
            await using var db = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();

            if (openConnection)
            {
                await db.Database.OpenConnectionAsync(cancellationToken: TestContext.Current.CancellationToken);
            }

            var note = new PooledNote { Text = "added by acme" };
            db.Notes.Add(note);

            using (ambient.MakeCurrent(Globex))
            {
                await db.Awaiting(d => d.SaveChangesAsync()).Should().ThrowAsync<TenantIsolationViolationException>();
            }

            note.TenantId.Should().BeEmpty();
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        RowsIn("acme").Should().Equal("acme:added by acme");
        RowsIn("globex").Should().BeEmpty();
    }

    // Deterministic: a context used outside its tenant fails at SaveChanges whether or not it has changes.
    [Fact]
    public async Task SaveChanges_WithNothingToSave_OutsideTheContextsTenant_Throws()
    {
        await using var services = Build();
        var ambient = services.GetRequiredService<ITenantContextSetter<string>>();
        PooledNotesContext db;

        using (ambient.MakeCurrent(Acme))
        {
            db = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();
        }

        await using (db)
        {
            var act = () => db.SaveChangesAsync();

            var thrown = (await act.Should().ThrowAsync<TenantIsolationViolationException>()).WithMessage("*current tenant is '(none)'*").Which;
            thrown.Kind.Should().Be(TenantIsolationViolationKind.TenantDatabaseMismatch);
            thrown.OffendingTenantId.Should().Be("acme");
            thrown.ExpectedTenantId.Should().BeNull("no tenant is current");
        }
    }

    [Theory]
    [InlineData("OpenConnection")]
    [InlineData("BeginTransaction")]
    public async Task ContextWithAnOpenConnection_UsedByItsOwnTenant_RunsCommands(string openedBy)
    {
        await using var services = Build();
        var ambient = services.GetRequiredService<ITenantContextSetter<string>>();

        using (ambient.MakeCurrent(Acme))
        {
            await using var db = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();
            var transaction = openedBy == "BeginTransaction" ? await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken) : null;

            if (transaction is null)
            {
                await db.Database.OpenConnectionAsync(cancellationToken: TestContext.Current.CancellationToken);
            }

            db.Notes.Add(new PooledNote { Text = "inside an open connection" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            (await db.Notes.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).Should().Be(1);

            if (transaction is not null)
            {
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }
        }

        RowsIn("acme").Should().Equal("acme:inside an open connection");
    }

    // The lease and tenant still match, so without comparing the connection itself Acme would read and write
    // Globex's database.
    [Theory]
    [InlineData("SetConnectionString")]
    [InlineData("SetDbConnection")]
    public async Task ContextWhoseConnectionTheAppReplaced_RefusesToRunCommands(string replacedBy)
    {
        await using var services = Build();
        var ambient = services.GetRequiredService<ITenantContextSetter<string>>();

        using (ambient.MakeCurrent(Globex))
        {
            await using var seed = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();
            seed.Notes.Add(new PooledNote { Text = "globex's own note" });
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using (ambient.MakeCurrent(Acme))
        {
            await using var db = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();

            if (replacedBy == "SetConnectionString")
            {
                db.Database.SetConnectionString(_databases["globex"].ConnectionString);
            }
            else
            {
                db.Database.SetDbConnection(new SqliteConnection(_databases["globex"].ConnectionString), contextOwnsConnection: true);
            }

            db.Notes.Add(new PooledNote { Text = "acme row in globex's database" });

            (await db.Awaiting(d => d.Notes.IgnoreQueryFilters().CountAsync()).Should().ThrowAsync<TenantIsolationViolationException>())
                .WithMessage("*connection was changed*");
            (await db.Awaiting(d => d.SaveChangesAsync()).Should().ThrowAsync<TenantIsolationViolationException>())
                .WithMessage("*connection was changed*");
        }

        RowsIn("globex").Should().Equal("globex:globex's own note");
        RowsIn("acme").Should().BeEmpty();
    }

    [Theory]
    [InlineData("SetConnectionString")]
    [InlineData("SetDbConnection")]
    public async Task ContextsLeasedAfterOneWhoseConnectionTheAppReplaced_UseTheirOwnTenantsDatabase(string replacedBy)
    {
        // EF Core keeps the connection for the next lease of a pooled context. The lease that replaced it runs no command, so
        // nothing else refuses it.
        await using var services = Build();
        var contexts = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>();

        using (services.GetRequiredService<ITenantContextSetter<string>>().MakeCurrent(Acme))
        {
            await using (var db = contexts.CreateDbContext())
            {
                if (replacedBy == "SetConnectionString")
                {
                    db.Database.SetConnectionString(_databases["globex"].ConnectionString);
                }
                else
                {
                    db.Database.SetDbConnection(new SqliteConnection(_databases["globex"].ConnectionString), contextOwnsConnection: true);
                }
            }

            foreach (var asynchronously in new[] { true, false, true })
            {
                await using var db = asynchronously
                    ? await contexts.CreateDbContextAsync(TestContext.Current.CancellationToken)
                    : contexts.CreateDbContext();
                db.Notes.Add(new PooledNote { Text = "acme's" });
                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
        }

        RowsIn("globex").Should().BeEmpty();
        RowsIn("acme").Should().Equal("acme:acme's", "acme:acme's", "acme:acme's");
    }

    [Fact]
    public async Task ContextNotConnectedForItsCurrentLease_RefusesToOpenAConnection()
    {
        await using var services = Build();
        var ambient = services.GetRequiredService<ITenantContextSetter<string>>();

        using (ambient.MakeCurrent(Globex))
        {
            await using var db = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();

            // As if the context had been leased without the factory: its connection belongs to an earlier lease.
            TenantDatabaseLeases.Record(db, db.ContextId.Lease - 1, "globex");

            (await db.Awaiting(d => d.Notes.CountAsync()).Should().ThrowAsync<TenantIsolationViolationException>())
                .WithMessage("*current lease*");
        }
    }

    [Fact]
    public async Task OnlyAnAsyncDelegate_WorksThroughCreateDbContextAsync()
    {
        await using var services = Build(asyncOnly: true);
        var factory = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>();

        using (services.GetRequiredService<ITenantContextSetter<string>>().MakeCurrent(Acme))
        {
            await using var db = await factory.CreateDbContextAsync(TestContext.Current.CancellationToken);
            (await db.Notes.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).Should().Be(0);
        }
    }

    [Fact]
    public async Task OnlyAnAsyncDelegate_TheScopedContextReadsItsConnectionStringWhenItFirstConnects()
    {
        await using var services = Build(asyncOnly: true);
        var scopes = services.GetRequiredService<ITenantScopeFactory<string>>();

        // Each tenant's database gets a note of its own, through injected contexts, a pooled one reused.
        foreach (var tenant in new[] { Acme, Globex, Acme })
        {
            await using var scope = scopes.CreateScope(tenant);
            var db = scope.ServiceProvider.GetRequiredService<PooledNotesContext>();
            db.Notes.Add(new PooledNote { Text = tenant.TenantId });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        foreach (var (tenant, count) in new[] { (Acme, 2), (Globex, 1) })
        {
            await using var scope = scopes.CreateScope(tenant);
            var db = scope.ServiceProvider.GetRequiredService<PooledNotesContext>();
            var texts = await db.Notes.Select(n => n.Text).ToListAsync(TestContext.Current.CancellationToken);
            texts.Should().HaveCount(count).And.OnlyContain(text => text == tenant.TenantId);
        }
    }

    [Fact]
    public async Task OnlyAnAsyncDelegate_ASynchronousQuery_ThrowsWithGuidance()
    {
        await using var services = Build(asyncOnly: true);
        await using var scope = services.GetRequiredService<ITenantScopeFactory<string>>().CreateScope(Acme);
        var db = scope.ServiceProvider.GetRequiredService<PooledNotesContext>();

        var count = () => db.Notes.Count();

        count.Should().Throw<InvalidOperationException>().WithMessage("*asynchronous EF Core methods*");
    }

    [Fact]
    public void WithoutConnectionStrings_FailsAtRegistration_WithGuidance()
    {
        ServiceCollection services = [];

        services.Invoking(collection => collection.AddTenantry<string>(tenant => tenant
                .AddDbContextPerTenantDatabase<PooledNotesContext>((_, options) => options.UseSqlite(), contexts => contexts.Pooled = pooled)))
            .Should().Throw<InvalidOperationException>().WithMessage("*PooledNotesContext*call UseConnectionStrings before it*");
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped, true)]
    [InlineData(ServiceLifetime.Transient, true)]
    [InlineData(ServiceLifetime.Scoped, false)]
    [InlineData(ServiceLifetime.Transient, false)]
    public void AConnectionStringProviderThatIsNotASingleton_FailsOnTheFirstContext_WithoutAHost(
        ServiceLifetime lifetime,
        bool beforeAddTenantry)
    {
        ServiceCollection services = [];
        var provider = ServiceDescriptor.Describe(
            typeof(ITenantConnectionStringProvider<string>),
            _ => Substitute.For<ITenantConnectionStringProvider<string>>(),
            lifetime);

        if (beforeAddTenantry)
        {
            services.Add(provider);
        }

        services.AddTenantry<string>(tenant => tenant
            .DecorateConnectionStrings((_, inner) => inner)
            .AddDbContextPerTenantDatabase<PooledNotesContext>((_, options) => options.UseSqlite(), contexts => contexts.Pooled = pooled));

        if (!beforeAddTenantry)
        {
            services.Add(provider);
        }

        using var built = services.BuildServiceProvider();

        built.Invoking(sp => sp.GetRequiredService<IDbContextFactory<PooledNotesContext>>())
            .Should().Throw<InvalidOperationException>()
            .WithMessage($"*PooledNotesContext*ITenantConnectionStringProvider<String> is registered as {lifetime.ToString().ToLowerInvariant()}*singleton*");
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public async Task AConnectionStringProviderThatIsNotASingleton_StopsTheHost_WithGuidance(ServiceLifetime lifetime)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddTenantry<string>(tenant => tenant
            .DecorateConnectionStrings((_, inner) => inner)
            .AddDbContextPerTenantDatabase<PooledNotesContext>((_, options) => options.UseSqlite(), contexts => contexts.Pooled = pooled));
        builder.Services.Add(ServiceDescriptor.Describe(
            typeof(ITenantConnectionStringProvider<string>),
            _ => Substitute.For<ITenantConnectionStringProvider<string>>(),
            lifetime));
        using var host = builder.Build();

        await host.Awaiting(h => h.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*PooledNotesContext*ITenantConnectionStringProvider<String> is registered as {lifetime.ToString().ToLowerInvariant()}*singleton*");
    }

    [Fact]
    public async Task TheHostStarts_WithASingletonConnectionStringProvider()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(Substitute.For<ITenantConnectionStringProvider<string>>());
        builder.Services.AddTenantry<string>(tenant => tenant
            .AddDbContextPerTenantDatabase<PooledNotesContext>((_, options) => options.UseSqlite(), contexts => contexts.Pooled = pooled));
        using var host = builder.Build();

        await host.Awaiting(h => h.StartAsync(TestContext.Current.CancellationToken)).Should().NotThrowAsync();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void AConnectionStringProviderOfTheApplicationsOwn_ThatIsASingleton_IsAccepted()
    {
        ServiceCollection services = [];
        services.AddSingleton(Substitute.For<ITenantConnectionStringProvider<string>>());
        services.AddTenantry<string>(tenant => tenant
            .AddDbContextPerTenantDatabase<PooledNotesContext>((_, options) => options.UseSqlite(), contexts => contexts.Pooled = pooled));
        using var built = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        built.Invoking(sp => sp.GetRequiredService<IDbContextFactory<PooledNotesContext>>()).Should().NotThrow();
    }

    [Fact]
    public void AScopedProviderReplacedByUseConnectionStrings_IsAccepted()
    {
        ServiceCollection services = [];
        services.AddScoped(_ => Substitute.For<ITenantConnectionStringProvider<string>>());
        services.AddTenantry<string>(tenant => tenant
            .UseConnectionStrings(_ => Substitute.For<ITenantConnectionStringProvider<string>>())
            .AddDbContextPerTenantDatabase<PooledNotesContext>((_, options) => options.UseSqlite(), contexts => contexts.Pooled = pooled));
        using var built = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        built.Invoking(sp => sp.GetRequiredService<IDbContextFactory<PooledNotesContext>>()).Should().NotThrow();
    }

    [Fact]
    public void SameContextTwice_FailsAtRegistration()
    {
        ServiceCollection services = [];

        services.Invoking(collection => collection.AddTenantry<string>(tenant => tenant
                .UseConnectionStrings(options => options.GetConnectionString = t => t.TenantId)
                .AddDbContextPerTenantDatabase<PooledNotesContext>((_, options) => options.UseSqlite(), contexts => contexts.Pooled = pooled)
                .AddDbContextPerTenantDatabase<PooledNotesContext>((_, options) => options.UseSqlite(), contexts => contexts.Pooled = pooled)))
            .Should().Throw<InvalidOperationException>().WithMessage("*already called*");
    }

    [Fact]
    public async Task ContextWhoseOptionsAlsoUseTenantry_IsWiredOnce()
    {
        await using var services = Build(useTenantryToo: true);
        var ambient = services.GetRequiredService<ITenantContextSetter<string>>();

        using (ambient.MakeCurrent(Acme))
        {
            await using var db = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();
            db.Notes.Add(new PooledNote { Text = "once" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.Interceptors!
                .Should().HaveCount(3, "the database guard, and Tenantry's save and query interceptors");
        }

        RowsIn("acme").Should().Equal("acme:once");
    }

    [Fact]
    public async Task PoolSize_ReachesThePool()
    {
        await using var services = Build(poolSize: 7);

        using (services.GetRequiredService<ITenantContextSetter<string>>().MakeCurrent(Acme))
        {
            await using var db = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();

            db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.MaxPoolSize.Should().Be(pooled ? 7 : null);
        }
    }

    [Fact]
    public async Task TheDatabasesUsedLongestAgo_AreLetGo_BeyondTheMostKept()
    {
        await using var services = Build(maxDatabases: 1);
        var scopes = services.GetRequiredService<ITenantScopeFactory<string>>();
        List<Guid> instances = [];

        foreach (var tenant in new[] { Acme, Acme, Globex, Acme })
        {
            await using var scope = scopes.CreateScope(tenant);
            var db = scope.ServiceProvider.GetRequiredService<PooledNotesContext>();
            db.Notes.Add(new PooledNote { Text = "note" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            instances.Add(db.ContextId.InstanceId);
        }

        (instances[0] == instances[1]).Should().Be(pooled);
        instances[3].Should().NotBe(instances[0], "acme's pool made room for globex's");
        RowsIn("acme").Should().HaveCount(3);
        RowsIn("globex").Should().HaveCount(1);
    }

    [Fact]
    public async Task ManyTenantDatabases_ShareEfCoresInternalServices()
    {
        await using var services = Build();
        var ambient = services.GetRequiredService<ITenantContextSetter<string>>();
        var factory = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>();
        HashSet<object> internalServices = [];

        for (var i = 0; i < 3; i++)
        {
            TenantDescriptor<string> tenant = new() { TenantId = $"t{i}", Name = $"t{i}" };
            _databases[tenant.TenantId] = new SqliteConnection($"DataSource=many{i}-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");

            using (ambient.MakeCurrent(tenant))
            {
                await using var db = factory.CreateDbContext();
                internalServices.Add(db.GetService<IModelSource>());
            }
        }

        internalServices.Should().ContainSingle("the connection string is no part of what EF Core's services depend on");
    }

    [Fact]
    public async Task OptionsFromConfigureDbContext_AreApplied()
    {
        StampObserver observer = new();
        await using var services = Build(configure: s =>
            s.ConfigureDbContext<PooledNotesContext>(options => options.AddInterceptors(observer)));

        using (services.GetRequiredService<ITenantContextSetter<string>>().MakeCurrent(Acme))
        {
            await using var db = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();
            db.Notes.Add(new PooledNote { Text = "observed" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        observer.TenantIds.Should().Equal("acme");
    }

    [Fact]
    public async Task AScopedConfigureDbContext_IsRefused_NamingIt()
    {
        await using var services = Build(configure: s =>
            s.ConfigureDbContext<PooledNotesContext>(_ => { }, ServiceLifetime.Scoped));

        services.Invoking(sp => sp.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext())
            .Should().Throw<InvalidOperationException>().WithMessage("*ConfigureDbContext<PooledNotesContext>*singleton*");
    }

    [Fact]
    public async Task ScopedContext_HasItsScopeAsItsApplicationServiceProvider_UnlessPooled()
    {
        await using var services = Build();
        await using var scope = services.GetRequiredService<ITenantScopeFactory<string>>().CreateScope(Acme);
        var db = scope.ServiceProvider.GetRequiredService<PooledNotesContext>();

        var applicationServices = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.ApplicationServiceProvider;

        // As with AddDbContext and AddDbContextPool: a pool's options, and so its contexts, are built once.
        (applicationServices == scope.ServiceProvider).Should().Be(!pooled);
    }

    [Fact]
    public async Task InterceptorsAddedInTheConfiguration_SeeNewEntitiesAlreadyStamped()
    {
        StampObserver observer = new();
        await using var services = Build(interceptor: observer);

        using (services.GetRequiredService<ITenantContextSetter<string>>().MakeCurrent(Acme))
        {
            await using var db = services.GetRequiredService<IDbContextFactory<PooledNotesContext>>().CreateDbContext();
            db.Notes.Add(new PooledNote { Text = "observed" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        observer.TenantIds.Should().Equal("acme");
    }

    [Fact]
    public async Task TheConfigureCallback_RunsOnce_WithNoConnectionString_ForEveryTenantDatabase()
    {
        List<string?> connectionStrings = [];
        await using var services = Build(onConfigure: options =>
            connectionStrings.Add(RelationalOptionsExtension.Extract(options.Options).ConnectionString));
        var scopes = services.GetRequiredService<ITenantScopeFactory<string>>();

        foreach (var tenant in new[] { Acme, Globex })
        {
            await using var scope = scopes.CreateScope(tenant);
            await scope.ServiceProvider.GetRequiredService<PooledNotesContext>().Notes.CountAsync(TestContext.Current.CancellationToken);
        }

        connectionStrings.Should().Equal([null]);
    }

    private sealed class StampObserver : SaveChangesInterceptor
    {
        public List<string> TenantIds { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            TenantIds.AddRange(eventData.Context!.ChangeTracker.Entries<PooledNote>().Select(entry => entry.Entity.TenantId));
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    protected ServiceProvider Build(
        int poolSize = 1024,
        bool asyncOnly = false,
        bool useTenantryToo = false,
        Action<IServiceCollection>? configure = null,
        bool context = true,
        IInterceptor? interceptor = null,
        int maxDatabases = 1000,
        Action<DbContextOptionsBuilder>? onConfigure = null)
    {
        ServiceCollection services = [];
        services.AddLogging();
        configure?.Invoke(services);
        services.AddTenantry<string>(tenant =>
        {
            tenant.UseInMemoryStore([Acme, Globex]);
            tenant.UseConnectionStrings(options =>
            {
                if (asyncOnly)
                {
                    options.GetConnectionStringAsync = (t, _) => ValueTask.FromResult(_databases[t.TenantId].ConnectionString);
                }
                else
                {
                    options.GetConnectionString = t => _databases[t.TenantId].ConnectionString;
                }
            });

            if (context)
            {
                tenant.AddDbContextPerTenantDatabase<PooledNotesContext>(
                    (_, options) =>
                    {
                        options.UseSqlite();
                        onConfigure?.Invoke(options);

                        if (interceptor is not null)
                        {
                            options.AddInterceptors(interceptor);
                        }

                        if (useTenantryToo)
                        {
                            options.UseTenantry();
                        }
                    },
                    contexts => (contexts.Pooled, contexts.PoolSize, contexts.MaxCachedDatabases) = (pooled, poolSize, maxDatabases));
            }
            else
            {
                tenant.AddDbContextPerTenantDatabase<NonPooledDatabasePerTenantTests.SessionNotesContext>(
                    (_, options) => options.UseSqlite());
            }
        });

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private List<string> RowsIn(string tenantId)
    {
        using var command = _databases[tenantId].CreateCommand();
        command.CommandText = "SELECT TenantId || ':' || Text FROM Notes ORDER BY Id";
        using var reader = command.ExecuteReader();
        List<string> rows = [];

        while (reader.Read())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
