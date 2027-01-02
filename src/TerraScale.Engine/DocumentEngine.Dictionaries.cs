using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int DictTrainBatchThreshold = 64;
    private const int DictTrainSampleThreshold = 128;
    private const int MaxDictSamplesPerCollection = 256;
    private const int MaxDictSamplePayloadBytes = 64 * 1024;

    private readonly ConditionalWeakTable<DbLeaseSlot, DbDictState> _slotDicts = new();
    private readonly ConditionalWeakTable<sqlite3, DbDictState> _handleDicts = new();

    private sealed class DbDictState
    {
        private readonly Lock _lock = new();
        private bool _loaded;
        private readonly ConcurrentDictionary<string, ulong> _collectionDicts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<byte[]>> _samples = new(StringComparer.Ordinal);
        private readonly HashSet<string> _attempted = new(StringComparer.Ordinal);

        public void EnsureLoadedRaw(sqlite3 db)
        {
            if (Volatile.Read(ref _loaded)) { return; }

            lock (_lock)
            {
                if (_loaded) { return; }

                var loaded = new Dictionary<string, ulong>(StringComparer.Ordinal);
                PayloadCodec.LoadDictionariesRaw(db, loaded);
                foreach (var kvp in loaded) { _collectionDicts[kvp.Key] = kvp.Value; }
                Volatile.Write(ref _loaded, true);
            }
        }

        public bool TryGetDictId(string collection, out ulong dictId) =>
            _collectionDicts.TryGetValue(collection, out dictId) && dictId != 0;

        public bool IsAttempted(string collection)
        {
            lock (_lock) { return _attempted.Contains(collection); }
        }

        public List<byte[]>? AddSamplesAndTakeIfReady(string collection, List<byte[]> incoming, int threshold)
        {
            lock (_lock)
            {
                if (_collectionDicts.ContainsKey(collection) || _attempted.Contains(collection)) { return null; }

                if (!_samples.TryGetValue(collection, out var list))
                {
                    list = new List<byte[]>(Math.Min(Math.Max(incoming.Count, threshold), MaxDictSamplesPerCollection));
                    _samples[collection] = list;
                }

                for (var i = 0; i < incoming.Count && list.Count < MaxDictSamplesPerCollection; i++)
                {
                    list.Add(incoming[i]);
                }

                if (list.Count < threshold) { return null; }

                _samples.Remove(collection);
                _attempted.Add(collection);
                return list;
            }
        }

        public List<byte[]>? AddSingleSampleAndTakeIfReady(string collection, byte[] sample)
        {
            lock (_lock)
            {
                if (_collectionDicts.ContainsKey(collection) || _attempted.Contains(collection)) { return null; }

                if (!_samples.TryGetValue(collection, out var list))
                {
                    list = new List<byte[]>(DictTrainSampleThreshold);
                    _samples[collection] = list;
                }

                if (list.Count < MaxDictSamplesPerCollection) { list.Add(sample); }
                if (list.Count < DictTrainSampleThreshold) { return null; }

                _samples.Remove(collection);
                _attempted.Add(collection);
                return list;
            }
        }

        public bool PersistDictionaryRaw(sqlite3 db, string collection, ulong dictId, byte[] dictBytes)
        {
            lock (_lock)
            {
                if (raw.sqlite3_exec(db, PayloadCodec.CreateDictsTableSql) != raw.SQLITE_OK) { return false; }
                if (raw.sqlite3_prepare_v2(db, PayloadCodec.UpsertDictSql, out var stmt) != raw.SQLITE_OK) { return false; }

                try
                {
                    raw.sqlite3_bind_int64(stmt, 1, unchecked((long)dictId));
                    raw.sqlite3_bind_text(stmt, 2, collection);
                    raw.sqlite3_bind_blob(stmt, 3, dictBytes);
                    if (raw.sqlite3_step(stmt) != raw.SQLITE_DONE) { return false; }
                }
                finally { stmt.Dispose(); }

                return true;
            }
        }

        public void PublishDict(string collection, ulong dictId)
        {
            if (dictId == 0) { return; }
            lock (_lock)
            {
                _collectionDicts[collection] = dictId;
                _samples.Remove(collection);
                _attempted.Remove(collection);
            }
        }

        public void ClearAttempt(string collection)
        {
            lock (_lock)
            {
                if (!_collectionDicts.ContainsKey(collection))
                {
                    _attempted.Remove(collection);
                }
            }
        }
    }

    private DbDictState ResolveDictState(sqlite3 db, string? databaseKey)
    {
        if (databaseKey is not null && _hot.Peek(databaseKey) is { } slot)
        {
            var slotState = _slotDicts.GetOrCreateValue(slot);
            _handleDicts.AddOrUpdate(db, slotState);
            return slotState;
        }

        if (_handleDicts.TryGetValue(db, out var cached)) { return cached; }

        var path = ReadMainDatabasePathRaw(db);
        if (!string.IsNullOrEmpty(path))
        {
            foreach (var entry in _hot.Snapshot())
            {
                if (_hot.Peek(entry.DatabaseKey) is { } hotSlot
                    && string.Equals(Path.GetFullPath(hotSlot.Path), path, StringComparison.Ordinal))
                {
                    var slotState = _slotDicts.GetOrCreateValue(hotSlot);
                    _handleDicts.AddOrUpdate(db, slotState);
                    return slotState;
                }
            }
        }

        return _handleDicts.GetOrCreateValue(db);
    }

    private static string? ReadMainDatabasePathRaw(sqlite3 db)
    {
        if (raw.sqlite3_prepare_v2(db, "PRAGMA database_list;", out var stmt) != raw.SQLITE_OK) { return null; }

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
        finally { stmt.Dispose(); }

        return null;
    }

    internal void EnsureDictionariesLoadedRaw(sqlite3 db, string? databaseKey = null) =>
        ResolveDictState(db, databaseKey).EnsureLoadedRaw(db);

    private ulong GetCollectionDictIdRaw(sqlite3 db, string? databaseKey, CompiledCollection compiled)
    {
        if (!CompactStorageEnabled) { return 0UL; }
        var state = ResolveDictState(db, databaseKey);
        state.EnsureLoadedRaw(db);
        return state.TryGetDictId(compiled.Schema.Name, out var dictId) ? dictId : 0UL;
    }

    private WriteDocumentOutcome ExecuteInsertPreparedRaw(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, PreparedDocument prepared,
        DateTimeOffset utcNow, ReadOnlySpan<byte> nowUtf8, out byte[]? snapshotUtf8, out int dataBytes,
        CancellationToken cancellationToken, StoredDocument? forkSource = null, string? databaseKey = null)
    {
        List<(string Collection, ulong DictId)>? stagedDicts = null;
        return ExecuteInsertPreparedRaw(db, state, compiled, prepared, utcNow, nowUtf8, out snapshotUtf8, out dataBytes, cancellationToken, ref stagedDicts, forkSource, databaseKey);
    }

    private ulong EnsureBatchDictionaryRaw(
        sqlite3 db, string? databaseKey, CompiledCollection compiled, PreparedDocument[] batch, int count, ref List<(string Collection, ulong DictId)>? stagedDicts, bool canStage)
    {
        if (!CompactStorageEnabled || !HasCompressibleColumn(compiled)) { return 0UL; }

        var state = ResolveDictState(db, databaseKey);
        state.EnsureLoadedRaw(db);
        var collection = compiled.Schema.Name;
        if (state.TryGetDictId(collection, out var existing)) { return existing; }
        if (TryGetStagedDictId(stagedDicts, collection, out var staged)) { return staged; }
        if (!canStage || state.IsAttempted(collection)) { return 0UL; }

        var incoming = new List<byte[]>(Math.Min(count, MaxDictSamplesPerCollection));
        for (var i = 0; i < count && incoming.Count < MaxDictSamplesPerCollection; i++)
        {
            if (TryExtractDictSample(compiled, in batch[i], out var sample)) { incoming.Add(sample); }
        }

        if (incoming.Count == 0) { return 0UL; }

        var threshold = count >= DictTrainBatchThreshold ? DictTrainBatchThreshold : DictTrainSampleThreshold;
        var ready = state.AddSamplesAndTakeIfReady(collection, incoming, threshold);
        if (ready is null || !PayloadCodec.TryTrainDictionary(ready, out var dictId, out var dictBytes)) { return 0UL; }
        if (!state.PersistDictionaryRaw(db, collection, dictId, dictBytes)) { state.ClearAttempt(collection); return 0UL; }

        (stagedDicts ??= []).Add((collection, dictId));
        return dictId;
    }

    private ulong GetOrTrainSingleDictionaryRaw(
        sqlite3 db, string? databaseKey, CompiledCollection compiled, in PreparedDocument prepared, ref List<(string Collection, ulong DictId)>? stagedDicts, bool canStage)
    {
        if (!CompactStorageEnabled || !HasCompressibleColumn(compiled)) { return 0UL; }

        var state = ResolveDictState(db, databaseKey);
        state.EnsureLoadedRaw(db);
        var collection = compiled.Schema.Name;
        if (state.TryGetDictId(collection, out var existing)) { return existing; }
        if (TryGetStagedDictId(stagedDicts, collection, out var staged)) { return staged; }
        if (!canStage || state.IsAttempted(collection) || !TryExtractDictSample(compiled, in prepared, out var sample)) { return 0UL; }

        var ready = state.AddSingleSampleAndTakeIfReady(collection, sample);
        if (ready is null || !PayloadCodec.TryTrainDictionary(ready, out var dictId, out var dictBytes)) { return 0UL; }
        if (!state.PersistDictionaryRaw(db, collection, dictId, dictBytes)) { state.ClearAttempt(collection); return 0UL; }

        (stagedDicts ??= []).Add((collection, dictId));
        return dictId;
    }

    private static bool TryGetStagedDictId(List<(string Collection, ulong DictId)>? staged, string collection, out ulong dictId)
    {
        if (staged is not null)
        {
            for (var i = 0; i < staged.Count; i++)
            {
                if (string.Equals(staged[i].Collection, collection, StringComparison.Ordinal))
                {
                    dictId = staged[i].DictId;
                    return dictId != 0;
                }
            }
        }

        dictId = 0UL;
        return false;
    }

    private void PublishTrainedDictionaries(sqlite3 db, string? databaseKey, List<(string Collection, ulong DictId)>? staged)
    {
        if (staged is not { Count: > 0 }) { return; }
        var state = ResolveDictState(db, databaseKey);
        for (var i = 0; i < staged.Count; i++) { state.PublishDict(staged[i].Collection, staged[i].DictId); }
    }

    private void DiscardStagedDictionaries(sqlite3 db, string? databaseKey, List<(string Collection, ulong DictId)>? staged)
    {
        if (staged is not { Count: > 0 }) { return; }
        var state = ResolveDictState(db, databaseKey);
        for (var i = 0; i < staged.Count; i++) { state.ClearAttempt(staged[i].Collection); }
    }

    private static bool HasCompressibleColumn(CompiledCollection compiled)
    {
        var schema = compiled.Schema;
        if (schema.Mode == CollectionMode.Schemaless) { return !compiled.HasLegacyExpressionIndexOnColumn("_data"); }
        if (schema.Mode == CollectionMode.Hybrid && !compiled.HasLegacyExpressionIndexOnColumn("_extra")) { return true; }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var f = schema.Fields[i];
            if (f.Type == FieldType.Json && !compiled.HasLegacyExpressionIndexOnColumn(Identifiers.FieldColumn(f.Name))) { return true; }
        }

        return false;
    }

    private static bool TryExtractDictSample(CompiledCollection compiled, in PreparedDocument prepared, out byte[] sample)
    {
        sample = [];
        var schema = compiled.Schema;
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return !compiled.HasLegacyExpressionIndexOnColumn("_data") && TrySampleJsonString(prepared.FullDataJson, out sample);
        }

        if (schema.Mode == CollectionMode.Hybrid
            && !compiled.HasLegacyExpressionIndexOnColumn("_extra")
            && !ReferenceEquals(prepared.ExtraJson, "{}")
            && prepared.ExtraJson != "{}"
            && TrySampleJsonString(prepared.ExtraJson, out sample))
        {
            return true;
        }

        var fields = schema.Fields;
        var typed = prepared.TypedValues;
        var cols = typed is null ? prepared.ColumnValues : null;
        for (var i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            if (f.Type != FieldType.Json || compiled.HasLegacyExpressionIndexOnColumn(Identifiers.FieldColumn(f.Name))) { continue; }

            string? json = typed is not null
                ? (typed[i].Kind == TypedSqlValue.KindText ? typed[i].TextValue : null)
                : (cols is not null ? cols[i] : prepared.Columns.GetValueOrDefault(f.Name)) as string;
            if (json is not null && !StartsNumericArray(json) && TrySampleJsonString(json, out sample)) { return true; }
        }

        return false;
    }

    private static bool StartsNumericArray(string json)
    {
        var i = 0;
        while (i < json.Length && json[i] is ' ' or '\t' or '\r' or '\n') { i++; }
        if (i >= json.Length || json[i] != '[') { return false; }
        i++;
        while (i < json.Length && json[i] is ' ' or '\t' or '\r' or '\n') { i++; }
        return i < json.Length && (json[i] == '-' || (uint)(json[i] - '0') <= 9u);
    }

    private static bool TrySampleJsonString(string json, out byte[] sample)
    {
        sample = [];
        if (string.IsNullOrEmpty(json)
            || Encoding.UTF8.GetMaxByteCount(json.Length) < PayloadCodec.MinDictCompressBytes
            || json.Length > MaxDictSamplePayloadBytes)
        {
            return false;
        }

        var bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length < PayloadCodec.MinDictCompressBytes || bytes.Length > MaxDictSamplePayloadBytes) { return false; }
        sample = bytes;
        return true;
    }

    private static void BindPatchedColumnValue(sqlite3_stmt stmt, int index, CompiledCollection compiled, PatchedColumn col, bool compactStorage, ulong dictId)
    {
        if (compactStorage
            && col.SqlValue is string json
            && compiled.FieldMap.TryGetValue(col.Name, out var field)
            && field.Type == FieldType.Json
            && !compiled.HasLegacyExpressionIndexOnColumn(Identifiers.FieldColumn(field.Name)))
        {
            CompactWriteHelpers.BindCompactJsonString(stmt, index, json, allowCompact: true, dictId);
            return;
        }

        SqliteRaw.BindValue(stmt, index, col.SqlValue);
    }

    private static void BindPreparedColumnsCompactNative(
        nint pStmt, CompiledCollection compiled, PreparedDocument prepared, ReadOnlySpan<byte> rawUtf8, int startIndex, bool skipExtraBind, ulong dictId)
    {
        var schema = compiled.Schema;
        if (schema.Mode == CollectionMode.Schemaless)
        {
            CompactWriteHelpers.BindCompactJsonStringNative(pStmt, startIndex, prepared.FullDataJson, !compiled.HasLegacyExpressionIndexOnColumn("_data"), dictId);
            return;
        }

        var fieldCount = schema.Fields.Count;
        if (prepared.TypedValues is { } typedValues)
        {
            for (var i = 0; i < fieldCount; i++)
            {
                var field = schema.Fields[i];
                ref readonly var tv = ref typedValues[i];
                if (field.Type == FieldType.Json && tv.Kind == TypedSqlValue.KindText)
                {
                    CompactWriteHelpers.BindCompactJsonStringNative(pStmt, startIndex + i, tv.TextValue!, !compiled.HasLegacyExpressionIndexOnColumn(Identifiers.FieldColumn(field.Name)), dictId);
                }
                else { BindTypedValueNative(pStmt, startIndex + i, in tv, rawUtf8); }
            }
        }
        else
        {
            var colValues = prepared.ColumnValues;
            for (var i = 0; i < fieldCount; i++)
            {
                var field = schema.Fields[i];
                var val = colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(field.Name);
                if (field.Type == FieldType.Json && val is string json)
                {
                    CompactWriteHelpers.BindCompactJsonStringNative(pStmt, startIndex + i, json, !compiled.HasLegacyExpressionIndexOnColumn(Identifiers.FieldColumn(field.Name)), dictId);
                }
                else { NativeSqlite.BindValue(pStmt, startIndex + i, val); }
            }
        }

        if (!skipExtraBind && schema.Mode == CollectionMode.Hybrid)
        {
            if (ReferenceEquals(prepared.ExtraJson, "{}") || prepared.ExtraJson == "{}") { NativeSqlite.BindUtf8Static(pStmt, startIndex + fieldCount, "{}"u8); }
            else { CompactWriteHelpers.BindCompactJsonStringNative(pStmt, startIndex + fieldCount, prepared.ExtraJson, !compiled.HasLegacyExpressionIndexOnColumn("_extra"), dictId); }
        }
    }

    private static void BindPreparedColumnsCompact(sqlite3_stmt stmt, CompiledCollection compiled, PreparedDocument prepared, int startIndex, ulong dictId)
    {
        var schema = compiled.Schema;
        if (schema.Mode == CollectionMode.Schemaless)
        {
            CompactWriteHelpers.BindCompactJsonString(stmt, startIndex, prepared.FullDataJson, !compiled.HasLegacyExpressionIndexOnColumn("_data"), dictId);
            return;
        }

        var fieldCount = schema.Fields.Count;
        if (prepared.TypedValues is { } typedValues)
        {
            var rawUtf8 = prepared.GetSourceUtf8Span();
            for (var i = 0; i < fieldCount; i++)
            {
                var field = schema.Fields[i];
                ref readonly var tv = ref typedValues[i];
                if (field.Type == FieldType.Json && tv.Kind == TypedSqlValue.KindText)
                {
                    CompactWriteHelpers.BindCompactJsonString(stmt, startIndex + i, tv.TextValue!, !compiled.HasLegacyExpressionIndexOnColumn(Identifiers.FieldColumn(field.Name)), dictId);
                }
                else { BindTypedValue(stmt, startIndex + i, in tv, rawUtf8); }
            }
        }
        else
        {
            var colValues = prepared.ColumnValues;
            for (var i = 0; i < fieldCount; i++)
            {
                var field = schema.Fields[i];
                var val = colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(field.Name);
                if (field.Type == FieldType.Json && val is string json)
                {
                    CompactWriteHelpers.BindCompactJsonString(stmt, startIndex + i, json, !compiled.HasLegacyExpressionIndexOnColumn(Identifiers.FieldColumn(field.Name)), dictId);
                }
                else { SqliteRaw.BindValue(stmt, startIndex + i, val); }
            }
        }

        if (schema.Mode == CollectionMode.Hybrid)
        {
            if (ReferenceEquals(prepared.ExtraJson, "{}") || prepared.ExtraJson == "{}") { raw.sqlite3_bind_text(stmt, startIndex + fieldCount, "{}"); }
            else { CompactWriteHelpers.BindCompactJsonString(stmt, startIndex + fieldCount, prepared.ExtraJson, !compiled.HasLegacyExpressionIndexOnColumn("_extra"), dictId); }
        }
    }

    private static TransactionOutcome? MapBulkFtsFailure(BulkFtsFailure failure, TransactionTrace? trace)
    {
        if (failure.Index == -2)
        {
            return trace?.Expired() is { } late ? late : new StorageFailure("Transaction timed out.");
        }

        var mapped = MapBulkCreateFailure(failure.Error);
        return failure.Index < 0 ? mapped : FailedInRun(trace, failure.Index, mapped);
    }
}
