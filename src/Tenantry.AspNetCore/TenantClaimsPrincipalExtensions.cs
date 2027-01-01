using System.Security.Claims;

// Beside ITenantContext, which code that signs a user in already uses.
// ReSharper disable once CheckNamespace
namespace Tenantry;

/// <summary>
/// Records the tenant a user signed in to in the user's claims.
/// </summary>
public static class TenantClaimsPrincipalExtensions
{
    /// <summary>
    /// Makes <paramref name="tenantId"/> the only tenant the user's claims name: removes every claim of the type,
    /// in upper or lower case, from all of the user's identities, whoever issued it, and adds one.
    /// </summary>
    /// <typeparam name="TKey">The tenant identifier type.</typeparam>
    /// <param name="user">The user, as the identity provider signed them in.</param>
    /// <param name="tenantId">The tenant the user signed in to.</param>
    /// <param name="claimType">The claim type that <c>ValidateTenantAccessByClaim</c> checks.</param>
    /// <remarks>
    /// Call it as a remote sign-in ends, in the scheme's <c>OnTicketReceived</c> event, before
    /// <c>ValidateTenantAccessByClaim</c> reads the claims. A tenant that runs its own identity provider decides what that
    /// provider's tokens say, so a tenant claim it issued must not be kept: it could name another tenant.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="tenantId"/> is the key type's default value, which no tenant has, or
    /// <paramref name="claimType"/> is empty.
    /// </exception>
    /// <exception cref="InvalidOperationException">The user has no authenticated identity to add the claim to.</exception>
    public static void SetTenantClaim<TKey>(this ClaimsPrincipal user, TKey tenantId, string claimType = "tenant_id")
        where TKey : IEquatable<TKey>, IParsable<TKey>
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimType);

        if (TenantIds.IsReserved(tenantId))
        {
            throw new ArgumentException("The default value of the key type names no tenant.", nameof(tenantId));
        }

        var signedIn = user.Identities.FirstOrDefault(identity => identity.IsAuthenticated)
            ?? throw new InvalidOperationException("The user is not signed in, so there is no identity to add the tenant to.");

        foreach (var identity in user.Identities)
        {
            // Not identity.FindAll, which the case-sensitive identity OpenID Connect signs in with overrides: a claim it
            // leaves, such as TENANT_ID, counts as the tenant's once a cookie has stored the user, as the identity read back
            // from it ignores case.
            foreach (var claim in identity.Claims
                         .Where(claim => string.Equals(claim.Type, claimType, StringComparison.OrdinalIgnoreCase))
                         .ToList())
            {
                identity.RemoveClaim(claim);
            }
        }

        signedIn.AddClaim(new Claim(claimType, TenantIds.Format(tenantId)));
    }
}
