namespace Tenantry.AspNetCore.Internal;

/// <summary>
/// Keeps the tenant that is current when it is created: <see cref="TenantActivityCircuitHandler"/> creates it as the
/// circuit opens, and a component that is prerendered as the request renders it.
/// </summary>
internal sealed class TenantCircuit(IServiceProvider services) : ITenantCircuit
{
    public ITenantDescriptor? Tenant { get; } =
        TenantActivityCheck.CurrentTenant(services, TenantActivityCircuitHandler.Registration);

    public async Task RunAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);

        using var current = TenantActivityCheck.MakeCurrent(services, TenantActivityCircuitHandler.Registration, Tenant);

        // Components run on their circuit's dispatcher, and must continue there.
        await CheckAsync().ConfigureAwait(true);
        await work().ConfigureAwait(true);
    }

    public async Task<TResult> RunAsync<TResult>(Func<Task<TResult>> work)
    {
        ArgumentNullException.ThrowIfNull(work);

        using var current = TenantActivityCheck.MakeCurrent(services, TenantActivityCircuitHandler.Registration, Tenant);
        await CheckAsync().ConfigureAwait(true);
        return await work().ConfigureAwait(true);
    }

    private ValueTask CheckAsync() =>
        TenantActivityCheck.ThrowIfInactiveAsync(services, TenantActivityCircuitHandler.Registration, CancellationToken.None);
}
