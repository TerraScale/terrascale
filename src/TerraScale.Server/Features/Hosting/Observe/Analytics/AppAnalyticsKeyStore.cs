using System.Security.Cryptography;
using TerraScale.Server.Features.Hosting.Background;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed record AppAnalyticsKeyOffer(
    string Day,
    byte[] Key,
    long CreatedAtMs,
    string CreatorNode,
    bool IsOwner);

internal readonly record struct AppAnalyticsKeyAdopted(bool Changed, AppAnalyticsKeyOffer Active);

internal sealed class AppAnalyticsKeyStore : IDisposable
{
    public const int KeySize = 32;

    private readonly string _selfNode;
    private readonly string _selfRegion;
    private readonly TimeProvider _time;
    private readonly TimeSpan _rolloverGrace;
    private readonly Func<IReadOnlyList<PeerDescriptor>>? _peers;
    private readonly Func<string, IReadOnlyList<PeerDescriptor>, CancellationToken, ValueTask<AppAnalyticsKeyOffer?>>? _fetchFromPeers;
    private readonly Func<AppAnalyticsKeyOffer, IReadOnlyList<PeerDescriptor>, CancellationToken, ValueTask>? _announceToPeers;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, AppAnalyticsKeyOffer> _keys = new(StringComparer.Ordinal);
    private bool _disposed;

    public AppAnalyticsKeyStore(
        string selfNode,
        string selfRegion,
        TimeProvider time,
        TimeSpan rolloverGrace,
        Func<IReadOnlyList<PeerDescriptor>>? peers = null,
        Func<string, IReadOnlyList<PeerDescriptor>, CancellationToken, ValueTask<AppAnalyticsKeyOffer?>>? fetchFromPeers = null,
        Func<AppAnalyticsKeyOffer, IReadOnlyList<PeerDescriptor>, CancellationToken, ValueTask>? announceToPeers = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selfNode);
        ArgumentNullException.ThrowIfNull(time);
        _selfNode = selfNode;
        _selfRegion = selfRegion;
        _time = time;
        _rolloverGrace = rolloverGrace < TimeSpan.Zero ? TimeSpan.Zero : rolloverGrace;
        _peers = peers;
        _fetchFromPeers = fetchFromPeers;
        _announceToPeers = announceToPeers;
    }

    public static string PickPreferredOwner(string day, string selfNode, IReadOnlyList<PeerDescriptor> peers)
    {
        var scope = OwnerScope(day);
        var bestNode = selfNode;
        var bestScore = BackgroundOwnership.Score(scope, selfNode);

        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (string.Equals(peer.Node, selfNode, StringComparison.Ordinal))
            {
                continue;
            }

            var score = BackgroundOwnership.Score(scope, peer.Node);
            var cmp = score.CompareTo(bestScore);
            if (cmp < 0 || (cmp == 0 && string.CompareOrdinal(peer.Node, bestNode) < 0))
            {
                bestScore = score;
                bestNode = peer.Node;
            }
        }

        return bestNode;
    }

    public static IReadOnlyList<PeerDescriptor> OrderPeersForDay(string day, string selfNode, IReadOnlyList<PeerDescriptor> peers)
    {
        var scope = OwnerScope(day);
        return peers
            .Where(p => !string.Equals(p.Node, selfNode, StringComparison.Ordinal))
            .OrderBy(p => BackgroundOwnership.Score(scope, p.Node))
            .ThenBy(p => p.Node, StringComparer.Ordinal)
            .ToArray();
    }

    public static bool OfferWins(AppAnalyticsKeyOffer candidate, AppAnalyticsKeyOffer current)
    {
        if (candidate.IsOwner != current.IsOwner)
        {
            return candidate.IsOwner;
        }

        var timeCmp = candidate.CreatedAtMs.CompareTo(current.CreatedAtMs);
        if (timeCmp != 0)
        {
            return timeCmp < 0;
        }

        var nodeCmp = string.CompareOrdinal(candidate.CreatorNode, current.CreatorNode);
        if (nodeCmp != 0)
        {
            return nodeCmp < 0;
        }

        return candidate.Key.AsSpan().SequenceCompareTo(current.Key) < 0;
    }

    public bool IsDayActive(string day, DateTimeOffset now)
    {
        if (!AppAnalyticsWindow.TryParseDay(day, out var parsedDay))
        {
            return false;
        }

        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (parsedDay > today)
        {
            return false;
        }

        if (parsedDay == today)
        {
            return true;
        }

        if (_rolloverGrace <= TimeSpan.Zero)
        {
            return false;
        }

        var dayEnd = new DateTimeOffset(parsedDay.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        return now - dayEnd < _rolloverGrace;
    }

    public bool TryGetCachedKey(string day, Span<byte> destination)
    {
        var now = _time.GetUtcNow();
        if (!IsDayActive(day, now))
        {
            return false;
        }

        lock (_lock)
        {
            if (_disposed || !_keys.TryGetValue(day, out var cached) || destination.Length < cached.Key.Length)
            {
                return false;
            }

            cached.Key.CopyTo(destination);
            return true;
        }
    }

    public bool TryGetOffer(string day, out AppAnalyticsKeyOffer offer)
    {
        offer = null!;
        var now = _time.GetUtcNow();
        if (!IsDayActive(day, now))
        {
            return false;
        }

        lock (_lock)
        {
            if (_disposed || !_keys.TryGetValue(day, out var cached))
            {
                return false;
            }

            offer = cached with { Key = cached.Key.ToArray() };
            return true;
        }
    }

    public AppAnalyticsKeyAdopted AdoptOffer(AppAnalyticsKeyOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (offer.Key.Length != KeySize || !IsDayActive(offer.Day, _time.GetUtcNow()))
        {
            throw new ArgumentException("Invalid or inactive daily key offer.", nameof(offer));
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_keys.TryGetValue(offer.Day, out var existing))
            {
                var stored = offer with { Key = offer.Key.ToArray() };
                _keys[offer.Day] = stored;
                return new AppAnalyticsKeyAdopted(true, stored with { Key = stored.Key.ToArray() });
            }

            if (existing.Key.AsSpan().SequenceEqual(offer.Key))
            {
                if (offer.IsOwner && !existing.IsOwner)
                {
                    var promoted = offer with { Key = existing.Key };
                    _keys[offer.Day] = promoted;
                    return new AppAnalyticsKeyAdopted(false, promoted with { Key = promoted.Key.ToArray() });
                }

                return new AppAnalyticsKeyAdopted(false, existing with { Key = existing.Key.ToArray() });
            }

            if (OfferWins(offer, existing))
            {
                CryptographicOperations.ZeroMemory(existing.Key);
                var winner = offer with { Key = offer.Key.ToArray() };
                _keys[offer.Day] = winner;
                return new AppAnalyticsKeyAdopted(true, winner with { Key = winner.Key.ToArray() });
            }

            return new AppAnalyticsKeyAdopted(false, existing with { Key = existing.Key.ToArray() });
        }
    }

    public async ValueTask<AppAnalyticsKeyOutcome> GetOrCreateKeyAsync(string day, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (!IsDayActive(day, now))
        {
            return new AppAnalyticsKeyFailure("Requested analytics day is not active.");
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return new AppAnalyticsKeyFailure("Key store is disposed.");
            }

            if (_keys.TryGetValue(day, out var cached))
            {
                return new AppAnalyticsKeyValue(day, cached.Key.ToArray());
            }
        }

        var peerList = _peers?.Invoke() ?? [];
        var orderedPeers = OrderPeersForDay(day, _selfNode, peerList);
        var preferredOwner = PickPreferredOwner(day, _selfNode, peerList);
        var isSelfOwner = string.Equals(preferredOwner, _selfNode, StringComparison.Ordinal);

        if (_fetchFromPeers is not null && orderedPeers.Count > 0)
        {
            var fetched = await _fetchFromPeers(day, orderedPeers, cancellationToken).ConfigureAwait(false);
            if (fetched is not null && fetched.Key.Length == KeySize)
            {
                var adopted = AdoptOffer(fetched);
                CryptographicOperations.ZeroMemory(fetched.Key);
                return new AppAnalyticsKeyValue(day, adopted.Active.Key);
            }
        }

        var keyBytes = new byte[KeySize];
        RandomNumberGenerator.Fill(keyBytes);
        var created = new AppAnalyticsKeyOffer(day, keyBytes, _time.GetUtcNow().ToUnixTimeMilliseconds(), _selfNode, isSelfOwner);
        var result = AdoptOffer(created);
        CryptographicOperations.ZeroMemory(keyBytes);

        if (_announceToPeers is not null && orderedPeers.Count > 0 && result.Changed)
        {
            await _announceToPeers(result.Active, orderedPeers, cancellationToken).ConfigureAwait(false);
        }

        return new AppAnalyticsKeyValue(day, result.Active.Key);
    }

    public async ValueTask<bool> ReconcileWithPeersAsync(string day, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (!IsDayActive(day, now) || _fetchFromPeers is null || _peers is null)
        {
            return false;
        }

        var orderedPeers = OrderPeersForDay(day, _selfNode, _peers());
        if (orderedPeers.Count == 0)
        {
            return false;
        }

        var fetched = await _fetchFromPeers(day, orderedPeers, cancellationToken).ConfigureAwait(false);
        if (fetched is null || fetched.Key.Length != KeySize)
        {
            return false;
        }

        var adopted = AdoptOffer(fetched);
        CryptographicOperations.ZeroMemory(fetched.Key);
        return adopted.Changed;
    }

    public int DestroyExpiredKeys(DateTimeOffset now)
    {
        var evicted = 0;
        var expired = new List<string>();
        lock (_lock)
        {
            foreach (var (day, entry) in _keys)
            {
                if (!IsDayActive(day, now))
                {
                    CryptographicOperations.ZeroMemory(entry.Key);
                    expired.Add(day);
                }
            }

            for (var i = 0; i < expired.Count; i++)
            {
                _keys.Remove(expired[i]);
                evicted++;
            }
        }

        return evicted;
    }

    public int ActiveKeyCount
    {
        get
        {
            lock (_lock)
            {
                return _keys.Count;
            }
        }
    }

    public string SelfRegion => _selfRegion;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var entry in _keys.Values)
            {
                CryptographicOperations.ZeroMemory(entry.Key);
            }

            _keys.Clear();
        }
    }

    private static string OwnerScope(string day) => $"analytics-day:{day}";
}
