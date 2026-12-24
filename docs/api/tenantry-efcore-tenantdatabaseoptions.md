# `TenantDatabaseOptions` class

Namespace: `Tenantry.EfCore` · Package: `Tenantry.EfCore` · [API reference](README.md)

How `AddDbContextPerTenantDatabase` creates its contexts.

```csharp
public sealed class TenantDatabaseOptions
```

## Properties

### `MaxCachedDatabases`

The most tenant databases whose options and pool are kept for reuse. Beyond it, the ones used longest ago are let go, and made again if their tenant returns. Defaults to 1000.

```csharp
public int MaxCachedDatabases { get; set; }
```

Value: `int`

It bounds memory only. It does not limit how many tenants or connections there can be.

### `PoolSize`

The most contexts the pool of one tenant database keeps for reuse. Defaults to 1024.

```csharp
public int PoolSize { get; set; }
```

Value: `int`

### `Pooled`

Whether contexts are pooled, as with `AddDbContextPool`. Defaults to [false](https://learn.microsoft.com/dotnet/csharp/language-reference/builtin-types/bool).

```csharp
public bool Pooled { get; set; }
```

Value: `bool`

A pooled context needs a constructor that takes only its options, and must keep no state of its own between leases. Each tenant database has a pool of its own.
