using Microsoft.AspNetCore.Http;
using Tenantry.AspNetCore.Internal;

namespace Tenantry.AspNetCore;

/// <summary>
/// Resolves the tenant from a claim on the current request principal. A user whose claims of the type list more than
/// one tenant, as repeated claims or a JSON array, resolves no tenant here, and the next resolver runs. A tenant listed
/// twice, such as by two identities that both carry the claim, counts once.
/// </summary>
/// <param name="claimType">The type of the claim that carries the tenant identifier.</param>
public sealed class ClaimTenantResolver(string claimType = "tenant_id") : ITenantResolver
{
    /// <inheritdoc />
    public bool RequiresUser => true;

    /// <inheritdoc />
    public ValueTask<string?> ResolveAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        // A token that lists several tenants names none of them as the one to use. One tenant repeated is still one.
        string? first = null;

        foreach (var id in ClaimTenantIds.Read(context.User, claimType))
        {
            if (first is null)
            {
                first = id;
            }
            else if (!string.Equals(first, id, StringComparison.Ordinal))
            {
                return ValueTask.FromResult<string?>(null);
            }
        }

        return ValueTask.FromResult(first);
    }
}
