# ASP.NET Core Identity

When tenants share the database ASP.NET Core Identity keeps users in, make the user type tenant-owned and its user
names unique within a tenant. Tenantry then keeps each tenant's users apart like any other tenant-owned entity. This page
uses these packages, with your database's EF Core provider:

```bash
dotnet add package Tenantry.AspNetCore
dotnet add package Tenantry.EfCore
dotnet add package Tenantry.Options
dotnet add package Microsoft.AspNetCore.Identity.EntityFrameworkCore
```

## The user type and context

```csharp
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Tenantry;

public class AppUser : IdentityUser, ITenantEntity<Guid>
{
    public Guid TenantId { get; set; }
}

// A user's claims, logins, roles and tokens (authenticator keys among them) belong to the tenant too.
public class AppUserClaim : IdentityUserClaim<string>, ITenantEntity<Guid> { public Guid TenantId { get; set; } }
public class AppUserLogin : IdentityUserLogin<string>, ITenantEntity<Guid> { public Guid TenantId { get; set; } }
public class AppUserRole : IdentityUserRole<string>, ITenantEntity<Guid> { public Guid TenantId { get; set; } }
public class AppUserToken : IdentityUserToken<string>, ITenantEntity<Guid> { public Guid TenantId { get; set; } }

public class AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
    : IdentityDbContext<AppUser, IdentityRole, string, AppUserClaim, AppUserRole, AppUserLogin,
        IdentityRoleClaim<string>, AppUserToken>(options)
{
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Identity makes user names unique across the table. Make them unique within a tenant, under the same name.
        var users = builder.Entity<AppUser>();
        users.Metadata.RemoveIndex([users.Metadata.FindProperty(nameof(AppUser.NormalizedUserName))!]);
        users.HasIndex(u => new { u.NormalizedUserName, u.TenantId }).HasDatabaseName("UserNameIndex").IsUnique();

        // Roles are the same for every tenant. Deleting one that has members is refused, in any tenant.
        builder.Entity<IdentityRole>().IsSharedAcrossTenants();
        builder.Entity<IdentityRoleClaim<string>>().IsSharedAcrossTenants();
        builder.Entity<AppUserRole>().HasOne<IdentityRole>().WithMany().HasForeignKey(r => r.RoleId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
```

With `IdentityDbContext<AppUser>` instead, those four types are shared. Identity's own calls start from the user, so they
stay within the tenant, but a query of your own, such as one on `db.UserTokens`, reads every tenant's rows.

Register the context with `UseTenantry()`, and Identity's stores as usual. `Reject` makes the first use of the context
throw if a type is neither tenant-owned nor marked as shared:

```csharp
using Tenantry.EfCore;

builder.Services.AddDbContext<AppIdentityDbContext>(options => options
    .UseSqlServer(connectionString)
    .UseTenantry(o => o.OnUnmarkedEntityType = UnmarkedEntityTypeBehavior.Reject));

builder.Services.AddIdentity<AppUser, IdentityRole>()
    .AddEntityFrameworkStores<AppIdentityDbContext>();
```

Then:

- `UserManager` and `SignInManager` find only the current tenant's users. Two tenants can each have a user named
  alice, and a user signs in to the tenant the request resolves to.
- A new user gets the current tenant when it is saved. Creating one with no tenant current throws, as for any
  tenant-owned entity.
- Roles are shared by every tenant, and list only the current tenant's members. For roles of a tenant's own, make the
  role type tenant-owned too, and its names unique within a tenant (`RoleNameIndex`), the same way.
- Identity keys an external login by its provider and the provider's key, so a Google or Entra ID account can be
  linked to a user in one tenant only.
- Users you already have belong to no tenant once the column is added, so nobody can sign in until the migration assigns
  them, and their claims, logins, roles and tokens
  ([Adding Tenantry to an existing application](existing-application.md#3-write-the-migration)).

## Sign-in cookies

By default, every tenant's cookies are protected with the same keys, so a user's cookie from one tenant also
decrypts for another ([Cookies](authentication-per-tenant.md#cookies)). Put the tenant in the cookie, and refuse a
signed-in user whose cookie names another tenant. The factory derives from the one that adds the user's roles, as
`AddIdentity<AppUser, IdentityRole>` does:

```csharp
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

public sealed class TenantClaimsFactory(
    UserManager<AppUser> users, RoleManager<IdentityRole> roles, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<AppUser, IdentityRole>(users, roles, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(AppUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim("tenant_id", user.TenantId.ToString()));
        return identity;
    }
}
```

```csharp
builder.Services.AddIdentity<AppUser, IdentityRole>()
    .AddEntityFrameworkStores<AppIdentityDbContext>()
    .AddClaimsPrincipalFactory<TenantClaimsFactory>();

builder.Services.AddTenantry<Guid>(tenant => tenant
    .ResolveFromSubdomain(o => o.BaseDomains.Add("example.com"))
    .UseStore<EfCoreTenantStore>()
    .ValidateTenantAccess((http, t) =>
        http.User.Identity?.IsAuthenticated != true ||
        http.User.FindFirst("tenant_id")?.Value == t.TenantId.ToString()));
```

The validator lets an anonymous caller through, so the sign-in page has its tenant current and finds the tenant's
users. Put `RequireAuthorization()` on every endpoint that is not for anonymous callers. Resolve the tenant from the request (its host or route), not from a claim, as nobody is signed in yet.

## Pipeline order

Resolve the tenant with `app.UseTenantResolution()`, before authentication, and authorize after `app.UseTenantry()`,
so no policy sees a tenant the validator has not checked ([Authentication per tenant](authentication-per-tenant.md)):

```csharp
app.UseTenantResolution();
app.UseAuthentication();
app.UseTenantry();
app.UseAuthorization();
```

The tenant must be current during authentication because the cookie handler then checks a signed-in user's security
stamp against the store, every `SecurityStampValidatorOptions.ValidationInterval` (30 minutes by default). With no
tenant, the tenant-owned user is not found and the user is signed out.

During authentication the tenant is not yet checked against the user. Cookie events such as `OnValidatePrincipal`
and `SecurityStampValidatorOptions.OnRefreshingPrincipal`, and claims transformations, must not grant claims, roles or
permissions from it. They must not write as it, or renew or reissue the cookie with claims taken from it
([How the two steps work](authentication-per-tenant.md#how-the-two-steps-work)).

Give each tenant's cookies keys of their own, so no other tenant's handler can read them. Also name Identity's four
cookie schemes per tenant whenever your tenants' hosts share cookies. Each tenant's handlers then read, check, renew and
delete only that tenant's cookies. A user of one tenant is then anonymous on another: its sign-in page works, and their
own session is untouched. `ConfigurePerTenant` is in `Tenantry.Options` ([Per-tenant options](per-tenant-options.md)). This
is the whole registration, the validator above included:

```csharp
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Tenantry;

string[] identityCookies =
[
    IdentityConstants.ApplicationScheme,
    IdentityConstants.ExternalScheme,
    IdentityConstants.TwoFactorRememberMeScheme,
    IdentityConstants.TwoFactorUserIdScheme,
];

builder.Services.AddTenantry<Guid>(tenant => tenant
    .ResolveFromSubdomain(o => o.BaseDomains.Add("example.com"))
    .UseStore<EfCoreTenantStore>()
    .ValidateTenantAccess((http, t) =>
        http.User.Identity?.IsAuthenticated != true ||
        http.User.HasClaim("tenant_id", t.TenantId.ToString()))
    .ConfigurePerTenant(perTenant =>
    {
        foreach (var scheme in identityCookies)
        {
            perTenant.Configure<CookieAuthenticationOptions>(scheme, (o, t, services) =>
            {
                o.Cookie.Name = $".App.{t.TenantId}.{scheme}";
                o.DataProtectionProvider = services.GetRequiredService<IDataProtectionProvider>()
                    .CreateProtector("tenant", t.TenantId.ToString());
            });
        }
    }));
```

The keys and the validator each stop a cookie from being used on another tenant. Keep both: the validator also covers
other schemes, such as bearer tokens.

Without a name per tenant, a user signed in to one tenant who visits another, with a cookie shared across subdomains, must sign out
before using the other tenant. That request goes one of two ways:

- When the security stamp is checked on it (every `ValidationInterval`), the tenant's users do not include them, so
  Identity rejects the cookie and deletes it. The request runs anonymous, and the user is signed out of their own
  tenant too.
- Otherwise the validator refuses the tenant for a signed-in user, so the whole request is refused (`403`), sign-in
  page and other `AllowMissingTenant()` pages included. Tenantry
  [signs Identity's cookies out](authentication-per-tenant.md#what-a-refusal-signs-out) and the response sets no
  cookie, so the browser keeps its cookies and the user stays signed in to their own tenant. With the ticket in a
  `SessionStore`, that session is removed instead, and the user is signed out.

Static files can go before `app.UseTenantResolution()` when `app.UseStaticFiles()` serves them
([Static files](authentication-per-tenant.md#static-files)). A sign-in page cannot, since it needs the tenant's cookie
settings.

## See also

- [Authentication per tenant](authentication-per-tenant.md)
- [Access control](access-control.md)
- [EF Core integration](efcore-integration.md)
