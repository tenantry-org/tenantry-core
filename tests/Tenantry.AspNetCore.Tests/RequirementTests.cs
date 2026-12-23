using System.Net;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tenantry.AspNetCore.Tests;

/// <summary>Which endpoints need a tenant, and what happens when a request cannot have one.</summary>
public sealed class RequirementTests
{
    [Theory]
    [InlineData("/derived-requires", HttpStatusCode.BadRequest)]
    [InlineData("/derived-allows", HttpStatusCode.OK)]
    [InlineData("/inherits-requirement", HttpStatusCode.BadRequest)]
    [InlineData("/override-requires", HttpStatusCode.BadRequest)]
    [InlineData("/action-allows", HttpStatusCode.OK)]
    public async Task TheMostDerivedDeclarationOnAControllerOrActionWins(string path, HttpStatusCode expected)
    {
        await using var app = await StartAsync(endpoints: a => a.MapControllers());

        (await GetAsync(app, path)).Status.Should().Be(expected);
    }

    [Theory]
    [InlineData("/hub-requires/negotiate", HttpStatusCode.BadRequest)]
    [InlineData("/hub-allows/negotiate", HttpStatusCode.OK)]
    public async Task AnAttributeOnAHub_WinsOverItsBaseClass_AndOverTheConvention(string path, HttpStatusCode expected)
    {
        await using var app = await StartAsync(
            services: s => s.AddSignalR(),
            endpoints: a =>
            {
                a.MapHub<RequiringHub>("/hub-requires").AllowMissingTenant();
                a.MapHub<AllowingHub>("/hub-allows").RequireTenant();
            });
        using var client = app.GetTestClient();

        using var response = await client.PostAsync(path + "?negotiateVersion=1", null, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(expected);
    }

    // A Razor component's endpoint carries its type, and its attributes before the conventions on MapRazorComponents().
    [Fact]
    public async Task AnAttributeOnARazorComponent_WinsOverTheConvention()
    {
        await using var app = await StartAsync(endpoints: a =>
        {
            a.MapGet("/component", () => "ran").WithMetadata(new ComponentTypeMetadata(typeof(RequiringComponent))).AllowMissingTenant();
        });

        (await GetAsync(app, "/component")).Status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/branch-only")]
    [InlineData("/short-circuit")]
    [InlineData("/derived-requires")]
    public async Task AnEndpointThatRequiresATenant_DoesNotRunWithoutUseTenantry(string path)
    {
        RecordingLoggerProvider logs = new();
        await using var app = await StartAsync(
            pipeline: a => a.UseWhen(http => http.Request.Path.StartsWithSegments("/api"), branch => branch.UseTenantry()),
            logs: logs,
            endpoints: a =>
            {
                a.MapControllers();
                a.MapGet("/branch-only", () => "ran").RequireTenant();
                a.MapGroup("").RequireTenant().MapGet("/short-circuit", () => "ran").ShortCircuit();
                a.MapGet("/allowed", () => "ran").RequireTenant().AllowMissingTenant();
            });

        (await GetAsync(app, path)).Should().Be((HttpStatusCode.InternalServerError, ""));
        logs.For(1017).Should().ContainSingle();
        (await GetAsync(app, "/allowed")).Should().Be((HttpStatusCode.OK, "ran"));
    }

    [Fact]
    public async Task ARequestRunAgainForAnError_NeedsNoTenant_UnlessItsEndpointSaysSo()
    {
        await using var app = await StartAsync(
            tenant => tenant.RequireTenantByDefault(),
            pipeline: a =>
            {
                a.UseExceptionHandler("/error");
                a.UseStatusCodePagesWithReExecute("/status/{0}");
                a.UseRouting();
                a.UseTenantry();
            },
            endpoints: a =>
            {
                a.MapGet("/error", () => Results.Text("error page", statusCode: 500));
                a.MapGet("/status/{code:int}", (int code) => $"status page {code}");
                a.MapGet("/throws", IResult () => throw new InvalidOperationException()).AllowMissingTenant();
                a.MapGet("/needs", () => "ran");
            });

        (await GetAsync(app, "/throws")).Should().Be((HttpStatusCode.InternalServerError, "error page"));
        (await GetAsync(app, "/needs")).Should().Be((HttpStatusCode.BadRequest, "status page 400"));

        // Asked for directly, an error page is an endpoint like any other.
        (await GetAsync(app, "/error")).Body.Should().NotBe("error page");
    }

    [Theory]
    [InlineData("xn--a.example.com")]
    [InlineData("xn--.example.com")]
    public async Task AHostThatIsNoValidName_NamesNoTenant(string host)
    {
        await using var app = await StartAsync(
            tenant => tenant.ResolveFromSubdomain(o => o.BaseDomains.Add("example.com")).ResolveFromHost(),
            endpoints: a => a.MapGet("/", (ITenantContext<string> t) => t.CurrentTenantId ?? "(none)"));

        var context = await app.GetTestServer().SendAsync(http => http.Request.Headers.Host = host, TestContext.Current.CancellationToken);

        context.Response.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task ARefusedSignedInRequest_AndOneForAnUnknownTenant_GetTheSameResponse()
    {
        await using var app = await StartAsync(
            tenant => tenant.ValidateTenantAccessByClaim("tenant_id"),
            services: s => s.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(),
            pipeline: a =>
            {
                a.UseTenantResolution();
                a.UseAuthentication();
                a.Use((http, next) =>
                {
                    http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", "initech")], "test"));
                    return next(http);
                });
                a.UseTenantry();
            },
            endpoints: a => a.MapGet("/needs", () => "ran").RequireTenant());
        using var client = app.GetTestClient();
        List<string> seen = [];

        foreach (var tenant in new[] { "acme", "no-such-tenant" })
        {
            using HttpRequestMessage request = new(HttpMethod.Get, "/needs") { Headers = { { "X-Tenant-Id", tenant } } };
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            seen.Add($"{(int)response.StatusCode}\n{response.Headers}\n{response.Content.Headers}");
        }

        seen[0].Should().StartWith("403").And.Be(seen[1]);
    }

    [Fact]
    public async Task ACustomResolverThatReadsTheUser_KeepsItsPlace_WithUseTenantResolution()
    {
        await using var app = await StartAsync(
            configure: null,
            services: s => s.AddTenantry<string>(tenant => tenant
                .UseInMemoryStore([new TenantDescriptor<string> { TenantId = "acme", Name = "Acme" }, new TenantDescriptor<string> { TenantId = "globex", Name = "Globex" }])
                .UseResolver(new UserResolver())
                .ResolveFromHeader("X-Tenant-Id")),
            pipeline: a =>
            {
                a.UseTenantResolution();
                a.Use((http, next) =>
                {
                    http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", "acme")], "test"));
                    return next(http);
                });
                a.UseTenantry();
            },
            endpoints: a => a.MapGet("/", (ITenantContext<string> t) => t.CurrentTenantId));
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", "globex");

        (await client.GetStringAsync("/", TestContext.Current.CancellationToken)).Should().Be("acme");
    }

    [Fact]
    public void ARejectionHandler_CanBeTestedOnItsOwn()
    {
        TenantRejectedContext<Guid> rejected = new()
        {
            HttpContext = new DefaultHttpContext(),
            Reason = TenantRejectionReason.NotFound,
            StatusCode = 404,
        };
        TenantResolvedContext<Guid> resolved = new()
        {
            HttpContext = new DefaultHttpContext(),
            Tenant = new TenantDescriptor<Guid> { TenantId = Guid.NewGuid(), Name = "Acme" },
        };

        rejected.HandleResponse();

        rejected.IsHandled.Should().BeTrue();
        rejected.Tenant.Should().BeNull();
        resolved.Tenant.Name.Should().Be("Acme");
    }

    [Fact]
    public void ABuilderMethodThatNeedsNoKey_KeepsTheBuildersType()
    {
        ServiceCollection services = new();

        // Compiles in any order after a method that names a type of its own.
        services.AddTenantry<Guid>(tenant => tenant
            .UseInMemoryStore([])
            .ResolveFromHeader("X-Tenant-Id")
            .ValidateTenantAccess((_, _) => true)
            .UseResolver<UserResolver>()
            .ResolveFromClaim()
            .UseResolver(new UserResolver())
            .UseResolver(_ => new UserResolver())
            .ValidateTenantAccessByClaim("tenant_id")
            .IsolateOutputCache()
            .RequireTenantByDefault());

        services.Count(d => d.ServiceType == typeof(ITenantResolver)).Should().Be(5);
        services.Count(d => d.ServiceType == typeof(ITenantAccessValidator<Guid>)).Should().Be(2);
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(WebApplication app, string path)
    {
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static Task<WebApplication> StartAsync(
        Action<ITenantBuilder<string>>? configure = null,
        Action<IServiceCollection>? services = null,
        Action<WebApplication>? pipeline = null,
        Action<WebApplication>? endpoints = null,
        RecordingLoggerProvider? logs = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        builder.Services.AddControllers().AddApplicationPart(typeof(RequirementTests).Assembly);
        services?.Invoke(builder.Services);

        if (builder.Services.All(d => d.ServiceType != typeof(ITenantStore<string>)))
        {
            builder.Services.AddTenantry<string>(tenant =>
            {
                tenant.ResolveFromHeader("X-Tenant-Id").UseInMemoryStore([new TenantDescriptor<string> { TenantId = "acme", Name = "Acme" }]);
                configure?.Invoke(tenant);
            });
        }

        var app = builder.Build();
        (pipeline ?? (a => a.UseTenantry()))(app);
        endpoints?.Invoke(app);

        return Started(app);
    }

    private static async Task<WebApplication> Started(WebApplication app)
    {
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private sealed class UserResolver : ITenantResolver
    {
        public bool RequiresUser => true;

        public ValueTask<string?> ResolveAsync(HttpContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(context.User.FindFirstValue("tenant_id"));
    }

    [RequireTenant]
    private sealed class RequiringComponent : ComponentBase;

    [RequireTenant]
    private sealed class RequiringHub : AllowingHub;

    [AllowMissingTenant]
    private class AllowingHub : Hub;
}

[AllowMissingTenant]
public abstract class AllowingControllerBase : ControllerBase
{
    [AllowMissingTenant]
    [HttpGet("/override-requires")]
    public virtual string Overridden() => "ran";
}

[RequireTenant]
public class DerivedRequiresController : AllowingControllerBase
{
    [HttpGet("/derived-requires")]
    public string Get() => "ran";

    [AllowMissingTenant]
    [HttpGet("/action-allows")]
    public string Action() => "ran";

    [RequireTenant]
    public override string Overridden() => "ran";
}

[RequireTenant]
public abstract class RequiringControllerBase : ControllerBase;

[AllowMissingTenant]
public class DerivedAllowsController : RequiringControllerBase
{
    [HttpGet("/derived-allows")]
    public string Get() => "ran";
}

public class InheritsRequirementController : RequiringControllerBase
{
    [HttpGet("/inherits-requirement")]
    public string Get() => "ran";
}
