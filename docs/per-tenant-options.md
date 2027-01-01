# Options per tenant

Settings that differ between tenants (a limit that follows the tenant's plan, a brand colour, an upstream endpoint) can
stay in the options pattern. `Tenantry.Options` makes `IOptionsSnapshot<T>` and `IOptionsMonitor<T>` give the current
tenant's value for the options types you name, while `IOptions<T>` keeps the ordinary value
([why](#why-ioptions-keeps-the-ordinary-value)).

```bash
dotnet add package Tenantry.Options
```

## Configuring options per tenant

Configure the defaults as usual, then, in `AddTenantry`, name each options type in `ConfigurePerTenant` with what
differs per tenant:

```csharp
using Tenantry;

builder.Services.Configure<LimitsOptions>(builder.Configuration.GetSection("Limits"));   // the defaults

builder.Services.AddTenantry<Guid>(tenant => tenant
    .UseStore<EfCoreTenantStore>()
    // Configure returns the per-tenant builder, so one call can name several types;
    // ConfigurePerTenant returns the tenant builder, so the chain goes on after it.
    .ConfigurePerTenant(perTenant => perTenant.Configure<LimitsOptions>((options, t) =>
    {
        if (t.As<AppTenant>().Plan == "enterprise")
            options.MaxUsers = 500;
    })));

public sealed class LimitsOptions
{
    public int MaxUsers { get; set; } = 20;
}
```

Read the tenant's value with `IOptionsSnapshot<T>` in request code, or with `IOptionsMonitor<T>`:

```csharp
using Microsoft.Extensions.Options;

app.MapGet("/limits", (IOptionsSnapshot<LimitsOptions> limits) => limits.Value.MaxUsers).RequireTenant();
```

- A tenant's value starts from the ordinary configuration. The tenant's steps run after every `services.Configure`
  and before every `PostConfigure`, wherever those were registered, and in the order you add them.
- Without a current tenant, the readers give the ordinary value.
- `IOptionsSnapshot<T>` is scoped, so scope validation refuses a singleton that depends on it. A singleton holds
  `IOptionsMonitor<T>` and reads `CurrentValue` each time it needs the value. Read once in a constructor,
  `CurrentValue` keeps one tenant's value.
- `Configure<T>(configure)` applies to the default-named options, `Configure<T>(name, configure)` to one name
  (`Get("name")`), and `ConfigureAll<T>(configure)` to every name. For authentication schemes, see
  [Authentication per tenant](authentication-per-tenant.md).

### With IHttpClientFactory

`IHttpClientFactory` keeps a client's message handlers for minutes and uses them for every tenant. An option read in a
handler's constructor, or in `ConfigurePrimaryHttpMessageHandler`, is the first tenant's, for all of them. Read it where
each client is configured, which runs for every `CreateClient`, with `IOptionsMonitor<T>`:

```csharp
using Microsoft.Extensions.Options;

builder.Services.AddHttpClient("payments", (services, client) =>
    client.DefaultRequestHeaders.Add(
        "X-Api-Key", services.GetRequiredService<IOptionsMonitor<PaymentOptions>>().CurrentValue.ApiKey));

public sealed class PaymentOptions
{
    public string ApiKey { get; set; } = "";
}
```

In a `DelegatingHandler`, read `CurrentValue` in `SendAsync`. What belongs to the connection, such as a client
certificate, needs a client name for each tenant, so that each has a handler of its own.

### Why IOptions keeps the ordinary value

Code reads `IOptions<T>.Value` once and keeps it, often in a singleton's constructor:

```csharp
public sealed class LimitsChecker(IOptions<LimitsOptions> options)
{
    private readonly LimitsOptions _limits = options.Value;   // read once, kept for every caller

    public bool Allows(int users) => users <= _limits.MaxUsers;
}
```

If `IOptions<T>` gave the tenant's value, this singleton would keep the settings of the first tenant that used it and
apply them to every other tenant. Library code you do not own does the same. So `IOptions<T>` always gives the ordinary
value, built with no tenant current, and a tenant's settings never reach code that keeps a value. Code that should see
the tenant's settings reads `IOptionsSnapshot<T>` or `IOptionsMonitor<T>`, where the value is used.

The first time `IOptions<T>` is read while a tenant is current, Tenantry logs a warning naming the options type (event
2008, [Diagnostics](diagnostics.md#logs)), since that code most likely expects the tenant's value. Where it does not,
turn the warning off with [`IgnoreWarnings`](diagnostics.md#turning-off-a-warning).

### Settings from a database

An overload gives the step the services of a scope created for it, with the tenant current, for settings read from a
database:

```csharp
builder.Services.AddTenantry<Guid>(tenant => tenant
    .UseStore<EfCoreTenantStore>()
    .ConfigurePerTenant(perTenant => perTenant.Configure<LimitsOptions>((options, t, services) =>
    {
        var catalog = services.GetRequiredService<CatalogDbContext>();
        options.MaxUsers = catalog.Tenants.Where(x => x.TenantId == t.TenantId).Select(x => x.Plan).Single() == "enterprise" ? 500 : 20;
    })));
```

The options pattern has no asynchronous configuration, so the step runs synchronously. It runs once per tenant, until
the tenant is invalidated (below). A step that throws is run again on the next read.

## When settings change

Each tenant's value is built on first use and cached, and `IOptionsSnapshot<T>` gives the cached value rather than
building one per request. The ordinary steps run then too, once per tenant: a `Configure<TDep>` step that reads a
scoped service, such as the signed-in user, runs with the first request's, and every later request of the tenant gets
that value. Read per-request values from the request, not from a per-tenant options type.

After a tenant's settings change, invalidate the tenant:
`ITenantInvalidator<TKey>.InvalidateAsync(tenantId)` clears its options with everything else Tenantry keeps for it
([Tenant stores](tenant-stores.md#everything-kept-for-a-tenant)), and `InvalidateAllAsync()` clears every tenant's.

- A change to the configuration the options are bound to (a reloaded `appsettings.json`) clears every tenant's value
  of that options type.
- Each instance of the application has its own values. [Publish the invalidation](tenant-stores.md#several-instances)
  to the others, or keep the settings in configuration that reloads.
- `IOptionsMonitor<T>.OnChange` reports only a change of that configuration, with the ordinary value: invalidating a
  tenant does not raise it. For something you build from a tenant's options, register an
  [`ITenantInvalidationHandler<TKey>`](tenant-stores.md#everything-kept-for-a-tenant) that drops it, and build it again
  on its next use. A handler registered before `AddTenantry` runs before the tenant's options are cleared, so it must not
  read them.
- Building a value reads the store once, blocking, since options have no asynchronous configuration. Use
  [`CacheTenants`](tenant-stores.md#caching) so that the read is usually answered from memory ([Details](#details)).

## Validation

`Validate` and `IValidateOptions<T>` run on each tenant's value when it is built, so reading the options as a tenant
whose settings are invalid throws `OptionsValidationException`. `ValidateOnStart` runs at startup, without a tenant, so
it validates the ordinary value.

## Details

With a store, a tenant's options are built from the store's copy of the tenant. After an invalidation, a request
resolved before it gets the new settings, and a descriptor passed to `MakeCurrent` or `CreateScope` cannot change them.
For an id the store does not hold, they are built from the current descriptor on each read and not kept. Without a
store, they are built from the descriptor current at the first read and kept until the tenant is invalidated.

When a synchronization context or a task scheduler other than the default is current, the store read runs on the thread
pool. A store that awaits without `ConfigureAwait(false)` then does not wait on the thread the read blocks. A store that
fails fails the read of the options whose value is being built, and the next read tries again.

The values are kept in memory, one per tenant for each options type and name, until an invalidation or a configuration
reload clears them. They have no size limit or expiry, so an application with many tenants and large options types
holds them all once each tenant has been served.

## See also

- [Your own tenant type](core-concepts.md#your-own-tenant-type), which the steps read with `As<T>()`
- [AOT & trimming](aot-and-trimming.md)
