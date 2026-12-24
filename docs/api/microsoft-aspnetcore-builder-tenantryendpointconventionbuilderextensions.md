# `TenantryEndpointConventionBuilderExtensions` class

Namespace: `Microsoft.AspNetCore.Builder` · Package: `Tenantry.AspNetCore` · [API reference](README.md)

Extension methods for applying Tenantry endpoint metadata.

```csharp
public static class TenantryEndpointConventionBuilderExtensions
```

## Methods

### `AllowMissingTenant<TBuilder>(TBuilder)`

Allows the endpoint to execute without a resolved tenant, even when tenant resolution is required by default.

```csharp
public static TBuilder AllowMissingTenant<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
```

Type parameters:

- `TBuilder`: The endpoint convention builder type.

Parameters:

- `builder` `TBuilder`: The endpoint, or group of endpoints, to configure.

Returns: `TBuilder`: The same `builder` for chaining.

With both this and `RequireTenant` on an endpoint, the one added last wins. A [`RequireTenantAttribute`](tenantry-aspnetcore-requiretenantattribute.md) or [`AllowMissingTenantAttribute`](tenantry-aspnetcore-allowmissingtenantattribute.md) on a controller, action, Razor Page, Razor component or hub wins over it, so on `MapControllers()` and the like it applies to those without one.

### `RequireTenant<TBuilder>(TBuilder)`

Requires Tenantry to resolve a tenant for the endpoint.

```csharp
public static TBuilder RequireTenant<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
```

Type parameters:

- `TBuilder`: The endpoint convention builder type.

Parameters:

- `builder` `TBuilder`: The endpoint, or group of endpoints, to configure.

Returns: `TBuilder`: The same `builder` for chaining.

With both this and `AllowMissingTenant` on an endpoint, the one added last wins. A [`RequireTenantAttribute`](tenantry-aspnetcore-requiretenantattribute.md) or [`AllowMissingTenantAttribute`](tenantry-aspnetcore-allowmissingtenantattribute.md) on a controller, action, Razor Page, Razor component or hub wins over it, so on `MapControllers()` and the like it applies to those without one.

A request that reaches the endpoint without passing `app.UseTenantry()`, in another branch of the pipeline or because the endpoint short-circuits, gets `500`, and log event 1017 says why.
