# `RouteValueTenantResolver` class

Namespace: `Tenantry.AspNetCore` · Package: `Tenantry.AspNetCore` · [API reference](README.md)

Resolves the tenant from a route value (e.g. `/api/{tenant}/resource`).

The value is trimmed, as a header's and a query parameter's are, and an empty one names no tenant.

```csharp
public sealed class RouteValueTenantResolver : ITenantResolver
```

Implements [`ITenantResolver`](tenantry-aspnetcore-itenantresolver.md).

## Constructors

### `RouteValueTenantResolver(string)`

Resolves the tenant from a route value (e.g. `/api/{tenant}/resource`).

```csharp
public RouteValueTenantResolver(string routeValueKey = "tenant")
```

Parameters:

- `routeValueKey` `string`: The name of the route value that carries the tenant identifier.

The value is trimmed, as a header's and a query parameter's are, and an empty one names no tenant.

## Properties

### `RequiresUser`

Whether this resolver reads the signed-in user (`User`), so it can run only after authentication.

```csharp
public bool RequiresUser { get; }
```

Value: `bool`

With `app.UseTenantResolution()`, resolution stops at the first such resolver until authentication has run, so a resolver added after it, such as a header one, never wins over it. A resolver that wraps another returns the other's value. If this wrongly returns [false](https://learn.microsoft.com/dotnet/csharp/language-reference/builtin-types/bool), a client can choose the tenant with a header the user's own tenant should have won over.

## Methods

### `ResolveAsync(HttpContext, CancellationToken)`

Attempts to read a tenant identifier from the current request.

```csharp
public ValueTask<string?> ResolveAsync(HttpContext context, CancellationToken cancellationToken = default)
```

Parameters:

- `context` `HttpContext`: The current HTTP context.
- `cancellationToken` `CancellationToken`: Cancellation token.

Returns: `ValueTask<string>`: The identifier, or [null](https://learn.microsoft.com/dotnet/csharp/language-reference/keywords/null) (or an empty string or whitespace) if this resolver cannot determine the tenant from the current request. Return it as the request carries it: the tenant store finds the tenant it names.
