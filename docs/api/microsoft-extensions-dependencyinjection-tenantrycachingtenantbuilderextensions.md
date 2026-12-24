# `TenantryCachingTenantBuilderExtensions` class

Namespace: `Microsoft.Extensions.DependencyInjection` · Package: `Tenantry.Caching` · [API reference](README.md)

Keeps cached data per tenant.

```csharp
public static class TenantryCachingTenantBuilderExtensions
```

## Methods

### `IsolateCaches<TBuilder>(TBuilder)`

Keys the application's `HybridCache` by tenant: an entry written while a tenant is current is read only while that tenant is current.

```csharp
public static TBuilder IsolateCaches<TBuilder>(this TBuilder builder) where TBuilder : ITenantBuilder
```

Type parameters:

- `TBuilder`: The type of the builder, which the method returns.

Parameters:

- `builder` `TBuilder`: The tenant builder.

Returns: `TBuilder`: The same `builder` for chaining.

Exceptions:

- `InvalidOperationException`: A `HybridCache`, keyed or not, is registered as scoped or transient.

Entries every tenant shares go through [`SharedHybridCache`](tenantry-caching-sharedhybridcache.md); code that uses `IDistributedCache` directly can inject [`ITenantDistributedCache`](tenantry-caching-itenantdistributedcache.md). Invalidating a tenant ([`ITenantInvalidator<TKey>.InvalidateAsync`](tenantry-itenantinvalidator.md)) removes its `HybridCache` entries.

It wraps the `HybridCache` registered before it, so call `AddHybridCache()` before `AddTenantry`. The host throws `InvalidOperationException` as it starts if a `HybridCache`, keyed or not, is registered after it (`AddHybridCache()` included), or one is registered for any key (`KeyedService.AnyKey`), whose keys are not known in advance to clear. A service provider built without a host is not checked. With no `HybridCache` registered at all, the one it registers throws when used, naming the fix.

The cache must be a singleton, as `AddHybridCache()` registers it: invalidating a tenant clears its entries outside any scope.

A keyed `HybridCache` registered before it is kept per tenant the same way, and the same key gives a [`SharedHybridCache`](tenantry-caching-sharedhybridcache.md) for that cache's shared entries.

A `HybridCache` call with no current tenant throws [`TenantNotResolvedException`](tenantry-tenantnotresolvedexception.md). Keep keys within the cache's maximum key length (1,024 characters by default) with the tenant's id added.

`AddHybridCache()` is in the Microsoft.Extensions.Caching.Hybrid package.

```csharp
builder.Services.AddHybridCache();
builder.Services.AddTenantry<Guid>(tenant => tenant
    .UseStore<AppTenantStore>()
    .IsolateCaches());
```
