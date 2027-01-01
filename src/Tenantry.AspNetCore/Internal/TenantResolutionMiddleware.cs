using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tenantry.AspNetCore.Internal;

/// <summary>
/// Resolves the current tenant from the HTTP request and makes it current for the rest of the pipeline.
/// </summary>
/// <typeparam name="TKey">
/// The tenant identifier type. Must implement <see cref="IEquatable{T}"/> and <see cref="IParsable{T}"/>.
/// </typeparam>
/// <remarks>
/// <para>
/// Registered via <c>app.UseTenantry()</c>. Resolvers, created in the request's scope, are tried in registration
/// order, and the first identifier one returns is looked up with <see cref="ITenantLookup{TKey}"/> (through
/// the cache, with <c>CacheTenants</c>). <see cref="ITenantActivity{TKey}"/> must find the tenant active, and the
/// access validators, also from the request's scope, must all allow it. The tenant is then current for the rest of the request, which is tagged <c>tenant.id</c> and logged with a
/// <c>TenantId</c> scope.
/// </para>
/// <para>
/// An endpoint that needs a tenant rejects a request without a usable one, with the status code from
/// <see cref="TenantResolutionOptions{TKey}"/> and, when an <see cref="IProblemDetailsService"/> is registered, a
/// problem details body. Any other endpoint runs without a tenant: a request whose identifier names no tenant, or names
/// one an access validator refuses, is treated as one without an identifier, so it tells a caller nothing about which
/// tenants exist. With <c>app.UseTenantResolution()</c>, a signed-in request whose tenant was current during
/// authentication, and that an access validator refuses, is rejected on every endpoint.
/// </para>
/// <para>
/// The validators check the user the endpoint runs as: one whose authorization policy names authentication schemes is
/// authenticated with them first (<see cref="EndpointUserAuthentication"/>), and a user signed in later is checked again
/// before the endpoint runs (<see cref="TenantUserCheck"/>).
/// </para>
/// </remarks>
internal sealed class TenantResolutionMiddleware<TKey> where TKey : IEquatable<TKey>, IParsable<TKey>
{
    private readonly RequestDelegate _next;
    private readonly ITenantContextSetter<TKey> _tenantContext;
    private readonly TenantResolutionOptions<TKey> _options;
    private readonly TenantResolutionMetrics _metrics;
    private readonly ILogger _logger;
    private readonly TenantRequestResolution<TKey> _resolution;
    private readonly TenantRequestMetricsOptions<TKey> _requestMetrics;
    private readonly EndpointUserAuthentication _endpointUser = new();
    private int _warnedBeforeRouting;
    private int _warnedBeforeAuthentication;

    public TenantResolutionMiddleware(
        RequestDelegate next,
        TenantRequestResolution<TKey> resolution,
        ITenantContextSetter<TKey> tenantContext,
        IOptions<TenantResolutionOptions<TKey>> options,
        TenantResolutionMetrics metrics,
        IOptions<TenantRequestMetricsOptions<TKey>> requestMetrics,
        ILoggerFactory loggerFactory)
    {
        _next = next;
        _resolution = resolution;
        _tenantContext = tenantContext;
        _options = options.Value;
        _metrics = metrics;
        _requestMetrics = requestMetrics.Value;
        _logger = loggerFactory.CreateLogger(TenantResolutionLog.Category);
    }

    /// <summary>
    /// Attempts to resolve and set the current tenant, then continues the pipeline.
    /// </summary>
    public async Task InvokeAsync(HttpContext context)
    {
        // Authorization that ran after app.UseTenantResolution() made the tenant current, and before the access
        // validators checked it, ran on a tenant the caller may not use, and may have let the request through.
        if (context.Features.Get<EarlyTenantResolution<TKey>>() is { Completed: false, AuthorizedBefore: false } &&
            context.Items.ContainsKey(AuthorizationMarkers.MiddlewareRan))
        {
            TenantResolutionLog.AuthorizationBeforeTenantry(_logger, context.Request.Method, context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return;
        }

        context.Features.Set(TenantResolutionFeature.Instance);
        context.Features.Set<TenantUserCheck>(null);

        // Captured first: the resolution's own activity is the current one while it runs.
        var requestActivity = Activity.Current;
        var endpoint = context.GetEndpoint();
        var early = context.Features.Get<EarlyTenantResolution<TKey>>();
        var resolution = early is not null
            ? await CompleteAsync(context, early).ConfigureAwait(false)
            : await ResolveForEndpointUserAsync(context).ConfigureAwait(false);

        // A user signed in while app.UseTenantResolution() made a tenant current that the validators now refuse was
        // authenticated as that tenant: events and claims transformations may have given it the tenant's claims.
        // Nothing may run with it, so the request is refused, whether or not the endpoint requires a tenant. A caller
        // that is not signed in and has no claims has nothing to carry over, and is treated as before.
        if (early is { Resolution.Result: ResolutionResult.Resolved } &&
            resolution.Result == ResolutionResult.AccessDenied &&
            TenantUserCheck.IsSignedInOrHasClaims(context.User))
        {
            early.RefusedSignedIn = true;
        }

        var required = IsTenantRequired(context, endpoint) || early is { RefusedSignedIn: true };

        RecordResult(endpoint, required, resolution.Result);

        if (resolution is { Tenant: { } tenant, Result: ResolutionResult.Resolved })
        {
            await NextAsTenantAsync(context, tenant, requestActivity, endpoint is null, resolution).ConfigureAwait(false);
            return;
        }

        // A tenant app.UseTenantResolution() made current, and the access validators then refused, is not current for the
        // rest of the request.
        using var noTenant = _tenantContext.HasTenant ? _tenantContext.MakeNoTenantCurrent() : null;

        if (resolution is { Result: ResolutionResult.AccessDenied or ResolutionResult.Inactive, Tenant: { } refused })
        {
            LogRefused(context, resolution.Result, refused);
        }

        if (required)
        {
            if (early is { RefusedSignedIn: true })
            {
                await SignOutLocalSchemesAsync(context).ConfigureAwait(false);
            }

            await RejectAsync(context, resolution).ConfigureAwait(false);
            return;
        }

        LogContinuingWithoutTenant(context, resolution.Result);
        await NextAsync(context, endpoint is null, resolution).ConfigureAwait(false);
    }

    // Before routing, whether the request is rejected is known only once routing has chosen its endpoint.
    private void RecordResult(Endpoint? endpoint, bool required, ResolutionResult result)
    {
        if (endpoint is not null || required || result == ResolutionResult.Resolved)
        {
            _metrics.Record(result, rejected: required && result != ResolutionResult.Resolved);
        }
    }

    // Tags the request with the tenant and runs the rest of the pipeline while it is current.
    private async Task NextAsTenantAsync(
        HttpContext context,
        ITenantDescriptor<TKey> tenant,
        Activity? requestActivity,
        bool endpointWasNull,
        TenantResolution<TKey> resolution)
    {
        var tenantId = TenantIds.Format(tenant.TenantId);
        requestActivity?.SetTag(TenantTelemetry.TenantIdTag, tenantId);

        if (_requestMetrics.Enabled)
        {
            TagRequestMetrics(context, tenant, tenantId);
        }

        using var current = _tenantContext.MakeCurrent(tenant);
        using var logScope = _logger.BeginScope(TenantTelemetry.CreateLogScope(tenantId));

        TenantResolutionLog.TenantResolved(_logger, tenantId, context.Request.Method, context.Request.Path);

        if (_options.OnResolved is { } onResolved)
        {
            await onResolved(new TenantResolvedContext<TKey> { HttpContext = context, Tenant = tenant }).ConfigureAwait(false);
        }

        if (ChecksUser(resolution))
        {
            context.Features.Set<TenantUserCheck>(new UserCheck(this, context.User, tenant, resolution));

            if (context.GetEndpoint() is { } endpoint && TenantUserCheck.Guard(endpoint) is { } guarded)
            {
                context.SetEndpoint(guarded);
            }
        }

        await NextAsync(context, endpointWasNull, resolution).ConfigureAwait(false);
    }

    // Without validators, any user may use a tenant that the request itself names. One read from the user is the tenant of
    // that user alone.
    private bool ChecksUser(TenantResolution<TKey> resolution) =>
        _resolution.HasValidators || resolution.UserResolver is not null;

    private void LogRefused(HttpContext context, ResolutionResult result, ITenantDescriptor<TKey> refused)
    {
        // A signed-in user without a name claim is named by its identifier, and is never logged as anonymous.
        var user = context.User.Identity?.Name
            ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? context.User.FindFirstValue("sub")
            ?? (context.User.Identities.Any(identity => identity.IsAuthenticated) ? "(unnamed)" : "(anonymous)");
        var refusedId = TenantIds.Format(refused.TenantId);

        if (result == ResolutionResult.Inactive)
        {
            TenantResolutionLog.TenantInactive(_logger, context.Request.Method, context.Request.Path, user, refusedId);
        }
        else
        {
            TenantResolutionLog.TenantAccessDenied(_logger, context.Request.Method, context.Request.Path, user, refusedId);
        }
    }

    private void LogContinuingWithoutTenant(HttpContext context, ResolutionResult result)
    {
        switch (result)
        {
            case ResolutionResult.Missing:
                TenantResolutionLog.NoTenantIdentifier(_logger, context.Request.Method, context.Request.Path);
                break;
            case ResolutionResult.NotFound:
                TenantResolutionLog.ContinuingWithoutTenant(_logger, context.Request.Method, context.Request.Path, "names no tenant");
                break;
            case ResolutionResult.Inactive:
                TenantResolutionLog.ContinuingWithoutTenant(
                    _logger,
                    context.Request.Method,
                    context.Request.Path,
                    "names a tenant that is not active");
                break;
            default:
                TenantResolutionLog.ContinuingWithoutTenant(
                    _logger,
                    context.Request.Method,
                    context.Request.Path,
                    "names a tenant the request may not use");
                break;
        }
    }

    private async ValueTask<TenantResolution<TKey>> ResolveForEndpointUserAsync(HttpContext context)
    {
        await _endpointUser.AuthenticateAsync(context).ConfigureAwait(false);
        return await _resolution.ResolveAsync(context, beforeAuthentication: false).ConfigureAwait(false);
    }

    // Before authentication, app.UseTenantResolution() found what it could: the access validators, and the claim
    // resolvers when nothing else named a tenant, run now that the user is known.
    private async ValueTask<TenantResolution<TKey>> CompleteAsync(HttpContext context, EarlyTenantResolution<TKey> early)
    {
        early.Completed = true;
        var resolution = early.Resolution;

        if (resolution.Result == ResolutionResult.Missing)
        {
            return await ResolveForEndpointUserAsync(context).ConfigureAwait(false);
        }

        // An inactive tenant is checked too, so a caller the validators refuse is denied access whatever its state.
        if (resolution is not { Result: ResolutionResult.Resolved or ResolutionResult.Inactive, Tenant: { } tenant })
        {
            return resolution;
        }

        // The user the default scheme signed in while the tenant was current is checked even when the endpoint's own
        // scheme then replaces it: its cookie may have been renewed as the tenant's.
        var defaultUser = context.User;
        var allowed = TenantUserCheck.IsSignedInOrHasClaims(defaultUser)
            ? await _resolution.ValidateAsync(context, tenant).ConfigureAwait(false)
            : (bool?)null;

        if (allowed is not false)
        {
            await _endpointUser.AuthenticateAsync(context).ConfigureAwait(false);

            if (allowed is null || !TenantUserCheck.IsSameUser(defaultUser, context.User))
            {
                allowed = await _resolution.ValidateAsync(context, tenant).ConfigureAwait(false);
            }
        }

        return allowed is true ? resolution : resolution with { Result = ResolutionResult.AccessDenied };
    }

    // Refuses a request whose user changed, after the tenant was current, to one the access validators do not allow or, for
    // a tenant read from the user, one who names another. The
    // endpoint, and what authorized the request, were chosen for the tenant, so it does not run without it instead.
    private async ValueTask RefuseChangedUserAsync(
        HttpContext context,
        ITenantDescriptor<TKey> tenant,
        TenantResolution<TKey> resolution)
    {
        using var noTenant = _tenantContext.MakeNoTenantCurrent();
        _metrics.Record(ResolutionResult.AccessDenied, rejected: true);
        LogRefused(context, ResolutionResult.AccessDenied, tenant);

        if (context.Features.Get<EarlyTenantResolution<TKey>>() is { } early &&
            TenantUserCheck.IsSignedInOrHasClaims(context.User))
        {
            early.RefusedSignedIn = true;
            await SignOutLocalSchemesAsync(context).ConfigureAwait(false);
        }

        await RejectAsync(context, resolution with { Result = ResolutionResult.AccessDenied }).ConfigureAwait(false);
    }

    // Runs the rest of the pipeline, then looks for what the request needed and only had later.
    // Before routing, a request without a tenant still fails closed: an endpoint routing chooses that requires one is
    // replaced by one that rejects the request. One with a tenant has its endpoint check the user before it runs.
    // An endpoint chosen after an earlier one (URL rewriting, an error page run again) is treated the same way.
    private async Task NextAsync(HttpContext context, bool endpointWasNull, TenantResolution<TKey> resolution)
    {
        ReplacingEndpointFeature? routed = null;
        IEndpointFeature? previous = null;

        var resolved = resolution.Result == ResolutionResult.Resolved;

        if (!resolved || ChecksUser(resolution))
        {
            previous = context.Features.Get<IEndpointFeature>();
            routed = new ReplacingEndpointFeature(previous, chosen => (resolved, IsTenantRequired(context, chosen)) switch
            {
                (true, _) => TenantUserCheck.Guard(chosen),
                (false, true) => RejectingEndpoint(chosen, resolution),
                _ => null,
            });
            context.Features.Set<IEndpointFeature>(routed);
        }

        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            if (routed is not null)
            {
                context.Features.Set(previous);

                if (previous is null)
                {
                    context.SetEndpoint(routed.Endpoint);
                }

                if (endpointWasNull && !resolved)
                {
                    _metrics.Record(resolution.Result, routed.Replaced);
                }
            }
        }

        await WarnIfTooEarlyAsync(context, endpointWasNull, resolution).ConfigureAwait(false);
    }

    // Logs, once each, that this middleware ran before what it needed: an endpoint routing chose after it, or a user the
    // authentication middleware signed in after it (that sets IAuthenticationFeature on every request it runs for, so a
    // user signed in later by other code, such as authorization with a scheme that is not the default, is not mistaken
    // for it).
    private async ValueTask WarnIfTooEarlyAsync(HttpContext context, bool endpointWasNull, TenantResolution<TKey> resolution)
    {
        if (endpointWasNull &&
            Volatile.Read(ref _warnedBeforeRouting) == 0 &&
            context.GetEndpoint() is { } endpoint &&
            (HasTenantMetadata(endpoint) ||
             (resolution.MissedResolvers is not null &&
              await resolution.ResolvesNowAsync(context, resolver => resolver is RouteValueTenantResolver).ConfigureAwait(false))) &&
            Interlocked.Exchange(ref _warnedBeforeRouting, 1) == 0)
        {
            TenantResolutionLog.TenantryBeforeRouting(_logger, endpoint.DisplayName ?? "(unnamed endpoint)");
        }

        if (resolution.MissedResolvers is not null &&
            Volatile.Read(ref _warnedBeforeAuthentication) == 0 &&
            context.Features.Get<IAuthenticationFeature>() is not null &&
            context.User.Identity?.IsAuthenticated == true &&
            await resolution.ResolvesNowAsync(context, resolver => resolver.RequiresUser).ConfigureAwait(false) &&
            Interlocked.Exchange(ref _warnedBeforeAuthentication, 1) == 0)
        {
            TenantResolutionLog.TenantryBeforeAuthentication(_logger, context.Request.Method, context.Request.Path);
        }
    }

    // A scheme that signed the refused user in may keep it on the server (a cookie's SessionStore) and renew it as the
    // response starts, which the cookies restored then cannot undo. The scheme that authenticated the request may be a
    // remote one over a cookie (OpenID Connect as the default), so every scheme that signs out locally is signed out:
    // its handler renews nothing, and a stored session is removed. A remote scheme would start a sign-out at the
    // identity provider, and a policy scheme forwards to one of the others, so neither is. The cookies the sign-outs
    // delete are dropped with the others the response would have set. A failed sign-out is logged, and the others
    // and the rejection still happen.
    private async Task SignOutLocalSchemesAsync(HttpContext context)
    {
        if (context.RequestServices.GetService<IAuthenticationSchemeProvider>() is not { } schemes)
        {
            return;
        }

        // A cookie scheme signed out on its LogoutPath redirects to the request's ReturnUrl: the rejection replaces the
        // status, and this the redirect's location. It also sets the cache headers, which would tell the caller that the
        // tenant exists: the response for an unknown tenant signs nobody out.
        var headers = context.Response.Headers;
        var (location, cacheControl, pragma, expires) =
            (headers.Location, headers.CacheControl, headers.Pragma, headers.Expires);

        foreach (var scheme in await schemes.GetAllSchemesAsync().ConfigureAwait(false))
        {
            if (!typeof(IAuthenticationSignOutHandler).IsAssignableFrom(scheme.HandlerType) ||
                typeof(IAuthenticationRequestHandler).IsAssignableFrom(scheme.HandlerType) ||
                typeof(PolicySchemeHandler).IsAssignableFrom(scheme.HandlerType))
            {
                continue;
            }

            try
            {
                await context.SignOutAsync(scheme.Name).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                TenantResolutionLog.SignOutFailed(
                    _logger, exception, scheme.Name, context.Request.Method, context.Request.Path);
            }
        }

        (headers.Location, headers.CacheControl, headers.Pragma, headers.Expires) =
            (location, cacheControl, pragma, expires);
    }

    // Keeps the endpoint's metadata, so authorization and the rest of the pipeline treat the request as before.
    private Endpoint RejectingEndpoint(Endpoint endpoint, TenantResolution<TKey> resolution)
    {
        return ReplacingEndpointFeature.WithDelegate(endpoint, context => RejectAsync(context, resolution));
    }

    // The user the validators allowed, or the tenant was read from, and that tenant.
    private sealed class UserCheck(
        TenantResolutionMiddleware<TKey> middleware,
        ClaimsPrincipal user,
        ITenantDescriptor<TKey> tenant,
        TenantResolution<TKey> resolution) : TenantUserCheck
    {
        private ClaimsPrincipal _allowed = user;

        public override async ValueTask<bool> MayContinueAsync(HttpContext context)
        {
            if (IsSameUser(_allowed, context.User))
            {
                return true;
            }

            if (await resolution.IsStillNamedAsync(context).ConfigureAwait(false) &&
                await middleware._resolution.ValidateAsync(context, tenant).ConfigureAwait(false))
            {
                _allowed = context.User;
                return true;
            }

            await middleware.RefuseChangedUserAsync(context, tenant, resolution).ConfigureAwait(false);
            return false;
        }
    }

    private static bool HasTenantMetadata(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<RequireTenantAttribute>() is not null ||
        endpoint.Metadata.GetMetadata<AllowMissingTenantAttribute>() is not null;

    private void TagRequestMetrics(HttpContext context, ITenantDescriptor<TKey> tenant, string tenantId)
    {
        // ASP.NET Core adds the feature only while something listens to the metric.
        if (context.Features.Get<IHttpMetricsTagsFeature>() is not { } metrics)
        {
            return;
        }

        var value = _requestMetrics.GetTagValue is { } getTagValue ? getTagValue(tenant) : tenantId;

        // A request the pipeline runs again (UseExceptionHandler("/error"), UseStatusCodePagesWithReExecute) is resolved
        // twice with the same feature.
        if (value is not null && !metrics.Tags.Any(tag => tag.Key == TenantTelemetry.TenantIdTag))
        {
            metrics.Tags.Add(new KeyValuePair<string, object?>(TenantTelemetry.TenantIdTag, value));
        }
    }

    // The default is for the endpoints a client asks for. The page an exception handler or the status code pages run for a
    // failed request must report that failure, so it needs a tenant only if its endpoint says so.
    private bool IsTenantRequired(HttpContext context, Endpoint? endpoint) =>
        (endpoint is null ? null : TenantRequirement.Of(endpoint)) ??
        (_options.RequireTenantByDefault && !IsReExecuted(context));

    private static bool IsReExecuted(HttpContext context) =>
        context.Features.Get<IExceptionHandlerFeature>() is not null ||
        context.Features.Get<IStatusCodeReExecuteFeature>() is not null;

    private async Task RejectAsync(HttpContext context, TenantResolution<TKey> resolution)
    {
        var request = context.Request;

        // With access validators, a tenant that does not exist gets the same response as one the caller may not
        // use, so a caller cannot find out which tenants exist. An inactive tenant gets that response too, with its own
        // status code, so only an application that changes the status tells a caller the tenant is suspended.
        var (statusCode, title, detail) = resolution.Result switch
        {
            ResolutionResult.Missing => (_options.MissingTenantStatusCode, "Tenant required",
                "This endpoint requires a tenant, and the request does not identify one."),
            ResolutionResult.NotFound when !_resolution.HasValidators => (_options.TenantNotFoundStatusCode, "Tenant not found",
                "The request's tenant does not exist."),
            _ => (resolution.Result == ResolutionResult.Inactive ? _options.InactiveTenantStatusCode : _options.AccessDeniedStatusCode,
                "Tenant access denied", "The request may not use its tenant."),
        };

        switch (resolution.Result)
        {
            case ResolutionResult.Missing:
                TenantResolutionLog.TenantRequired(_logger, request.Method, request.Path, statusCode);
                break;
            case ResolutionResult.NotFound:
                TenantResolutionLog.TenantNotFound(
                    _logger, ForLog(resolution.Identifier!), request.Method, request.Path, statusCode);
                break;
        }

        await WarnIfNotAuthenticatedAsync(context, resolution).ConfigureAwait(false);

        var reason = resolution.Result switch
        {
            ResolutionResult.Missing => TenantRejectionReason.Missing,
            ResolutionResult.NotFound => TenantRejectionReason.NotFound,
            ResolutionResult.Inactive => TenantRejectionReason.Inactive,
            _ => TenantRejectionReason.AccessDenied,
        };

        TenantRejectedContext<TKey> rejected = new()
        {
            HttpContext = context,
            Reason = reason,
            StatusCode = statusCode,
            Identifier = resolution.Identifier,
            Tenant = resolution.Result is ResolutionResult.AccessDenied or ResolutionResult.Inactive ? resolution.Tenant : null,
        };

        if (_options.OnRejected is { } onRejected)
        {
            await onRejected(rejected).ConfigureAwait(false);

            if (rejected.IsHandled)
            {
                return;
            }
        }

        if (IsGrpc(request))
        {
            RejectGrpc(context.Response, rejected.StatusCode, resolution.Result, $"{title}: {detail}");
            return;
        }

        context.Response.StatusCode = rejected.StatusCode;

        // Never repeats the identifier the request sent.
        if (context.RequestServices.GetService<IProblemDetailsService>() is { } problemDetails)
        {
            await problemDetails.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = context,
                ProblemDetails = new ProblemDetails { Status = rejected.StatusCode, Title = title, Detail = detail },
            }).ConfigureAwait(false);
        }
    }

    // A request rejected before the authentication middleware ran may be one it would have signed in: every request that
    // needs the user is then rejected, and nothing else says why. The middleware sets the feature on every request.
    private async ValueTask WarnIfNotAuthenticatedAsync(HttpContext context, TenantResolution<TKey> resolution)
    {
        var mayNeedUser = resolution.Result == ResolutionResult.AccessDenied ||
            (resolution.Result == ResolutionResult.Missing &&
             resolution.MissedResolvers?.Any(resolver => resolver.RequiresUser) == true);

        if (mayNeedUser &&
            Volatile.Read(ref _warnedBeforeAuthentication) == 0 &&
            context.Features.Get<IAuthenticationFeature>() is null &&
            !TenantUserCheck.IsSignedInOrHasClaims(context.User) &&
            context.RequestServices.GetService<IAuthenticationSchemeProvider>() is { } schemes &&
            await schemes.GetDefaultAuthenticateSchemeAsync().ConfigureAwait(false) is not null &&
            Interlocked.Exchange(ref _warnedBeforeAuthentication, 1) == 0)
        {
            TenantResolutionLog.TenantryBeforeAuthentication(_logger, context.Request.Method, context.Request.Path);
        }
    }

    // The identifier is the client's text. In a log written as plain text, a line break could forge an entry.
    private static string ForLog(string identifier)
    {
        const int longest = 100;
        var text = identifier.Length <= longest ? identifier : string.Concat(identifier.AsSpan(0, longest), "…");

        return text.Any(char.IsControl) ? string.Concat(text.Select(c => char.IsControl(c) ? '\uFFFD' : c)) : text;
    }

    private static bool IsGrpc(HttpRequest request) =>
        request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;

    // A gRPC client reads the status in grpc-status, which a response without a body carries as a header. It reports a
    // plain 400 as Internal and a plain 404 as Unimplemented.
    private static void RejectGrpc(HttpResponse response, int statusCode, ResolutionResult result, string message)
    {
        const int notFound = 5, permissionDenied = 7, failedPrecondition = 9, unauthenticated = 16;

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/grpc";
        response.Headers.GrpcMessage = message;
        response.Headers.GrpcStatus = ((statusCode, result) switch
        {
            (StatusCodes.Status401Unauthorized, _) => unauthenticated,
            (StatusCodes.Status403Forbidden, _) => permissionDenied,
            (_, ResolutionResult.Missing) => failedPrecondition,
            (_, ResolutionResult.NotFound) => notFound,
            _ => permissionDenied,
        }).ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// The endpoint feature while a Tenantry middleware runs before routing, or needs to change the endpoint: an endpoint
/// set through it is replaced by the one the replacement function gives, if any. It keeps the endpoint in the feature it
/// replaced, when there was one.
/// </summary>
internal sealed class ReplacingEndpointFeature(IEndpointFeature? inner, Func<Endpoint, Endpoint?> replace) : IEndpointFeature
{
    public bool Replaced { get; private set; }

    public Endpoint? Endpoint
    {
        get => inner is null ? field : inner.Endpoint;
        set
        {
            if (value is not null && replace(value) is { } replacement)
            {
                value = replacement;
                Replaced = true;
            }

            if (inner is null)
            {
                field = value;
            }
            else
            {
                inner.Endpoint = value;
            }
        }
    }

    /// <summary>The same endpoint, with its metadata, running <paramref name="requestDelegate"/> instead.</summary>
    public static Endpoint WithDelegate(Endpoint endpoint, RequestDelegate requestDelegate) =>
        endpoint is RouteEndpoint route
            ? new RouteEndpoint(requestDelegate, route.RoutePattern, route.Order, route.Metadata, route.DisplayName)
            : new Endpoint(requestDelegate, endpoint.Metadata, endpoint.DisplayName);
}
