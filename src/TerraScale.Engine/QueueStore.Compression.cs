using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const string QueueDictKeyPrefix = "__q:";
    private const int QueueDictTrainThreshold = 48;
    private const int QueueDictMaxSamples = 96;
    private const int QueueDictMinSampleBytes = 64;
    private const int QueueDictMaxSampleBytes = 64 * 1024;
    private const int MaxTrackedDictDatabases = 1024;
    private const string MainDatabaseListSql = "PRAGMA database_list;";

    private static readonly ConcurrentDictionary<string, QueueDictState> DbDictStates = new(StringComparer.Ordinal);

    internal static void InvalidateDatabaseDicts(string dbPath)
    {
        if (DbDictStates.TryRemove(Path.GetFullPath(dbPath), out var old))
        {
            old.MarkInvalidated();
        }
    }

    private readonly record struct PendingQueueDict(string DictKey, ulong DictId, bool CreatedTable);

    private sealed partial class HandleState
    {
        public QueueDictState? DictState;
        public List<PendingQueueDict>? PendingDicts;
        public byte[]? LastQueueUtf8;
        public string? LastQueueDictKey;
    }

    private sealed class QueueDictState
    {
        private readonly Lock _lock = new();
        private bool _loaded;
        private bool _tableExists;
        private volatile bool _invalidated;
        private readonly ConcurrentDictionary<string, ulong> _queueDicts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<byte[]>> _samples = new(StringComparer.Ordinal);
        private readonly HashSet<string> _attempted = new(StringComparer.Ordinal);

        public bool IsInvalidated => _invalidated;

        public void MarkInvalidated() => _invalidated = true;

        public void EnsureLoadedRaw(sqlite3 db, bool forceTableCheck)
        {
            if (Volatile.Read(ref _loaded) && !forceTableCheck)
            {
                return;
            }

            lock (_lock)
            {
                var hasTable = HasDictsTableRaw(db);
                if (!hasTable)
                {
                    if (_tableExists || forceTableCheck)
                    {
                        _queueDicts.Clear();
                        _samples.Clear();
                        _attempted.Clear();
                        _tableExists = false;
                    }

                    Volatile.Write(ref _loaded, true);
                    return;
                }

                if (_loaded && !forceTableCheck && _tableExists)
                {
                    return;
                }

                if (forceTableCheck)
                {
                    _queueDicts.Clear();
                }

                LoadAllFromDbLocked(db);
            }
        }

        public void ReloadRaw(sqlite3 db)
        {
            lock (_lock)
            {
                if (!HasDictsTableRaw(db))
                {
                    return;
                }

                LoadAllFromDbLocked(db);
            }
        }

        private void LoadAllFromDbLocked(sqlite3 db)
        {
            var loaded = new Dictionary<string, ulong>(StringComparer.Ordinal);
            PayloadCodec.LoadDictionariesRaw(db, loaded);
            foreach (var kvp in loaded)
            {
                if (kvp.Key.StartsWith(QueueDictKeyPrefix, StringComparison.Ordinal))
                {
                    _queueDicts[kvp.Key] = kvp.Value;
                }
            }

            _tableExists = true;
            Volatile.Write(ref _loaded, true);
        }

        public bool TryGetDictId(string dictKey, out ulong dictId) =>
            _queueDicts.TryGetValue(dictKey, out dictId) && dictId != 0;

        public bool IsAttempted(string dictKey)
        {
            lock (_lock)
            {
                return _attempted.Contains(dictKey);
            }
        }

        public bool TableExists
        {
            get
            {
                lock (_lock)
                {
                    return _tableExists;
                }
            }
        }

        public List<byte[]>? AddSingleSampleAndTakeIfReady(string dictKey, byte[] sample)
        {
            lock (_lock)
            {
                if (_queueDicts.ContainsKey(dictKey) || _attempted.Contains(dictKey))
                {
                    return null;
                }

                if (!_samples.TryGetValue(dictKey, out var list))
                {
                    list = new List<byte[]>(QueueDictTrainThreshold);
                    _samples[dictKey] = list;
                }

                if (list.Count < QueueDictMaxSamples)
                {
                    list.Add(sample);
                }

                if (list.Count < QueueDictTrainThreshold)
                {
                    return null;
                }

                _samples.Remove(dictKey);
                _attempted.Add(dictKey);
                return list;
            }
        }

        public List<byte[]>? AddBatchSamplesAndTakeIfReady(string dictKey, List<byte[]> incoming)
        {
            lock (_lock)
            {
                if (_queueDicts.ContainsKey(dictKey) || _attempted.Contains(dictKey))
                {
                    return null;
                }

                if (!_samples.TryGetValue(dictKey, out var list))
                {
                    list = new List<byte[]>(Math.Min(Math.Max(incoming.Count, QueueDictTrainThreshold), QueueDictMaxSamples));
                    _samples[dictKey] = list;
                }

                for (var i = 0; i < incoming.Count && list.Count < QueueDictMaxSamples; i++)
                {
                    list.Add(incoming[i]);
                }

                if (list.Count < QueueDictTrainThreshold)
                {
                    return null;
                }

                _samples.Remove(dictKey);
                _attempted.Add(dictKey);
                return list;
            }
        }

        public void PublishCommitted(List<PendingQueueDict> pending)
        {
            lock (_lock)
            {
                for (var i = 0; i < pending.Count; i++)
                {
                    var item = pending[i];
                    if (item.CreatedTable)
                    {
                        _tableExists = true;
                    }

                    _queueDicts[item.DictKey] = item.DictId;
                    _samples.Remove(item.DictKey);
                    _attempted.Add(item.DictKey);
                }
            }
        }

        public void DiscardRolledBack(List<PendingQueueDict> pending)
        {
            lock (_lock)
            {
                for (var i = 0; i < pending.Count; i++)
                {
                    var dictKey = pending[i].DictKey;
                    if (!_queueDicts.ContainsKey(dictKey))
                    {
                        _attempted.Remove(dictKey);
                    }
                }
            }
        }

        public void ClearAttempt(string dictKey)
        {
            lock (_lock)
            {
                if (!_queueDicts.ContainsKey(dictKey))
                {
                    _attempted.Remove(dictKey);
                }
            }
        }
    }

    private static bool HasDictsTableRaw(sqlite3 db)
    {
        if (raw.sqlite3_prepare_v2(db, PayloadCodec.CheckDictsTableSql, out var stmt) != raw.SQLITE_OK)
        {
            return false;
        }

        try
        {
            return raw.sqlite3_step(stmt) == raw.SQLITE_ROW;
        }
        finally
        {
            stmt.Dispose();
        }
    }

    private static string? ReadMainDatabasePathRaw(sqlite3 db)
    {
        if (raw.sqlite3_prepare_v2(db, MainDatabaseListSql, out var stmt) != raw.SQLITE_OK)
        {
            return null;
        }

        try
        {
            while (raw.sqlite3_step(stmt) == raw.SQLITE_ROW)
            {
                var name = raw.sqlite3_column_text(stmt, 1).utf8_to_string();
                if (string.Equals(name, "main", StringComparison.Ordinal))
                {
                    var file = raw.sqlite3_column_text(stmt, 2).utf8_to_string();
                    return string.IsNullOrEmpty(file) ? null : Path.GetFullPath(file);
                }
            }
        }
        finally
        {
            stmt.Dispose();
        }

        return null;
    }

    private QueueDictState ResolveDictState()
    {
        if (_handleState.DictState is { IsInvalidated: false } cached)
        {
            return cached;
        }

        var path = ReadMainDatabasePathRaw(_db);
        QueueDictState state;
        if (path is null)
        {
            state = new QueueDictState();
        }
        else
        {
            if (DbDictStates.Count >= MaxTrackedDictDatabases && !DbDictStates.ContainsKey(path))
            {
                DbDictStates.Clear();
            }

            state = DbDictStates.GetOrAdd(path, static _ => new QueueDictState());
        }

        state.EnsureLoadedRaw(_db, forceTableCheck: true);
        _handleState.DictState = state;
        return state;
    }

    private string ResolveQueueDictKey(ReadOnlySpan<byte> queueUtf8)
    {
        if (_handleState.LastQueueUtf8 is { } lastBytes
            && _handleState.LastQueueDictKey is { } lastKey
            && queueUtf8.SequenceEqual(lastBytes))
        {
            return lastKey;
        }

        var bytes = queueUtf8.ToArray();
        var key = string.Concat(QueueDictKeyPrefix, Encoding.UTF8.GetString(bytes));
        _handleState.LastQueueUtf8 = bytes;
        _handleState.LastQueueDictKey = key;
        return key;
    }

    private bool TryGetPendingDictId(string dictKey, out ulong dictId)
    {
        if (_handleState.PendingDicts is { } pending)
        {
            for (var i = pending.Count - 1; i >= 0; i--)
            {
                if (string.Equals(pending[i].DictKey, dictKey, StringComparison.Ordinal))
                {
                    dictId = pending[i].DictId;
                    return true;
                }
            }
        }

        dictId = 0;
        return false;
    }

    private bool TryPersistQueueDictionaryRaw(QueueDictState state, string dictKey, ulong dictId, byte[] dictBytes)
    {
        var createdTable = false;
        if (!state.TableExists)
        {
            if (raw.sqlite3_exec(_db, PayloadCodec.CreateDictsTableSql) != raw.SQLITE_OK)
            {
                return false;
            }

            createdTable = true;
        }

        if (raw.sqlite3_prepare_v2(_db, PayloadCodec.UpsertDictSql, out var stmt) != raw.SQLITE_OK)
        {
            return false;
        }

        try
        {
            raw.sqlite3_bind_int64(stmt, 1, unchecked((long)dictId));
            raw.sqlite3_bind_text(stmt, 2, dictKey);
            raw.sqlite3_bind_blob(stmt, 3, dictBytes);
            if (raw.sqlite3_step(stmt) != raw.SQLITE_DONE)
            {
                return false;
            }
        }
        finally
        {
            stmt.Dispose();
        }

        (_handleState.PendingDicts ??= []).Add(new PendingQueueDict(dictKey, dictId, createdTable));
        return true;
    }

    private ulong GetOrTrainQueueDictId(ReadOnlySpan<byte> queueUtf8, ReadOnlySpan<byte> bodyUtf8)
    {
        if (!_compactStorage)
        {
            return 0UL;
        }

        var state = ResolveDictState();
        var dictKey = ResolveQueueDictKey(queueUtf8);
        if (TryGetPendingDictId(dictKey, out var pendingId))
        {
            return pendingId;
        }

        if (state.TryGetDictId(dictKey, out var existing))
        {
            return existing;
        }

        if (_transaction is not null
            || bodyUtf8.Length is < QueueDictMinSampleBytes or > QueueDictMaxSampleBytes
            || state.IsAttempted(dictKey))
        {
            return 0UL;
        }

        var ready = state.AddSingleSampleAndTakeIfReady(dictKey, bodyUtf8.ToArray());
        if (ready is null || !PayloadCodec.TryTrainDictionary(ready, out var dictId, out var dictBytes))
        {
            return 0UL;
        }

        if (!TryPersistQueueDictionaryRaw(state, dictKey, dictId, dictBytes))
        {
            state.ClearAttempt(dictKey);
            return 0UL;
        }

        return dictId;
    }

    private ulong EnsureQueueDictForBatch(ReadOnlySpan<byte> queueUtf8, ReadOnlySpan<SendEntry> entries)
    {
        if (!_compactStorage)
        {
            return 0UL;
        }

        var state = ResolveDictState();
        var dictKey = ResolveQueueDictKey(queueUtf8);
        if (TryGetPendingDictId(dictKey, out var pendingId))
        {
            return pendingId;
        }

        if (state.TryGetDictId(dictKey, out var existing))
        {
            return existing;
        }

        if (_transaction is not null || state.IsAttempted(dictKey))
        {
            return 0UL;
        }

        var incoming = new List<byte[]>(Math.Min(entries.Length, QueueDictMaxSamples));
        for (var i = 0; i < entries.Length && incoming.Count < QueueDictMaxSamples; i++)
        {
            var body = entries[i].BodyUtf8Span();
            if (body.Length is >= QueueDictMinSampleBytes and <= QueueDictMaxSampleBytes)
            {
                incoming.Add(body.ToArray());
            }
        }

        if (incoming.Count == 0)
        {
            return 0UL;
        }

        var ready = state.AddBatchSamplesAndTakeIfReady(dictKey, incoming);
        if (ready is null || !PayloadCodec.TryTrainDictionary(ready, out var dictId, out var dictBytes))
        {
            return 0UL;
        }

        if (!TryPersistQueueDictionaryRaw(state, dictKey, dictId, dictBytes))
        {
            state.ClearAttempt(dictKey);
            return 0UL;
        }

        return dictId;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryEncodeBody(ReadOnlySpan<byte> queueUtf8, ReadOnlySpan<byte> bodyUtf8, out byte[] encoded)
    {
        if (!_compactStorage)
        {
            encoded = [];
            return false;
        }

        var dictId = GetOrTrainQueueDictId(queueUtf8, bodyUtf8);
        return PayloadCodec.TryEncodeJson(bodyUtf8, dictId, out encoded);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryEncodeBodyWithDict(ReadOnlySpan<byte> bodyUtf8, ulong dictId, out byte[] encoded)
    {
        if (!_compactStorage)
        {
            encoded = [];
            return false;
        }

        return PayloadCodec.TryEncodeJson(bodyUtf8, dictId, out encoded);
    }

    private void ReloadQueueDictsRaw() => ResolveDictState().ReloadRaw(_db);

    private void PublishPendingDicts()
    {
        if (_handleState.PendingDicts is { Count: > 0 } pending)
        {
            _handleState.DictState?.PublishCommitted(pending);
            pending.Clear();
        }
    }

    private void DiscardPendingDicts()
    {
        if (_handleState.PendingDicts is { Count: > 0 } pending)
        {
            _handleState.DictState?.DiscardRolledBack(pending);
            pending.Clear();
        }
    }
}
