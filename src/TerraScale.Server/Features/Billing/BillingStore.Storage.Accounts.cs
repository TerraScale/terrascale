using System.Collections.Concurrent;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private sealed partial class BillingStorageCache
    {
        private const int MaxKnownEventIds = 16_384;

        public sealed class AccountLoadTicket(string userId, long globalEpoch)
        {
            public string UserId { get; } = userId;

            public long GlobalEpoch { get; } = globalEpoch;

            public volatile bool Dirty;
        }

        private readonly Lock _accountIndexGate = new();
        private readonly ConcurrentDictionary<string, AccountBilling> _accounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _usersByCustomerId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _usersBySubscriptionId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _userCustomers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _userSubscriptions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<AccountLoadTicket>> _inFlightAccountLoads = new(StringComparer.Ordinal);
        private long _accountsGlobalEpoch;

        private readonly ConcurrentDictionary<string, byte> _knownEventIds = new(StringComparer.Ordinal);
        private int _knownEventIdsCount;
        private long _knownEventsEpoch;

        private long _unextractedEpoch = 1;
        private long _verifiedEmptyUnextractedEpoch;

        private volatile bool _legacyUsageAbsent;

        public bool IsLegacyUsageAbsent => _legacyUsageAbsent;

        public void MarkLegacyUsageAbsent() => _legacyUsageAbsent = true;

        public void ClearLegacyUsageAbsent() => _legacyUsageAbsent = false;

        public bool HasVerifiedNoUnextracted =>
            Volatile.Read(ref _verifiedEmptyUnextractedEpoch) == Volatile.Read(ref _unextractedEpoch);

        public long CaptureUnextractedEpoch() => Volatile.Read(ref _unextractedEpoch);

        public void MarkNoUnextracted(long epoch)
        {
            if (Volatile.Read(ref _unextractedEpoch) == epoch)
            {
                Volatile.Write(ref _verifiedEmptyUnextractedEpoch, epoch);
            }
        }

        public void BumpUnextractedEpoch() => Interlocked.Increment(ref _unextractedEpoch);

        public long CaptureKnownEventsEpoch() => Volatile.Read(ref _knownEventsEpoch);

        public bool IsKnownProcessedEvent(string eventId) => _knownEventIds.ContainsKey(eventId);

        public void RememberProcessedEvent(string eventId, long epoch)
        {
            if (Volatile.Read(ref _knownEventsEpoch) != epoch)
            {
                return;
            }

            if (_knownEventIds.TryAdd(eventId, 0))
            {
                if (Interlocked.Increment(ref _knownEventIdsCount) > MaxKnownEventIds)
                {
                    _knownEventIds.Clear();
                    Volatile.Write(ref _knownEventIdsCount, 0);
                    if (_knownEventIds.TryAdd(eventId, 0))
                    {
                        Interlocked.Increment(ref _knownEventIdsCount);
                    }
                }
            }

            Thread.MemoryBarrier();
            if (Volatile.Read(ref _knownEventsEpoch) != epoch && _knownEventIds.TryRemove(eventId, out _))
            {
                Interlocked.Decrement(ref _knownEventIdsCount);
            }
        }

        public void ClearKnownEvents()
        {
            Interlocked.Increment(ref _knownEventsEpoch);
            _knownEventIds.Clear();
            Volatile.Write(ref _knownEventIdsCount, 0);
        }

        public AccountBilling? FindAccount(string userId) =>
            _accounts.TryGetValue(userId, out var cached) ? cached : null;

        public AccountLoadTicket BeginAccountLoad(string userId)
        {
            lock (_accountIndexGate)
            {
                var ticket = new AccountLoadTicket(userId, _accountsGlobalEpoch);
                if (!_inFlightAccountLoads.TryGetValue(userId, out var list))
                {
                    list = [];
                    _inFlightAccountLoads[userId] = list;
                }

                list.Add(ticket);
                return ticket;
            }
        }

        public void EndAccountLoad(AccountLoadTicket ticket)
        {
            lock (_accountIndexGate)
            {
                RemoveAccountTicketLocked(ticket);
            }
        }

        public AccountBilling RememberAccount(
            AccountLoadTicket ticket,
            AccountBilling account,
            HashSet<string>? customerIds,
            HashSet<string>? subscriptionIds)
        {
            lock (_accountIndexGate)
            {
                RemoveAccountTicketLocked(ticket);
                if (ticket.Dirty || ticket.GlobalEpoch != _accountsGlobalEpoch || account.LiveSubscriptions.Count > 1)
                {
                    return account;
                }

                var userId = account.Subscription.UserId;
                if (!_accounts.ContainsKey(userId) && _accounts.Count >= MaxOwners)
                {
                    _accounts.Clear();
                    _usersByCustomerId.Clear();
                    _usersBySubscriptionId.Clear();
                    _userCustomers.Clear();
                    _userSubscriptions.Clear();
                }
                else
                {
                    UnindexAccountLocked(userId);
                }

                _accounts[userId] = account;
                if (customerIds is { Count: > 0 })
                {
                    _userCustomers[userId] = customerIds;
                    foreach (var customerId in customerIds)
                    {
                        if (!_usersByCustomerId.TryGetValue(customerId, out var users))
                        {
                            users = new HashSet<string>(StringComparer.Ordinal);
                            _usersByCustomerId[customerId] = users;
                        }

                        users.Add(userId);
                    }
                }

                if (subscriptionIds is { Count: > 0 })
                {
                    _userSubscriptions[userId] = subscriptionIds;
                    foreach (var subscriptionId in subscriptionIds)
                    {
                        if (!_usersBySubscriptionId.TryGetValue(subscriptionId, out var users))
                        {
                            users = new HashSet<string>(StringComparer.Ordinal);
                            _usersBySubscriptionId[subscriptionId] = users;
                        }

                        users.Add(userId);
                    }
                }
            }

            return account;
        }

        private void ClearAccounts()
        {
            lock (_accountIndexGate)
            {
                _accountsGlobalEpoch++;
                foreach (var list in _inFlightAccountLoads.Values)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        list[i].Dirty = true;
                    }
                }

                _accounts.Clear();
                _usersByCustomerId.Clear();
                _usersBySubscriptionId.Clear();
                _userCustomers.Clear();
                _userSubscriptions.Clear();
            }
        }

        private void InvalidateAccountTargets(
            string? userId,
            string? customerId,
            string? subscriptionId,
            ref HashSet<string>? invalidatedUsers,
            ref bool clearUnattributedQuotas)
        {
            var matched = 0;
            lock (_accountIndexGate)
            {
                if (userId is { Length: > 0 })
                {
                    matched++;
                    (invalidatedUsers ??= new HashSet<string>(StringComparer.Ordinal)).Add(userId);
                    if (_userCustomers.TryGetValue(userId, out var prevCustomers))
                    {
                        foreach (var prevCustomer in prevCustomers)
                        {
                            if (_usersByCustomerId.TryGetValue(prevCustomer, out var prevShared))
                            {
                                foreach (var owner in prevShared)
                                {
                                    invalidatedUsers.Add(owner);
                                }
                            }
                        }
                    }
                }

                if (customerId is { Length: > 0 } && _usersByCustomerId.TryGetValue(customerId, out var byCustomer))
                {
                    foreach (var owner in byCustomer)
                    {
                        matched++;
                        (invalidatedUsers ??= new HashSet<string>(StringComparer.Ordinal)).Add(owner);
                    }
                }

                if (subscriptionId is { Length: > 0 } && _usersBySubscriptionId.TryGetValue(subscriptionId, out var bySubscription))
                {
                    foreach (var owner in bySubscription)
                    {
                        matched++;
                        (invalidatedUsers ??= new HashSet<string>(StringComparer.Ordinal)).Add(owner);
                    }
                }

                if (invalidatedUsers is not null)
                {
                    foreach (var owner in invalidatedUsers)
                    {
                        RemoveAccountLocked(owner);
                    }
                }

                if (customerId is { Length: > 0 } || subscriptionId is { Length: > 0 })
                {
                    foreach (var list in _inFlightAccountLoads.Values)
                    {
                        for (var i = 0; i < list.Count; i++)
                        {
                            list[i].Dirty = true;
                        }
                    }
                }
                else if (userId is { Length: > 0 } && _inFlightAccountLoads.TryGetValue(userId, out var userTickets))
                {
                    for (var i = 0; i < userTickets.Count; i++)
                    {
                        userTickets[i].Dirty = true;
                    }
                }
            }

            if (matched == 0 && userId is null)
            {
                clearUnattributedQuotas = true;
            }
        }

        private void RemoveAccountLocked(string userId)
        {
            _accounts.TryRemove(userId, out _);
            UnindexAccountLocked(userId);
        }

        private void UnindexAccountLocked(string userId)
        {
            if (_userCustomers.Remove(userId, out var customers))
            {
                foreach (var customerId in customers)
                {
                    if (_usersByCustomerId.TryGetValue(customerId, out var users)
                        && users.Remove(userId)
                        && users.Count == 0)
                    {
                        _usersByCustomerId.Remove(customerId);
                    }
                }
            }

            if (_userSubscriptions.Remove(userId, out var subscriptions))
            {
                foreach (var subscriptionId in subscriptions)
                {
                    if (_usersBySubscriptionId.TryGetValue(subscriptionId, out var users)
                        && users.Remove(userId)
                        && users.Count == 0)
                    {
                        _usersBySubscriptionId.Remove(subscriptionId);
                    }
                }
            }
        }

        private void RemoveAccountTicketLocked(AccountLoadTicket ticket)
        {
            if (_inFlightAccountLoads.TryGetValue(ticket.UserId, out var list))
            {
                list.Remove(ticket);
                if (list.Count == 0)
                {
                    _inFlightAccountLoads.Remove(ticket.UserId);
                }
            }
        }
    }
}
