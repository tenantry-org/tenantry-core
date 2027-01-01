# Calling other services

When one of your services calls another as a tenant, `Tenantry.Http` sends the current tenant with an `HttpClient`'s or
gRPC client's requests, in the `tenantry-tenant-id` header (`TenantPropagation.HeaderName`). `Tenantry.AspNetCore`
reads it on the other side with `ResolveFromPropagationHeader`.

```bash
dotnet add package Tenantry.Http
```

## Sending the tenant

Add `UseTenantry()` to each client of your own services:

```csharp
builder.Services.AddTenantry<Guid>(tenant => tenant
    .ResolveFromSubdomain(o => o.BaseDomains.Add("example.com"))
    .UseStore<EfCoreTenantStore>());

builder.Services.AddHttpClient<BillingClient>(c => c.BaseAddress = new Uri("https://billing.internal"))
    .UseTenantry();
```

A typed client then calls as whoever the current tenant is, in a request, a tenant scope or a job:

```csharp
public sealed class BillingClient(HttpClient http)
{
    public Task<string> GetBalanceAsync(CancellationToken ct) => http.GetStringAsync("/balance", ct);
}
```

The tenant goes only to the service at the client's `BaseAddress`, so the registration must set one. A gRPC client
from `Grpc.Net.ClientFactory`, or a typed client that sets `BaseAddress` in its constructor, passes the address to
`UseTenantry` instead
([`UseTenantry`](api/microsoft-extensions-dependencyinjection-tenantryhttpclientbuilderextensions.md)):

```csharp no-compile
var inventory = new Uri("https://inventory.internal");
builder.Services.AddGrpcClient<Inventory.InventoryClient>(o => o.Address = inventory)
    .UseTenantry(inventory);
```

A client with neither stops the host as it starts (`InvalidOperationException`), saying what to add. In a service
provider built without a host, the client fails when it is created.

### Which requests carry it

- While a tenant is current, the request carries its id, formatted with the invariant culture (`TenantIds.FormatExact`).
  With none, it carries no header, and the called service decides what that means, for example with
  `RequireTenant()`.
- A request that already carries the header throws `InvalidOperationException` unless it names the current tenant, so
  it always throws with no tenant current. The header may be forwarded from the incoming request or set in
  `DefaultRequestHeaders`. To call as another tenant, make it current with `MakeCurrent` or `RunInScopeAsync`. The id
  is compared as the called service reads it, so a forwarded uppercase GUID names its tenant, and the request then
  carries the id once, in the form `TenantIds.Format` writes.
- Call `UseTenantry()` after `AddHeaderPropagation()` and after any handler that sets headers: a handler added after it
  sets headers Tenantry does not see.
- Only requests to the scheme, host and port of the address passed to `UseTenantry`, or else of the registration's
  `BaseAddress`, get the header. A request with an absolute address elsewhere goes without it. The address is
  compared before any handler changes it, so a service discovery address such as `https+http://billing` (.NET Aspire's
  service defaults) works: the request carries the tenant to whichever endpoint service discovery picks.
- `BaseAddress` may differ between tenants or change while the application runs: the registration is read again before a
  request goes without the header. If it throws outside a request, the check at startup is skipped for that client.
- For a gRPC client with client-side load balancing, pass its `dns:///` or `static:///` address itself. Every request of
  that client then carries the tenant, whichever address it resolves to.
- A redirect keeps the header: `HttpClient` follows it inside its primary handler with the request's headers, so a
  service that redirects to another passes the tenant id on. If a service you call may redirect where the id should
  not go, turn redirects off for the client
  (`ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })`).
- The client's primary handler keeps the cookies a service sets and sends them with every later request, whichever tenant
  it is for. If a service you call sets cookies, turn them off for the client, in the same call, since a second one
  replaces the handler: `new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }`.
- Tenant ids must be printable ASCII with no leading or trailing space (a GUID, number or slug), and the key type must
  read the id back from the text it is formatted as ([The tenant key](core-concepts.md#the-tenant-key-tkey)). Sending
  any other id throws `InvalidOperationException`.

`UseTenantry()` refuses `ConfigureHttpClientDefaults`, which configures every client in the application, third-party
SDKs' included: tenant ids go only to the services you name.

## Receiving the tenant

Any caller that reaches the service can set the header, so `ResolveFromPropagationHeader` takes a check of the caller
and reads the header only when it passes. Here the caller must have authenticated with a token carrying an `internal`
scope, which your identity provider gives only to your services:

```csharp
using System.Security.Claims;
using Tenantry;

builder.Services.AddTenantry<Guid>(tenant => tenant
    .ResolveFromPropagationHeader(http => HasScope(http.User, "internal"))
    .UseStore<EfCoreTenantStore>());

// An OAuth scope claim is usually one space-separated value ("internal orders.read"); some providers send one claim
// per scope. This reads both.
static bool HasScope(ClaimsPrincipal user, string scope) =>
    user.FindAll("scope").SelectMany(c => c.Value.Split(' ')).Contains(scope);
```

The claim's type and shape depend on your identity provider. Look at a token your calling service really gets, and at how
your application reads it: `AddJwtBearer` renames some claims unless you set `options.MapInboundClaims = false`. With
Microsoft Entra ID, for example, a user's delegated scopes are in `scp`, which it renames to
`http://schemas.microsoft.com/identity/claims/scope`. A token a service gets for itself has no user and may have no
scopes, so check what your provider puts there instead, such as an application role or the client's id. Mutual TLS works
too: check `http.Connection.ClientCertificate`.

- When the check fails, the header is ignored and the next resolver runs.
- The check reads the authenticated user, so the resolver runs after `app.UseAuthentication()`
  ([details](#the-check-and-authentication)).
- The value is read as a tenant id and looked up with the store's `GetTenantAsync`, so a store whose identifiers are
  slugs still finds the tenant
  ([`ResolveFromPropagationHeader`](api/microsoft-extensions-dependencyinjection-tenantryaspnetcoretenantbuilderextensions.md)).

Resolvers run in the order they are added, and the first that finds a value wins
([Resolver ordering](tenant-resolution.md#resolver-ordering-and-fallback)). A service that serves both users and other
services resolves its users' requests first and takes the header only when nothing else names a tenant:

```csharp
using System.Security.Claims;
using Tenantry;

builder.Services.AddTenantry<Guid>(tenant => tenant
    .ResolveFromSubdomain(o => o.BaseDomains.Add("example.com"))
    .ResolveFromPropagationHeader(http => HasScope(http.User, "internal"))
    // A user may use only the tenants their token lists. Your own services may use any.
    .ValidateTenantAccess((http, t) =>
        HasScope(http.User, "internal") || http.User.HasClaim("tenant_id", t.TenantId.ToString()))
    .UseStore<EfCoreTenantStore>());

static bool HasScope(ClaimsPrincipal user, string scope) =>
    user.FindAll("scope").SelectMany(c => c.Value.Split(' ')).Contains(scope);
```

`ValidateTenantAccessByClaim` alone would refuse the services here, as their tokens list no tenant
([Access control](access-control.md)).

### A trusted caller can name any tenant

Where a calling service should act only for some tenants, check that with an [access validator](access-control.md).
A service that only other services call should not be reachable from outside at all. Where the calling service
already sends a token that names the tenant, `ResolveFromClaim` reads it from the token instead, and the header is not
needed.

### Behind a gateway

A reverse proxy forwards the headers it was sent, `tenantry-tenant-id` among them. When the service trusts the gateway
itself, by a token or certificate of the gateway's own, a client that sends the header chooses its tenant. So every proxy
the service trusts must remove the header from its clients' requests. `UseTenantry()` does not apply to YARP, which has
no `HttpClient` registration. Use a transform that always removes the header, and then adds the gateway's own tenant:

```csharp
using Tenantry;
using Yarp.ReverseProxy.Transforms;

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddTransforms(context => context.AddRequestTransform(transform =>
    {
        // First, whether or not a tenant is current: the client may have sent one.
        transform.ProxyRequest.Headers.Remove(TenantPropagation.HeaderName);

        var current = transform.HttpContext.RequestServices.GetRequiredService<ITenantContext<Guid>>();
        if (current.HasTenant)
            transform.ProxyRequest.Headers.Add(TenantPropagation.HeaderName, TenantIds.FormatExact(current.CurrentTenantId));

        return ValueTask.CompletedTask;
    }));
```

A gateway that forwards the user's token, and that the service does not trust for itself, needs none of this: the check
fails and the header is ignored.

## Another header

The header name is fixed. To call a service that expects another header, set it from the current tenant in a
`DelegatingHandler` of your own. To accept another header, use `ResolveFromHeader("X-Tenant-Id")`. Unlike
`ResolveFromPropagationHeader`, it accepts the header from any caller and looks it up as an identifier, so add an
[access validator](access-control.md).

## Jobs and messages

Tenantry.Pro's Hangfire, MassTransit, Quartz.NET and Rebus integrations carry the tenant under the same name, as a
job parameter or message header. A job that calls a service with `UseTenantry()` calls it as the job's tenant.

## Details

### The check and authentication

`app.UseTenantResolution()` stops before this resolver, and `app.UseTenantry()` runs it after
`app.UseAuthentication()` ([How the two steps work](authentication-per-tenant.md#how-the-two-steps-work)). So a tenant
from the header is not known while authentication runs, and its schemes use their default settings. A caller with no
token is not trusted, so placing `app.UseTenantry()` before `app.UseAuthentication()` makes every header ignored rather
than accepted.

## See also

- [Tenant resolution](tenant-resolution.md): the other resolvers, and their order
- [Access control](access-control.md): access validators
- [Diagnostics](diagnostics.md): the `tenant.id` tag and the `TenantId` log scope
