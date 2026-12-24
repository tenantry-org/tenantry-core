using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Tenantry;
using Tenantry.EfCore;

namespace TenantryWorker;

// Tenant-owned: every query is filtered by TenantId, and Tenantry stamps it when the row is saved.
public sealed class Order : ITenantEntity<string>
{
    public int Id { get; set; }

    [MaxLength(64)]
    public string TenantId { get; set; } = string.Empty;

    [MaxLength(500)]
    public string Description { get; set; } = string.Empty;
}

// A plain DbContext: UseTenantry() in AddOrdersDbContext isolates its tenant-owned entities. After you change an entity:
//   dotnet ef migrations add <Name>
public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    // Every query is filtered by TenantId, so lead indexes with it.
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Order>().HasIndex(order => new { order.TenantId, order.Id });
}

public static class OrdersRegistration
{
    /// <summary>
    /// The one registration of <see cref="OrdersDbContext"/>, which Program.cs and an isolation test both call, so the test fails
    /// if UseTenantry() is ever lost here.
    /// </summary>
    public static IServiceCollection AddOrdersDbContext(
        this IServiceCollection services, Action<DbContextOptionsBuilder> database) =>
        services.AddDbContext<OrdersDbContext>(options =>
        {
            database(options);

            // Filters queries and checks writes by the current tenant. An entity that is neither ITenantEntity nor marked
            // [SharedAcrossTenants] is an error, so a new table cannot be shared by every tenant by mistake.
            options.UseTenantry(isolation => isolation.OnUnmarkedEntityType = UnmarkedEntityTypeBehavior.Reject);
        });
}

// A tenant as the store lists it: TenantDescriptor's id and name, and whether it is active.
public sealed class AppTenant : TenantDescriptor<string>
{
    public bool IsActive { get; set; } = true;
}

// A message carries only its tenant's id, as one from a queue does.
public sealed record OrderMessage(string TenantId, string Description);
