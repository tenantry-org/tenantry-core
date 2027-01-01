# `UnmarkedEntityTypeBehavior` enum

Namespace: `Tenantry.EfCore` · Package: `Tenantry.EfCore` · [API reference](README.md)

What a context does when its model has tenant-owned entity types and also entity types that are neither tenant-owned nor marked as shared across tenants. Set with [`EfCoreIsolationOptions.OnUnmarkedEntityType`](tenantry-efcore-efcoreisolationoptions.md).

An entity type that is not tenant-owned is shared by every tenant, and the model alone does not say whether that is meant. Marking each shared type finds a type left without [`ITenantEntity<TKey>`](tenantry-itenantentity.md) by mistake. A context applies its behaviour whenever EF Core compiles one of its queries, and on every save, before anything is read or written. Contexts with different values never share a compiled query: each value has its own model, so a static compiled query (`EF.CompileQuery`) used by contexts with different values throws EF Core's "executed with a different model" error. Keep one per value. A model with no tenant-owned entity type, such as a database-per-tenant context's, is never checked.

```csharp
public enum UnmarkedEntityTypeBehavior
```

## Values

| Value | Description |
|-------|-------------|
| `Allow = 0` | Use the model as it is. Event 2009 is still logged for unmarked types that have a required foreign key to a tenant-owned one. |
| `Warn = 1` | Use the model, and log a structured warning naming the unmarked entity types (event 2006), once for each model EF Core builds. The default. |
| `Reject = 2` | Throw [`TenantIsolationViolationException`](tenantry-tenantisolationviolationexception.md) of kind [`TenantIsolationViolationKind.ModelConfiguration`](tenantry-tenantisolationviolationkind.md), naming the unmarked entity types, before the first query or save. A value outside the enum does the same. |
