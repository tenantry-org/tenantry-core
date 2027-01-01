# Caching per tenant

A cache keyed only by what the code asks for (`"orders:recent"`) serves one tenant's data to another. `Tenantry.Caching`
keeps `HybridCache` entries per tenant, and `Tenantry.AspNetCore` does the same for the output cache, so code that
reads and writes the cache need not name the tenant.

```bash
dotnet add package Tenantry.Caching
dotnet add package Microsoft.Extensions.Caching.Hybrid   # AddHybridCache(), unless you already register a HybridCache
```

## HybridCache

Register the cache before `AddTenantry`, then call `IsolateCaches()` in it:

```csharp
builder.Services.AddHybridCache();
builder.Services.AddTenantry<Guid>(tenant => tenant
    .ResolveFromSubdomain(o => o.BaseDomains.Add("example.com"))
    .UseStore<EfCoreTenantStore>()
    .IsolateCaches());
```

Code that injects `HybridCache` is unchanged, and its entries are now the current tenant's:

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;

public sealed class RecentOrders(HybridCache cache, AppDbContext db)
{
    public ValueTask<List<Order>> GetAsync(CancellationToken ct) =>
        cache.GetOrCreateAsync("orders:recent", async token =>
            await db.Orders.OrderByDescending(o => o.CreatedAt).Take(20).ToListAsync(token), cancellationToken: ct);
}
```

- An entry written while Acme is current is read only while Acme is current.
- `RemoveAsync` and `RemoveByTagAsync` reach only the current tenant's entries, and the tag `*` means every entry of the
  current tenant.
- The factory runs as the calling tenant ([why](#the-factory-and-the-async-context)).
- A call with no current tenant throws `TenantNotResolvedException`, rather than reading or writing an entry no tenant
  owns.
- `IsolateCaches()` wraps the `HybridCache` registered before it, by `AddHybridCache()` or another library. It must be a
  singleton, as `AddHybridCache()` registers it. A `HybridCache` registered after `AddTenantry`, keyed or not, or one
  registered under `KeyedService.AnyKey`, stops the host. One registered as scoped or transient throws
  ([`IsolateCaches()`](api/microsoft-extensions-dependencyinjection-tenantrycachingtenantbuilderextensions.md)).
- A keyed `HybridCache` registered before `AddTenantry` is kept per tenant the same way.
  `[FromKeyedServices("reports")] HybridCache` holds the current tenant's entries, and
  `[FromKeyedServices("reports")] SharedHybridCache` holds the entries every tenant shares in that cache.
- Each key carries the tenant's id, so keep keys within the cache's maximum key length (1,024 characters by default)
  with the id added.

### Entries every tenant shares

Inject `SharedHybridCache` where an entry is meant for every tenant, so the constructor says so:

```csharp
using Tenantry.Caching;

public sealed class ExchangeRates(SharedHybridCache cache)
{
    public ValueTask<decimal> GetAsync(string currency, CancellationToken ct) =>
        cache.GetOrCreateAsync($"fx:{currency}", _ => ValueTask.FromResult(1.17m), cancellationToken: ct);
}
```

It works with or without a current tenant. Its keys and tags never name a tenant's entry, and `*` means every shared
entry. Its factory always runs with no current tenant, on the thread pool, whoever calls, so it cannot cache one tenant's
rows for every tenant. Do not query tenant-owned entities there: with a shared database such a query returns no rows, and
that empty result is then cached for every tenant. With a database per tenant, it throws. Use `HybridCache` for a
tenant's data.

### IDistributedCache

`IsolateCaches()` leaves `IDistributedCache` as it is. Framework components use it outside any tenant (session state,
and `HybridCache`'s own second level, whose keys already carry the tenant), and isolating it everywhere would break
them. Code that uses `IDistributedCache` directly for a tenant's data injects `ITenantDistributedCache` instead: the
same cache, with each key under the current tenant's prefix.

```csharp
using Microsoft.Extensions.Caching.Distributed;

public sealed class DraftStore(ITenantDistributedCache cache)
{
    public Task SaveAsync(string id, byte[] draft, CancellationToken ct) =>
        cache.SetAsync($"draft:{id}", draft, new DistributedCacheEntryOptions(), ct);
}
```

### IMemoryCache

Tenantry does not isolate `IMemoryCache`: a tenant's data cached there under a key without the tenant is read by every
tenant. Use `HybridCache`, which `IsolateCaches()` isolates, or put the tenant id in the key.

### Session state

`HttpContext.Session` belongs to the browser's session cookie, not to a tenant, and Tenantry does not isolate it. When a
header, a route value or a claim names the tenant, a user who moves to another tenant keeps the same session. With a host
per tenant, a browser does not send the cookie to another tenant's host, unless you set the cookie's domain, but its user
can. So put the tenant id in the key of any value that belongs to a tenant, and never keep a role or permission there.

### Fragments in Razor views and Blazor

MVC's `<cache>` and `<distributed-cache>` tag helpers make their own keys, without the tenant. Put it in `vary-by` on
each one, or a tenant is shown what was rendered for another:

```cshtml
@inject Tenantry.ITenantContext<Guid> Tenant

<cache vary-by="@Tenant.CurrentTenantId">…</cache>
<distributed-cache name="menu" vary-by="@Tenant.CurrentTenantId">…</distributed-cache>
```

Blazor's `CacheView` (.NET 11) keeps its fragments in the application's `HybridCache` when there is one. Register
`AddHybridCache()` and `IsolateCaches()`, and they are kept per tenant. On a page that is also shown without a tenant, turn
the cache off there, `<CacheView Enabled="@tenant.HasTenant">`, as the isolated cache throws with no current tenant.
Without `IsolateCaches()`, put the tenant id in its `CacheKey`.

## Output caching

`IsolateOutputCache()`, in `Tenantry.AspNetCore`, makes every cached response vary by the request's tenant:

```csharp
builder.Services.AddOutputCache();
builder.Services.AddTenantry<Guid>(tenant => tenant
    .ResolveFromSubdomain(o => o.BaseDomains.Add("example.com"))
    .UseStore<EfCoreTenantStore>()
    .IsolateOutputCache());

var app = builder.Build();
app.UseTenantry();
app.UseOutputCache();   // after UseTenantry()

app.MapGet("/catalogue", () => "…").CacheOutput();
```

The output cache must come after `app.UseTenantry()`, so the tenant is known when it runs. A response for a request
`app.UseTenantry()` did not handle first (the other order, or a branch of the pipeline without it) is not cached, and a
warning says so once (event 1009). A response for a request without a tenant (an endpoint with `AllowMissingTenant()`)
is cached apart from every tenant's.

## Response caching

Tenantry does not isolate `app.UseResponseCaching()`, a browser's cache or a CDN. They follow the response's headers, and
`[ResponseCache(Duration = 60)]` marks it `public`: with the tenant in a header, a claim or a cookie, one tenant is then
served another's response. Cache tenants' data with the output cache above instead, or send it as `private`
(`ResponseCacheLocation.Client`) or `no-store`. Where only the tenant's header tells responses apart, varying by it is
enough: `[ResponseCache(Duration = 60, VaryByHeader = "X-Tenant-Id")]`.

## Invalidating a tenant

Call `ITenantInvalidator<TKey>.InvalidateAsync(tenantId)` when a tenant changes or is removed
([Tenant stores](tenant-stores.md#everything-kept-for-a-tenant)). It removes the tenant's `HybridCache` entries, from
each keyed cache too, evicts its cached responses, and removes its cached descriptor. `InvalidateAllAsync()` does it for
every tenant and leaves shared entries.

- It takes effect on the instance that calls it ([why](#invalidation-on-other-instances)). Other instances serve their
  copies until the entries expire, unless you [publish the invalidation to them](tenant-stores.md#several-instances).
  Otherwise keep entries short-lived (`HybridCacheEntryOptions.Expiration` and `LocalCacheExpiration`), as with the
  tenant cache.
- The output cache's in-memory store (the default) is per instance too. A store shared between instances shares the
  eviction.
- `ITenantDistributedCache` entries cannot be removed by tag: they expire.
- An entry that `GetOrCreateAsync` is building while you invalidate the tenant is stored afterwards, with the old data,
  and served until it expires. Save the change before you invalidate, and keep entries that must follow it short-lived.

## Details

### The factory and the async context

Microsoft's `HybridCache` can run a factory outside the caller's async context, where the current tenant lives. It
does when the call's token can be cancelled. Without Tenantry, a factory that queries a tenant's `DbContext` could then
run with no tenant.

### Invalidation on other instances

Invalidating removes a tenant's entries by a tag every tenant entry carries. Microsoft's `HybridCache` marks the tag
invalid in its second level, but each instance keeps the invalidation times it has already read.

## See also

- [Tenant stores](tenant-stores.md): caching tenants, and invalidation handlers of your own
- [AOT & trimming](aot-and-trimming.md)
