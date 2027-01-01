using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tenantry.Internal;

/// <summary>
/// The <see cref="ITenantBuilder{TKey}"/> that <c>AddTenantry</c> passes to its configuration callback.
/// </summary>
internal sealed class TenantBuilder<TKey>(IServiceCollection services) : ITenantBuilder<TKey>
    where TKey : IEquatable<TKey>, IParsable<TKey>
{
    public IServiceCollection Services { get; } = services;

    public void Add(ITenantRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);

        registration.Apply(this);
    }

    public ITenantBuilder<TKey> UseStore<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
        where TStore : class, ITenantStore<TKey>
    {
        TenantStores.ThrowIfRegistered<TKey>(Services);
        Services.AddScoped<ITenantStore<TKey>, TStore>();
        return this;
    }

    public ITenantBuilder<TKey> ValidateTenantActivity<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TValidator>()
        where TValidator : class, ITenantActivityValidator<TKey>
    {
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<ITenantActivityValidator<TKey>, TValidator>());
        return this;
    }

    ITenantBuilder ITenantBuilder.UseStore<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
    {
        ThrowUnlessImplements(typeof(ITenantStore<TKey>), typeof(TStore), "tenant store");
        TenantStores.ThrowIfRegistered<TKey>(Services);
        Services.AddScoped(typeof(ITenantStore<TKey>), typeof(TStore));
        return this;
    }

    ITenantBuilder ITenantBuilder.ValidateTenantActivity<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TValidator>()
    {
        ThrowUnlessImplements(typeof(ITenantActivityValidator<TKey>), typeof(TValidator), "activity validator");
        Services.TryAddEnumerable(
            ServiceDescriptor.Singleton(typeof(ITenantActivityValidator<TKey>), typeof(TValidator)));
        return this;
    }

    // What the constraint of the method with the key type checks when it compiles.
    private static void ThrowUnlessImplements(Type service, Type type, string role)
    {
        if (!service.IsAssignableFrom(type))
        {
            throw new InvalidOperationException(
                $"{type.Name} does not implement {service.Name.Split('`')[0]}<{typeof(TKey).Name}>, the {role} of this " +
                $"application's tenant key type '{typeof(TKey).Name}'.");
        }
    }
}

/// <summary>
/// Checks that an application registers one tenant store.
/// </summary>
internal static class TenantStores
{
    public static void ThrowIfRegistered<TKey>(IServiceCollection services)
        where TKey : IEquatable<TKey>, IParsable<TKey>
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(ITenantStore<TKey>) && !descriptor.IsKeyedService))
        {
            throw new InvalidOperationException(
                $"A tenant store is already registered for ITenantStore<{typeof(TKey).Name}>. Register one store, with " +
                "UseStore or UseInMemoryStore.");
        }
    }
}
