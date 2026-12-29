using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Rooms;

public sealed partial class AppRoomRelay
{
    private sealed class PeerInterestState(string bootId)
    {
        private readonly Dictionary<AppKey, Dictionary<string, long>> _apps = new();
        private long _totalRooms;
        private long _lastSnapshotSequence = -1;
        private long _pendingSnapshotSequence = -1;
        private int _pendingSnapshotParts;
        private readonly HashSet<int> _pendingReceivedParts = [];
        private readonly List<RoomTopic> _pendingTopics = [];

        public string BootId { get; private set; } = bootId;

        public void ResetForRestart(string newBootId)
        {
            BootId = newBootId;
            _apps.Clear();
            _totalRooms = 0;
            _lastSnapshotSequence = -1;
            ClearPendingSnapshot();
        }

        public bool HasActiveInterest(AppKey key, string room, long now)
        {
            if (!_apps.TryGetValue(key, out var rooms) || !rooms.TryGetValue(room, out var expiresAt))
            {
                return false;
            }

            if (expiresAt <= now)
            {
                RemoveEntry(key, rooms, room);
                return false;
            }

            return true;
        }

        public void ApplyDelta(
            List<RoomTopic> joins,
            List<RoomTopic> leaves,
            long expiresAt,
            int maxApps,
            int maxRooms)
        {
            for (var i = 0; i < leaves.Count; i++)
            {
                var topic = leaves[i];
                if (_apps.TryGetValue(topic.Key, out var rooms))
                {
                    RemoveEntry(topic.Key, rooms, topic.Room);
                }
            }

            for (var i = 0; i < joins.Count; i++)
            {
                AddOrRefresh(joins[i], expiresAt, maxApps, maxRooms);
            }
        }

        public void ApplySnapshotPart(
            long sequence,
            int part,
            int parts,
            List<RoomTopic> topics,
            long expiresAt,
            int maxApps,
            int maxRooms)
        {
            if (sequence <= _lastSnapshotSequence)
            {
                return;
            }

            if (parts == 1)
            {
                _apps.Clear();
                _totalRooms = 0;
                for (var i = 0; i < topics.Count; i++)
                {
                    AddOrRefresh(topics[i], expiresAt, maxApps, maxRooms);
                }

                _lastSnapshotSequence = sequence;
                ClearPendingSnapshot();
                return;
            }

            if (sequence > _pendingSnapshotSequence)
            {
                ClearPendingSnapshot();
                _pendingSnapshotSequence = sequence;
                _pendingSnapshotParts = parts;
            }
            else if (sequence < _pendingSnapshotSequence || parts != _pendingSnapshotParts)
            {
                return;
            }

            if (_pendingReceivedParts.Add(part))
            {
                for (var i = 0; i < topics.Count && _pendingTopics.Count < maxRooms; i++)
                {
                    _pendingTopics.Add(topics[i]);
                }
            }

            if (_pendingReceivedParts.Count == _pendingSnapshotParts)
            {
                _apps.Clear();
                _totalRooms = 0;
                for (var i = 0; i < _pendingTopics.Count; i++)
                {
                    AddOrRefresh(_pendingTopics[i], expiresAt, maxApps, maxRooms);
                }

                _lastSnapshotSequence = sequence;
                ClearPendingSnapshot();
            }
        }

        public void PruneExpired(long now)
        {
            if (_apps.Count == 0)
            {
                return;
            }

            List<AppKey>? emptyApps = null;
            foreach (var (key, rooms) in _apps)
            {
                List<string>? expiredRooms = null;
                foreach (var (room, expiresAt) in rooms)
                {
                    if (expiresAt <= now)
                    {
                        expiredRooms ??= [];
                        expiredRooms.Add(room);
                    }
                }

                if (expiredRooms is not null)
                {
                    for (var i = 0; i < expiredRooms.Count; i++)
                    {
                        rooms.Remove(expiredRooms[i]);
                        _totalRooms--;
                    }
                }

                if (rooms.Count == 0)
                {
                    emptyApps ??= [];
                    emptyApps.Add(key);
                }
            }

            if (emptyApps is not null)
            {
                for (var i = 0; i < emptyApps.Count; i++)
                {
                    _apps.Remove(emptyApps[i]);
                }
            }
        }

        private void AddOrRefresh(RoomTopic topic, long expiresAt, int maxApps, int maxRooms)
        {
            if (!_apps.TryGetValue(topic.Key, out var rooms))
            {
                if (_apps.Count >= maxApps || _totalRooms >= maxRooms)
                {
                    return;
                }

                rooms = new Dictionary<string, long>(StringComparer.Ordinal);
                _apps[topic.Key] = rooms;
            }

            if (rooms.TryAdd(topic.Room, expiresAt))
            {
                if (_totalRooms >= maxRooms)
                {
                    rooms.Remove(topic.Room);
                    if (rooms.Count == 0)
                    {
                        _apps.Remove(topic.Key);
                    }

                    return;
                }

                _totalRooms++;
            }
            else
            {
                rooms[topic.Room] = expiresAt;
            }
        }

        private void RemoveEntry(AppKey key, Dictionary<string, long> rooms, string room)
        {
            if (rooms.Remove(room))
            {
                _totalRooms--;
                if (rooms.Count == 0)
                {
                    _apps.Remove(key);
                }
            }
        }

        private void ClearPendingSnapshot()
        {
            _pendingSnapshotSequence = -1;
            _pendingSnapshotParts = 0;
            _pendingReceivedParts.Clear();
            _pendingTopics.Clear();
        }
    }
}
