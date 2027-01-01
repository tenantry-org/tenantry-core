# Choosing how to isolate tenants

Decide where each tenant's rows live before you add a table, as it shapes migrations, backups and cost. If you are not
sure, start with a shared database.

| | Shared database | Database per tenant | Schema per tenant | Mixed mode |
|-|-----------------|---------------------|-------------------|------------|
| Package | Tenantry | Tenantry; [Tenantry Pro](https://tenantry.dev/pro) provisions and migrates | Tenantry Pro | Tenantry Pro |
| What separates tenants | A `TenantId` on each row, which Tenantry adds to queries and checks in saves | A connection to the tenant's own database, and the `TenantId` on entities that have one | The tenant's own tables, and the `TenantId` on entities that have one | Either, chosen for each tenant |
| Raw SQL that forgets the tenant | Reaches every tenant's rows | Reaches one tenant's database | Must name the schema itself, so it can reach any tenant's | As for that tenant |
| Adding a tenant | Insert a row in your tenants table | Create and migrate a database | Create and migrate a schema | As for that tenant |
| Migrations | Once | Once for each tenant | Once for each tenant | Once, and once for each separate tenant |
| Restoring one tenant | By hand, from a restored copy | Restore its database | By hand, from a restored copy | As for that tenant |
| One tenant's load | Slows the others, unless you limit it | Can move to another server | Slows the others | Large tenants can move out |
| Connections to the server | One pool | A pool for each tenant database, all counted in the server's limit ([Connections](efcore-integration.md#connections)) | One pool | One pool, and one for each separate tenant |
| Reporting across tenants | One query | A query for each database | A query for each schema | Both |
| Databases | Any EF Core relational provider | Any EF Core relational provider | SQL Server, PostgreSQL | SQL Server, PostgreSQL |

## Start with a shared database

It costs least to run, adding a tenant is an insert, and one migration updates everyone. Choose something else when one of
these holds:

- A contract or a regulation asks for a customer's data to be stored apart, or in a region or with a key of its own.
- You must be able to restore, export or delete one customer's data without touching the others'.
- One customer is so large, or so busy, that it needs hardware of its own.

If that is true of every tenant, use a database per tenant. If it is true of a few, use mixed mode: those get a database
of their own, and the rest share one.

Schema per tenant sits between the two. It keeps tables apart on one server without a database for each tenant, but the
tenants still share that server's resources and backups, and each schema adds its own tables, so migrations take longer
with every tenant.

## Changing later

Your entities, queries and endpoints stay the same: every way uses `ITenantEntity<TKey>` and the same resolution. What
changes is how the context is registered, and the data has to be copied. So:

- Make tenant-owned entities `ITenantEntity<TKey>` whichever way you choose. With a database per tenant it still hides
  another tenant's rows when a connection string is wrong, though not what is saved there, and the rows can be merged
  later.
- Prefer `Guid` keys for your rows. With generated `int` keys, two tenants' databases hold the same ids, and merging them
  means renumbering.

With Tenantry Pro's mixed mode, [Moving a tenant](https://tenantry.dev/docs/pro/moving-a-tenant) has the steps and the SQL
to take one tenant from the shared database to its own.

## See also

- [EF Core integration](efcore-integration.md): a shared database, and [a database per tenant](efcore-integration.md#database-per-tenant)
- [What is and isn't isolated](efcore-integration.md#what-is-and-isnt-isolated)
- [Mixed mode](https://tenantry.dev/docs/pro/mixed-mode) and
  [schema per tenant](https://tenantry.dev/docs/pro/schema-per-tenant) in Tenantry Pro
