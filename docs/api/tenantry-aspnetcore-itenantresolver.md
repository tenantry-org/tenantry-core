# `ITenantResolver` interface

Namespace: `Tenantry.AspNetCore` · Package: `Tenantry.AspNetCore` · [API reference](README.md)

Reads a tenant identifier from an HTTP request: the tenant's id, or a name the tenant store maps to a tenant, such as a subdomain or a host name (see [`ITenantStore<TKey>.FindByIdentifierAsync`](tenantry-itenantstore.md)). Multiple resolvers can be registered; the middleware tries them in registration order and uses the first identifier one returns.

```csharp
public interface ITenantResolver
```

Derived types: [`ClaimTenantResolver`](tenantry-aspnetcore-claimtenantresolver.md), [`HeaderTenantResolver`](tenantry-aspnetcore-headertenantresolver.md), [`HostTenantResolver`](tenantry-aspnetcore-hosttenantresolver.md), [`QueryStringTenantResolver`](tenantry-aspnetcore-querystringtenantresolver.md), [`RouteValueTenantResolver`](tenantry-aspnetcore-routevaluetenantresolver.md), [`SubdomainTenantResolver`](tenantry-aspnetcore-subdomaintenantresolver.md).

## Properties

### `RequiresUser`

Whether this resolver reads the signed-in user (`User`), so it can run only after authentication.

```csharp
bool RequiresUser { get; }
```

Value: `bool`

With `app.UseTenantResolution()`, resolution stops at the first such resolver until authentication has run, so a resolver added after it, such as a header one, never wins over it. A resolver that wraps another returns the other's value. If this wrongly returns [false](https://learn.microsoft.com/dotnet/csharp/language-reference/builtin-types/bool), a client can choose the tenant with a header the user's own tenant should have won over.

## Methods

### `ResolveAsync(HttpContext, CancellationToken)`

Attempts to read a tenant identifier from the current request.

```csharp
ValueTask<string?> ResolveAsync(HttpContext context, CancellationToken cancellationToken = default)
```

Parameters:

- `context` `HttpContext`: The current HTTP context.
- `cancellationToken` `CancellationToken`: Cancellation token.

Returns: `ValueTask<string>`: The identifier, or [null](https://learn.microsoft.com/dotnet/csharp/language-reference/keywords/null) (or an empty string or whitespace) if this resolver cannot determine the tenant from the current request. Return it as the request carries it: the tenant store finds the tenant it names.
