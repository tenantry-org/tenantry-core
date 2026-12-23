using Microsoft.AspNetCore.Http;

namespace Tenantry.AspNetCore;

/// <summary>
/// Reads a tenant identifier from an HTTP request: the tenant's id, or a name the tenant store maps to a tenant, such
/// as a subdomain or a host name (see <see cref="ITenantStore{TKey}.FindByIdentifierAsync"/>).
/// Multiple resolvers can be registered; the middleware tries them in registration order
/// and uses the first identifier one returns.
/// </summary>
public interface ITenantResolver
{
    /// <summary>
    /// Whether this resolver reads the signed-in user (<see cref="HttpContext.User"/>), so it can run only after
    /// authentication.
    /// </summary>
    /// <remarks>
    /// With <c>app.UseTenantResolution()</c>, resolution stops at the first such resolver until authentication has run,
    /// so a resolver added after it, such as a header one, never wins over it. A resolver that wraps another returns the
    /// other's value. If this wrongly returns <see langword="false"/>, a client can choose the tenant with a header the
    /// user's own tenant should have won over.
    /// </remarks>
    bool RequiresUser { get; }

    /// <summary>
    /// Attempts to read a tenant identifier from the current request.
    /// </summary>
    /// <param name="context">The current HTTP context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The identifier, or <see langword="null"/> (or an empty string or whitespace) if this resolver cannot determine
    /// the tenant from the current request. Return it as the request carries it: the tenant store finds the tenant it
    /// names.
    /// </returns>
    ValueTask<string?> ResolveAsync(HttpContext context, CancellationToken cancellationToken = default);
}
