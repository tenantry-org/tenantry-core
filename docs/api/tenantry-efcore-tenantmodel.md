# `TenantModel` class

Namespace: `Tenantry.EfCore` · Package: `Tenantry.EfCore` · [API reference](README.md)

An extension point: for code that extends the package, such as another package that builds on it. An application rarely needs it.

Reads which entity types of an EF Core model Tenantry isolates, for packages and tests that build on it.

```csharp
[EditorBrowsable(EditorBrowsableState.Advanced)]
public static class TenantModel
```

## Fields

### `SharedAcrossTenantsAnnotation`

The model annotation `IsSharedAcrossTenants()` sets.

```csharp
public const string SharedAcrossTenantsAnnotation = "Tenantry:SharedAcrossTenants"
```

Returns: `string`

## Methods

### `FindUnisolatedEntityTypes(IReadOnlyModel)`

Returns the entity types of `model` that are neither tenant-owned nor marked as shared by every tenant. Every tenant reads and writes their rows, as for a marked type.

```csharp
public static IReadOnlyList<IReadOnlyEntityType> FindUnisolatedEntityTypes(IReadOnlyModel model)
```

Parameters:

- `model` `IReadOnlyModel`: The model, such as `context.Model`.

Returns: `IReadOnlyList<IReadOnlyEntityType>`

It returns the types to mark, which are the roots of inheritance hierarchies. A derived type and an owned type are left out, as each follows its hierarchy's root or its owner. So is the join entity type of a many-to-many relationship with a tenant-owned type, whose rows `UseTenantry()` filters through that type (unless a query filter of the application's on that type reads other entities), and one that holds only the foreign keys to two shared types. [`EfCoreIsolationOptions.OnUnmarkedEntityType`](tenantry-efcore-efcoreisolationoptions.md) decides what `UseTenantry()` does with a model that has a tenant-owned entity type and types on this list.

### `HasTenantOwnedEntityTypes(IReadOnlyModel)`

Returns whether `model` has an entity type that implements [`ITenantEntity<TKey>`](tenantry-itenantentity.md), which is what `UseTenantry()` isolates. A model without one has nothing for Tenantry's filters and checks to do.

```csharp
public static bool HasTenantOwnedEntityTypes(IReadOnlyModel model)
```

Parameters:

- `model` `IReadOnlyModel`: The model, such as `context.Model`.

Returns: `bool`

### `IsSharedAcrossTenants(IReadOnlyEntityType)`

Returns whether `entityType` is marked as shared by every tenant, with [`SharedAcrossTenantsAttribute`](tenantry-sharedacrosstenantsattribute.md) or `IsSharedAcrossTenants()`, or belongs to a type that is: a base type of its hierarchy, or the type that owns it.

```csharp
public static bool IsSharedAcrossTenants(IReadOnlyEntityType entityType)
```

Parameters:

- `entityType` `IReadOnlyEntityType`: The entity type.

Returns: `bool`

### `IsTenantOwned(IReadOnlyEntityType)`

Returns whether `entityType` is tenant-owned: it implements [`ITenantEntity<TKey>`](tenantry-itenantentity.md), or it is an owned type whose owner is.

```csharp
public static bool IsTenantOwned(IReadOnlyEntityType entityType)
```

Parameters:

- `entityType` `IReadOnlyEntityType`: The entity type.

Returns: `bool`
