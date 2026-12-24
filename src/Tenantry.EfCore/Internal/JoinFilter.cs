using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Tenantry.EfCore.Internal;

/// <summary>
/// Builds the tenant filter of a many-to-many relationship's join entity type, whose rows have no <c>TenantId</c> of
/// their own: a join row is the current tenant's when the tenant-owned row it names is. The write guard refuses a join
/// row between two tenants' rows, so one end decides.
/// </summary>
internal static class JoinFilter
{
    private static readonly MethodInfo SetMethod = typeof(DbContext).GetMethod(nameof(DbContext.Set), 1, [])!;
    private static readonly MethodInfo NamedSetMethod = typeof(DbContext).GetMethod(nameof(DbContext.Set), 1, [typeof(string)])!;
    private static readonly MethodInfo PropertyMethod = typeof(EF).GetMethod(nameof(EF.Property))!;

    private static readonly MethodInfo EqualsMethod =
        typeof(object).GetMethod(nameof(Equals), BindingFlags.Public | BindingFlags.Static)!;

    // Named through a delegate, as trimming cannot follow a lookup among all of Queryable's methods.
    private static readonly MethodInfo AnyMethod =
        new Func<IQueryable<object>, Expression<Func<object, bool>>, bool>(Queryable.Any).Method.GetGenericMethodDefinition();

    /// <summary>Whether <paramref name="entityType"/>, a join entity type, has the tenant filter.</summary>
    public static bool IsFiltered(IReadOnlyEntityType entityType) =>
        entityType.GetDeclaredQueryFilters().Any(filter => filter.Key == TenantryQueryFilters.Tenant);

    /// <summary>
    /// The filter for <paramref name="entityType"/>, or <see langword="null"/> when it is not the join entity type of a
    /// relationship with a tenant-owned end, or when no end can decide (<see cref="ReadsOtherEntities"/>).
    /// </summary>
    /// <param name="entityType">Any entity type of the model.</param>
    /// <param name="context">The context the model is built for.</param>
    /// <param name="tenantMatch">Compares an expression of a row's tenant id with the current tenant's.</param>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Builds the filter of a model built at run time, which requires dynamic code anyway.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "The entity types are the model's, whose members EF Core keeps.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The entity types are the model's, whose members EF Core keeps.")]
    public static LambdaExpression? Build<TKey>(
        IReadOnlyEntityType entityType,
        DbContext context,
        Func<Expression, DbContext, Expression> tenantMatch)
        where TKey : IEquatable<TKey>, IParsable<TKey>
    {
        var ends = TenantEntityTypes.TenantOwnedJoinEnds(entityType, typeof(TKey)).ToList();
        var join = Expression.Parameter(entityType.ClrType, "join");

        // A foreign key that includes the end's TenantId says whose the row is without reading the end.
        foreach (var end in ends)
        {
            var tenantId = end.PrincipalKey.Properties.ToList().FindIndex(property => property.Name == TenantOwnership.TenantIdProperty);

            if (tenantId >= 0 && end.Properties[tenantId].ClrType == typeof(TKey))
            {
                return Expression.Lambda(tenantMatch(Read(join, end.Properties[tenantId]), context), join);
            }
        }

        // context.Set<End>().Any(end => end.Key == join.ForeignKey), which takes the end's own filters: the tenant
        // filter, and the application's. So an end without a filter of the application's is preferred.
        var chosen = ends
            .OrderBy(end => ApplicationFilters(end).Count())
            .FirstOrDefault(end => !ApplicationFilters(end).Any(filter => ReadsOtherEntities(filter, entityType.Model)));

        if (chosen is null)
        {
            return null;
        }

        var endType = chosen.PrincipalEntityType;
        var row = Expression.Parameter(endType.ClrType, "end");
        var match = chosen.PrincipalKey.Properties
            .Zip(chosen.Properties, (key, foreignKey) => (Expression)Expression.Call(
                EqualsMethod,
                Expression.Convert(Read(row, key), typeof(object)),
                Expression.Convert(Read(join, foreignKey), typeof(object))))
            .Aggregate(Expression.AndAlso);

        Expression set = endType.HasSharedClrType
            ? Expression.Call(Expression.Constant(context, typeof(DbContext)), NamedSetMethod.MakeGenericMethod(endType.ClrType), Expression.Constant(endType.Name))
            : Expression.Call(Expression.Constant(context, typeof(DbContext)), SetMethod.MakeGenericMethod(endType.ClrType));

        return Expression.Lambda(
            Expression.Call(AnyMethod.MakeGenericMethod(endType.ClrType), set, Expression.Quote(Expression.Lambda(match, row))),
            join);
    }

    [RequiresDynamicCode("Calls EF.Property for a type known only at run time.")]
    [RequiresUnreferencedCode("Calls EF.Property for a type known only at run time.")]
    private static MethodCallExpression Read(ParameterExpression entity, IReadOnlyProperty property) =>
        Expression.Call(PropertyMethod.MakeGenericMethod(property.ClrType), entity, Expression.Constant(property.Name));

    private static IEnumerable<LambdaExpression> ApplicationFilters(IReadOnlyForeignKey end) =>
        end.PrincipalEntityType.GetRootType().GetDeclaredQueryFilters()
            .Where(filter => filter.Key != TenantryQueryFilters.Tenant)
            .Select(filter => filter.Expression)
            .OfType<LambdaExpression>();

    // Whether a filter reads entities besides the one it filters, such as `project => project.Members.Any(…)`. It could
    // read the join rows, whose filter would read the end again: EF Core does not detect such a cycle, and overflows the
    // stack as it translates the query.
    private static bool ReadsOtherEntities(LambdaExpression filter, IReadOnlyModel model)
    {
        EntityReadFinder finder = new(filter.Parameters[0], model);
        finder.Visit(filter.Body);
        return finder.Found;
    }

    private sealed class EntityReadFinder(ParameterExpression filtered, IReadOnlyModel model) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (node is not (null or UnaryExpression) && node != filtered && (IsEntity(node.Type) || IsSetOfEntities(node.Type)))
            {
                Found = true;
            }

            return Found ? node : base.Visit(node);
        }

        private bool IsEntity(Type type) =>
            model.FindEntityTypes(type).Any(entityType => !entityType.IsOwned());

        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "EF Core keeps the collection types it queries.")]
        private bool IsSetOfEntities(Type type) =>
            type != typeof(string) &&
            type.GetInterfaces().Append(type).Any(candidate =>
                candidate.IsGenericType &&
                candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>) &&
                IsEntity(candidate.GetGenericArguments()[0]));
    }
}
