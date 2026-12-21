using System.Collections.Concurrent;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private sealed partial class BillingStorageCache
    {
        private sealed class CachedQuota(
            QuotaAvailable quota,
            long expiresAtMs,
            DateTimeOffset expiresAtUtc,
            DateTimeOffset periodEnd,
            long epoch)
        {
            private int _invalidated;

            public QuotaAvailable Quota { get; } = quota;

            public long ExpiresAtMs { get; } = expiresAtMs;

            public DateTimeOffset ExpiresAtUtc { get; } = expiresAtUtc;

            public DateTimeOffset PeriodEnd { get; } = periodEnd;

            public long Epoch { get; } = epoch;

            public bool IsInvalidated => Volatile.Read(ref _invalidated) != 0;

            public void Invalidate() => Volatile.Write(ref _invalidated, 1);

            public QuotaCheckOutcome Current => Quota.Operations is { Exhausted: true }
                ? new PlanLimitExceeded(Quota.Resource, Quota.PlanSlug, Quota.Limit, Math.Max(Quota.Used, Quota.Limit))
                : Quota;
        }

        private sealed class StorageQuotaEntry(
            QuotaCheckOutcome outcome,
            long expiresAtMs,
            DateTimeOffset expiresAtUtc,
            long remainingBudgetBytes)
        {
            private long _remainingBudget = remainingBudgetBytes;

            public QuotaCheckOutcome Outcome { get; } = outcome;

            public long ExpiresAtMs { get; } = expiresAtMs;

            public DateTimeOffset ExpiresAtUtc { get; } = expiresAtUtc;

            public bool HasBudget => Volatile.Read(ref _remainingBudget) > 0;

            public bool TryConsume(long bytes) => Interlocked.Add(ref _remainingBudget, -bytes) > 0;
        }

        private readonly OwnerLoadTracker _requestQuotaTracker = new();
        private readonly ConcurrentDictionary<string, CachedQuota> _accountRequestQuota = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<(string OwnerId, string ProjectId), CachedQuota> _projectRequestQuota =
            new(OrdinalPairComparer.Instance);
        private int _accountRequestQuotaCount;
        private int _projectRequestQuotaCount;

        private readonly OwnerLoadTracker _storageQuotaTracker = new();
        private readonly ConcurrentDictionary<string, StorageQuotaEntry> _storageQuota = new(StringComparer.Ordinal);
        private int _storageQuotaCount;

        private readonly OwnerLoadTracker _projectStorageQuotaTracker = new();
        private readonly ConcurrentDictionary<string, StorageQuotaEntry> _projectStorageQuota = new(StringComparer.Ordinal);
        private int _projectStorageQuotaCount;

        private readonly Lock _membershipGate = new();
        private readonly Dictionary<string, long> _members = new(StringComparer.Ordinal);
        private DateTimeOffset _membershipEnd;
        private IReadOnlyList<PeerDescriptor>? _knownPeers;
        private int _rank;

        public bool HasProjectRequestQuotas => !_projectRequestQuota.IsEmpty;

        private bool IsExpired(long expiresAtMs, DateTimeOffset expiresAtUtc) =>
            _useTickCount64
                ? Environment.TickCount64 >= expiresAtMs
                : expiresAtUtc <= _timeProvider.GetUtcNow();

        public OwnerLoadTracker.LoadTicket BeginRequestQuotaLoad(string ownerId) =>
            _requestQuotaTracker.BeginLoad(ownerId);

        public void EndRequestQuotaLoad(OwnerLoadTracker.LoadTicket ticket) =>
            _requestQuotaTracker.EndLoad(ticket);

        public bool TryGetAccountRequestQuota(string ownerId, out QuotaCheckOutcome outcome)
        {
            if (_accountRequestQuota.TryGetValue(ownerId, out var cached)
                && !cached.IsInvalidated
                && cached.Epoch == _requestQuotaTracker.GlobalEpoch
                && !IsExpired(cached.ExpiresAtMs, cached.ExpiresAtUtc))
            {
                outcome = cached.Current;
                return true;
            }

            outcome = default;
            return false;
        }

        public bool TryGetProjectRequestQuota((string OwnerId, string ProjectId) key, out QuotaCheckOutcome outcome)
        {
            if (_projectRequestQuota.TryGetValue(key, out var cached)
                && !cached.IsInvalidated
                && cached.Epoch == _requestQuotaTracker.GlobalEpoch
                && !IsExpired(cached.ExpiresAtMs, cached.ExpiresAtUtc))
            {
                outcome = cached.Current;
                return true;
            }

            outcome = default;
            return false;
        }

        private bool TryUpdateMembership(DateTimeOffset end, out int memberCount, out int rank)
        {
            lock (_membershipGate)
            {
                var peers = _discovery.GetPeers();
                if (_membershipEnd == end && ReferenceEquals(peers, _knownPeers))
                {
                    memberCount = _members.Count;
                    rank = _rank;
                    return true;
                }

                var scope = PeriodFor(end);
                if (_membershipEnd != end)
                {
                    _members.Clear();
                    if (!_analytics.TryTransfers(scope, _members))
                    {
                        memberCount = 0;
                        rank = 0;
                        return false;
                    }

                    _membershipEnd = end;
                    _knownPeers = null;
                }

                for (var i = 0; i < peers.Count; i++)
                {
                    var peerNode = peers[i].Node;
                    if (!_members.ContainsKey(peerNode) && !_analytics.TryTransfers(scope, _members, peerNode, 0))
                    {
                        memberCount = 0;
                        rank = 0;
                        return false;
                    }
                }

                if (!_members.ContainsKey(_node) && !_analytics.TryTransfers(scope, _members, _node, 0))
                {
                    memberCount = 0;
                    rank = 0;
                    return false;
                }

                var lower = 0;
                foreach (var name in _members.Keys)
                {
                    if (string.CompareOrdinal(name, _node) < 0)
                    {
                        lower++;
                    }
                }

                _rank = lower;
                _knownPeers = peers;
                memberCount = _members.Count;
                rank = _rank;
                return true;
            }
        }

        public QuotaCheckOutcome? SetRequestQuota(
            OwnerLoadTracker.LoadTicket ticket,
            string? projectId,
            QuotaAvailable quota,
            long localPersisted,
            DateTimeOffset periodEnd)
        {
            var now = _timeProvider.GetUtcNow();
            if (now >= periodEnd)
            {
                _requestQuotaTracker.EndLoad(ticket);
                return null;
            }

            var memberCount = 1;
            var rank = 0;
            if (quota.Limit < long.MaxValue && !TryUpdateMembership(periodEnd, out memberCount, out rank))
            {
                _requestQuotaTracker.EndLoad(ticket);
                return new BillingStorageError("The regional operation allowance could not be loaded.");
            }

            var expires = now + RequestQuotaCacheTtl;
            var expiresUtc = expires < periodEnd ? expires : periodEnd;
            var remainingMs = Math.Max(0L, (long)(expiresUtc - now).TotalMilliseconds);
            var expiresAtMs = _useTickCount64 ? Environment.TickCount64 + remainingMs : 0L;
            var ownerId = ticket.OwnerId;
            QuotaCheckOutcome? result = null;
            var committed = _requestQuotaTracker.TryCommitLoad(ticket, () =>
            {
                if (projectId is null)
                {
                    _accountRequestQuota.TryGetValue(ownerId, out var previous);
                    var updatedQuota = AttachAllowance(ownerId, string.Empty, quota, previous, localPersisted, periodEnd, memberCount, rank);
                    if (previous is null && ++_accountRequestQuotaCount > MaxCachedQuotaEntries)
                    {
                        EvictOldest(_accountRequestQuota, ref _accountRequestQuotaCount);
                    }

                    var cached = new CachedQuota(updatedQuota, expiresAtMs, expiresUtc, periodEnd, ticket.GlobalEpoch);
                    _accountRequestQuota[ownerId] = cached;
                    result = cached.Current;
                }
                else
                {
                    var key = (ownerId, projectId);
                    _projectRequestQuota.TryGetValue(key, out var previous);
                    var updatedQuota = AttachAllowance(ownerId, projectId, quota, previous, localPersisted, periodEnd, memberCount, rank);
                    if (previous is null && ++_projectRequestQuotaCount > MaxCachedQuotaEntries)
                    {
                        EvictOldest(_projectRequestQuota, ref _projectRequestQuotaCount);
                    }

                    var cached = new CachedQuota(updatedQuota, expiresAtMs, expiresUtc, periodEnd, ticket.GlobalEpoch);
                    _projectRequestQuota[key] = cached;
                    result = cached.Current;
                }
            });
            return committed ? result : null;
        }

        private QuotaAvailable AttachAllowance(
            string ownerId,
            string projectId,
            QuotaAvailable quota,
            CachedQuota? previous,
            long localPersisted,
            DateTimeOffset periodEnd,
            int memberCount,
            int rank)
        {
            if (quota.Limit >= long.MaxValue)
            {
                return quota;
            }

            var allowance = previous?.PeriodEnd == periodEnd ? previous.Quota.Operations : null;
            allowance ??= new OperationAllowance(ownerId, projectId, periodEnd, _analytics, _discovery, _peers, _borrow);
            allowance.Refresh(quota.Limit, quota.Used, localPersisted, memberCount, rank);
            return quota with { Operations = allowance };
        }

        private static void EvictOldest<TKey>(ConcurrentDictionary<TKey, CachedQuota> dict, ref int count)
            where TKey : notnull
        {
            foreach (var entry in dict.OrderBy(static pair => pair.Value.ExpiresAtUtc).Take(MaxCachedQuotaEntries / 8))
            {
                if (dict.TryRemove(entry.Key, out _))
                {
                    count--;
                }
            }
        }

        public void InvalidateRequestQuotaOwner(string ownerId)
        {
            _requestQuotaTracker.InvalidateOwner(ownerId, () =>
            {
                if (_accountRequestQuota.TryGetValue(ownerId, out var accountCached))
                {
                    accountCached.Invalidate();
                }

                if (!_projectRequestQuota.IsEmpty)
                {
                    foreach (var pair in _projectRequestQuota)
                    {
                        if (string.Equals(pair.Key.OwnerId, ownerId, StringComparison.Ordinal))
                        {
                            pair.Value.Invalidate();
                        }
                    }
                }
            });
        }

        private void ClearRequestQuotas() => _requestQuotaTracker.InvalidateAll();

        public OwnerLoadTracker.LoadTicket BeginStorageQuotaLoad(string ownerId) =>
            _storageQuotaTracker.BeginLoad(ownerId);

        public void EndStorageQuotaLoad(OwnerLoadTracker.LoadTicket ticket) =>
            _storageQuotaTracker.EndLoad(ticket);

        public bool TryGetStorageQuota(string ownerId, out QuotaCheckOutcome outcome)
        {
            if (_storageQuota.TryGetValue(ownerId, out var cached)
                && !IsExpired(cached.ExpiresAtMs, cached.ExpiresAtUtc)
                && (cached.Outcome is not QuotaAvailable || cached.HasBudget))
            {
                outcome = cached.Outcome;
                return true;
            }

            outcome = default;
            return false;
        }

        public bool TryConsumeStorageQuota(string ownerId, long bytes) =>
            _storageQuota.TryGetValue(ownerId, out var cached)
            && cached.Outcome is QuotaAvailable
            && !IsExpired(cached.ExpiresAtMs, cached.ExpiresAtUtc)
            && cached.TryConsume(bytes);

        public void SetStorageQuota(OwnerLoadTracker.LoadTicket ticket, QuotaCheckOutcome outcome, DateTimeOffset now)
        {
            var remainingBudget = outcome switch
            {
                QuotaAvailable avail => Math.Min(
                    MaxStorageQuotaHeadroomBudgetBytes,
                    (avail.Limit > avail.Used ? avail.Limit - avail.Used : 0L) / 2),
                PlanLimitExceeded => 0L,
                BillingStorageError => 0L,
            };
            var expiresUtc = now + RequestQuotaCacheTtl;
            var expiresAtMs = _useTickCount64 ? Environment.TickCount64 + (long)RequestQuotaCacheTtl.TotalMilliseconds : 0L;
            var ownerId = ticket.OwnerId;
            var entry = new StorageQuotaEntry(outcome, expiresAtMs, expiresUtc, remainingBudget);
            _storageQuotaTracker.TryCommitLoad(ticket, () =>
            {
                if (!_storageQuota.ContainsKey(ownerId) && _storageQuotaCount >= MaxCachedQuotaEntries)
                {
                    _storageQuota.Clear();
                    _storageQuotaCount = 0;
                }

                if (_storageQuota.TryAdd(ownerId, entry))
                {
                    _storageQuotaCount++;
                }
                else
                {
                    _storageQuota[ownerId] = entry;
                }
            });
        }

        public void InvalidateStorageQuota(string ownerId)
        {
            _storageQuotaTracker.InvalidateOwner(ownerId, () =>
            {
                if (_storageQuota.TryRemove(ownerId, out _))
                {
                    _storageQuotaCount = Math.Max(0, _storageQuotaCount - 1);
                }
            });
        }

        public void InvalidateStorageQuotaIfExceeded(string ownerId)
        {
            if (_storageQuota.TryGetValue(ownerId, out var cached) && cached.Outcome is PlanLimitExceeded)
            {
                InvalidateStorageQuota(ownerId);
            }
        }

        private void ClearStorageQuotas()
        {
            _storageQuotaTracker.InvalidateAll(() =>
            {
                _storageQuota.Clear();
                _storageQuotaCount = 0;
            });
            ClearProjectStorageQuotas();
        }

        public OwnerLoadTracker.LoadTicket BeginProjectStorageQuotaLoad(string projectId) =>
            _projectStorageQuotaTracker.BeginLoad(projectId);

        public void EndProjectStorageQuotaLoad(OwnerLoadTracker.LoadTicket ticket) =>
            _projectStorageQuotaTracker.EndLoad(ticket);

        public bool TryGetProjectStorageQuota(string projectId, out QuotaCheckOutcome outcome)
        {
            if (_projectStorageQuota.TryGetValue(projectId, out var cached)
                && !IsExpired(cached.ExpiresAtMs, cached.ExpiresAtUtc)
                && (cached.Outcome is not QuotaAvailable || cached.HasBudget))
            {
                outcome = cached.Outcome;
                return true;
            }

            outcome = default;
            return false;
        }

        public bool TryConsumeProjectStorageQuota(string projectId, long bytes) =>
            _projectStorageQuota.TryGetValue(projectId, out var cached)
            && cached.Outcome is QuotaAvailable
            && !IsExpired(cached.ExpiresAtMs, cached.ExpiresAtUtc)
            && cached.TryConsume(bytes);

        public void SetProjectStorageQuota(OwnerLoadTracker.LoadTicket ticket, QuotaCheckOutcome outcome, DateTimeOffset now)
        {
            var remainingBudget = outcome switch
            {
                QuotaAvailable avail => Math.Min(
                    MaxStorageQuotaHeadroomBudgetBytes,
                    (avail.Limit > avail.Used ? avail.Limit - avail.Used : 0L) / 2),
                PlanLimitExceeded => 0L,
                BillingStorageError => 0L,
            };
            var expiresUtc = now + RequestQuotaCacheTtl;
            var expiresAtMs = _useTickCount64 ? Environment.TickCount64 + (long)RequestQuotaCacheTtl.TotalMilliseconds : 0L;
            var projectId = ticket.OwnerId;
            var entry = new StorageQuotaEntry(outcome, expiresAtMs, expiresUtc, remainingBudget);
            _projectStorageQuotaTracker.TryCommitLoad(ticket, () =>
            {
                if (!_projectStorageQuota.ContainsKey(projectId) && _projectStorageQuotaCount >= MaxCachedQuotaEntries)
                {
                    _projectStorageQuota.Clear();
                    _projectStorageQuotaCount = 0;
                }

                if (_projectStorageQuota.TryAdd(projectId, entry))
                {
                    _projectStorageQuotaCount++;
                }
                else
                {
                    _projectStorageQuota[projectId] = entry;
                }
            });
        }

        public void InvalidateProjectStorageQuota(string projectId)
        {
            _projectStorageQuotaTracker.InvalidateOwner(projectId, () =>
            {
                if (_projectStorageQuota.TryRemove(projectId, out _))
                {
                    _projectStorageQuotaCount = Math.Max(0, _projectStorageQuotaCount - 1);
                }
            });
        }

        public void InvalidateProjectStorageQuotaIfExceeded(string projectId)
        {
            if (_projectStorageQuota.TryGetValue(projectId, out var cached) && cached.Outcome is PlanLimitExceeded)
            {
                InvalidateProjectStorageQuota(projectId);
            }
        }

        private void ClearProjectStorageQuotas()
        {
            _projectStorageQuotaTracker.InvalidateAll(() =>
            {
                _projectStorageQuota.Clear();
                _projectStorageQuotaCount = 0;
            });
        }
    }
}
