Tenantry filters EF Core queries and checks saves by tenant. It is Apache-2.0 and free for commercial use.

Install the templates, then create an application from one:

```bash
dotnet new install Tenantry.Templates
dotnet new tenantry-api -n Orders.Api
dotnet new tenantry-worker -n Orders.Worker
```

- `tenantry-api`: an ASP.NET Core API with EF Core. Callers authenticate with a JWT bearer token, pick a tenant with
  the `X-Tenant-Id` header, and Tenantry checks it against the token's `tenant_id` claims. Each tenant's rows are kept
  apart in one SQLite database.
- `tenantry-worker`: a worker service with EF Core that runs each message as the tenant it names, with
  `RunInScopeAsync`, which refuses a tenant the store does not have.

Each creates its database with an EF Core migration, so after you change an entity, run
`dotnet ef migrations add <Name>`. Add `--tests` for an xUnit project whose test checks that one tenant cannot read,
change or delete another's rows:

```bash
dotnet new tenantry-api -n Orders.Api --tests
cd Orders.Api/Orders.Api.Tests && dotnet test
```

Each references the Tenantry packages of the same version as the templates; `--TenantryVersion` picks another. The
projects target `net10.0` and reference Microsoft packages at 10.0.x, so building one needs the .NET 10 SDK or later,
and running it the .NET 10 runtime, although an older SDK can install the templates and create a project. A coding
agent working on an application made from them should follow
[the guide for AI coding agents](https://tenantry.dev/docs/core/ai-agents).

[Docs](https://tenantry.dev/docs/core) ·
[Source](https://github.com/tenantry-org/tenantry-core) ·
[Changelog](https://github.com/tenantry-org/tenantry-core/blob/master/CHANGELOG.md)

The package is licensed under the Apache License 2.0. The code it creates is under
[MIT No Attribution](https://github.com/tenantry-org/tenantry-core/blob/master/templates/content/LICENSE): it is yours to
use and change, with no notice to keep.
