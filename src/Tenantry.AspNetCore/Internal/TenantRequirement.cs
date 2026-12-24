using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tenantry.AspNetCore.Internal;

/// <summary>
/// Whether an endpoint says it needs a tenant. What its code says, on the action and then on the class, wins over a
/// convention on the call that mapped it, and a derived class or override wins over what it derives from.
/// </summary>
internal static class TenantRequirement
{
    // By metadata, which an endpoint keeps when a Tenantry middleware replaces what it runs.
    private static readonly ConditionalWeakTable<EndpointMetadataCollection, Declaration> Declared = [];

    /// <summary>What the endpoint declares, or <see langword="null"/> when it declares nothing.</summary>
    public static bool? Of(Endpoint endpoint) =>
        Declared.GetValue(endpoint.Metadata, static metadata => new(Read(metadata))).Required;

    /// <summary>
    /// Whether the endpoint requires a tenant, and the request reached it without <c>app.UseTenantry()</c>. It must not
    /// run: the response is then a 500, and the reason is logged.
    /// </summary>
    public static bool RefusesWithoutTenantry(HttpContext context)
    {
        if (context.Features.Get<TenantResolutionFeature>() is not null ||
            context.GetEndpoint() is not { } endpoint ||
            Of(endpoint) is not true)
        {
            return false;
        }

        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(TenantResolutionLog.Category);
        TenantResolutionLog.RequiredTenantWithoutTenantry(
            logger, endpoint.DisplayName ?? "(unnamed endpoint)", context.Request.Method, context.Request.Path);
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        return true;
    }

    /// <summary>Makes an endpoint that ends up requiring a tenant refuse a request <c>app.UseTenantry()</c> did not see.</summary>
    public static void Enforce(IEndpointConventionBuilder builder)
    {
        try
        {
            builder.Finally(static endpoint =>
            {
                if (endpoint.RequestDelegate is { } run)
                {
                    endpoint.RequestDelegate = context => RefusesWithoutTenantry(context) ? Task.CompletedTask : run(context);
                }
            });
        }
        catch (NotImplementedException)
        {
            // The interface's default: a convention builder of another library that has no final step to add to.
        }
    }

    private static bool? Read(EndpointMetadataCollection metadata)
    {
        // A descriptor's own list has the attributes on its code, and what application model conventions added to it.
        // A convention on MapControllers() or MapRazorPages() is only in the endpoint's metadata, after them.
        if (metadata.GetMetadata<ActionDescriptor>() is { } action)
        {
            var onCode = action switch
            {
                ControllerActionDescriptor controller => On(controller.MethodInfo) ?? On(controller.ControllerTypeInfo),
                CompiledPageActionDescriptor page => On(page.HandlerTypeInfo) ?? On(page.PageTypeInfo),
                _ => null,
            };

            if ((onCode ?? Last(action.EndpointMetadata)) is { } declared)
            {
                return declared;
            }
        }

        return On(metadata.GetMetadata<HubMetadata>()?.HubType)
            ?? On(metadata.GetMetadata<ComponentTypeMetadata>()?.Type)
            ?? Last(metadata);
    }

    // An override's attributes come before those of the method it overrides.
    private static bool? On(MethodInfo method) =>
        On((MemberInfo)method) ?? First(Attribute.GetCustomAttributes(method, inherit: true));

    private static bool? On(Type? type)
    {
        for (; type is not null; type = type.BaseType)
        {
            if (On((MemberInfo)type) is { } declared)
            {
                return declared;
            }
        }

        return null;
    }

    // With both on one declaration, it requires a tenant.
    private static bool? On(MemberInfo member)
    {
        if (member.IsDefined(typeof(RequireTenantAttribute), inherit: false))
        {
            return true;
        }

        return member.IsDefined(typeof(AllowMissingTenantAttribute), inherit: false) ? false : null;
    }

    private static bool? First(IEnumerable<object> metadata) =>
        metadata.Select(Says).FirstOrDefault(says => says is not null);

    private static bool? Last(IEnumerable<object> metadata) =>
        metadata.Select(Says).LastOrDefault(says => says is not null);

    private static bool? Says(object metadata) => metadata switch
    {
        RequireTenantAttribute => true,
        AllowMissingTenantAttribute => false,
        _ => null,
    };

    private sealed class Declaration(bool? required)
    {
        public bool? Required { get; } = required;
    }
}
