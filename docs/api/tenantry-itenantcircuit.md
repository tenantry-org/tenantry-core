# `ITenantCircuit` interface

Namespace: `Tenantry` · Package: `Tenantry.AspNetCore` · [API reference](README.md)

The tenant of the Blazor Server circuit a component runs in, and a way to run code as that tenant when something outside the circuit starts it. `AddInteractiveServerComponents().AddTenantry()` registers it, one for each circuit.

Blazor runs a circuit's own activity (a browser event, a JavaScript interop call, a navigation) with the circuit's tenant current. An event that another request, a background service or a timer raises runs its handlers with *that* code's tenant, or with none, and `ComponentBase.InvokeAsync` does not change it. A component that reloads its data in such a handler would show its user the other tenant's rows. Run the reload with [`ITenantCircuit.RunAsync`](tenantry-itenantcircuit.md):

```csharp
private void OnOrderSaved(object? sender, EventArgs e) =>
    _ = InvokeAsync(async () =>
    {
        try
        {
            await Circuit.RunAsync(ReloadAsync);
        }
        catch (Exception exception)
        {
            await DispatchExceptionAsync(exception);
        }
    });
```

Render inside `RunAsync` too (`StateHasChanged`), so child components that load data as they get their parameters do so as the circuit's tenant.

While a component is prerendered there is no circuit, and the tenant is the one of the request that renders it.

```csharp
public interface ITenantCircuit
```

## Properties

### `Tenant`

The tenant the circuit opened with, or [null](https://learn.microsoft.com/dotnet/csharp/language-reference/keywords/null) for a circuit without one. It stays the same as long as the circuit lives, whatever is current.

```csharp
ITenantDescriptor? Tenant { get; }
```

Value: [`ITenantDescriptor`](tenantry-itenantdescriptor.md)

## Methods

### `RunAsync(Func<Task>)`

Runs `work` with the circuit's tenant current, or with no tenant current in a circuit without one, after checking that the tenant still exists and is active. What was current before is current again when the returned task completes.

```csharp
Task RunAsync(Func<Task> work)
```

Parameters:

- `work` `Func<Task>`: The code to run. It continues on the caller's synchronization context.

Returns: `Task`: A task that completes when `work` does.

Exceptions:

- [`TenantNotFoundException`](tenantry-tenantnotfoundexception.md): The store no longer has the circuit's tenant.
- [`TenantInactiveException`](tenantry-tenantinactiveexception.md): An activity validator refuses the circuit's tenant.
- `InvalidOperationException`: Tenantry is not registered.

### `RunAsync<TResult>(Func<Task<TResult>>)`

Runs `work` as [`ITenantCircuit.RunAsync`](tenantry-itenantcircuit.md) does, and returns its result.

```csharp
Task<TResult> RunAsync<TResult>(Func<Task<TResult>> work)
```

Type parameters:

- `TResult`: The type of the result.

Parameters:

- `work` `Func<Task<TResult>>`: The code to run. It continues on the caller's synchronization context.

Returns: `Task<TResult>`: The result of `work`.

Exceptions:

- [`TenantNotFoundException`](tenantry-tenantnotfoundexception.md): The store no longer has the circuit's tenant.
- [`TenantInactiveException`](tenantry-tenantinactiveexception.md): An activity validator refuses the circuit's tenant.
- `InvalidOperationException`: Tenantry is not registered.
