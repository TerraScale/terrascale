using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Cache;

public sealed partial class AppResponseCache
{
    private int PurgeLocal(AppKey key, List<string> tags, List<string> paths, string? tenant)
    {
        var removed = 0;
        lock (_gate)
        {
            if (tenant is null)
            {
                _purgeEpochs[key] = _purgeEpochs.GetValueOrDefault(key) + 1;
            }
            else
            {
                var scopeKey = (key, tenant);
                _tenantPurgeEpochs[scopeKey] = _tenantPurgeEpochs.GetValueOrDefault(scopeKey) + 1;
            }

            if (!_apps.TryGetValue(key, out var bucket))
            {
                return 0;
            }

            HashSet<CacheNode>? toRemove = null;
            for (var i = 0; i < tags.Count; i++)
            {
                if (bucket.Tags.TryGetValue(tags[i], out var tagged))
                {
                    foreach (var node in tagged)
                    {
                        if (tenant is null || string.Equals(node.Key.Tenant, tenant, StringComparison.Ordinal))
                        {
                            toRemove ??= new HashSet<CacheNode>();
                            toRemove.Add(node);
                        }
                    }
                }
            }

            for (var i = 0; i < paths.Count; i++)
            {
                var selector = paths[i];
                if (selector.EndsWith('*'))
                {
                    var prefix = selector[..^1];
                    foreach (var (entryPath, pathNodes) in bucket.Paths)
                    {
                        if (entryPath.StartsWith(prefix, StringComparison.Ordinal))
                        {
                            foreach (var node in pathNodes)
                            {
                                if (tenant is null || string.Equals(node.Key.Tenant, tenant, StringComparison.Ordinal))
                                {
                                    toRemove ??= new HashSet<CacheNode>();
                                    toRemove.Add(node);
                                }
                            }
                        }
                    }
                }
                else if (bucket.Paths.TryGetValue(selector, out var exactNodes))
                {
                    foreach (var node in exactNodes)
                    {
                        if (tenant is null || string.Equals(node.Key.Tenant, tenant, StringComparison.Ordinal))
                        {
                            toRemove ??= new HashSet<CacheNode>();
                            toRemove.Add(node);
                        }
                    }
                }
            }

            if (toRemove is null)
            {
                return 0;
            }

            foreach (var node in toRemove)
            {
                RemoveNodeLocked(bucket, node);
                removed++;
            }

            if (bucket.EntryCount == 0)
            {
                _apps.Remove(key);
            }
        }

        return removed;
    }

    private bool TryLookupLocked(
        AppCacheKey key,
        IHeaderDictionary headers,
        long now,
        out CachedSnapshot? snapshot,
        out CacheNode? matchedNode,
        out string? varyBypass)
    {
        snapshot = null;
        matchedNode = null;
        varyBypass = null;
        if (!_apps.TryGetValue(key.App, out var bucket) || !bucket.Keys.TryGetValue(key, out var variantBucket))
        {
            return false;
        }

        if (!AppCacheKeyBuilder.TryBuildVariantKey(headers, variantBucket.VaryFlags, _options.MaxVaryValueLength, out var variantKey))
        {
            varyBypass = "vary_too_long";
            return true;
        }

        if (!variantBucket.Variants.TryGetValue(variantKey, out var node))
        {
            return false;
        }

        if (now >= node.StaleUntilTicks)
        {
            RemoveNodeLocked(bucket, node);
            if (bucket.EntryCount == 0)
            {
                _apps.Remove(key.App);
            }

            return false;
        }

        var stale = now >= node.FreshUntilTicks;
        bucket.Lru.Remove(node.LruNode);
        bucket.Lru.AddLast(node.LruNode);
        matchedNode = node;
        snapshot = new CachedSnapshot(node.Entry, stale);
        return true;
    }

    private void StoreLocked(
        AppCacheKey key,
        AppCacheVariantKey variantKey,
        AppCachePreparedEntry prepared,
        long entryBytes,
        long freshUntil,
        long staleUntil)
    {
        if (!_apps.TryGetValue(key.App, out var bucket))
        {
            bucket = new AppBucket();
            _apps[key.App] = bucket;
        }

        if (bucket.Keys.TryGetValue(key, out var existingBucket))
        {
            if (existingBucket.VaryFlags != prepared.VaryFlags)
            {
                var oldVariants = existingBucket.Variants.Values.ToArray();
                for (var i = 0; i < oldVariants.Length; i++)
                {
                    RemoveNodeLocked(bucket, oldVariants[i]);
                }

                existingBucket = new VariantBucket(prepared.VaryFlags);
                bucket.Keys[key] = existingBucket;
            }
            else if (existingBucket.Variants.TryGetValue(variantKey, out var existingNode))
            {
                RemoveNodeLocked(bucket, existingNode);
            }
            else if (existingBucket.Variants.Count >= _options.MaxVariantsPerKey)
            {
                CacheNode? oldest = null;
                foreach (var candidate in existingBucket.Variants.Values)
                {
                    if (oldest is null || candidate.StoredSequence < oldest.StoredSequence)
                    {
                        oldest = candidate;
                    }
                }

                if (oldest is not null)
                {
                    RemoveNodeLocked(bucket, oldest);
                    _metrics.Evicted();
                }
            }
        }
        else
        {
            existingBucket = new VariantBucket(prepared.VaryFlags);
            bucket.Keys[key] = existingBucket;
        }

        while (bucket.EntryCount > 0 && (bucket.Bytes + entryBytes > _options.MaxAppBytes || bucket.EntryCount >= _options.MaxEntriesPerApp))
        {
            var victim = bucket.Lru.First!.Value;
            RemoveNodeLocked(bucket, victim);
            _metrics.Evicted();
        }

        while (_totalBytes + entryBytes > _options.MaxServerBytes)
        {
            var heaviest = FindHeaviestBucketLocked();
            if (heaviest is null || heaviest.Lru.First is null)
            {
                break;
            }

            var victim = heaviest.Lru.First.Value;
            var victimApp = victim.Key.App;
            RemoveNodeLocked(heaviest, victim);
            if (heaviest.EntryCount == 0 && victimApp != key.App)
            {
                _apps.Remove(victimApp);
            }

            _metrics.Evicted();
        }

        if (!_apps.ContainsKey(key.App))
        {
            _apps[key.App] = bucket;
        }

        if (!bucket.Keys.TryGetValue(key, out existingBucket))
        {
            existingBucket = new VariantBucket(prepared.VaryFlags);
            bucket.Keys[key] = existingBucket;
        }

        var node = new CacheNode(key, variantKey, prepared, entryBytes, freshUntil, staleUntil, ++bucket.Sequence);
        node.LruNode = bucket.Lru.AddLast(node);
        existingBucket.Variants[variantKey] = node;
        bucket.EntryCount++;
        bucket.Bytes += entryBytes;
        _totalBytes += entryBytes;

        if (!bucket.Paths.TryGetValue(key.Path, out var pathSet))
        {
            pathSet = new HashSet<CacheNode>();
            bucket.Paths[key.Path] = pathSet;
        }

        pathSet.Add(node);

        for (var i = 0; i < prepared.Tags.Count; i++)
        {
            var tag = prepared.Tags[i];
            if (!bucket.Tags.TryGetValue(tag, out var tagSet))
            {
                tagSet = new HashSet<CacheNode>();
                bucket.Tags[tag] = tagSet;
            }

            tagSet.Add(node);
        }
    }

    private AppBucket? FindHeaviestBucketLocked()
    {
        AppBucket? heaviest = null;
        foreach (var candidate in _apps.Values)
        {
            if (candidate.EntryCount == 0)
            {
                continue;
            }

            if (heaviest is null || candidate.Bytes > heaviest.Bytes)
            {
                heaviest = candidate;
            }
        }

        return heaviest;
    }

    private void RemoveNodeLocked(AppBucket bucket, CacheNode node)
    {
        bucket.Lru.Remove(node.LruNode);
        bucket.EntryCount--;
        bucket.Bytes -= node.Bytes;
        _totalBytes -= node.Bytes;

        if (bucket.Keys.TryGetValue(node.Key, out var variantBucket))
        {
            variantBucket.Variants.Remove(node.VariantKey);
            if (variantBucket.Variants.Count == 0)
            {
                bucket.Keys.Remove(node.Key);
            }
        }

        if (bucket.Paths.TryGetValue(node.Key.Path, out var pathSet))
        {
            pathSet.Remove(node);
            if (pathSet.Count == 0)
            {
                bucket.Paths.Remove(node.Key.Path);
            }
        }

        var tags = node.Entry.Tags;
        for (var i = 0; i < tags.Count; i++)
        {
            if (bucket.Tags.TryGetValue(tags[i], out var tagSet))
            {
                tagSet.Remove(node);
                if (tagSet.Count == 0)
                {
                    bucket.Tags.Remove(tags[i]);
                }
            }
        }
    }

    private async ValueTask WriteCachedAsync(
        HttpContext context,
        CachedSnapshot snapshot,
        bool isHead,
        CancellationToken cancellationToken)
    {
        var response = context.Response;
        var entry = snapshot.Entry;
        var statusLabel = snapshot.Stale ? "stale" : "hit";
        if (snapshot.Stale)
        {
            _metrics.StaleHit();
        }
        else
        {
            _metrics.Hit();
        }

        StripTagsHeader(response);

        if (AppCacheRules.MatchesIfNoneMatch(context.Request.Headers.IfNoneMatch, entry.ETag))
        {
            _metrics.NotModifiedHit();
            response.StatusCode = StatusCodes.Status304NotModified;
            for (var i = 0; i < entry.Headers.Count; i++)
            {
                var header = entry.Headers[i];
                if (string.Equals(header.Key, "Cache-Control", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(header.Key, "Vary", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(header.Key, "Content-Language", StringComparison.OrdinalIgnoreCase))
                {
                    response.Headers.Append(header.Key, header.Value);
                }
            }

            response.Headers.ETag = entry.ETag;
            response.Headers[AppCacheRules.CacheStatusHeader] = statusLabel;
            return;
        }

        response.StatusCode = entry.Status;
        for (var i = 0; i < entry.Headers.Count; i++)
        {
            var header = entry.Headers[i];
            response.Headers.Append(header.Key, header.Value);
        }

        response.Headers.ETag = entry.ETag;
        response.Headers[AppCacheRules.CacheStatusHeader] = statusLabel;
        response.ContentLength = entry.Body.Length;

        if (!isHead && entry.Body.Length > 0)
        {
            await response.Body.WriteAsync(entry.Body, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<FlightOutcome> WaitForFlightAsync(Flight flight, CancellationToken cancellationToken)
    {
        try
        {
            return await flight.Completion.Task
                .WaitAsync(_options.MaxSingleFlightWait, _time, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return FlightOutcome.TimedOut;
        }
    }

    private void RegisterFlightCleanup(HttpContext context) =>
        context.Response.OnCompleted(() =>
        {
            if (TakeFlight(context) is { } flight)
            {
                ReleaseFlightLockedIfOwned(flight, FlightOutcome.NotCacheable);
            }

            return Task.CompletedTask;
        });

    private void ReleaseFlightLockedIfOwned(Flight flight, FlightOutcome outcome)
    {
        if (flight.IsRefresh)
        {
            if (outcome != FlightOutcome.Stored)
            {
                var now = _time.GetTimestamp();
                var retryAfter = now + ToTicks(_options.StaleRetryBackoff);
                lock (_gate)
                {
                    var node = flight.RefreshTarget!;
                    node.Revalidating = false;
                    node.RevalidateLeaseUntilTicks = 0;
                    if (retryAfter > node.RevalidateAfterTicks)
                    {
                        node.RevalidateAfterTicks = retryAfter;
                    }
                }

                _metrics.StaleRefreshFailure();
            }

            flight.Complete(outcome);
            return;
        }

        lock (_gate)
        {
            if (ReferenceEquals(_inFlight.GetValueOrDefault(flight.Key), flight))
            {
                _inFlight.Remove(flight.Key);
            }
        }

        flight.Complete(outcome);
    }

    private static Flight? TakeFlight(HttpContext context)
    {
        if (context.Items.TryGetValue(FlightItemKey, out var obj) && obj is Flight flight)
        {
            context.Items.Remove(FlightItemKey);
            return flight;
        }

        return null;
    }

    private void SetBypass(HttpResponse response, string reason)
    {
        _metrics.Bypass();
        if (!response.HasStarted)
        {
            StripTagsHeader(response);
            response.Headers[AppCacheRules.CacheStatusHeader] = $"bypass; reason={reason}";
        }
    }

    private static void SetMissHeader(HttpResponse response)
    {
        if (!response.HasStarted)
        {
            response.Headers[AppCacheRules.CacheStatusHeader] = "miss";
        }
    }

    private static void StripTagsHeader(HttpResponse response)
    {
        if (!response.HasStarted && response.Headers.ContainsKey(AppCacheRules.CacheTagsHeader))
        {
            response.Headers.Remove(AppCacheRules.CacheTagsHeader);
        }
    }

    private long ToTicks(TimeSpan duration) =>
        (long)Math.Max(0, duration.TotalSeconds * _time.TimestampFrequency);

    private static long EstimateEntryBytes(AppCacheKey key, AppCacheVariantKey variantKey, AppCachePreparedEntry entry)
    {
        long bytes = 256 + key.EstimateBytes() + variantKey.EstimateBytes() + entry.Body.Length + entry.ETag.Length * 2;
        for (var i = 0; i < entry.Headers.Count; i++)
        {
            bytes += 24 + (entry.Headers[i].Key.Length + entry.Headers[i].Value.Length) * 2;
        }

        for (var i = 0; i < entry.Tags.Count; i++)
        {
            bytes += 16 + entry.Tags[i].Length * 2;
        }

        return bytes;
    }

    private enum FlightOutcome
    {
        Stored,
        NotCacheable,
        Expired,
        TimedOut,
    }

    private sealed class Flight(AppCacheKey key, long appEpoch, long tenantEpoch, long expiresAtTicks, CacheNode? refreshTarget)
    {
        public AppCacheKey Key { get; } = key;
        public long AppEpoch { get; } = appEpoch;
        public long TenantEpoch { get; } = tenantEpoch;
        public long ExpiresAtTicks { get; } = expiresAtTicks;
        public CacheNode? RefreshTarget { get; } = refreshTarget;
        public bool IsRefresh => RefreshTarget is not null;
        public TaskCompletionSource<FlightOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(FlightOutcome outcome) => Completion.TrySetResult(outcome);
    }

    private sealed record CachedSnapshot(AppCachePreparedEntry Entry, bool Stale);

    private sealed class VariantBucket(AppCacheVaryFlags varyFlags)
    {
        public AppCacheVaryFlags VaryFlags { get; } = varyFlags;
        public Dictionary<AppCacheVariantKey, CacheNode> Variants { get; } = new();
    }

    private sealed class CacheNode(
        AppCacheKey key,
        AppCacheVariantKey variantKey,
        AppCachePreparedEntry entry,
        long bytes,
        long freshUntilTicks,
        long staleUntilTicks,
        long storedSequence)
    {
        public AppCacheKey Key { get; } = key;
        public AppCacheVariantKey VariantKey { get; } = variantKey;
        public AppCachePreparedEntry Entry { get; } = entry;
        public long Bytes { get; } = bytes;
        public long FreshUntilTicks { get; } = freshUntilTicks;
        public long StaleUntilTicks { get; } = staleUntilTicks;
        public long StoredSequence { get; } = storedSequence;
        public bool Revalidating { get; set; }
        public long RevalidateLeaseUntilTicks { get; set; }
        public long RevalidateAfterTicks { get; set; }
        public LinkedListNode<CacheNode> LruNode { get; set; } = null!;
    }

    private sealed class AppBucket
    {
        public long Bytes { get; set; }
        public int EntryCount { get; set; }
        public long Sequence { get; set; }
        public LinkedList<CacheNode> Lru { get; } = new();
        public Dictionary<AppCacheKey, VariantBucket> Keys { get; } = new();
        public Dictionary<string, HashSet<CacheNode>> Paths { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<CacheNode>> Tags { get; } = new(StringComparer.Ordinal);
    }
}
