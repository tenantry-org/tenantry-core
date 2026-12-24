namespace Tenantry.EfCore.Tests.Infrastructure;

/// <summary>
/// Starts the options of a context a test builds by hand. EF Core builds an internal service provider for each set of
/// options, the order they are set in included, and throws once a process has built more than twenty; the core options
/// come first, as <c>AddDbContext</c> puts them, so these contexts share the registered contexts' providers.
/// <see cref="InternalServiceProviderBudget"/> fails the run above eighteen.
/// </summary>
internal static class TestDbOptions
{
    public static DbContextOptionsBuilder<TContext> For<TContext>()
        where TContext : DbContext =>
        new DbContextOptionsBuilder<TContext>().EnableServiceProviderCaching();
}
