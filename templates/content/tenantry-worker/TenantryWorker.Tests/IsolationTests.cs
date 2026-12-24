using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tenantry;
using Xunit;

namespace TenantryWorker.Tests;

// Calls the application's own registration of its context, with only the database replaced. To see that it can fail,
// remove UseTenantry() from AddOrdersDbContext and run it.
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
            .AddOrdersDbContext(options => options.UseSqlite(_connection))
            .BuildServiceProvider(validateScopes: true);

        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().Database.MigrateAsync();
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
            var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
            var order = new Order { Description = "Acme's" };
            db.Orders.Add(order);
            await db.SaveChangesAsync(ct);
            id = order.Id;
        }, cancellationToken);

        await scopes.RunInScopeAsync(Globex.TenantId, async (scope, ct) =>
        {
            var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
            Assert.Empty(await db.Orders.ToListAsync(ct));
            Assert.Equal(0, await db.Orders.Where(order => order.Id == id).ExecuteDeleteAsync(ct));

            db.Orders.Update(new Order { Id = id, TenantId = Acme.TenantId, Description = "Globex's" });
            await Assert.ThrowsAsync<TenantIsolationViolationException>(() => db.SaveChangesAsync(ct));
        }, cancellationToken);

        await scopes.RunInScopeAsync(Acme.TenantId, async (scope, ct) =>
        {
            var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
            Assert.Equal("Acme's", (await db.Orders.SingleAsync(ct)).Description);
        }, cancellationToken);
    }
}
