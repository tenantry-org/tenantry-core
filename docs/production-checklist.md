# Production checklist

What to check before an application that uses Tenantry serves real tenants. Each line links to the page that explains it.

## Who may use which tenant

- [ ] Every tenant a caller can choose, by a header, route, host, subdomain or query string, has an access validator
      ([Validating tenant access](access-control.md#validating-tenant-access)). The build reports a missing one as
      [TNY2001](analyzers.md#tny2001).
- [ ] Endpoints need a tenant unless marked otherwise: `RequireTenantByDefault()`, with `AllowMissingTenant()` on the
      exceptions ([Access control](access-control.md)).
- [ ] No tenant comes from the query string, which ends up in logs, browser history and links.
- [ ] Behind a proxy, only the proxy can set the host a tenant is resolved from
      ([Tenant resolution](tenant-resolution.md)).
- [ ] SignalR messages go to groups named with the tenant's id
      ([SignalR and Blazor Server](aspnetcore-integration.md#signalr-and-blazor-server)).
- [ ] Blazor Server components run what another request, a service or a timer starts in them with
      `ITenantCircuit.RunAsync`
      ([Events from outside a circuit](aspnetcore-integration.md#events-from-outside-a-blazor-server-circuit)).
- [ ] Every place that creates a tenant, a public sign-up above all, checks the new id with a pattern that ends in `\z`
      ([Managing tenants](tenant-stores.md#managing-tenants)).

## Where tenants come from

- [ ] The store reads your tenants table (`UseStore`), not `UseInMemoryStore` ([Tenant stores](tenant-stores.md)).
- [ ] Tenants are cached, and code that changes a tenant invalidates it on every instance
      ([Caching](tenant-stores.md#caching), [Several instances](tenant-stores.md#several-instances)).
- [ ] Suspending a tenant stops its requests and jobs
      ([Suspended and inactive tenants](tenant-stores.md#suspended-and-inactive-tenants)).
- [ ] Requests are rate limited before `app.UseTenantry()`, as an unknown tenant queries the store each time
      ([Caching](tenant-stores.md#caching)).

## What keeps their data apart

- [ ] Every entity type is tenant-owned or marked as shared: `OnUnmarkedEntityType = Reject`
      ([Entity types that are not tenant-owned](efcore-integration.md#entity-types-that-are-not-tenant-owned)).
- [ ] With `string` ids, `TenantId` has a collation that tells them apart
      ([String tenant ids](efcore-integration.md#string-tenant-ids-and-the-databases-collation)).
- [ ] Foreign keys between tenant-owned rows include `TenantId`, or the code checks the ids it receives
      ([References between tenant-owned rows](efcore-integration.md#references-between-tenant-owned-rows)).
- [ ] Every raw SQL query and `IgnoreQueryFilters()` has been read by someone, with its own tenant condition
      ([What is and isn't isolated](efcore-integration.md#what-is-and-isnt-isolated)).
- [ ] `TenantId` leads the indexes your queries use.
- [ ] Caches and options that differ per tenant are isolated ([Caching](caching.md), [Options](per-tenant-options.md)).

## How you would notice

- [ ] A test signs in as one tenant and fails to read, change and delete another's rows ([Testing](testing.md)). Remove
      `UseTenantry()` once and see it fail.
- [ ] The build treats Tenantry's warnings as errors:
      `<WarningsAsErrors>TNY1001;TNY1002;TNY1004;TNY2001</WarningsAsErrors>` ([Analyzers](analyzers.md)).
- [ ] Event 2001, a refused write to another tenant's row, raises an alert ([Diagnostics](diagnostics.md#logs)).
- [ ] Log entries and traces carry the tenant's id ([Diagnostics](diagnostics.md)).

## With a database per tenant

- [ ] A deployment step migrates every tenant's database, suspended tenants' too, and fails when one fails
      ([Creating and migrating tenant databases](efcore-integration.md#creating-and-migrating-tenant-databases)).
- [ ] A tenant's id is checked before it becomes part of a connection string
      ([Database per tenant](efcore-integration.md#database-per-tenant)).
- [ ] Backups are taken for each database, and restoring one tenant has been tried.

With Tenantry Pro, see its [documentation](https://tenantry.dev/docs/pro) for the licence key, the migration step and the
rights each login needs.
