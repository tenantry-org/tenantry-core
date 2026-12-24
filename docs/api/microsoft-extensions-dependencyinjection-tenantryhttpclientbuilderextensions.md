# `TenantryHttpClientBuilderExtensions` class

Namespace: `Microsoft.Extensions.DependencyInjection` · Package: `Tenantry.Http` · [API reference](README.md)

Sends the current tenant with an HTTP or gRPC client's requests.

```csharp
public static class TenantryHttpClientBuilderExtensions
```

## Methods

### `UseTenantry(IHttpClientBuilder, Uri?)`

Adds the current tenant's id to the client's requests, in the [`TenantPropagation.HeaderName`](tenantry-tenantpropagation.md) header, formatted by [`TenantIds.Format<TKey>`](tenantry-tenantids.md), for the service it calls to resolve with Tenantry.AspNetCore's `ResolveFromPropagationHeader(...)`.

```csharp
public static IHttpClientBuilder UseTenantry(this IHttpClientBuilder builder, Uri? serviceAddress = null)
```

Parameters:

- `builder` `IHttpClientBuilder`: The client's builder, from `AddHttpClient` or `AddGrpcClient`.
- `serviceAddress` `Uri`: The address of the service the client calls, for a client whose registration sets no `BaseAddress`. A gRPC client keeps its `Address` in its own options, which Tenantry cannot read, and a typed client may set its address in its constructor, after the handlers are built. Only its scheme, host and port are used. For a gRPC client that balances the load itself, pass its `dns:///` or `static:///` address: every request of the client then carries the tenant.

Returns: `IHttpClientBuilder`: The same `builder` for chaining.

Exceptions:

- `InvalidOperationException`: `builder` is `ConfigureHttpClientDefaults`'s, which configures every client, third-party SDKs' included. The client has neither `serviceAddress` nor an absolute `BaseAddress` in its registration (thrown as the host starts, or, in a service provider built without a host, when the client is created). Tenantry is not registered with `AddTenantry` (thrown as the host starts, or, in a service provider built without a host, when the client is created). A request already carries the header with an id other than the current tenant's, or with no tenant current, the tenant's id is not printable ASCII without a space at either end, or the key type's `Parse` does not read the formatted id back as the same id (thrown when the request is sent).
- `ArgumentException`: `serviceAddress` is not absolute.

A request that already carries the header (forwarded from an incoming request, or from the client's `DefaultRequestHeaders`) throws `InvalidOperationException`, unless it names the current tenant. Call `UseTenantry()` after `AddHeaderPropagation()` and after any handler that sets headers: a handler added after it sets headers Tenantry does not see. With no tenant current, the request goes without the header, and the receiving service decides what that means, for example with `RequireTenant()`.

The header goes only to the scheme, host and port of `serviceAddress`, or else of the base address set in the client's registration (`AddHttpClient(c => c.BaseAddress = …)`), not to an absolute address elsewhere. The request's address is compared before any handler changes it, so a service discovery address such as `https+http://billing` (.NET Aspire) works. A redirect the client follows keeps the header. A header the request already carries that names the current tenant in another form, such as an uppercase GUID, is sent in the form [`TenantIds.Format<TKey>`](tenantry-tenantids.md) writes. The id must be printable ASCII with no space at either end, and the key type's `Parse` must read it back as the same id.

```csharp
builder.Services.AddHttpClient<BillingClient>(c => c.BaseAddress = new Uri("https://billing.internal"))
    .UseTenantry();

var inventory = new Uri("https://inventory.internal");
builder.Services.AddGrpcClient<Inventory.InventoryClient>(o => o.Address = inventory)
    .UseTenantry(inventory);
```
