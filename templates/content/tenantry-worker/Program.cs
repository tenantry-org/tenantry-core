// A multi-tenant worker, from the tenantry-worker template (https://tenantry.dev/docs/core/ai-agents has the rules to
// keep). It takes messages that name their tenant by id, and runs each as that tenant with RunInScopeAsync, which
// looks the tenant up and refuses one that does not exist, so EF Core reads and writes only that tenant's rows.
//
// Run it: dotnet run. It processes the demonstration messages queued below, then waits for more.
// Replace WorkQueue with your message broker's consumer, and the in-memory store with one backed by your database.

using Microsoft.EntityFrameworkCore;
using Tenantry;
using TenantryWorker;

var builder = Host.CreateApplicationBuilder(args);

var tenants = builder.Configuration.GetSection("Tenants").Get<List<AppTenant>>() ?? [];

builder.Services.AddTenantry<string>(tenant => tenant
    .UseInMemoryStore(tenants)                                // use a database-backed store in production
    .ValidateTenantActivity(t => t is AppTenant { IsActive: true })); // RunInScopeAsync refuses a suspended tenant

builder.Services.AddOrdersDbContext(options => options.UseSqlite(builder.Configuration.GetConnectionString("Orders")));

builder.Services.AddSingleton<WorkQueue>();
builder.Services.AddHostedService<OrderWorker>();

var host = builder.Build();

// Apply the migrations at startup, which suits development. In production, apply them as a step of your deployment
// (https://learn.microsoft.com/ef/core/managing-schemas/migrations/applying), before the new version starts.
await using (var scope = host.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().Database.MigrateAsync();
}

// Demonstration messages: one for each active tenant, one for a tenant the store does not have, one for a suspended
// tenant, and one that fails. The worker drops or logs the last three and goes on.
var queue = host.Services.GetRequiredService<WorkQueue>();
await queue.EnqueueAsync(new OrderMessage("acme", "Acme's first order"));
await queue.EnqueueAsync(new OrderMessage("initech", "An order for a tenant that does not exist"));
await queue.EnqueueAsync(new OrderMessage("umbrella", "An order for a suspended tenant"));
await queue.EnqueueAsync(new OrderMessage("acme", ""));
await queue.EnqueueAsync(new OrderMessage("globex", "Globex's first order"));

await host.RunAsync();
