using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tenantry.EfCore.Internal;

/// <summary>
/// What the tenant query filter calls to read the current tenant:
/// <c>TenantFilter.HasTenant&lt;TKey&gt;(context) &amp;&amp; entity.TenantId.Equals(TenantFilter.CurrentTenantId&lt;TKey&gt;(context))</c>.
/// </summary>
/// <remarks>
/// The filter passes a <see cref="DbContext"/> constant, which EF Core replaces with the context running the query, and
/// it evaluates both calls as query parameters on every execution. So a model built once serves every tenant, a
/// pooled context serves whichever tenant is current, and no tenant id is ever reserved to mean "none".
/// </remarks>
internal static class TenantFilter
{
    public static readonly MethodInfo HasTenantMethod = typeof(TenantFilter).GetMethod(nameof(HasTenant))!;

    public static readonly MethodInfo CurrentTenantIdMethod = typeof(TenantFilter).GetMethod(nameof(CurrentTenantId))!;

    // The context types already warned of, for each application: its logger factory is a singleton.
    private static readonly ConditionalWeakTable<ILoggerFactory, ConcurrentDictionary<Type, bool>> WarnedOf = [];

    public static bool HasTenant<TKey>(DbContext context)
        where TKey : IEquatable<TKey>, IParsable<TKey>
    {
        if (ApplicationServices.TenantContext<TKey>(context).HasTenant)
        {
            return true;
        }

        WarnOnce(context);
        return false;
    }

    public static TKey? CurrentTenantId<TKey>(DbContext context)
        where TKey : IEquatable<TKey>, IParsable<TKey> =>
        ApplicationServices.TenantContext<TKey>(context).CurrentTenantId;

    // The query returns nothing, which looks like there being nothing to return.
    private static void WarnOnce(DbContext context)
    {
        if (ApplicationServices.Find(context) is { } services &&
            services.GetService<ILoggerFactory>() is { } factory &&
            TenantIsolationLog.Find(services) is { } logger &&
            WarnedOf.GetOrCreateValue(factory).TryAdd(context.GetType(), true) &&
            !TenantryWarnings.IsIgnored(services, TenantryWarnings.ReadWithoutTenant))
        {
            TenantIsolationLog.ReadWithoutTenant(logger, context.GetType().Name);
        }
    }

    /// <summary>Whether <paramref name="expression"/> calls <paramref name="method"/> for <paramref name="keyType"/>.</summary>
    public static bool IsCall(Expression expression, MethodInfo method, Type keyType) =>
        expression is MethodCallExpression { Method: { IsGenericMethod: true } called } &&
        called.GetGenericMethodDefinition() == method &&
        called.GetGenericArguments()[0] == keyType;
}
