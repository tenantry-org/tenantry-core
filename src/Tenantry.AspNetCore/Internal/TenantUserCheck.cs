using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tenantry.AspNetCore.Internal;

/// <summary>
/// The request feature that keeps the access validators' answer true until the endpoint runs: they checked one user, and
/// anything after <c>app.UseTenantry()</c> may sign in another (authorization with a scheme that is not the default, an
/// MVC <c>AuthorizeFilter</c>, the application's own middleware).
/// </summary>
internal abstract class TenantUserCheck
{
    /// <summary>
    /// Whether the request may go on: its user is the one the validators allowed, or they allow the new one too.
    /// Otherwise the request has been rejected, and nothing more may run for it.
    /// </summary>
    public abstract ValueTask<bool> MayContinueAsync(HttpContext context);

    /// <summary>
    /// The same endpoint, checking the user before it runs, or <see langword="null"/> for one that runs nothing.
    /// </summary>
    public static Endpoint? Guard(Endpoint endpoint)
    {
        if (endpoint.RequestDelegate is not { } run)
        {
            return null;
        }

        return ReplacingEndpointFeature.WithDelegate(endpoint, async context =>
        {
            if (await MayRunAsync(context).ConfigureAwait(false))
            {
                await run(context).ConfigureAwait(false);
            }
        });
    }

    /// <summary>Whether the request has no check, or passes it.</summary>
    public static ValueTask<bool> MayRunAsync(HttpContext context) =>
        context.Features.Get<TenantUserCheck>()?.MayContinueAsync(context) ?? ValueTask.FromResult(true);

    /// <summary>
    /// Whether two principals are the same user to a validator. Authenticating again gives a new principal around the
    /// same identities, and every caller who is not signed in and has no claims is the same.
    /// </summary>
    public static bool IsSameUser(ClaimsPrincipal validated, ClaimsPrincipal current) =>
        ReferenceEquals(validated, current) ||
        validated.Identities.SequenceEqual(current.Identities) ||
        (!IsSignedInOrHasClaims(validated) && !IsSignedInOrHasClaims(current));

    public static bool IsSignedInOrHasClaims(ClaimsPrincipal user) =>
        user.Identities.Any(identity => identity.IsAuthenticated) || user.Claims.Any();
}

/// <summary>
/// Signs the request in with the schemes its endpoint's authorization policy names, as the authorization middleware
/// will, so the claim resolvers and the access validators see the user the endpoint runs as.
/// </summary>
internal sealed class EndpointUserAuthentication
{
    // By metadata, which an endpoint keeps when a Tenantry middleware replaces what it runs.
    private readonly ConditionalWeakTable<EndpointMetadataCollection, Schemes> _cache = [];

    /// <summary>
    /// Sets the request's user as the endpoint's policy asks. Does nothing without a policy that names schemes, or when
    /// the authorization middleware has already run.
    /// </summary>
    public async ValueTask AuthenticateAsync(HttpContext context)
    {
        if (context.GetEndpoint() is not { } endpoint ||
            context.Items.ContainsKey(AuthorizationMarkers.MiddlewareRan) ||
            context.RequestServices.GetService<IAuthorizationPolicyProvider>() is not { } policies ||
            context.RequestServices.GetService<IPolicyEvaluator>() is not { } evaluator)
        {
            return;
        }

        if (!_cache.TryGetValue(endpoint.Metadata, out var schemes))
        {
            var policy = await AuthorizationPolicy.CombineAsync(
                policies,
                endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
                endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>()).ConfigureAwait(false);
            schemes = new Schemes(policy is { AuthenticationSchemes.Count: > 0 } ? policy : null);

            if (policies.AllowsCachingPolicies)
            {
                _cache.TryAdd(endpoint.Metadata, schemes);
            }
        }

        if (schemes.Policy is { } named)
        {
            await evaluator.AuthenticateAsync(named, context).ConfigureAwait(false);
        }
    }

    // The policy, when it names schemes.
    private sealed record Schemes(AuthorizationPolicy? Policy);
}

/// <summary>Adds the user check to MVC, whose authorization filters can sign in another user inside the endpoint.</summary>
internal sealed class TenantUserCheckMvcOptions : IConfigureOptions<MvcOptions>
{
    public void Configure(MvcOptions options)
    {
        options.Filters.Add(new AfterAuthorizationFilters());
        options.Filters.Add(new AfterPageFilters());
    }

    // The first resource filter: it runs after every authorization filter, and before anything they protect.
    private sealed class AfterAuthorizationFilters : IAsyncResourceFilter, IOrderedFilter
    {
        public int Order => int.MinValue;

        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            // [RequireTenant] on a controller or page adds nothing to the endpoint that could check this earlier.
            if (!TenantRequirement.RefusesWithoutTenantry(context.HttpContext) &&
                await TenantUserCheck.MayRunAsync(context.HttpContext).ConfigureAwait(false))
            {
                await next().ConfigureAwait(false);
            }
            else
            {
                context.Result = new EmptyResult();
            }
        }
    }

    // The last page filter: ASP.NET Core's documentation authorizes a single page handler in a page filter.
    private sealed class AfterPageFilters : IAsyncPageFilter, IOrderedFilter
    {
        public int Order => int.MaxValue;

        public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

        public async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
        {
            if (await TenantUserCheck.MayRunAsync(context.HttpContext).ConfigureAwait(false))
            {
                await next().ConfigureAwait(false);
            }
            else
            {
                context.Result = new EmptyResult();
            }
        }
    }
}
