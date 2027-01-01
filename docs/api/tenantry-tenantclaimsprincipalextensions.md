# `TenantClaimsPrincipalExtensions` class

Namespace: `Tenantry` · Package: `Tenantry.AspNetCore` · [API reference](README.md)

Records the tenant a user signed in to in the user's claims.

```csharp
public static class TenantClaimsPrincipalExtensions
```

## Methods

### `SetTenantClaim<TKey>(ClaimsPrincipal, TKey, string)`

Makes `tenantId` the only tenant the user's claims name: removes every claim of the type, in upper or lower case, from all of the user's identities, whoever issued it, and adds one.

```csharp
public static void SetTenantClaim<TKey>(this ClaimsPrincipal user, TKey tenantId, string claimType = "tenant_id") where TKey : IEquatable<TKey>, IParsable<TKey>
```

Type parameters:

- `TKey`: The tenant identifier type.

Parameters:

- `user` `ClaimsPrincipal`: The user, as the identity provider signed them in.
- `tenantId` `TKey`: The tenant the user signed in to.
- `claimType` `string`: The claim type that `ValidateTenantAccessByClaim` checks.

Exceptions:

- `ArgumentException`: `tenantId` is the key type's default value, which no tenant has, or `claimType` is empty.
- `InvalidOperationException`: The user has no authenticated identity to add the claim to.

Call it as a remote sign-in ends, in the scheme's `OnTicketReceived` event, before `ValidateTenantAccessByClaim` reads the claims. A tenant that runs its own identity provider decides what that provider's tokens say, so a tenant claim it issued must not be kept: it could name another tenant.
