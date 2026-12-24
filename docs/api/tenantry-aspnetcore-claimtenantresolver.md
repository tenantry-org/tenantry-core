# `ClaimTenantResolver` class

Namespace: `Tenantry.AspNetCore` · Package: `Tenantry.AspNetCore` · [API reference](README.md)

Resolves the tenant from a claim on the current request principal. A user whose claims of the type list more than one tenant, as repeated claims or a JSON array, resolves no tenant here, and the next resolver runs. A tenant listed twice, such as by two identities that both carry the claim, counts once.

```csharp
public sealed class ClaimTenantResolver : ITenantResolver
```

Implements [`ITenantResolver`](tenantry-aspnetcore-itenantresolver.md).

## Constructors

### `ClaimTenantResolver(string)`

Resolves the tenant from a claim on the current request principal. A user whose claims of the type list more than one tenant, as repeated claims or a JSON array, resolves no tenant here, and the next resolver runs. A tenant listed twice, such as by two identities that both carry the claim, counts once.

```csharp
public ClaimTenantResolver(string claimType = "tenant_id")
```

Parameters:

- `claimType` `string`: The type of the claim that carries the tenant identifier.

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
