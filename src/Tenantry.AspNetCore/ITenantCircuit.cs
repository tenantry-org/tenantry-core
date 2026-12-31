// Beside ITenantContext, which components already use.
// ReSharper disable once CheckNamespace
namespace Tenantry;

/// <summary>
/// The tenant of the Blazor Server circuit a component runs in, and a way to run code as that tenant when something
/// outside the circuit starts it. <c>AddInteractiveServerComponents().AddTenantry()</c> registers it, one for each
/// circuit.
/// </summary>
/// <remarks>
/// <para>
/// Blazor runs a circuit's own activity (a browser event, a JavaScript interop call, a navigation) with the circuit's
/// tenant current. An event that another request, a background service or a timer raises runs its handlers with
/// <em>that</em> code's tenant, or with none, and <c>ComponentBase.InvokeAsync</c> does not change it. A component that
/// reloads its data in such a handler would show its user the other tenant's rows. Run the reload with
/// <see cref="RunAsync(Func{Task})"/>:
/// </para>
/// <code>
/// private void OnOrderSaved(object? sender, EventArgs e) =>
///     _ = InvokeAsync(async () =>
///     {
///         try
///         {
///             await Circuit.RunAsync(ReloadAsync);
///         }
///         catch (Exception exception)
///         {
///             await DispatchExceptionAsync(exception);
///         }
///     });
/// </code>
/// <para>
/// Render inside <c>RunAsync</c> too (<c>StateHasChanged</c>), so child components that load data as they get their
/// parameters do so as the circuit's tenant.
/// </para>
/// <para>
/// While a component is prerendered there is no circuit, and the tenant is the one of the request that renders it.
/// </para>
/// </remarks>
public interface ITenantCircuit
{
    /// <summary>
    /// The tenant the circuit opened with, or <see langword="null"/> for a circuit without one. It stays the same as long
    /// as the circuit lives, whatever is current.
    /// </summary>
    ITenantDescriptor? Tenant { get; }

    /// <summary>
    /// Runs <paramref name="work"/> with the circuit's tenant current, or with no tenant current in a circuit without one,
    /// after checking that the tenant still exists and is active. What was current before is current again when the
    /// returned task completes.
    /// </summary>
    /// <param name="work">The code to run. It continues on the caller's synchronization context.</param>
    /// <returns>A task that completes when <paramref name="work"/> does.</returns>
    /// <exception cref="TenantNotFoundException">The store no longer has the circuit's tenant.</exception>
    /// <exception cref="TenantInactiveException">An activity validator refuses the circuit's tenant.</exception>
    /// <exception cref="InvalidOperationException">Tenantry is not registered.</exception>
    Task RunAsync(Func<Task> work);

    /// <summary>
    /// Runs <paramref name="work"/> as <see cref="RunAsync(Func{Task})"/> does, and returns its result.
    /// </summary>
    /// <typeparam name="TResult">The type of the result.</typeparam>
    /// <param name="work">The code to run. It continues on the caller's synchronization context.</param>
    /// <returns>The result of <paramref name="work"/>.</returns>
    /// <exception cref="TenantNotFoundException">The store no longer has the circuit's tenant.</exception>
    /// <exception cref="TenantInactiveException">An activity validator refuses the circuit's tenant.</exception>
    /// <exception cref="InvalidOperationException">Tenantry is not registered.</exception>
    Task<TResult> RunAsync<TResult>(Func<Task<TResult>> work);
}
