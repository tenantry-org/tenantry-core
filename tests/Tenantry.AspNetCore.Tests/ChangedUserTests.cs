using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Rewrite;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Options;

namespace Tenantry.AspNetCore.Tests;

/// <summary>
/// What runs after <c>app.UseTenantry()</c> may sign in another user or choose another endpoint. The tenant must still be
/// one that user may use, and a tenant read from the user must still be theirs. The "A" scheme is the default, "B" is
/// another, and each one's user comes from its own header, whose value is the user's tenant.
/// </summary>
public sealed class ChangedUserTests
{
    private const string A = "A", B = "B";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("authorize-filter", "/open")]
    [InlineData("before-routing", "/b")]
    [InlineData("own-middleware", "/default?become=globex")]
    public async Task ATenantReadFromAUser_IsNotCurrentForTheNextUser(string pipeline, string path)
    {
        await using var app = await StartAsync(pipeline, tenant => tenant.ResolveFromClaim());

        var (status, body) = await SendAsync(app, path, a: "acme", b: "globex");

        status.Should().Be(HttpStatusCode.Forbidden);
        body.Should().NotContain("acme");
    }

    [Theory]
    [InlineData("authorize-filter", "/open", "acme B")]
    [InlineData("before-routing", "/b", "acme B")]
    [InlineData("own-middleware", "/default?become=acme", "acme own")]
    public async Task AnotherUserOfTheSameTenant_IsAllowed_WhenTheTenantIsReadFromTheUser(string pipeline, string path, string expected)
    {
        await using var app = await StartAsync(pipeline, tenant => tenant.ResolveFromClaim());

        (await SendAsync(app, path, a: "acme", b: "acme")).Should().Be((HttpStatusCode.OK, expected));
    }

    // UseRewriter clears the endpoint, and routing then chooses one again. With a fallback endpoint the request already
    // had one at app.UseTenantry().
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEndpointChosenAgain_IsCheckedToo(bool fallback)
    {
        await using var app = await StartAsync("rewriter", ByHeaderForMembers, fallback);

        (await SendAsync(app, "/v1/b", b: "globex", tenant: "acme")).Status.Should().Be(HttpStatusCode.Forbidden);
        (await SendAsync(app, "/v1/default")).Status.Should().Be(HttpStatusCode.BadRequest, "it requires a tenant");
        (await SendAsync(app, "/v1/b", b: "acme", tenant: "acme")).Should().Be((HttpStatusCode.OK, "acme B"));
    }

    [Theory]
    [InlineData("status-page", "/missing")]
    [InlineData("exception-page", "/throw")]
    public async Task AnErrorPageRunAfterwards_IsCheckedToo(string pipeline, string path)
    {
        await using var app = await StartAsync(pipeline, ByHeaderForMembers);

        (await SendAsync(app, path, b: "globex", tenant: "acme")).Body.Should().NotContain("acme");
        (await SendAsync(app, path, b: "acme", tenant: "acme")).Body.Should().Be("acme B");
    }

    // ASP.NET Core's documentation authorizes a single handler of a Razor Page in a page filter, which may sign in a user.
    [Fact]
    public async Task AUserAPageFilterSignsIn_IsCheckedBeforeThePagesHandlerRuns()
    {
        await using var app = await StartAsync("page-filter", ByHeaderForMembers);

        var (status, body) = await SendAsync(app, "/handled?become=globex", tenant: "acme");
        status.Should().Be(HttpStatusCode.Forbidden);
        body.Should().NotContain("acme");

        (await SendAsync(app, "/handled?become=acme", tenant: "acme")).Should().Be((HttpStatusCode.OK, "acme page filter"));
    }

    private static void ByHeaderForMembers(ITenantBuilder<string> tenant) => tenant
        .ResolveFromHeader("X-Tenant-Id")
        .ValidateTenantAccess((http, t) =>
            http.User.Identity?.IsAuthenticated != true || http.User.HasClaim("tenant_id", t.TenantId));

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        WebApplication app,
        string path,
        string? a = null,
        string? b = null,
        string? tenant = null)
    {
        using var client = app.GetTestClient();
        using HttpRequestMessage request = new(HttpMethod.Get, path);

        foreach (var (name, value) in new[] { ("X-Tenant-Id", tenant), ("X-A", a), ("X-B", b) })
        {
            if (value is not null)
            {
                request.Headers.Add(name, value);
            }
        }

        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<WebApplication> StartAsync(
        string pipeline,
        Action<ITenantBuilder<string>> configure,
        bool fallback = false)
    {
        var signedInByB = new AuthorizationPolicyBuilder(B).RequireAuthenticatedUser().Build();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(A)
            .AddScheme<AuthenticationSchemeOptions, HeaderUser>(A, null)
            .AddScheme<AuthenticationSchemeOptions, HeaderUser>(B, null);
        builder.Services.AddAuthorization();
        builder.Services.AddControllers(options =>
        {
            if (pipeline == "authorize-filter")
            {
                options.Filters.Add(new AuthorizeFilter(signedInByB));
            }
        });
        builder.Services.AddRazorPages();

        if (pipeline == "page-filter")
        {
            builder.Services.Configure<MvcOptions>(options => options.Filters.Add(new SignInPageFilter()));
        }

        builder.Services.AddTenantry<string>(tenant =>
        {
            tenant.UseInMemoryStore(
            [
                new TenantDescriptor<string> { TenantId = "acme", Name = "Acme" },
                new TenantDescriptor<string> { TenantId = "globex", Name = "Globex" },
            ]);
            configure(tenant);
        });

        var app = builder.Build();
        app.UseAuthentication();
        app.UseTenantry();

        switch (pipeline)
        {
            case "before-routing":
                app.UseRouting();
                break;
            case "rewriter":
                app.UseRewriter(new RewriteOptions().AddRewrite("^v1/(.*)", "$1", skipRemainingRules: true));
                break;
            case "status-page":
                app.UseStatusCodePagesWithReExecute("/page");
                break;
            case "exception-page":
                app.UseExceptionHandler("/page");
                break;
            case "own-middleware":
                app.Use((http, next) =>
                {
                    http.User = UserOf(http.Request.Query["become"]!, "own");
                    return next(http);
                });
                break;
        }

        app.UseAuthorization();

        app.MapGet("/default", Who).RequireTenant();
        app.MapGet("/b", Who).RequireTenant().RequireAuthorization(signedInByB);
        app.MapGet("/page", Who).RequireAuthorization(signedInByB);
        app.MapGet("/missing", () => Results.NotFound());
        app.MapGet("/throw", string () => throw new InvalidOperationException("Always"));
        app.MapControllers();
        app.MapRazorPages();

        if (fallback)
        {
            app.MapFallback(() => "fallback").AllowMissingTenant();
        }

        await app.StartAsync(Ct);
        return app;
    }

    private static string Who(HttpContext http, ITenantContext<string> tenant) =>
        $"{tenant.CurrentTenantId} {http.User.Identity?.AuthenticationType}";

    private static ClaimsPrincipal UserOf(string tenant, string scheme) =>
        new(new ClaimsIdentity([new Claim("tenant_id", tenant)], scheme));

    private sealed class SignInPageFilter : IPageFilter
    {
        public void OnPageHandlerSelected(PageHandlerSelectedContext context)
        {
        }

        public void OnPageHandlerExecuting(PageHandlerExecutingContext context) =>
            context.HttpContext.User = UserOf(context.HttpContext.Request.Query["become"]!, "page filter");

        public void OnPageHandlerExecuted(PageHandlerExecutedContext context)
        {
        }
    }

    private sealed class HeaderUser(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Request.Headers[$"X-{Scheme.Name}"] is [{ } tenant]
                ? AuthenticateResult.Success(new AuthenticationTicket(UserOf(tenant, Scheme.Name), Scheme.Name))
                : AuthenticateResult.NoResult());
    }
}
