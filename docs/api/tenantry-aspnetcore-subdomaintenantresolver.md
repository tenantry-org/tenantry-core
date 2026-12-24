# `SubdomainTenantResolver` class

Namespace: `Tenantry.AspNetCore` · Package: `Tenantry.AspNetCore` · [API reference](README.md)

Resolves the tenant from the subdomain of the request host. For example, `acme.app.example.com` resolves to `acme`.

Without [`SubdomainTenantResolverOptions.BaseDomains`](tenantry-aspnetcore-subdomaintenantresolveroptions.md), the first label of a host with at least three labels is the tenant: `acme.example.com` resolves to `acme`, and `example.com`, `localhost` and `acme.localhost` resolve nothing. With them, only a host of exactly one label followed by a base domain resolves: with `example.com`, `acme.example.com` resolves to `acme`, while `example.com`, `other.org` and `x.acme.example.com` resolve nothing.

A subdomain in [`SubdomainTenantResolverOptions.IgnoredSubdomains`](tenantry-aspnetcore-subdomaintenantresolveroptions.md) (`www` by default) and a host that is an IP address resolve nothing. The subdomain is returned in lower case, as host names are compared without regard to case, and an international domain name is compared and returned in its ASCII form (`xn--…`).

```csharp
public sealed class SubdomainTenantResolver : ITenantResolver
```

Implements [`ITenantResolver`](tenantry-aspnetcore-itenantresolver.md).

## Constructors

### `SubdomainTenantResolver()`

Creates a resolver with the default options.

```csharp
public SubdomainTenantResolver()
```

### `SubdomainTenantResolver(SubdomainTenantResolverOptions)`

Creates a resolver with the given options, copied when it is created.

```csharp
public SubdomainTenantResolver(SubdomainTenantResolverOptions options)
```

Parameters:

- `options` [`SubdomainTenantResolverOptions`](tenantry-aspnetcore-subdomaintenantresolveroptions.md): The base domains and the subdomains to ignore.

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
