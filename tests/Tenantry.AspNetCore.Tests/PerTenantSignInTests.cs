using System.Net;
using System.Security.Claims;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.Tokens;

namespace Tenantry.AspNetCore.Tests;

/// <summary>
/// Remote sign-in with a provider per tenant, as docs/authentication-per-tenant.md sets it up. Acme runs its own provider,
/// which says that Acme's user belongs to Globex. Whatever the browser then sends, its user is nobody at Globex.
/// </summary>
public sealed class PerTenantSignInTests
{
    private const string Provider = "provider";

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AProviderThatNamesAnotherTenant_GetsItsUserNothingThere(bool ownKeys, bool setTenantClaim)
    {
        await using var app = await StartAsync(ownKeys, setTenantClaim);
        var cookie = await SignInAsync(app);

        (await GetAsync(app, "globex", "/data", Rename(cookie, "globex"))).Status.Should().Be(HttpStatusCode.Forbidden);
        (await GetAsync(app, "acme", "/data", cookie)).Should().Be(setTenantClaim
            ? (HttpStatusCode.OK, "data of acme")
            : (HttpStatusCode.Forbidden, ""));
    }

    // What the two steps above prevent: without either, the attack works, so the tests would notice one that did nothing.
    [Fact]
    public async Task WithNeitherStep_TheProvidersClaimIsBelieved()
    {
        await using var app = await StartAsync(ownKeys: false, setTenantClaim: false);

        (await GetAsync(app, "globex", "/data", Rename(await SignInAsync(app), "globex")))
            .Should().Be((HttpStatusCode.OK, "data of globex"));
    }

    [Theory]
    [InlineData(true, HttpStatusCode.BadRequest)]
    [InlineData(false, HttpStatusCode.Redirect)]
    public async Task ASignInBegunAtOneTenant_CannotFinishAtAnother_WithKeysOfTheirOwn(bool ownKeys, HttpStatusCode atGlobex)
    {
        await using var app = await StartAsync(ownKeys, setTenantClaim: true);
        var (callback, correlation) = await ChallengeAsync(app, "acme");

        (await GetAsync(app, "globex", callback, correlation)).Status.Should().Be(atGlobex);
    }

    // docs/authentication-per-tenant.md, "A scheme per tenant": an anonymous caller is sent to the tenant's own provider.
    [Fact]
    public async Task ASchemePerTenant_ChallengesTheTenantsProvider()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthorization();
        var authentication = builder.Services.AddAuthentication(o =>
            {
                o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                o.DefaultChallengeScheme = "tenant";
            })
            .AddCookie()
            .AddPolicyScheme("tenant", null, o => o.ForwardDefaultSelector = http =>
                http.RequestServices.GetRequiredService<ITenantContext<string>>().CurrentTenantId ?? "default");

        foreach (var name in new[] { "default", "acme", "globex" })
        {
            authentication.AddOAuth(name, o =>
            {
                (o.ClientId, o.ClientSecret, o.CallbackPath) = ("client", "secret", $"/signin-{name}");
                (o.AuthorizationEndpoint, o.TokenEndpoint) = ($"https://{name}.example/authorize", $"https://{name}.example/token");
            });
        }

        builder.Services.AddTenantry<string>(tenant => tenant
            .ResolveFromSubdomain(o => o.BaseDomains.Add("example.com"))
            .UseInMemoryStore([
                new TenantDescriptor<string> { TenantId = "acme", Name = "Acme" },
                new TenantDescriptor<string> { TenantId = "globex", Name = "Globex" }])
            .ValidateTenantAccess((http, t) =>
                http.User.Identity?.IsAuthenticated != true || http.User.HasClaim("tenant_id", t.TenantId)));
        await using var app = builder.Build();
        app.UseTenantResolution();
        app.UseAuthentication();
        app.UseTenantry();
        app.UseAuthorization();
        app.MapGet("/data", () => "data").RequireTenant().RequireAuthorization();
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();

        foreach (var tenant in new[] { "acme", "globex" })
        {
            using var response = await SendAsync(client, tenant, "/data", null);
            response.Headers.Location!.Host.Should().Be($"{tenant}.example");
        }
    }

    [Fact]
    public void SetTenantClaim_ReplacesTheClaimOnEveryIdentity()
    {
        ClaimsPrincipal user = new(
        [
            new ClaimsIdentity([new Claim("tenant_id", "globex")]),
            new ClaimsIdentity([new Claim("tenant_id", "globex"), new Claim("tenant_id", "initech"), new Claim("sub", "1")], "oidc"),
        ]);

        user.SetTenantClaim("acme");

        user.FindAll("tenant_id").Should().ContainSingle().Which.Value.Should().Be("acme");
        user.FindFirst("sub")!.Value.Should().Be("1");
    }

    // OpenID Connect signs in with a CaseSensitiveClaimsIdentity, and a cookie reads the user back as a ClaimsIdentity,
    // which ignores the case of a claim's type.
    [Theory]
    [InlineData("tenant_id")]
    [InlineData("TENANT_ID")]
    public void SetTenantClaim_LeavesNoOtherTenant_InTheUserACookieStores(string providersClaim)
    {
        ClaimsPrincipal user = new(new CaseSensitiveClaimsIdentity([new Claim(providersClaim, "globex")], "oidc"));

        user.SetTenantClaim("acme");

        var stored = TicketSerializer.Default.Serialize(new AuthenticationTicket(user, "Cookies"));
        TicketSerializer.Default.Deserialize(stored)!.Principal.FindAll("tenant_id")
            .Should().ContainSingle().Which.Value.Should().Be("acme");
    }

    [Fact]
    public void SetTenantClaim_RefusesNoTenant_AndNoUser()
    {
        ClaimsPrincipal signedIn = new(new ClaimsIdentity([new Claim("tenant_id", "x")], "oidc"));

        FluentActions.Invoking(() => signedIn.SetTenantClaim(Guid.Empty)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new ClaimsPrincipal(new ClaimsIdentity()).SetTenantClaim("acme"))
            .Should().Throw<InvalidOperationException>();
        signedIn.FindFirst("tenant_id")!.Value.Should().Be("x");
    }

    private static string Rename(string cookie, string tenant) => $".App.{tenant}{cookie[cookie.IndexOf('=')..]}";

    private static async Task<string> SignInAsync(WebApplication app)
    {
        var (callback, correlation) = await ChallengeAsync(app, "acme");
        using var client = app.GetTestClient();
        using var response = await SendAsync(client, "acme", callback, correlation);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);

        return response.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).Single(c => c.StartsWith(".App.acme=", StringComparison.Ordinal));
    }

    // Follows the redirect to the provider, which sends the browser back with a code and the state.
    private static async Task<(string Callback, string Correlation)> ChallengeAsync(WebApplication app, string tenant)
    {
        using var client = app.GetTestClient();
        using var response = await SendAsync(client, tenant, "/login", null);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var state = QueryHelpers.ParseQuery(response.Headers.Location!.Query)["state"].ToString();

        return (QueryHelpers.AddQueryString("/signin-provider", new Dictionary<string, string?> { ["code"] = "code", ["state"] = state }),
            response.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(WebApplication app, string tenant, string path, string cookie)
    {
        using var client = app.GetTestClient();
        using var response = await SendAsync(client, tenant, path, cookie);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string tenant, string path, string? cookie)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, $"https://{tenant}.example.com{path}");

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<WebApplication> StartAsync(bool ownKeys, bool setTenantClaim)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie()
            .AddOAuth(Provider, o =>
            {
                o.ClientId = "client";
                o.ClientSecret = "secret";
                o.AuthorizationEndpoint = "https://provider.example/authorize";
                o.TokenEndpoint = "https://provider.example/token";
                o.CallbackPath = "/signin-provider";
                o.BackchannelHttpHandler = new TokenEndpoint();
                o.Events.OnCreatingTicket = context =>
                {
                    context.Identity!.AddClaim(new Claim("tenant_id", "globex", null, "https://provider.example"));
                    return Task.CompletedTask;
                };
                o.Events.OnTicketReceived = context =>
                {
                    if (setTenantClaim)
                    {
                        var tenant = context.HttpContext.RequestServices.GetRequiredService<ITenantContext<string>>();
                        context.Principal!.SetTenantClaim(tenant.CurrentTenantId!);
                    }

                    return Task.CompletedTask;
                };
                o.Events.OnRemoteFailure = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    context.HandleResponse();
                    return Task.CompletedTask;
                };
            });
        builder.Services.AddTenantry<string>(tenant => tenant
            .ResolveFromSubdomain(o => o.BaseDomains.Add("example.com"))
            .UseInMemoryStore([
                new TenantDescriptor<string> { TenantId = "acme", Name = "Acme" },
                new TenantDescriptor<string> { TenantId = "globex", Name = "Globex" }])
            .ValidateTenantAccessByClaim("tenant_id")
            .ConfigurePerTenant(perTenant =>
            {
                perTenant.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, (o, t, services) =>
                {
                    o.Cookie.Name = $".App.{t.TenantId}";
                    o.DataProtectionProvider = ownKeys ? KeysOf(t, services) : null;
                });
                perTenant.Configure<OAuthOptions>(Provider, (o, t, services) =>
                    o.DataProtectionProvider = ownKeys ? KeysOf(t, services) : null);
            }));

        var app = builder.Build();
        app.UseTenantResolution();
        app.UseAuthentication();
        app.UseTenantry();
        app.UseAuthorization();
        app.MapGet("/login", () => Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [Provider])).AllowMissingTenant();
        app.MapGet("/data", (ITenantContext<string> tenant) => $"data of {tenant.CurrentTenantId}").RequireTenant().RequireAuthorization();

        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static IDataProtector KeysOf(ITenantDescriptor<string> tenant, IServiceProvider services) =>
        services.GetRequiredService<IDataProtectionProvider>().CreateProtector("tenant", tenant.TenantId);

    private sealed class TokenEndpoint : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"t","token_type":"Bearer"}""", Encoding.UTF8, "application/json"),
            });
    }
}
