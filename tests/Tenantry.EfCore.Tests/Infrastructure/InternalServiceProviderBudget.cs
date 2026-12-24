using System.Collections;
using System.Reflection;

[assembly: AssemblyFixture(typeof(InternalServiceProviderBudget))]

namespace Tenantry.EfCore.Tests.Infrastructure;

/// <summary>
///     Fails the run, once every test has run, when the tests have made EF Core build more than
///     <see cref="Budget" /> internal service providers. EF Core throws <c>ManyServiceProvidersCreatedWarning</c> in
///     whichever context builds the 21st, which is seldom in the test that added one, so this keeps two in hand and
///     names the count.
/// </summary>
public sealed class InternalServiceProviderBudget : IDisposable
{
    /// <summary>The most internal service providers the tests may build, two below EF Core's limit of twenty.</summary>
    public const int Budget = 18;

    public void Dispose()
    {
        // EF Core does not expose the count, so it is read from its cache, and a change there fails the run rather than
        // passing it unchecked.
        var cache = Type.GetType("Microsoft.EntityFrameworkCore.Internal.ServiceProviderCache, Microsoft.EntityFrameworkCore", throwOnError: true)!;
        var built = cache.GetField("_configurations", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(cache.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)) as ICollection ??
            throw new InvalidOperationException(
                "EF Core's ServiceProviderCache no longer keeps its providers in _configurations: count them another way.");

        if (built.Count > Budget)
            throw new InvalidOperationException(
                $"The tests made EF Core build {built.Count} internal service providers, more than {Budget}; it throws " +
                "ManyServiceProvidersCreatedWarning at the 21st. A context gets a new one for each new shape of options: " +
                "other extensions or the same in another order, or another ConfigureWarnings or ReplaceService. Give the " +
                "new test the options another test uses (TestDbOptions).");
    }
}
