# `QueryStringTenantResolver` class

Namespace: `Tenantry.AspNetCore` · Package: `Tenantry.AspNetCore` · [API reference](README.md)

Resolves the tenant from a query string parameter (e.g. `?tenantId=acme`).

A parameter given more than once names no tenant. For local development and tests only. Do not use it in production: query string parameters are logged, and appear in analytics, CDN caches and browser history.

```csharp
public sealed class QueryStringTenantResolver : ITenantResolver
```

Implements [`ITenantResolver`](tenantry-aspnetcore-itenantresolver.md).

## Constructors

### `QueryStringTenantResolver(string)`

Resolves the tenant from a query string parameter (e.g. `?tenantId=acme`).

```csharp
public QueryStringTenantResolver(string parameterName = "tenantId")
```

Parameters:

- `parameterName` `string`: The name of the query string parameter that carries the tenant identifier.

A parameter given more than once names no tenant. For local development and tests only. Do not use it in production: query string parameters are logged, and appear in analytics, CDN caches and browser history.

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
