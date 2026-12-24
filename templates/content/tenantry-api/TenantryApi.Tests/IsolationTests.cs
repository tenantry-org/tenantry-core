using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tenantry;
using Xunit;

namespace TenantryApi.Tests;

// Calls the application's own registration of its context, with only the database replaced. To see that it can fail,
// remove UseTenantry() from AddNotesDbContext and run it.
public sealed class IsolationTests : IAsyncLifetime
{
    private static readonly TenantDescriptor<string> Acme = new() { TenantId = "acme", Name = "Acme" };
    private static readonly TenantDescriptor<string> Globex = new() { TenantId = "globex", Name = "Globex" };

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ServiceProvider _services = null!;

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync();
        _services = new ServiceCollection()
            .AddTenantry<string>(tenant => tenant.UseInMemoryStore([Acme, Globex]))
            .AddNotesDbContext(options => options.UseSqlite(_connection))
            .BuildServiceProvider(validateScopes: true);

        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NotesDbContext>().Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task ATenant_CannotReadChangeOrDeleteAnothersRows()
    {
        var scopes = _services.GetRequiredService<ITenantScopeFactory<string>>();
        var cancellationToken = TestContext.Current.CancellationToken;
        var id = 0;

        await scopes.RunInScopeAsync(Acme.TenantId, async (scope, ct) =>
        {
            var db = scope.ServiceProvider.GetRequiredService<NotesDbContext>();
            var note = new Note { Text = "Acme's" };
            db.Notes.Add(note);
            await db.SaveChangesAsync(ct);
            id = note.Id;
        }, cancellationToken);

        await scopes.RunInScopeAsync(Globex.TenantId, async (scope, ct) =>
        {
            var db = scope.ServiceProvider.GetRequiredService<NotesDbContext>();
            Assert.Empty(await db.Notes.ToListAsync(ct));
            Assert.Equal(0, await db.Notes.Where(note => note.Id == id).ExecuteDeleteAsync(ct));

            db.Notes.Update(new Note { Id = id, TenantId = Acme.TenantId, Text = "Globex's" });
            await Assert.ThrowsAsync<TenantIsolationViolationException>(() => db.SaveChangesAsync(ct));
        }, cancellationToken);

        await scopes.RunInScopeAsync(Acme.TenantId, async (scope, ct) =>
        {
            var db = scope.ServiceProvider.GetRequiredService<NotesDbContext>();
            Assert.Equal("Acme's", (await db.Notes.SingleAsync(ct)).Text);
        }, cancellationToken);
    }
}
