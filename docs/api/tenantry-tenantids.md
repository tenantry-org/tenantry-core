# `TenantIds` class

Namespace: `Tenantry` · Package: `Tenantry.Core` · [API reference](README.md)

An extension point: for code that extends the package, such as another package that builds on it. An application rarely needs it.

Tenant ids as text, and the ids Tenantry reserves for "no tenant". Tenantry formats and parses tenant ids this way wherever they leave or enter the process: in log scopes and traces, in the headers Tenantry.Http and Tenantry.Pro's jobs and messages carry, and in the identifiers [`ITenantStore<TKey>.FindByIdentifierAsync`](tenantry-itenantstore.md) reads by default.

```csharp
[EditorBrowsable(EditorBrowsableState.Advanced)]
public static class TenantIds
```

## Methods

### `FormatExact<TKey>(TKey)`

Formats a tenant id as [`TenantIds.Format<TKey>`](tenantry-tenantids.md) does, where the text decides whose data is used: a cache key, or an id sent to another service. Throws when the key type does not read the same id back from it.

```csharp
public static string FormatExact<TKey>(TKey tenantId) where TKey : IEquatable<TKey>, IParsable<TKey>
```

Type parameters:

- `TKey`: The tenant identifier type.

Parameters:

- `tenantId` `TKey`: The tenant id.

Returns: `string`: The id as text, which no other tenant's id has.

Exceptions:

- `ArgumentNullException`: `tenantId` is null.
- `InvalidOperationException`: The key type's `TryParse` does not read the text back as the same id.

A key type that does not override `ToString()` can write every id as the same text, its type name. Every tenant would then share one cache entry.

### `Format<TKey>(TKey)`

Formats a tenant id with the invariant culture, so it reads the same on every machine: `42`, a GUID's `D` format, or a string as it is.

```csharp
public static string Format<TKey>(TKey tenantId) where TKey : IEquatable<TKey>, IParsable<TKey>
```

Type parameters:

- `TKey`: The tenant identifier type.

Parameters:

- `tenantId` `TKey`: The tenant id.

Returns: `string`: The id as text.

Exceptions:

- `ArgumentNullException`: `tenantId` is null.

### `IsReserved<TKey>(TKey?)`

Returns true when `tenantId` is [null](https://learn.microsoft.com/dotnet/csharp/language-reference/keywords/null), the key type's default (`Empty`, `0`) or an empty string. [`ITenantContext<TKey>.CurrentTenantId`](tenantry-itenantcontext.md) has that value when no tenant is current, so no tenant can have it, and an entity whose `TenantId` has it belongs to no tenant yet.

```csharp
public static bool IsReserved<TKey>(TKey? tenantId) where TKey : IEquatable<TKey>, IParsable<TKey>
```

Type parameters:

- `TKey`: The tenant identifier type.

Parameters:

- `tenantId` `TKey`: The tenant id.

Returns: `bool`: Whether the id is one Tenantry reserves for "no tenant".

### `TryParse<TKey>(string?, out TKey)`

Parses `text` as a tenant id with the invariant culture, as [`TenantIds.Format<TKey>`](tenantry-tenantids.md) writes it. Returns false for text that does not parse and for the ids Tenantry reserves for "no tenant" ([`TenantIds.IsReserved<TKey>`](tenantry-tenantids.md)), so a parsed id can name a tenant.

```csharp
public static bool TryParse<TKey>(string? text, out TKey tenantId) where TKey : IEquatable<TKey>, IParsable<TKey>
```

Type parameters:

- `TKey`: The tenant identifier type.

Parameters:

- `text` `string`: The text, from a header, a route value or a claim.
- `tenantId` `TKey`: The parsed id, when this returns true.

Returns: `bool`: Whether `text` is a tenant id.
