# `ITenantBuilder` interface

Namespace: `Tenantry` · Package: `Tenantry.Core` · [API reference](README.md)

The builder `AddTenantry` passes to its configuration callback, without the tenant key type. Features that take a type parameter of their own register through [`ITenantBuilder.Add`](tenantry-itenantbuilder.md), so their callers never repeat the key type.

Tenantry implements it, and a minor release may add members to it.

```csharp
public interface ITenantBuilder
```

## Properties

### `Services`

Gets the application's service collection.

```csharp
IServiceCollection Services { get; }
```

Value: `IServiceCollection`

## Methods

### `Add(ITenantRegistration)`

Applies `registration` with the tenant key type this builder was created for.

```csharp
[EditorBrowsable(EditorBrowsableState.Advanced)]
void Add(ITenantRegistration registration)
```

Parameters:

- `registration` [`ITenantRegistration`](tenantry-itenantregistration.md): The registration to apply.

### `UseStore<TStore>()`

Registers a custom [`ITenantStore<TKey>`](tenantry-itenantstore.md) implementation, as [`ITenantBuilder<TKey>.UseStore<TStore>`](tenantry-itenantbuilder-1.md) does, after a method that returns the builder without its key type.

```csharp
ITenantBuilder UseStore<TStore>() where TStore : class
```

Type parameters:

- `TStore`: The store type, created through dependency injection. It implements [`ITenantStore<TKey>`](tenantry-itenantstore.md) for the application's tenant key type.

Returns: [`ITenantBuilder`](tenantry-itenantbuilder.md): The same builder for chaining.

Exceptions:

- `InvalidOperationException`: A tenant store is already registered, or `TStore` does not implement [`ITenantStore<TKey>`](tenantry-itenantstore.md) for the builder's key type.

### `ValidateTenantActivity<TValidator>()`

Adds an activity validator, as [`ITenantBuilder<TKey>.ValidateTenantActivity<TValidator>`](tenantry-itenantbuilder-1.md) does, after a method that returns the builder without its key type.

```csharp
ITenantBuilder ValidateTenantActivity<TValidator>() where TValidator : class
```

Type parameters:

- `TValidator`: The validator type, created through dependency injection. It implements [`ITenantActivityValidator<TKey>`](tenantry-itenantactivityvalidator.md) for the application's tenant key type.

Returns: [`ITenantBuilder`](tenantry-itenantbuilder.md): The same builder for chaining.

Exceptions:

- `InvalidOperationException`: `TValidator` does not implement [`ITenantActivityValidator<TKey>`](tenantry-itenantactivityvalidator.md) for the builder's key type.
