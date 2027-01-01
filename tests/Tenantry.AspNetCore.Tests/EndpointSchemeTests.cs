using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Options;

namespace Tenantry.AspNetCore.Tests;

/// <summary>
/// The access validators must check the user an endpoint runs as, not the default scheme's: a policy that names another
/// scheme signs that user in after <c>app.UseTenantry()</c>. Every request is to acme; the "A" scheme is the default,
/// and endpoints name "B". Each scheme's user comes from its own header, whose value is the user's tenant.
/// </summary>
public sealed class EndpointSchemeTests
{
    private const string A = "A", B = "B";

    public static TheoryData<string> Pipelines => ["early", "tenantry-first", "before-routing", "authorization-first"];

    [Theory]
    [MemberData(nameof(Pipelines))]
    public async Task AUserOfAnotherTenant_IsRefused_WhicheverSchemeSignsThemIn(string pipeline)
    {
        await using var app = await StartAsync(pipeline, AnonymousOrMember);

        foreach (var path in new[] { "/api", "/mvc", "/hub-like" })
        {
            (await SendAsync(app, path, a: null, b: "globex")).Status.Should().Be(HttpStatusCode.Forbidden, "{0}: B alone", path);
            (await SendAsync(app, path, a: "acme", b: "globex")).Status.Should().Be(HttpStatusCode.Forbidden, "{0}: another tenant's B beside a valid A", path);
        }
    }

    [Theory]
    [MemberData(nameof(Pipelines))]
    public async Task AMemberSignedInByTheEndpointsScheme_IsAllowed(string pipeline)
    {
        await using var app = await StartAsync(pipeline, tenant => tenant.ValidateTenantAccessByClaim("tenant_id"));

        // Before routing, the endpoint and so its scheme are not known when the tenant is checked.
        if (pipeline != "before-routing")
        {
            (await SendAsync(app, "/api", a: null, b: "acme")).Should().Be((HttpStatusCode.OK, "acme B"));
        }

        (await SendAsync(app, "/api", a: "acme", b: "acme")).Should().Be((HttpStatusCode.OK, "acme B"));
        (await SendAsync(app, "/default", a: "acme", b: null)).Should().Be((HttpStatusCode.OK, "acme A"));
        (await SendAsync(app, "/default", a: "globex", b: "acme")).Status.Should().Be(HttpStatusCode.Forbidden);
    }

    // The default scheme ran as the tenant, so what it did for its user (a cookie renewed with the tenant's claims) was done
    // as the tenant, even when the endpoint then runs as another user.
    [Fact]
    public async Task ADefaultUserOfAnotherTenant_IsRefused_WhenTheTenantWasCurrentAsTheySignedIn()
    {
        await using var app = await StartAsync("early", AnonymousOrMember);

        (await SendAsync(app, "/api", a: "globex", b: "acme")).Status.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [MemberData(nameof(Pipelines))]
    public async Task AGlobalAuthorizeFilter_ThatNamesAScheme_IsCheckedToo(string pipeline)
    {
        await using var app = await StartAsync(pipeline, AnonymousOrMember, filterScheme: B);

        (await SendAsync(app, "/open", a: null, b: "globex")).Status.Should().Be(HttpStatusCode.Forbidden);
        (await SendAsync(app, "/open", a: "acme", b: "globex")).Status.Should().Be(HttpStatusCode.Forbidden);
        (await SendAsync(app, "/open", a: null, b: "acme")).Should().Be((HttpStatusCode.OK, "acme B"));
    }

    [Fact]
    public async Task ARefusalAfterTheTenantWasCurrent_RunsNothingAsTheTenant_AndIsLogged()
    {
        RecordingLoggerProvider logs = new();
        string? current = "not called";
        await using var app = await StartAsync(
            "authorization-first",
            tenant =>
            {
                AnonymousOrMember(tenant);
                tenant.ConfigureResolution(options => options.OnRejected = rejected =>
                {
                    current = rejected.HttpContext.RequestServices.GetRequiredService<ITenantContext<string>>().CurrentTenantId;
                    return Task.CompletedTask;
                });
            },
            filterScheme: B,
            logs: logs);

        (await SendAsync(app, "/open", a: null, b: "globex")).Status.Should().Be(HttpStatusCode.Forbidden);

        current.Should().BeNull();
        logs.For(1005).Should().ContainSingle();
    }

    [Fact]
    public async Task AClaimResolver_ReadsTheUserOfTheEndpointsScheme()
    {
        await using var app = await StartAsync("tenantry-first", _ => { }, resolveFromClaim: true);

        (await SendAsync(app, "/api", a: null, b: "globex")).Should().Be((HttpStatusCode.OK, "globex B"));
        (await SendAsync(app, "/api", a: "acme", b: "globex")).Should().Be((HttpStatusCode.OK, "globex B"));
    }

    [Fact]
    public async Task AUserTheApplicationReplacesAfterTenantry_IsCheckedOnce_AndTheSameUserIsNotCheckedAgain()
    {
        var checks = 0;
        await using var app = await StartAsync("tenantry-first", tenant => tenant.ValidateTenantAccess((http, t) =>
        {
            Interlocked.Increment(ref checks);
            return http.User.FindFirst("tenant_id")?.Value == t.TenantId;
        }));

        (await SendAsync(app, "/default", a: "acme", b: null)).Status.Should().Be(HttpStatusCode.OK);
        checks.Should().Be(1);

        (await SendAsync(app, "/default?impersonate=globex", a: "acme", b: null)).Status.Should().Be(HttpStatusCode.Forbidden);
        checks.Should().Be(3);
    }

    // As docs/aspnetcore-identity.md has it: a caller who is not signed in may use the tenant's sign-in page.
    private static void AnonymousOrMember(ITenantBuilder<string> tenant) => tenant.ValidateTenantAccess((http, t) =>
        http.User.Identity?.IsAuthenticated != true || http.User.FindFirst("tenant_id")?.Value == t.TenantId);

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(WebApplication app, string path, string? a, string? b)
    {
        using var client = app.GetTestClient();
        using HttpRequestMessage request = new(HttpMethod.Get, path);
        request.Headers.Add("X-Tenant-Id", "acme");

        if (a is not null)
        {
            request.Headers.Add("X-A", a);
        }

        if (b is not null)
        {
            request.Headers.Add("X-B", b);
        }

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<WebApplication> StartAsync(
        string pipeline,
        Action<ITenantBuilder<string>> configure,
        string? filterScheme = null,
        bool resolveFromClaim = false,
        RecordingLoggerProvider? logs = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        if (logs is not null)
        {
            builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Debug);
        }

        builder.Services.AddAuthentication(A)
            .AddScheme<AuthenticationSchemeOptions, HeaderScheme>(A, null)
            .AddScheme<AuthenticationSchemeOptions, HeaderScheme>(B, null);
        builder.Services.AddAuthorization();
        builder.Services.AddControllers(options =>
            {
                if (filterScheme is not null)
                {
                    options.Filters.Add(new AuthorizeFilter(
                        new AuthorizationPolicyBuilder(filterScheme).RequireAuthenticatedUser().Build()));
                }
            })
            .ConfigureApplicationPartManager(parts => parts.FeatureProviders.Add(new OnlyTheseControllers()));
        builder.Services.AddTenantry<string>(tenant =>
        {
            _ = resolveFromClaim ? tenant.ResolveFromClaim() : tenant.ResolveFromHeader("X-Tenant-Id");
            tenant.UseInMemoryStore([
                new TenantDescriptor<string> { TenantId = "acme", Name = "Acme" },
                new TenantDescriptor<string> { TenantId = "globex", Name = "Globex" }]);
            configure(tenant);
        });

        var app = builder.Build();

        switch (pipeline)
        {
            case "early":
                app.UseTenantResolution();
                app.UseAuthentication();
                app.UseTenantry();
                break;
            case "tenantry-first":
                app.UseAuthentication();
                app.UseTenantry();
                break;
            case "before-routing":
                app.UseAuthentication();
                app.UseTenantry();
                app.UseRouting();
                break;
            default:
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseTenantry();
                break;
        }

        if (pipeline != "authorization-first")
        {
            app.Use((http, next) =>
            {
                if (http.Request.Query["impersonate"] is [{ } other])
                {
                    http.User = HeaderScheme.UserOf(other, "impersonation");
                }

                return next(http);
            });
            app.UseAuthorization();
        }

        static string Who(HttpContext http, ITenantContext<string> tenant) =>
            $"{tenant.CurrentTenantId} {http.User.Identity?.AuthenticationType}";

        app.MapGet("/default", Who).RequireTenant().RequireAuthorization();
        app.MapGet("/api", Who).RequireTenant()
            .RequireAuthorization(policy => policy.AddAuthenticationSchemes(B).RequireAuthenticatedUser());
        app.Map("/hub-like", Who).RequireTenant().RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = B });
        app.MapControllers().RequireTenant();

        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private sealed class HeaderScheme(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public static ClaimsPrincipal UserOf(string tenant, string scheme) =>
            new(new ClaimsIdentity([new Claim("tenant_id", tenant)], scheme));

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Request.Headers[$"X-{Scheme.Name}"] is [{ } tenant]
                ? AuthenticateResult.Success(new AuthenticationTicket(UserOf(tenant, Scheme.Name), Scheme.Name))
                : AuthenticateResult.NoResult());
    }

    private sealed class OnlyTheseControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(SchemeController).GetTypeInfo());
        }
    }
}

public sealed class SchemeController(ITenantContext<string> tenant) : ControllerBase
{
    [HttpGet("/mvc")]
    [Authorize(AuthenticationSchemes = "B")]
    public string Named() => $"{tenant.CurrentTenantId} {User.Identity?.AuthenticationType}";

    [HttpGet("/open")]
    public string Open() => $"{tenant.CurrentTenantId} {User.Identity?.AuthenticationType}";
}
