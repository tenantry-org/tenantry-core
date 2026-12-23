# Access control

Access control answers two questions: whether a request needs a tenant, and whether the caller may use the tenant it
named. The [`tenantry-api` template](../templates/content/tenantry-api) does both with JWT authentication, and
[its tests](../tests/Tenantry.IntegrationTests/SecureApiTests.cs) check the 401, 403 and 400 responses.

## Requiring a tenant

By default, a request with no tenant continues without one, which suits health checks and sign-up. To reject it,
require a tenant for every endpoint or for one.

### Globally

```csharp
builder.Services.AddTenantry<Guid>(tenant =>
{
    tenant.ResolveFromHeader("X-Tenant-Id");
    tenant.UseInMemoryStore(tenants);
    tenant.RequireTenantByDefault();   // every request must resolve a tenant…
});
```

With this on, a request that does not resolve a tenant gets `400 Bad Request`, and one whose tenant is unknown or
refused is rejected too ([status codes](aspnetcore-integration.md#status-codes)). Individual endpoints opt out with
`AllowMissingTenant()`. On an endpoint that does not require a tenant, a request whose tenant is unknown or refused
continues without one ([The middleware](aspnetcore-integration.md#the-middleware)), with one exception
[below](#validating-tenant-access).

### Per-endpoint

Minimal APIs:

```csharp
app.MapGet("/orders", Handler).RequireTenant();          // must have a tenant
app.MapGet("/health", () => "ok").AllowMissingTenant();  // tenant optional even if required by default
```

Controllers (attributes target both classes and methods):

```csharp
using Microsoft.AspNetCore.Mvc;
using Tenantry.AspNetCore;

[RequireTenant]                       // applies to the whole controller
public class OrdersController : ControllerBase
{
    [AllowMissingTenant]              // …except this action
    [HttpGet("ping")]
    public IActionResult Ping() => Ok();
}
```

What an endpoint says overrides `RequireTenantByDefault()`. When several places say something, the closest to the code
wins:

1. An attribute on the action, then one on the controller, Razor Page, Razor component or hub. A derived class or an
   override wins over what it derives from.
2. `.RequireTenant()` or `.AllowMissingTenant()` where the endpoint is mapped. With both, the one added last wins.

So `app.MapControllers().AllowMissingTenant()` with `[RequireTenant]` on an action still requires a tenant for that
action.

An endpoint with `.RequireTenant()`, and an action or Razor Page with `[RequireTenant]`, does not run for a request that
did not pass `app.UseTenantry()`, such as one in another branch of the pipeline or on an endpoint with
`ShortCircuit()`. It gets `500`, and [event 1017](diagnostics.md#logs) says why. `RequireTenantByDefault()` cannot check
that, so call `app.UseTenantry()` in the main pipeline, not only in a branch.

`RequireTenantByDefault()` does not apply to the page that `UseExceptionHandler("/error")` or
`UseStatusCodePagesWithReExecute` runs for a failed request, so it can report the failure without a tenant.

## Validating tenant access

A tenant that is in the store is not necessarily one the caller may use: a user of Acme should not be able to send
`X-Tenant-Id: globex`. Access validators run after the tenant is found in the store. If one refuses, an endpoint that
requires a tenant responds `403 Forbidden`, and any other endpoint runs without a tenant, never with the refused one.

With `app.UseTenantResolution()`, the tenant is already current during authentication, before the validators run. A
signed-in request whose tenant they refuse then gets `403 Forbidden` on every endpoint
([Authentication per tenant](authentication-per-tenant.md#how-the-two-steps-work)).

Once any validator is configured, an endpoint that requires a tenant answers a request for one that does not exist as
it answers one the caller may not use ([Status codes](aspnetcore-integration.md#status-codes)).

### Claim-based validation

When the caller's token lists the tenants it may use:

```csharp
tenant.ValidateTenantAccessByClaim("tenant_id");
```

This passes when any `tenant_id` claim on `HttpContext.User` matches the resolved tenant's id. It supports:

- repeated claims, each holding one id (`tenant_id: acme`, `tenant_id: globex`), and
- one claim holding a JSON array (`tenant_id: ["acme","globex"]`, or numbers `[1,2]` for numeric keys).

Trust the claim only from an issuer you control. If tenants sign in through identity providers of their own, set it
yourself with `SetTenantClaim` ([Cookies](authentication-per-tenant.md#cookies)).

The claims hold tenant ids, not other identifiers such as slugs
([`ValidateTenantAccessByClaim`](api/microsoft-extensions-dependencyinjection-tenantryaspnetcoretenantbuilderextensions.md)).
`UseTenantry()` must run [after `UseAuthentication()`](aspnetcore-integration.md#pipeline-ordering).

### Custom validators

A validator that needs your services, such as a `DbContext` that lists each user's memberships, is a class that
implements `ITenantAccessValidator<TKey>`. `ValidateTenantAccess<TValidator>()` creates it in each request's scope:

```csharp
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Tenantry;
using Tenantry.AspNetCore;

public sealed class MembershipValidator(AppDbContext db) : ITenantAccessValidator<Guid>
{
    public async ValueTask<bool> ValidateAsync(HttpContext http, ITenantDescriptor<Guid> tenant, CancellationToken ct)
    {
        // JWT bearer authentication maps "sub" to NameIdentifier, unless MapInboundClaims is false.
        var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? http.User.FindFirstValue("sub");

        return userId is not null &&
            await db.Set<Membership>().AnyAsync(m => m.UserId == userId && m.TenantId == tenant.TenantId, ct);
    }
}

public sealed class Membership
{
    public int Id { get; set; }
    public required string UserId { get; set; }
    public Guid TenantId { get; set; }
}
```

```csharp
tenant.ValidateTenantAccess<MembershipValidator>();
```

Refuse a caller who has no user id, as above, before you query: a membership without a user, such as a pending invitation,
would otherwise let anyone in.

Like `UseResolver<T>()`, it returns the builder without its key type ([Registration](core-concepts.md#registration)).

A validator that needs only the request and the tenant can be a delegate, synchronous or asynchronous:

```csharp
// synchronous
tenant.ValidateTenantAccess((http, t) => !http.Request.Headers.ContainsKey("X-Block-Access"));

// asynchronous: it receives the request's cancellation token
tenant.ValidateTenantAccess(async (http, t, ct) =>
    await http.RequestServices.GetRequiredService<Entitlements>().CanAccessAsync(http.User, t.TenantId, ct));
```

### Combining validators: AND vs OR

Several validators combine with AND: each must pass, in the order they were added, and the first that refuses stops
the rest:

```csharp
tenant.ValidateTenantAccessByClaim("tenant_id");           // must hold the claim …
tenant.ValidateTenantAccess((http, _) => IsFromTrustedIp(http)); // … AND be from a trusted IP
```

For OR, put the alternatives in one validator:

```csharp
tenant.ValidateTenantAccess((http, t) =>
    http.User.HasClaim("tenant_id", t.TenantId.ToString())        // a matching tenant claim …
    || (http.Request.Headers.ContainsKey("X-Admin") && IsInternal(http))); // … OR an internal admin
```

That validator still combines with any others by AND. `HasClaim` compares the claim value as a string, so it does not
read the JSON-array form that `ValidateTenantAccessByClaim` accepts.

### Suspended tenants

Refuse suspended tenants with `ValidateTenantActivity`, not an access validator: it also stops their background
work, jobs and messages ([Suspended and inactive tenants](tenant-stores.md#suspended-and-inactive-tenants)).

## Putting it together

```csharp
builder.Services.AddTenantry<Guid>(tenant =>
{
    tenant.ResolveFromHeader("X-Tenant-Id");     // the tenant the caller asks for
    tenant.UseStore<EfCoreTenantStore>();
    tenant.RequireTenantByDefault();             // every endpoint needs a tenant
    tenant.ValidateTenantAccessByClaim("tenant_id"); // the token must list that tenant
    tenant.ValidateTenantActivity(t => t is AppTenant { IsActive: true }); // and it must be active
});
```

A user whose token lists several tenants picks one with the header, and the validator checks it against all of them,
as in the [`tenantry-api` template](../templates/content/tenantry-api). The
[`Quickstart` sample](../samples/Tenantry.Samples.Quickstart) shows required tenants, chained (AND) validators and
endpoint metadata.
