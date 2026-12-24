using Tenantry.AspNetCore;
using Tenantry.AspNetCore.Internal;

namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// Extension methods for applying Tenantry endpoint metadata.
/// </summary>
public static class TenantryEndpointConventionBuilderExtensions
{
    /// <summary>
    /// Requires Tenantry to resolve a tenant for the endpoint.
    /// </summary>
    /// <typeparam name="TBuilder">The endpoint convention builder type.</typeparam>
    /// <param name="builder">The endpoint, or group of endpoints, to configure.</param>
    /// <returns>The same <paramref name="builder"/> for chaining.</returns>
    /// <remarks>
    /// <para>
    /// With both this and <c>AllowMissingTenant</c> on an endpoint, the one added last wins. A
    /// <see cref="RequireTenantAttribute"/> or <see cref="AllowMissingTenantAttribute"/> on a controller, action, Razor
    /// Page, Razor component or hub wins over it, so on <c>MapControllers()</c> and the like it applies to those without
    /// one.
    /// </para>
    /// <para>
    /// A request that reaches the endpoint without passing <c>app.UseTenantry()</c>, in another branch of the pipeline or
    /// because the endpoint short-circuits, gets <c>500</c>, and log event 1017 says why.
    /// </para>
    /// </remarks>
    public static TBuilder RequireTenant<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new RequireTenantAttribute());
        TenantRequirement.Enforce(builder);
        return builder;
    }

    /// <summary>
    /// Allows the endpoint to execute without a resolved tenant, even when tenant resolution is required by default.
    /// </summary>
    /// <typeparam name="TBuilder">The endpoint convention builder type.</typeparam>
    /// <param name="builder">The endpoint, or group of endpoints, to configure.</param>
    /// <returns>The same <paramref name="builder"/> for chaining.</returns>
    /// <remarks>
    /// With both this and <c>RequireTenant</c> on an endpoint, the one added last wins. A
    /// <see cref="RequireTenantAttribute"/> or <see cref="AllowMissingTenantAttribute"/> on a controller, action, Razor
    /// Page, Razor component or hub wins over it, so on <c>MapControllers()</c> and the like it applies to those without
    /// one.
    /// </remarks>
    public static TBuilder AllowMissingTenant<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new AllowMissingTenantAttribute());
        return builder;
    }
}
