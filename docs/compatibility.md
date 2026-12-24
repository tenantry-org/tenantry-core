# Compatibility

The .NET versions, EF Core versions and databases Tenantry supports, and how its package dependencies are declared.

## .NET versions

| .NET | Microsoft support | Tenantry | Supported until |
|------|-------------------|----------|-----------------|
| .NET 10 | LTS, until 14 November 2028 | Primary | .NET 10's end of support |
| .NET 11 | STS, two years from its release on 10 November 2026 | Primary | .NET 11's end of support |

The packages target net10.0 and net11.0. The net11.0 builds depend on .NET 11.0.0; prereleases before .NET 11 shipped on
10 November 2026 were built against its release candidate.

.NET 8 and 9, which Microsoft stopped patching on 10 November 2026, are not supported from 0.8: Tenantry 0.7 is the
last release with net8.0 and net9.0 builds. Tenantry 0.7 and its documentation said those would be supported until
10 November 2027. That is withdrawn: 0.7 gets no more fixes for them. Move to .NET 10.

## EF Core

Each target framework's build of `Tenantry.EfCore` accepts only that framework's EF Core major, from the release below,
and is compiled and tested against it.

| Target framework | EF Core |
|------------------|---------|
| net10.0 | 10.0.12 or later 10.x |
| net11.0 | 11.0.0 or later 11.x |

The tests run against these minimums.

## Databases

Tenantry works with any relational EF Core provider that reports the rows an `UPDATE` or `DELETE` matched, as it uses
only standard EF Core features. A forged write matches no row, which EF Core reports as a concurrency failure.

These combinations run the write-isolation suite against a real database on every build:

| Database | EF Core provider | Framework | Status |
|----------|------------------|-----------|--------|
| SQLite (in-memory) | `Microsoft.EntityFrameworkCore.Sqlite` | .NET 10, 11 | Tested (unit suite) |
| SQL Server 2022 | `Microsoft.EntityFrameworkCore.SqlServer` 10.0.12, 11.0.0 | .NET 10, 11 | Tested |
| PostgreSQL 16 | `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.3, 11.0.0 | .NET 10, 11 | Tested |
| MySQL 8.4 | `Microting.EntityFrameworkCore.MySql` 10.0.12, 11.0.0 | .NET 10, 11 | Tested |
| MySQL 8.4 | `MySql.EntityFrameworkCore` (Oracle) 10.0.9 | .NET 10 | Tested |
| MySQL 8.4 | `MySql.EntityFrameworkCore` (Oracle) | .NET 11 | Not tested (only a preview, built against an EF Core 11 preview) |

Oracle's provider and its driver, `MySql.Data`, are licensed under GPL-2.0 with Oracle's Universal FOSS Exception.
Shipping them inside software that customers install, under a licence of your own, may need a commercial licence from
Oracle. Running them on your own servers distributes nothing. Tenantry's packages depend on neither.

`Microting.EntityFrameworkCore.MySql` is a maintained fork of `Pomelo.EntityFrameworkCore.MySql`, which has no release for
EF Core 10 or later. It keeps Pomelo's API and its MIT licence.

Each framework runs the suite with its own EF Core version. MariaDB is not tested.

On MySQL:

- Keep the default of reporting matched rows. With an option that reports changed rows, such as
  `UseAffectedRows=true`, an update that changes no values reports zero rows. EF Core then raises a false concurrency
  failure.
- Use a transactional engine such as InnoDB, the default. A save whose tenant check is another of its statements is
  undone by rolling it back, and a MyISAM table keeps the rows it wrote
  ([Saves that succeed or fail as a whole](efcore-advanced.md#saves-that-succeed-or-fail-as-a-whole)).

With `string` tenant ids, every tenant's id must be unique under the `TenantId` column's collation, as the database
compares ids under it. SQL Server's and MySQL's defaults ignore case
([String tenant ids and the database's collation](efcore-integration.md#string-tenant-ids-and-the-databases-collation)).

## Dependency versions

- `Microsoft.Extensions.*` packages take a minimum from the target framework's own major (10.0 on net10.0), with no
  upper bound. Microsoft ships every `Microsoft.Extensions` major for all supported frameworks, and current Azure SDKs
  can need a newer major than the framework's own.
- On net11.0, `Tenantry.Core`, `Tenantry.Caching` and `Tenantry.Options` declare no `Microsoft.Extensions.*` package
  dependency: they use the copies of `DependencyInjection.Abstractions`, `Caching.Abstractions`,
  `Logging.Abstractions` and `Options` in the shared framework, which the .NET runtime's own updates patch.
  `Tenantry.Http` still depends on `Microsoft.Extensions.Http`, which the shared framework does not include.
- EF Core is taken in the target framework's major only, as above.
- `Tenantry.EfCore`, `Tenantry.AspNetCore`, `Tenantry.Http`, `Tenantry.Caching` and `Tenantry.Options` take
  `Tenantry.Core` from their own release up to the next minor (`[x.y.z, x.(y+1).0)`), as a minor release may break
  the API before 1.0. Within a minor they can be updated separately.
- Until 1.0, Tenantry.Pro releases each minor version with Tenantry Core's, and runs on that Core minor.

CI checks that every minimum is a version the tests run against. A weekly job runs the whole test suite with every
dependency at the newest version it allows.

## API stability

Until 1.0, a minor release may break the API, and its changelog starts with what to change. From 1.0, only a major
release does, by [Semantic Versioning](https://semver.org).

These interfaces are for your code to implement, so from 1.0 a minor release adds to them only members with a default
implementation:

- `ITenantStore<TKey>`, `ITenantDescriptor<TKey>`, `ITenantEntity<TKey>`, `ITenantActivityValidator<TKey>`,
  `ITenantConnectionStringProvider<TKey>` and `ITenantInvalidationHandler<TKey>`;
- `ITenantResolver` and `ITenantAccessValidator<TKey>`;
- for packages that build on Tenantry: `ITenantRegistration`, `ITenantKeyTypeVisitor<TResult>`,
  `ITenantModelContributor` and `ITenantDbContextOptionsContributor`.

Tenantry implements the others, such as `ITenantBuilder<TKey>`, `ITenantContext<TKey>` and `ITenantScopeFactory<TKey>`,
and a minor release may add members to them. A mocking library's substitute keeps working; a class of your own that
implements one needs the new member.

The ids of log events and analyzer rules keep their meaning too. Their messages are for people and may change.

## Supported versions

Fixes other than security fixes go only into the latest minor version. Security fixes go into it too, and until 1.0
into some older Tenantry Core minors: the [security policy](../.github/SECURITY.md#supported-versions) says which.

## Details

### What Tenantry reads from EF Core

EF Core does not document three things Tenantry reads from it. Tests pin each for every EF Core major above, and the
weekly run takes the newest release of each major. If a release changed one:

- The expressions of `ExecuteUpdate` setters: Tenantry would reject every `ExecuteUpdate`.
- The name EF Core gives a failed transaction operation: Tenantry would refuse the commit after any failed transaction
  operation that follows a save relying on a tenant check.
- The query behind `GetDatabaseValues()` and `Reload()`: Tenantry would refuse every such read.

### The write-isolation suite

The suite covers forged writes, entities loaded under another tenant, unchanged-value updates, writes without a tenant,
`ExecuteUpdate`/`ExecuteDelete` and the `TenantId` guard, `GetDatabaseValues` of another tenant's row, pooled contexts,
and a database per tenant.

Every build runs it against the versions in the table: the oldest release of each provider that the tests allow, with
the ADO.NET driver that provider requires at the least. The server images are pinned: SQL Server 2022 CU27,
PostgreSQL 16.16 and MySQL 8.4.13. Only these versions run on every build.

Each week two more runs report what has changed since, so they find a break soon after a release:

- The newest release of each provider within its major, against the pinned images. It runs with the newest ADO.NET
  driver an application can update to: Npgsql and MySqlConnector in the major
  their provider supports, `Microsoft.Data.SqlClient` and `MySql.Data` at their newest release.
- The pinned packages against the newest server releases: SQL Server 2025, the latest PostgreSQL and MySQL releases,
  and MySQL's long-term support release.
