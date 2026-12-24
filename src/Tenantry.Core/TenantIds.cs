using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tenantry;

/// <summary>
/// Tenant ids as text, and the ids Tenantry reserves for "no tenant". Tenantry formats and parses tenant ids this way
/// wherever they leave or enter the process: in log scopes and traces, in the headers Tenantry.Http and Tenantry.Pro's
/// jobs and messages carry, and in the identifiers <see cref="ITenantStore{TKey}.FindByIdentifierAsync"/> reads by
/// default.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Advanced)]
public static class TenantIds
{
    /// <summary>
    /// Formats a tenant id with the invariant culture, so it reads the same on every machine: <c>42</c>, a GUID's
    /// <c>D</c> format, or a string as it is.
    /// </summary>
    /// <typeparam name="TKey">The tenant identifier type.</typeparam>
    /// <param name="tenantId">The tenant id.</param>
    /// <returns>The id as text.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tenantId"/> is null.</exception>
    public static string Format<TKey>(TKey tenantId)
        where TKey : IEquatable<TKey>, IParsable<TKey>
    {
        if (tenantId is null)
            throw new ArgumentNullException(nameof(tenantId));

        return tenantId is IFormattable formattable
            ? formattable.ToString(null, CultureInfo.InvariantCulture)
            : tenantId.ToString() ?? string.Empty;
    }

    /// <summary>
    /// Formats a tenant id as <see cref="Format{TKey}"/> does, where the text decides whose data is used: a cache key, or
    /// an id sent to another service. Throws when the key type does not read the same id back from it.
    /// </summary>
    /// <typeparam name="TKey">The tenant identifier type.</typeparam>
    /// <param name="tenantId">The tenant id.</param>
    /// <returns>The id as text, which no other tenant's id has.</returns>
    /// <remarks>
    /// A key type that does not override <see cref="object.ToString"/> can write every id as the same text, its type
    /// name. Every tenant would then share one cache entry.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="tenantId"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The key type's <c>TryParse</c> does not read the text back as the same id.
    /// </exception>
    public static string FormatExact<TKey>(TKey tenantId)
        where TKey : IEquatable<TKey>, IParsable<TKey>
    {
        var text = Format(tenantId);

        // These read back what they write. The others are parsed on each call.
        if (typeof(TKey) == typeof(string) || typeof(TKey) == typeof(Guid) ||
            typeof(TKey) == typeof(int) || typeof(TKey) == typeof(long) ||
            (TKey.TryParse(text, CultureInfo.InvariantCulture, out var parsed) && parsed.Equals(tenantId)))
        {
            return text;
        }

        throw new InvalidOperationException(
            $"The tenant's id formats as '{text}', which {typeof(TKey).Name}.TryParse does not read back as the same id, " +
            $"so the text could stand for another tenant. Make {typeof(TKey).Name} implement IFormattable, or override " +
            "its ToString(), to return the text its Parse reads.");
    }

    /// <summary>
    /// Parses <paramref name="text"/> as a tenant id with the invariant culture, as <see cref="Format{TKey}"/> writes
    /// it. Returns false for text that does not parse and for the ids Tenantry reserves for "no tenant"
    /// (<see cref="IsReserved{TKey}"/>), so a parsed id can name a tenant.
    /// </summary>
    /// <typeparam name="TKey">The tenant identifier type.</typeparam>
    /// <param name="text">The text, from a header, a route value or a claim.</param>
    /// <param name="tenantId">The parsed id, when this returns true.</param>
    /// <returns>Whether <paramref name="text"/> is a tenant id.</returns>
    public static bool TryParse<TKey>([NotNullWhen(true)] string? text, [MaybeNullWhen(false)] out TKey tenantId)
        where TKey : IEquatable<TKey>, IParsable<TKey>
    {
        if (TKey.TryParse(text, CultureInfo.InvariantCulture, out var parsed) && !IsReserved(parsed))
        {
            tenantId = parsed;
            return true;
        }

        tenantId = default;
        return false;
    }

    /// <summary>
    /// Returns true when <paramref name="tenantId"/> is <see langword="null"/>, the key type's default
    /// (<see cref="Guid.Empty"/>, <c>0</c>) or an empty string. <see cref="ITenantContext{TKey}.CurrentTenantId"/> has
    /// that value when no tenant is current, so no tenant can have it, and an entity whose <c>TenantId</c> has it
    /// belongs to no tenant yet.
    /// </summary>
    /// <typeparam name="TKey">The tenant identifier type.</typeparam>
    /// <param name="tenantId">The tenant id.</param>
    /// <returns>Whether the id is one Tenantry reserves for "no tenant".</returns>
    public static bool IsReserved<TKey>([NotNullWhen(false)] TKey? tenantId)
        where TKey : IEquatable<TKey>, IParsable<TKey> =>
        tenantId is null or string { Length: 0 } || EqualityComparer<TKey>.Default.Equals(tenantId, default!) ||
        (typeof(TKey).IsValueType && IsAllZeros(ref tenantId));

    // A generated id type, such as Vogen's, can say that its default value equals nothing, not even itself. Every
    // value type's default is all zeros, whatever its Equals says.
    private static bool IsAllZeros<TKey>(ref TKey tenantId) =>
        !MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<TKey, byte>(ref tenantId), Unsafe.SizeOf<TKey>()).ContainsAnyExcept((byte)0);

    /// <summary>Throws for an id that no tenant can have, as an argument named <paramref name="paramName"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="tenantId"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is reserved for "no tenant".</exception>
    internal static void ThrowIfReserved<TKey>(TKey tenantId, string paramName)
        where TKey : IEquatable<TKey>, IParsable<TKey>
    {
        if (tenantId is null)
            throw new ArgumentNullException(paramName);

        if (IsReserved(tenantId))
        {
            throw new ArgumentException(
                $"'{Format(tenantId)}' is reserved for \"no tenant\" ({Reserved<TKey>()}), so no tenant has it.",
                paramName);
        }
    }

    internal static void ThrowIfReserved<TKey>(ITenantDescriptor<TKey> tenant, string paramName)
        where TKey : IEquatable<TKey>, IParsable<TKey>
    {
        if (IsReserved(tenant.TenantId))
        {
            throw new ArgumentException(
                $"Tenant '{tenant.Name}' has the id '{tenant.TenantId}', which Tenantry reserves for \"no tenant\" " +
                $"({Reserved<TKey>()}). Give every tenant another id.",
                paramName);
        }
    }

    private static string Reserved<TKey>() => $"the {typeof(TKey).Name} default value, or an empty string";
}
