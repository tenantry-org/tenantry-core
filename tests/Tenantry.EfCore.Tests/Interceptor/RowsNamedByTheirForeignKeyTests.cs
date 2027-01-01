using System.ComponentModel.DataAnnotations;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Tenantry.EfCore.Tests.Interceptor;

/// <summary>
/// Owned rows and many-to-many join rows have no <c>TenantId</c>: their foreign key says whose they are. A delete of the
/// row they name, and an <c>ExecuteUpdate</c> of that key, must not reach another tenant's.
/// </summary>
public sealed class RowsNamedByTheirForeignKeyTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = DbContextFactory.CreateSharedConnection();
    private readonly TestTenantContext _tenant = TestTenantContext.Empty();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    [Theory]
    [InlineData(CascadeTiming.Immediate, CascadeTiming.Immediate)]
    [InlineData(CascadeTiming.OnSaveChanges, CascadeTiming.Immediate)]
    [InlineData(CascadeTiming.OnSaveChanges, CascadeTiming.OnSaveChanges)]
    [InlineData(CascadeTiming.OnSaveChanges, CascadeTiming.Never)]
    public async Task DeletingAStubOfAnotherTenantsRow_KeepsItsRows_WhateverTheCascadeTiming(
        CascadeTiming cascade, CascadeTiming orphans)
    {
        var id = await SeedAsync();

        await using (var db = Create("acme"))
        {
            db.ChangeTracker.CascadeDeleteTiming = cascade;
            db.ChangeTracker.DeleteOrphansTiming = orphans;
            db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
            Post stub = new() { Id = id, TenantId = "acme", Title = "stub" };
            stub.Lines.Add(new Line { Id = 1, Text = "globex line" });
            db.Remove(stub);

            await db.Awaiting(d => d.SaveChangesAsync(Ct)).Should().ThrowAsync<DbUpdateConcurrencyException>();
        }

        await ShouldBeWholeAsync(id);
    }

    [Fact]
    public async Task DeletingATenantsOwnRow_WithCascadesOnSaveChanges_DeletesItsRows()
    {
        var id = await SeedAsync();

        await using (var db = Create("globex"))
        {
            db.ChangeTracker.CascadeDeleteTiming = CascadeTiming.OnSaveChanges;
            db.Remove(await db.Posts.Include(p => p.Topics).SingleAsync(p => p.Id == id, Ct));
            await db.SaveChangesAsync(Ct);
        }

        Count("PostLines").Should().Be(0);
        Count("PostTopic").Should().Be(0);
        Count("Topics").Should().Be(1);
    }

    [Fact]
    public async Task ABulkUpdate_CannotNameAnotherTenantsRow_ThroughAnOwnedOrJoinRowsForeignKey()
    {
        var id = await SeedAsync();
        await using (var acme = Create("acme"))
        {
            Post post = new() { Title = "acme post" };
            post.Lines.Add(new Line { Id = 2, Text = "acme line" });
            post.Topics.Add(await acme.Topics.SingleAsync(Ct));
            acme.Add(post);
            await acme.SaveChangesAsync(Ct);
        }

        await using var db = Create("acme");
        var joins = db.Set<Dictionary<string, object>>("PostTopic");
        var unread = new[] { "PostsId" };

        Func<Task>[] updates =
        [
            () => joins.ExecuteUpdateAsync(s => s.SetProperty(j => EF.Property<int>(j, "PostsId"), id), Ct),
            () => joins.ExecuteUpdateAsync(s => s.SetProperty(j => (int)j["PostsId"], id), Ct),
            () => joins.ExecuteUpdateAsync(s => s.SetProperty(j => EF.Property<int>(j, unread.First()), id), Ct),
            // ReSharper disable once AccessToDisposedClosure
            () => db.Posts.SelectMany(p => p.Lines).ExecuteUpdateAsync(s => s.SetProperty(l => EF.Property<int>(l, "PostId"), id), Ct),
        ];

        foreach (var update in updates)
        {
            (await update.Should().ThrowAsync<TenantIsolationViolationException>())
                .Which.Kind.Should().Be(TenantIsolationViolationKind.BulkUpdate);
        }

        (await db.Posts.SelectMany(p => p.Lines).ExecuteUpdateAsync(s => s.SetProperty(l => l.Text, "changed"), Ct)).Should().Be(1);
        (await joins.ExecuteUpdateAsync(s => s.SetProperty(j => EF.Property<int>(j, "TopicsId"), j => EF.Property<int>(j, "TopicsId")), Ct))
            .Should().Be(1, "the other end is shared by every tenant");
        await ShouldBeWholeAsync(id);
    }

    [Fact]
    public async Task ABulkUpdate_ThroughANestedProjection_CannotSetTenantId()
    {
        var id = await SeedAsync();
        await using var db = Create("globex");

        await db.Awaiting(d => d.Posts
                .LeftJoin(d.Topics, p => p.Id, t => t.Id, (p, t) => new { Inner = new { Tenant = p.TenantId }, p.Id })
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Inner.Tenant, "acme"), Ct))
            .Should().ThrowAsync<TenantIsolationViolationException>();
        await db.Awaiting(d => d.Topics
                .RightJoin(d.Posts, t => t.Id, p => p.Id, (t, p) => new { Inner = new { Tenant = p.TenantId }, p.Id })
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Inner.Tenant, "acme"), Ct))
            .Should().ThrowAsync<TenantIsolationViolationException>();

        (await db.Posts
                .LeftJoin(db.Topics, p => p.Id, t => t.Id, (p, t) => new { Post = p, t })
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Post.Title, "globex post"), Ct))
            .Should().Be(1);
        await ShouldBeWholeAsync(id);
    }

    private async Task<int> SeedAsync()
    {
        await using var db = Create("globex");
        await db.Database.EnsureCreatedAsync(Ct);
        Post post = new() { Title = "globex post" };
        post.Lines.Add(new Line { Id = 1, Text = "globex line" });
        post.Topics.Add(new Topic { Name = "news" });
        db.Add(post);
        await db.SaveChangesAsync(Ct);
        return post.Id;
    }

    private async Task ShouldBeWholeAsync(int id)
    {
        await using var db = Create("globex");
        var post = await db.Posts.Include(p => p.Topics).SingleAsync(Ct);
        post.Id.Should().Be(id);
        post.Lines.Should().ContainSingle().Which.Text.Should().Be("globex line");
        post.Topics.Should().ContainSingle();
    }

    private BlogContext Create(string tenantId) =>
        new(DbContextFactory.Options<BlogContext>(_tenant.As(tenantId), _connection));

    private long Count(string table)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
        return (long)command.ExecuteScalar()!;
    }

    public sealed class Post : TenantEntity<string>
    {
        public int Id { get; set; }

        [MaxLength(64)]
        public string Title { get; set; } = string.Empty;

        public List<Line> Lines { get; } = [];

        public List<Topic> Topics { get; } = [];
    }

    public sealed class Line
    {
        public int Id { get; set; }

        [MaxLength(64)]
        public string Text { get; set; } = string.Empty;
    }

    [SharedAcrossTenants]
    public sealed class Topic
    {
        public int Id { get; set; }

        [MaxLength(64)]
        public string Name { get; set; } = string.Empty;

        public List<Post> Posts { get; } = [];
    }

    private sealed class BlogContext(DbContextOptions<BlogContext> options) : DbContext(options)
    {
        public DbSet<Post> Posts => Set<Post>();

        public DbSet<Topic> Topics => Set<Topic>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Post>(post =>
            {
                post.HasMany(p => p.Topics).WithMany(t => t.Posts).UsingEntity("PostTopic");
                post.OwnsMany(p => p.Lines, line =>
                {
                    line.ToTable("PostLines");
                    line.Property(l => l.Id).ValueGeneratedNever();
                });
            });
    }
}
