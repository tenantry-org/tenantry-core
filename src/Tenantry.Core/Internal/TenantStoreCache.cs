using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Collections.Concurrent;

namespace Tenantry.Internal;

/// <summary>
/// The cache <c>CacheTenants</c> puts in front of the tenant store: <see cref="ITenantLookup{TKey}"/>, and
/// so the request middleware, read tenants through it. It keeps tenants the store found, by the id or identifier
/// they were looked up with, for <see cref="TenantStoreCacheOptions.Duration"/>; a lookup that finds no tenant is
/// not cached, so a new tenant is found at once, and neither is one by an identifier longer than
/// <see cref="MaxIdentifierLength"/>.
/// </summary>
internal sealed class TenantStoreCache<TKey>
    where TKey : IEquatable<TKey>, IParsable<TKey>
{
    // Each map stops growing at this size: identifiers are request input, and a store that matches them without
    // regard to case would otherwise cache every variant a client sends.
    internal const int MaxEntries = 100_000;

    // An identifier longer than this is read from the store each time, not cached. The count limit alone bounds
    // memory only when entries are small, and a store's default parse reads one id from unlimited spellings (leading
    // zeros, padding), so anonymous requests could fill the map with long copies of one tenant's id. The longest host
    // name is 253 characters.
    internal const int MaxIdentifierLength = 256;

    private readonly Map<TKey> _byId = new(null);
    private readonly Map<string> _byIdentifier = new(StringComparer.Ordinal);
    private readonly TenantStoreCacheOptions _options;
    private readonly TimeProvider _time;

    // Taken by Set's check and write, and by an invalidation's change of generation and removal, so a store's answer
    // read before an invalidation is never published after it: Set sees the new generation and writes nothing, or
    // writes first and the invalidation removes it. Lookups take no lock.
    private readonly object _writes = new();
    private long _generation;

    public TenantStoreCache(TenantStoreCacheOptions options, TimeProvider time)
    {
        _options = options;
        _time = time;
    }

    /// <summary>Changes whenever entries are invalidated; read it before a store lookup and pass it to Set.</summary>
    public long Generation => Interlocked.Read(ref _generation);

    public bool TryGet(TKey tenantId, out ITenantDescriptor<TKey> tenant) => _byId.TryGet(tenantId, _time.GetUtcNow(), out tenant);

    public bool TryGetByIdentifier(string identifier, out ITenantDescriptor<TKey> tenant) =>
        _byIdentifier.TryGet(identifier, _time.GetUtcNow(), out tenant);

    public void Set(TKey tenantId, ITenantDescriptor<TKey> tenant, long generation) => Set(_byId, tenantId, tenant, generation);

    public void SetByIdentifier(string identifier, ITenantDescriptor<TKey> tenant, long generation)
    {
        if (identifier.Length <= MaxIdentifierLength)
        {
            Set(_byIdentifier, identifier, tenant, generation);
        }
    }

    /// <summary>Removes the tenant's cached copies, by its id and every identifier, without running the handlers.</summary>
    public void Remove(TKey tenantId)
    {
        lock (_writes)
        {
            Interlocked.Increment(ref _generation);
            _byId.RemoveWhere((key, entry) => key.Equals(tenantId) || entry.Tenant.TenantId.Equals(tenantId));
            _byIdentifier.RemoveWhere((_, entry) => entry.Tenant.TenantId.Equals(tenantId));
        }
    }

    /// <summary>Removes every cached tenant, without running the handlers.</summary>
    public void RemoveAll()
    {
        lock (_writes)
        {
            Interlocked.Increment(ref _generation);
            _byId.Entries.Clear();
            _byIdentifier.Entries.Clear();
        }
    }

    private void Set<TLookup>(Map<TLookup> map, TLookup key, ITenantDescriptor<TKey> tenant, long generation)
        where TLookup : notnull
    {
        var now = _time.GetUtcNow();

        if (!map.MakeRoom(now))
        {
            return;
        }

        var duration = _options.Duration;

        // A duration too long to add to the current time (such as TimeSpan.MaxValue) never expires.
        Entry entry = new(tenant, duration < DateTimeOffset.MaxValue - now ? now + duration : DateTimeOffset.MaxValue);

        lock (_writes)
        {
            // Invalidated while the store was read: its answer may predate the change, so it is not cached.
            if (Generation == generation)
            {
                map.Entries[key] = entry;
            }
        }
    }

    private sealed record Entry(ITenantDescriptor<TKey> Tenant, DateTimeOffset ExpiresAt);

    private sealed class Map<TLookup>(IEqualityComparer<TLookup>? comparer)
        where TLookup : notnull
    {
        private const int MinPruneAt = 1024;

        private int _pruneAt = MinPruneAt;
        private long _prunedAtTicks;

        public ConcurrentDictionary<TLookup, Entry> Entries { get; } = new(comparer);

        public bool TryGet(TLookup key, DateTimeOffset now, out ITenantDescriptor<TKey> tenant)
        {
            if (Entries.TryGetValue(key, out var entry))
            {
                if (entry.ExpiresAt > now)
                {
                    tenant = entry.Tenant;
                    return true;
                }

                Entries.TryRemove(KeyValuePair.Create(key, entry));
            }

            tenant = null!;
            return false;
        }

        // Prunes expired entries as the map doubles, and at most once a second once it is full. Returns false when
        // the map is full of entries that have not expired.
        public bool MakeRoom(DateTimeOffset now)
        {
            var count = Entries.Count;

            if (count >= Volatile.Read(ref _pruneAt) &&
                (count < MaxEntries || now.UtcTicks - Interlocked.Read(ref _prunedAtTicks) >= TimeSpan.TicksPerSecond))
            {
                RemoveWhere((_, entry) => entry.ExpiresAt <= now);
                Interlocked.Exchange(ref _prunedAtTicks, now.UtcTicks);
                count = Entries.Count;
                Volatile.Write(ref _pruneAt, Math.Clamp(count * 2, MinPruneAt, MaxEntries));
            }

            return count < MaxEntries;
        }

        public void RemoveWhere(Func<TLookup, Entry, bool> predicate)
        {
            foreach (var pair in Entries.Where(pair => predicate(pair.Key, pair.Value)))
            {
                Entries.TryRemove(pair);
            }
        }
    }
}

/// <summary>
/// The <see cref="ITenantInvalidator{TKey}"/>: removes the tenant from <c>CacheTenants</c>' cache, when there is one,
/// then runs every <see cref="ITenantInvalidationHandler{TKey}"/>, and the broadcasting ones unless it is local.
/// </summary>
internal sealed class TenantInvalidator<TKey>(TenantStoreCache<TKey>? cache, TenantInvalidationHandlers<TKey> handlers)
    : ITenantInvalidator<TKey>
    where TKey : IEquatable<TKey>, IParsable<TKey>
{
    public ValueTask InvalidateAsync(TKey tenantId, CancellationToken cancellationToken = default) =>
        Invalidate(tenantId, broadcast: true, cancellationToken);

    public ValueTask InvalidateAllAsync(CancellationToken cancellationToken = default) =>
        InvalidateAll(broadcast: true, cancellationToken);

    public ValueTask InvalidateLocallyAsync(TKey tenantId, CancellationToken cancellationToken = default) =>
        Invalidate(tenantId, broadcast: false, cancellationToken);

    public ValueTask InvalidateAllLocallyAsync(CancellationToken cancellationToken = default) =>
        InvalidateAll(broadcast: false, cancellationToken);

    private ValueTask Invalidate(TKey tenantId, bool broadcast, CancellationToken cancellationToken)
    {
        // No tenant has an id reserved for "no tenant", and a handler could read an empty one as every tenant.
        TenantIds.ThrowIfReserved(tenantId, nameof(tenantId));
        cache?.Remove(tenantId);
        return handlers.InvalidateAsync(tenantId, broadcast, cancellationToken);
    }

    private ValueTask InvalidateAll(bool broadcast, CancellationToken cancellationToken)
    {
        cache?.RemoveAll();
        return handlers.InvalidateAllAsync(broadcast, cancellationToken);
    }
}

/// <summary>Registers the tenant store's cache for the builder's key type.</summary>
internal sealed class TenantStoreCacheRegistration : ITenantRegistration
{
    public static TenantStoreCacheRegistration Instance { get; } = new();

    public void Apply<TKey>(ITenantBuilder<TKey> tenant)
        where TKey : IEquatable<TKey>, IParsable<TKey> =>
        tenant.Services.TryAddSingleton(sp => new TenantStoreCache<TKey>(
            sp.GetRequiredService<TenantStoreCacheOptions>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
}
