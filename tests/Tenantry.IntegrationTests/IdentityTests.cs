using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tenantry.EfCore;
using Tenantry.IntegrationTests.Providers;

namespace Tenantry.IntegrationTests;

/// <summary>
/// ASP.NET Core Identity in a database its tenants share, as docs/aspnetcore-identity.md sets it up: the user type is
/// tenant-owned, with its claims, logins, roles and tokens, and its user names are unique within a tenant, so each tenant's
/// <see cref="UserManager{TUser}"/> sees its own users only.
/// </summary>
public sealed class IdentityTests(SqlServerFixture fixture) : IAsyncLifetime
{
    private static readonly TenantDescriptor<string> Acme = new() { TenantId = "acme", Name = "Acme" };
    private static readonly TenantDescriptor<string> Globex = new() { TenantId = "globex", Name = "Globex" };

    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var connectionString = fixture.WithDatabase($"identity_{Guid.NewGuid():N}");

        ServiceCollection services = new();
        services.AddLogging();
        services.AddTenantry<string>(tenant => tenant.UseInMemoryStore([Acme, Globex]));
        services.AddDbContext<IdentityContext>(options => options
            .UseSqlServer(connectionString)
            .UseTenantry(o => o.OnUnmarkedEntityType = UnmarkedEntityTypeBehavior.Reject));
        services.AddIdentityCore<TenantUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<IdentityContext>()
            .AddClaimsPrincipalFactory<TenantClaimsFactory>();
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IdentityContext>().Database.EnsureCreatedAsync(Ct);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task TwoTenants_EachHaveAUserNamedAlice_AndEachSeesOnlyItsOwn()
    {
        var acmeAlice = await CreateAsync(Acme, "alice");
        var globexAlice = await CreateAsync(Globex, "alice");

        await AsAsync(Acme, async users =>
        {
            (await users.FindByNameAsync("alice"))!.Id.Should().Be(acmeAlice);
            (await users.FindByIdAsync(globexAlice)).Should().BeNull();
        });

        await AsAsync(Globex, async users => (await users.FindByNameAsync("alice"))!.TenantId.Should().Be("globex"));
    }

    [Fact]
    public async Task AUserName_IsUniqueWithinATenant()
    {
        await CreateAsync(Acme, "bob");

        await AsAsync(Acme, async users =>
        {
            var result = await users.CreateAsync(new TenantUser { UserName = "bob" }, Password);
            result.Errors.Select(e => e.Code).Should().Equal(nameof(IdentityErrorDescriber.DuplicateUserName));
        });
    }

    [Fact]
    public async Task ARoleTheTenantsShare_ListsTheCurrentTenantsMembersOnly()
    {
        await CreateRoleAsync("admin");

        var acmeCarol = await CreateAsync(Acme, "carol", role: "admin");
        await CreateAsync(Globex, "carol", role: "admin");

        await AsAsync(Acme, async users =>
            (await users.GetUsersInRoleAsync("admin")).Select(u => u.Id).Should().Equal(acmeCarol));
    }

    [Fact]
    public async Task AnUpdate_KeepsTheUsersTenant()
    {
        var id = await CreateAsync(Acme, "dave");

        await AsAsync(Acme, async users =>
        {
            var dave = (await users.FindByIdAsync(id))!;
            dave.Email = "dave@acme.example";
            (await users.UpdateAsync(dave)).Succeeded.Should().BeTrue();
        });

        await AsAsync(Acme, async users => (await users.FindByEmailAsync("dave@acme.example"))!.Id.Should().Be(id));
        await AsAsync(Globex, async users => (await users.FindByEmailAsync("dave@acme.example")).Should().BeNull());
    }

    [Fact]
    public async Task TheSignInPrincipal_NamesTheUsersTenant_AndKeepsTheirRoles()
    {
        await CreateRoleAsync("admin");
        var id = await CreateAsync(Acme, "erin", role: "admin");

        await AsAsync(Acme, async (users, scope) =>
        {
            var principal = await scope.GetRequiredService<IUserClaimsPrincipalFactory<TenantUser>>()
                .CreateAsync((await users.FindByIdAsync(id))!);

            principal.FindFirst("tenant_id")!.Value.Should().Be("acme");
            principal.IsInRole("admin").Should().BeTrue();
        });
    }

    [Fact]
    public async Task WhatBelongsToAUser_BelongsToTheirTenant_AlsoInAQueryOfYourOwn()
    {
        await CreateRoleAsync("admin");
        var id = await CreateAsync(Acme, "frank", role: "admin");
        await AsAsync(Acme, async users =>
        {
            var frank = (await users.FindByIdAsync(id))!;
            (await users.AddClaimAsync(frank, new Claim("department", "sales"))).Succeeded.Should().BeTrue();
            (await users.AddLoginAsync(frank, new UserLoginInfo("Google", "google-frank", null))).Succeeded.Should().BeTrue();
            (await users.ResetAuthenticatorKeyAsync(frank)).Succeeded.Should().BeTrue();

            (await users.GetClaimsAsync(frank)).Should().ContainSingle(c => c.Value == "sales");
            (await users.FindByLoginAsync("Google", "google-frank"))!.Id.Should().Be(id);
            (await users.GetAuthenticatorKeyAsync(frank)).Should().NotBeNull();
        });

        (await CountsAsync(Acme)).Should().Be((1, 1, 1, 1));
        (await CountsAsync(Globex)).Should().Be((0, 0, 0, 0));

        async Task<(int Claims, int Logins, int Roles, int Tokens)> CountsAsync(TenantDescriptor<string> tenant)
        {
            await using var scope = _services.GetRequiredService<ITenantScopeFactory<string>>().CreateScope(tenant);
            var db = scope.ServiceProvider.GetRequiredService<IdentityContext>();
            return (await db.UserClaims.CountAsync(Ct), await db.UserLogins.CountAsync(Ct),
                await db.UserRoles.CountAsync(Ct), await db.UserTokens.CountAsync(Ct));
        }
    }

    [Fact]
    public async Task ARoleWithMembersInAnotherTenant_IsNotDeleted()
    {
        await CreateRoleAsync("admin");
        await CreateAsync(Globex, "grace", role: "admin");

        await AsAsync(Acme, async (_, scope) =>
        {
            var roles = scope.GetRequiredService<RoleManager<IdentityRole>>();
            var delete = async () => await roles.DeleteAsync((await roles.FindByNameAsync("admin"))!);
            await delete.Should().ThrowAsync<DbUpdateException>();
        });
    }

    private const string Password = "Correct-horse-1";

    private Task CreateRoleAsync(string name) => AsAsync(Acme, async (_, scope) =>
        (await scope.GetRequiredService<RoleManager<IdentityRole>>().CreateAsync(new IdentityRole(name))).Succeeded.Should().BeTrue());

    private async Task<string> CreateAsync(TenantDescriptor<string> tenant, string userName, string? role = null)
    {
        string? id = null;

        await AsAsync(tenant, async users =>
        {
            TenantUser user = new() { UserName = userName };
            (await users.CreateAsync(user, Password)).Succeeded.Should().BeTrue();
            user.TenantId.Should().Be(tenant.TenantId, "Tenantry stamps the new user with the current tenant");

            if (role is not null)
            {
                (await users.AddToRoleAsync(user, role)).Succeeded.Should().BeTrue();
            }

            id = user.Id;
        });

        return id!;
    }

    private Task AsAsync(TenantDescriptor<string> tenant, Func<UserManager<TenantUser>, Task> work) =>
        AsAsync(tenant, (users, _) => work(users));

    private async Task AsAsync(TenantDescriptor<string> tenant, Func<UserManager<TenantUser>, IServiceProvider, Task> work)
    {
        await using var scope = _services.GetRequiredService<ITenantScopeFactory<string>>().CreateScope(tenant);
        await work(scope.ServiceProvider.GetRequiredService<UserManager<TenantUser>>(), scope.ServiceProvider);
    }
}

public sealed class TenantUser : IdentityUser, ITenantEntity<string>
{
    public string TenantId { get; set; } = null!;
}

public sealed class TenantUserClaim : IdentityUserClaim<string>, ITenantEntity<string>
{
    public string TenantId { get; set; } = null!;
}

public sealed class TenantUserLogin : IdentityUserLogin<string>, ITenantEntity<string>
{
    public string TenantId { get; set; } = null!;
}

public sealed class TenantUserRole : IdentityUserRole<string>, ITenantEntity<string>
{
    public string TenantId { get; set; } = null!;
}

public sealed class TenantUserToken : IdentityUserToken<string>, ITenantEntity<string>
{
    public string TenantId { get; set; } = null!;
}

/// <summary>The guide's claims factory: the user's tenant beside their roles.</summary>
public sealed class TenantClaimsFactory(
    UserManager<TenantUser> users, RoleManager<IdentityRole> roles, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<TenantUser, IdentityRole>(users, roles, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(TenantUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim("tenant_id", user.TenantId));
        return identity;
    }
}

public sealed class IdentityContext(DbContextOptions<IdentityContext> options)
    : IdentityDbContext<TenantUser, IdentityRole, string, TenantUserClaim, TenantUserRole, TenantUserLogin,
        IdentityRoleClaim<string>, TenantUserToken>(options)
{
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Identity makes user names unique across the table. Each tenant has its own users, so make them unique within
        // a tenant instead, under the index's own name.
        var users = builder.Entity<TenantUser>();
        users.Metadata.RemoveIndex([users.Metadata.FindProperty(nameof(TenantUser.NormalizedUserName))!]);
        users.HasIndex(u => new { u.NormalizedUserName, u.TenantId }).HasDatabaseName("UserNameIndex").IsUnique();
        users.Property(u => u.TenantId).HasMaxLength(64);

        // Roles are the same for every tenant. Deleting one that has members is refused, in any tenant.
        builder.Entity<IdentityRole>().IsSharedAcrossTenants();
        builder.Entity<IdentityRoleClaim<string>>().IsSharedAcrossTenants();
        builder.Entity<TenantUserRole>().HasOne<IdentityRole>().WithMany().HasForeignKey(r => r.RoleId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
