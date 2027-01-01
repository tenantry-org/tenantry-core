# Diagnostics

Tenantry writes logs with stable event ids, tags the request's trace span with its tenant, and counts how requests
were resolved. None of it needs setting up beyond your logging, tracing and metrics pipelines.

## Logs

Tenantry logs under four categories: `Tenantry.AspNetCore` (the request middleware), `Tenantry.AspNetCore.OutputCache`
(output caching per tenant, event 1009), `Tenantry.EfCore` (the isolation in your `DbContext`) and `Tenantry.Options`
(options per tenant). Tenantry's event ids are 1000 to 2999 and Tenantry.Pro's are 3000 to 9999, so an id of theirs
names one event; 10000 and above are left for integrations by others. An id changes only in a release whose changelog
says so, so you can alert on them. Above all, alert on 2001, a save that tried to write another tenant's row.

An attempt to write another tenant's row logs 2001 only if the entity names that tenant. Given a row's id alone, with the
current tenant's `TenantId`, it is refused with 2003, which ordinary concurrency conflicts log too, so watch its rate.
Event 2011 is a bug to fix in the application, which built an entity without its `TenantId`. Code that loads a row before
it changes it, as it should, finds no other tenant's row and logs nothing: there, someone trying ids shows only as a rise
in the application's own `404`s.

| Event id | Name | Level | When |
|----------|------|-------|------|
| 1001 | `TenantResolved` | Debug | A request's tenant is made current. |
| 1002 | `NoTenantIdentifier` | Debug | A request carries no identifier, and its endpoint does not require a tenant. |
| 1003 | `TenantRequired` | Warning | A request carries no identifier, and its endpoint requires a tenant. |
| 1004 | `TenantNotFound` | Warning | A request's identifier names no tenant, and its endpoint requires a tenant. The entry has the identifier's first 100 characters, with control characters replaced. |
| 1005 | `TenantAccessDenied` | Warning | An access validator refuses a request's tenant. |
| 1006 | `ContinuingWithoutTenant` | Debug | A request's identifier names no tenant, one that is not active, or one it may not use, and its endpoint does not require a tenant. |
| 1007 | `TenantryBeforeRouting` | Warning | `app.UseTenantry()` ran before routing chose the endpoint. The endpoint has `RequireTenant()` or `AllowMissingTenant()`, or the route value `ResolveFromRouteValue` reads. Requests without a tenant are still rejected where one is required. Logged once. |
| 1008 | `TenantryBeforeAuthentication` | Warning | `app.UseTenantry()` ran before the authentication middleware. It rejected a request without having seen a user, or a resolver that reads the user missed the tenant of one signed in later. Logged once. |
| 1009 | `OutputCacheBeforeTenantry` | Warning | The output cache ran before `app.UseTenantry()` for a request, so `IsolateOutputCache()` did not cache its response. Logged once. |
| 1010 | `TenantResolutionAfterAuthentication` | Warning | `app.UseTenantResolution()` ran after the authentication middleware, so authentication used no tenant's settings. Logged once. |
| 1011 | `TenantryDidNotRun` | Error | `app.UseTenantResolution()` resolved a request, but `app.UseTenantry()` did not run before its endpoint. The endpoint was not run (500). |
| 1012 | `TenantInactive` | Warning | A request's tenant is not active (`ValidateTenantActivity`). |
| 1013 | `AuthorizationBeforeTenantry` | Error | The authorization middleware ran after `app.UseTenantResolution()` and before `app.UseTenantry()`, so it saw a tenant the access validators had not checked. The request was refused (500). |
| 1014 | `AuthorizationMarkersMissing` | Warning | The running ASP.NET Core does not set the keys Tenantry reads to catch authorization between `app.UseTenantResolution()` and `app.UseTenantry()`. Tenantry no longer catches that order. Logged once, as the application starts. |
| 1015 | `SignOutFailed` | Error | Signing out a scheme failed while Tenantry refused a request. The request's user was signed in under a tenant the access validators refused. A session that scheme keeps may still hold that user. The request was refused as usual. |
| 1016 | `TenantResolutionBeforeRouting` | Warning | `app.UseTenantResolution()` ran before routing chose an endpoint with the route value `ResolveFromRouteValue` reads. The tenant current during authentication, if any, did not come from the route. Logged once. |
| 1017 | `RequiredTenantWithoutTenantry` | Error | A request reached an endpoint that requires a tenant without passing `app.UseTenantry()`: in another branch of the pipeline, or because the endpoint short-circuits. The endpoint was not run (500). |
| 2001 | `TenantIsolationViolation` | Error | `SaveChanges` refused to write an entity of another tenant. |
| 2002 | `WriteWithoutTenant` | Warning | `SaveChanges` wrote tenant-owned entities without a tenant, under `OnMissingTenant = Warn`. |
| 2003 | `WriteMatchedNoRow` | Warning | An update or delete of a tenant-owned entity matched no row: it does not exist, belongs to another tenant, or changed concurrently. |
| 2004 | `TransactionNotCommitted` | Error | A save that sent statements in a transaction failed or never reported success, and a save in that transaction wrote rows that depend on another of its statements' tenant check. EF Core could not undo only the failed save (no savepoint, a failed rollback to its savepoint, or a `TransactionScope`), so the transaction is rolled back instead of committed. `EntityType` is the entity whose check failed, or the context's type for any other failure, such as a caught save failure the application went on after. |
| 2005 | `SaveInTransaction` | Debug | A save whose rows rely on another of its statements' tenant check runs in a transaction although `AutoTransactionBehavior` is `Never` (`OnSaveWithoutTransaction = UseTransaction`). |
| 2006 | `UnmarkedEntityTypes` | Warning | A context's model has entity types that are neither tenant-owned nor marked as shared across tenants. Implement `ITenantEntity<TKey>` on each whose rows belong to a tenant, and mark the others as shared ([Entity types that are not tenant-owned](efcore-integration.md#entity-types-that-are-not-tenant-owned)). Logged under `OnUnmarkedEntityType = Warn`, the default, once for each model EF Core builds: usually once per context type, and again if EF Core drops the model from its cache. |
| 2007 | `StringTenantIdCollation` | Warning | On SQL Server or MySQL, a context's model has `string` tenant ids in tables where neither the `TenantId` column, the table nor the model sets a collation. The database's default, which ignores case, then compares them ([String tenant ids](efcore-integration.md#string-tenant-ids-and-the-databases-collation)). Logged once for each model EF Core builds, also in `dotnet ef` commands that start the application's host. |
| 2008 | `OrdinaryOptionsReadAsTenant` | Warning | `IOptions<T>` of a type configured per tenant was read while a tenant is current. It gives the ordinary value, so the code most likely wants `IOptionsSnapshot<T>` or `IOptionsMonitor<T>`. Logged once per options type. |
| 2009 | `DependentsNotIsolated` | Warning | A context's model has entity types that are neither tenant-owned nor marked as shared, and have a required foreign key to a tenant-owned one, so every tenant reads and changes rows that belong to one tenant. Implement `ITenantEntity<TKey>` on them, or mark them as shared. Logged once for each model EF Core builds, under `OnUnmarkedEntityType = Allow`. |
| 2010 | `SharedRowCascade` | Warning | Deleting a shared row also deletes every tenant's rows that reference it ([Entity types that are not tenant-owned](efcore-integration.md#entity-types-that-are-not-tenant-owned)). Logged once for each model EF Core builds. |
| 2011 | `ChangeWithoutTenantId` | Warning | `SaveChanges` refused to update or delete a tenant-owned entity with no `TenantId`, which the application built instead of loading ([Troubleshooting](troubleshooting.md#tenantisolationviolationexception-on-save)). |
| 2012 | `ReadWithoutTenant` | Warning | A query of tenant-owned entities ran with no current tenant, so it matched no rows ([Troubleshooting](troubleshooting.md#queries-return-no-rows-for-a-valid-tenant)). Logged once for each context type. A query with `IgnoreQueryFilters()` is not reported. |

While a request's tenant is current, a log scope with one property, `TenantId`, is open. Every entry the request writes
carries it in a logging provider that records scopes: Serilog's, or the console's and OpenTelemetry's with
`IncludeScopes`. Tenantry.Pro's jobs and messages open the same scope. `RunInScopeAsync` and `CreateScope` open none
([Non-HTTP hosts](non-http-hosts.md#when-you-have-a-tenant-id)), so open it yourself around work you run with them, as
below.

```csharp
builder.Logging.AddJsonConsole(o => o.IncludeScopes = true);
```

Entries written outside `app.UseTenantry()` have no `TenantId`: ASP.NET Core's "Request finished", and the unhandled
exception that `app.UseExceptionHandler()` logs when it comes first, as it usually does. To have the tenant on the
exception, add the handler again after Tenantry. The inner one then logs the endpoints' exceptions, once each, and the
outer one still covers a failure to find the tenant:

```csharp
app.UseExceptionHandler("/error");
app.UseTenantry();
app.UseExceptionHandler("/error");   // logs an endpoint's exception with its TenantId
```

The names are public, in `TenantTelemetry`, so your own code can record the tenant the same way. `TenantIdTag` is
`tenant.id` and `LogScopeName` is `TenantId`. `CreateLogScope` gives the scope's state, with the id formatted as
Tenantry formats it (`TenantIds.Format`).

```csharp
using Tenantry;

using (logger.BeginScope(TenantTelemetry.CreateLogScope(tenantId)))
{
    logger.LogInformation("Invoicing");
}
```

### Turning off a warning

Three warnings report configuration that may be what you meant. Once you have checked that it is, stop them with
`IgnoreWarnings`:

```csharp
builder.Services.AddTenantry<string>(tenant => tenant
    .UseStore<AppTenantStore>()
    .IgnoreWarnings(TenantryWarnings.StringTenantIdCollation));
```

It accepts 2007 (`TenantryWarnings.StringTenantIdCollation`), 2008 (`TenantryWarnings.OrdinaryOptionsReadAsTenant`),
2010 (`TenantryWarnings.SharedRowCascade`), 2012 (`TenantryWarnings.ReadWithoutTenant`) and the ids an integration
registered, and throws for any other id. Events 2002, 2006 and 2009 have their own switches, `OnMissingTenant` and `OnUnmarkedEntityType`. Each call adds to the ids of the others. Call it after the method that
adds an integration whose warning it names.

The warnings for a refused request, 1003, 1004, 1005 and 1012, are not among those ids: `IgnoreWarnings` throws for
them. A public app with a subdomain per tenant can log one for each request a bot or a stale link sends. Lower them
with your logging configuration instead. Microsoft's logging filters by category and level, not by event id, and a
category's setting covers the categories whose names start with it. So this setting in `appsettings.json` also hides
the other warnings of `Tenantry.AspNetCore` and `Tenantry.AspNetCore.OutputCache`, 1007 to 1010, 1014 and 1016. Each
reports middleware in the wrong order, or that Tenantry cannot check the order, and is logged once:

```json
{
  "Logging": {
    "LogLevel": {
      "Tenantry.AspNetCore": "Error"
    }
  }
}
```

Check that none of those is logged before you raise the level, or drop only the four ids in a logging provider that
filters by event id, such as Serilog. The [`tenantry.resolutions` metric](#metrics) still counts every refused request.

An integration registers the warnings it lets the application turn off with `TenantryWarnings.Register`, in the method
that adds it, with ids from 10000 up, and reads `TenantryWarnings.IsIgnored` before it logs one:

```csharp no-compile
public static ITenantBuilder<TKey> AddReports<TKey>(this ITenantBuilder<TKey> tenant)
    where TKey : IEquatable<TKey>, IParsable<TKey>
{
    TenantryWarnings.Register(tenant.Services, 10001);
    return tenant;
}
```

## Traces

The middleware tags the request's span (ASP.NET Core's, which OpenTelemetry's ASP.NET Core instrumentation
records) with `tenant.id`, the tenant's id formatted with the invariant culture. A request without a tenant gets no
tag. Tenantry.Pro tags its jobs' and messages' spans the same way.

It also starts a span of its own, `Tenantry.ResolveTenant`, on the `Tenantry.AspNetCore` activity source, around the
resolvers, the store lookup and the access validators. It has the tags `tenantry.resolution.result` (`resolved`,
`missing`, `not_found`, `access_denied` or `inactive`) and, when resolved, `tenant.id`. Add the source to record it:

```csharp
using OpenTelemetry.Trace;
using Tenantry.AspNetCore;

builder.Services.AddOpenTelemetry()
    .WithTracing(t => t
        .AddAspNetCoreInstrumentation()
        .AddSource(TenantryAspNetCoreTelemetry.ActivitySourceName));
```

## Metrics

The `Tenantry.AspNetCore` meter has one instrument:

| Instrument | Type | Unit | Tags |
|------------|------|------|------|
| `tenantry.resolutions` | Counter | `{request}` | `tenantry.resolution.result` (`resolved`, `missing`, `not_found`, `access_denied`, `inactive`); `tenantry.resolution.rejected` (`true` when the request was refused) |

It counts every request the middleware handles, including those refused before they reach your endpoints. It has no
`tenant.id` tag, to keep its series few.

```csharp
using OpenTelemetry.Metrics;

builder.Services.AddOpenTelemetry()
    .WithMetrics(m => m.AddMeter(TenantryAspNetCoreTelemetry.MeterName));
```

```bash
dotnet-counters monitor --counters Tenantry.AspNetCore --process-id <pid>
```

### Request metrics per tenant

`TagRequestMetrics()` adds the tenant to ASP.NET Core's own request metric, `http.server.request.duration`, as
`tenant.id`, so latency and errors can be read per tenant. A request without a tenant gets no tag.

```csharp
builder.Services.AddTenantry<string>(tenant => tenant
    .ResolveFromSubdomain()
    .UseStore<AppTenantStore>()
    .TagRequestMetrics());
```

Each tag value is a series of its own for every route, method and status code. With many tenants, tag the ones you
watch and group the rest: the function returns the tag for a tenant, or `null` to leave it off.

```csharp
tenant.TagRequestMetrics(t => t.TenantId.StartsWith("enterprise-") ? t.TenantId : "other");
```
