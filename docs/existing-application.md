# Adding Tenantry to an existing application

[Getting started](getting-started.md) builds a new application. This guide adds Tenantry to an application that already
has users and data, in a shared database: which entities to mark, how to assign the rows you already have, and which code
the change breaks. Registering Tenantry, the middleware and the context is the same as in Getting started.

Do it in this order, on a copy of your production data first:

1. [Decide which entities belong to a tenant](#1-decide-which-entities-belong-to-a-tenant).
2. [Mark them](#2-mark-them), keeping an owner column you already have.
3. [Write the migration](#3-write-the-migration), which gives every existing row its tenant.
4. [Check that every row has one](#4-check-the-rows).
5. [Fix the code the change breaks](#5-fix-the-code-the-change-breaks).
6. [Test it](#6-test-it).

> **Assign the rows you already have.** A new `TenantId` column gives each of them the key type's default (`Guid.Empty`,
> `0` or `""`), which means "no tenant". No tenant then sees them, ASP.NET Core Identity does not find the users among
> them, and nothing is logged, as a query that finds no rows is not an error.

## 1. Decide which entities belong to a tenant

Mark an entity when each of its rows belongs to one tenant. Leave it unmarked when every tenant must see the same rows.

| Usually tenant-owned | Usually shared |
|----------------------|----------------|
| Orders, invoices, projects, documents, and users of one tenant | Countries, currencies, plans, a product catalogue for everyone |
| Child rows of those: order lines, comments, attachments | The table that lists your tenants (`Organisation`, `Account`) |
| Join entities with a key or columns of their own between tenant-owned types | Membership rows that say which tenants a user belongs to |

The most common gap is an unmarked child: `db.Orders` is filtered, and `db.OrderLines` still returns every tenant's
lines. Mark children too, and mark the shared types as shared: Tenantry logs a warning that names every type that is
neither, and can refuse the model instead
([Entity types that are not tenant-owned](efcore-integration.md#entity-types-that-are-not-tenant-owned)).

Use the type of your existing owner id as the tenant key: `Guid`, `int`, `long` or `string`. Your table of customers
becomes the [tenant store](tenant-stores.md#writing-a-store).

## 2. Mark them

An entity with no owner column gets one:

```csharp
using Tenantry;

public class OrderLine : TenantEntity<Guid>   // adds public Guid TenantId { get; set; }
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public string Product { get; set; } = "";
}
```

An entity that already has one keeps its column. Rename the property to `TenantId` and map it to the old column, so that
no data moves:

```csharp
using Microsoft.EntityFrameworkCore;
using Tenantry;

public class Organisation
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public class Order : ITenantEntity<Guid>
{
    public int Id { get; set; }
    public string Reference { get; set; } = "";
    public Guid TenantId { get; private set; }                 // was OrganisationId
    public Organisation? Organisation { get; private set; }
}

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Organisation>().IsSharedAcrossTenants();
        modelBuilder.Entity<Order>(order =>
        {
            order.Property(o => o.TenantId).HasColumnName("OrganisationId");
            order.HasOne(o => o.Organisation).WithMany().HasForeignKey(o => o.TenantId).OnDelete(DeleteBehavior.Restrict);

            // Queries filter on the tenant, so it leads their indexes, and a unique value is unique within a tenant.
            order.HasIndex(o => new { o.TenantId, o.Reference }).IsUnique();   // was HasIndex(o => o.Reference)
        });
    }
}
```

With a private setter, the compiler finds each line that set the owner id by hand. Delete those lines: Tenantry stamps
the id, through EF Core. The property must be a public `TenantId` of the key type, so implementing the interface
explicitly is refused when the model is built.

Inheritance hierarchies, owned types and join entities have rules of their own
([Owned and multi-table entities](efcore-advanced.md)). For users, see
[ASP.NET Core Identity](aspnetcore-identity.md).

## 3. Write the migration

Call `UseTenantry()` on the context, add the migration, and read the generated file before you apply it:

```bash
dotnet ef migrations add AddTenantry
```

### When the column is new

EF Core adds the column with a default value, which the rows you already have then hold. Assign them in the same
migration, after the `AddColumn` and before any index that includes the column. Use SQL, as `ExecuteUpdate` may not set
`TenantId`. Then drop the default, so that a row inserted outside EF Core fails instead of silently belonging to no
tenant:

```csharp no-compile
migrationBuilder.AddColumn<Guid>(
    name: "TenantId",
    table: "OrderLines",
    nullable: false,
    defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

// Each line belongs to its order's tenant. "OrganisationId" is the column Order.TenantId is mapped to.
migrationBuilder.Sql("""
    UPDATE "OrderLines" SET "TenantId" =
        (SELECT "OrganisationId" FROM "Orders" WHERE "Orders"."Id" = "OrderLines"."OrderId")
    """);

// Drop the default that AddColumn added.
migrationBuilder.AlterColumn<Guid>(
    name: "TenantId",
    table: "OrderLines",
    nullable: false,
    oldClrType: typeof(Guid),
    oldDefaultValue: new Guid("00000000-0000-0000-0000-000000000000"));
```

Where a row's tenant comes from depends on your application:

- A child row takes its parent's, as above. Assign parents before children.
- An application that served one customer until now gives every row to that customer:
  `UPDATE "Orders" SET "TenantId" = '<that tenant's id>'`.
- Rows with neither need a decision from someone who knows the data. A guess shows one customer's rows to another.

Write the SQL for your database. Double-quoted names work on SQL Server, PostgreSQL and SQLite, and MySQL uses
backticks. EF Core stores a `Guid` in SQLite as upper-case text, so write a literal one in upper case there. On a large
table, one `UPDATE` holds its locks until it finishes: add the column as nullable in a first deployment, fill it in
batches, and make it required in a second.

### When you kept a column

The migration should leave the column alone, and only drop and create the indexes you changed. EF Core also drops the
foreign key's single-column index when another index starts with that column. If the migration drops, adds or renames the
column, the `HasColumnName` mapping is missing. If it makes the column required, some rows may have no owner: assign those
with SQL before the `AlterColumn`.

## 4. Check the rows

After applying the migration, count the rows of each tenant-owned table that name no tenant you have:

```sql
SELECT COUNT(*) FROM "OrderLines"
WHERE "TenantId" NOT IN (SELECT "Id" FROM "Organisations");   -- expect 0
```

A row still holding the default is counted, as no tenant has that id. To look at such rows from the application, query
with `IgnoreQueryFilters()`.

## 5. Fix the code the change breaks

- **Code that sets the owner id.** Delete it: Tenantry stamps new rows.
- **Code that filters by the owner id.** It still works, and is no longer needed.
- **`db.Update(new Order { Id = id, … })` from a request body.** It is refused, as the new instance has no tenant. Load
  the entity, then change it ([Troubleshooting](troubleshooting.md#tenantisolationviolationexception-on-save)).
- **Admin pages and reports across tenants.** Add `IgnoreQueryFilters()` to those queries only, behind an authorization
  policy ([Cross-tenant queries](efcore-integration.md#bypassing-the-filter-admin--reporting)).
- **Background jobs, hosted services and message handlers.** They have no request, so no tenant: reads find nothing and
  saves throw. Run each unit of work in a tenant's scope ([Non-HTTP hosts](non-http-hosts.md)).
- **Raw SQL, stored procedures and Dapper.** Tenantry does not see them. Add the tenant's condition yourself
  ([What is and isn't isolated](efcore-integration.md#what-is-and-isnt-isolated)).
- **Caches.** Data cached before the change, or under a key without the tenant, is read by every tenant: clear the cache
  as you deploy, and isolate it ([Caching](caching.md)).
- **Endpoints that work without a tenant**, such as sign-in, sign-up and health checks. Mark them with
  `AllowMissingTenant()` when you set `RequireTenantByDefault()` ([Access control](access-control.md)).

Deploy the migration and the code together. The old version of the application does not know the new column, so its
inserts fail once the default is gone.

## 6. Test it

Write a test that signs in as one tenant and fails to read, change and delete another's rows, through the registration
your application really uses ([Testing](testing.md)). Remove `UseTenantry()` once and see it fail. Then go through the
[production checklist](production-checklist.md).

## See also

- [EF Core integration](efcore-integration.md): the query filter, the save checks and [migrations](efcore-integration.md#migrations)
- [Choosing how to isolate tenants](choosing-isolation.md)
- [For AI coding agents](ai-agents.md): the same work as steps for an agent
