using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static partial class DocumentCodec
{
    private const int MaxRetainedSlabRowsCapacity = 1024;

    [ThreadStatic]
    private static List<PendingSlabRow>? _slabRows;

    private readonly record struct PendingSlabRow(string Id, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int SliceStart, int SliceLength, IReadOnlyDictionary<string, JsonElement>? Materialized);

    private static List<PendingSlabRow> AcquireSlabRows(int capacityHint)
    {
        var list = _slabRows;
        if (list is null) { return new List<PendingSlabRow>(Math.Min(capacityHint, 128)); }
        _slabRows = null;
        return list;
    }

    private static void ReleaseSlabRows(List<PendingSlabRow> list) { list.Clear(); if (list.Capacity <= MaxRetainedSlabRowsCapacity) { _slabRows = list; } }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int StepStmt(sqlite3_stmt stmt, nint pStmt, bool useFastStep = false) => pStmt != 0 ? (useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static ReadOnlySpan<byte> ColBlob(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, col) : raw.sqlite3_column_blob(stmt, col);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int ColType(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnType(pStmt, col) : raw.sqlite3_column_type(stmt, col);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static long ColInt64(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, col) : raw.sqlite3_column_int64(stmt, col);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static double ColDouble(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnDouble(pStmt, col) : raw.sqlite3_column_double(stmt, col);

    private static void ReadRowHeader(sqlite3_stmt stmt, nint pStmt, out string id, out DateTimeOffset createdAt, out DateTimeOffset updatedAt)
    {
        id = Encoding.UTF8.GetString(ColBlob(stmt, pStmt, 0));
        var createdSpan = ColBlob(stmt, pStmt, 1);
        createdAt = QueryCompiler.ParseTimestampUtf8(createdSpan);
        var updatedSpan = ColBlob(stmt, pStmt, 2);
        updatedAt = updatedSpan.SequenceEqual(createdSpan) ? createdAt : QueryCompiler.ParseTimestampUtf8(updatedSpan);
    }

    public static StoredDocument ReadRowRaw(CollectionDefinition schema, sqlite3_stmt stmt) => ReadRowRaw(schema, null, null, stmt, 0);
    public static StoredDocument ReadRowRaw(CompiledCollection compiled, sqlite3_stmt stmt) => ReadRowRaw(compiled.Schema, compiled.FieldReadSpecs, compiled.EncodedFieldNames, stmt, 0);
    public static StoredDocument ReadRowRaw(CompiledCollection compiled, sqlite3_stmt stmt, nint pStmt) => ReadRowRaw(compiled.Schema, compiled.FieldReadSpecs, compiled.EncodedFieldNames, stmt, pStmt);

    private static StoredDocument ReadRowRaw(CollectionDefinition schema, CompiledFieldReadSpec[]? fieldReadSpecs, JsonEncodedText[]? encodedNames, sqlite3_stmt stmt, nint pStmt)
    {
        var added = false;
        try { if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); } return ReadRowRawCore(schema, fieldReadSpecs, encodedNames, stmt, pStmt); }
        finally { if (added) { stmt.DangerousRelease(); } }
    }

    private static StoredDocument ReadRowRawCore(CollectionDefinition schema, CompiledFieldReadSpec[]? fieldReadSpecs, JsonEncodedText[]? encodedNames, sqlite3_stmt stmt, nint pStmt)
    {
        ReadRowHeader(stmt, pStmt, out var id, out var createdAt, out var updatedAt);
        if (schema.Mode == CollectionMode.Schemaless)
        {
            var dataSpan = ColBlob(stmt, pStmt, 3);
            return new StoredDocument(id, createdAt, updatedAt, IsEmptyJsonObject(dataSpan) ? RawJsonDocumentData.Empty : new RawJsonDocumentData(dataSpan.ToArray()));
        }
        if (schema.Mode == CollectionMode.Hybrid)
        {
            var extraSpan = ColBlob(stmt, pStmt, 3 + schema.Fields.Count);
            if (!IsEmptyJsonObject(extraSpan))
            {
                var merged = ReadTypedFieldsMaterialized(schema.Fields, stmt, pStmt, colOffset: 3);
                MergeJsonObjectUtf8(extraSpan, merged, overwrite: false);
                return new StoredDocument(id, createdAt, updatedAt, merged);
            }
        }
        if (schema.Fields.Count == 0) { return new StoredDocument(id, createdAt, updatedAt, RawJsonDocumentData.Empty); }
        if (fieldReadSpecs is not null && pStmt != 0)
        {
            var fastBuffer = EngineJson.AcquireBuffer();
            try { WriteTypedFieldsDirectNative(fieldReadSpecs, pStmt, colOffset: 3, fastBuffer); return new StoredDocument(id, createdAt, updatedAt, new RawJsonDocumentData(fastBuffer.WrittenSpan.ToArray())); }
            finally { EngineJson.ReleaseBuffer(fastBuffer); }
        }
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try { return new StoredDocument(id, createdAt, updatedAt, WriteTypedFieldsToRawJson(schema.Fields, encodedNames, stmt, pStmt, colOffset: 3, buffer, writer)); }
        finally { EngineJson.ReleaseFastWriter(writer); EngineJson.ReleaseBuffer(buffer); }
    }

    public static StoredDocument ReadProjectedRowRaw(ProjectedSelectPlan plan, sqlite3_stmt stmt)
    {
        var added = false;
        nint pStmt = 0;
        try { if (NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); } return ReadProjectedRowRawCore(plan, stmt, pStmt); }
        finally { if (added) { stmt.DangerousRelease(); } }
    }

    private static StoredDocument ReadProjectedRowRawCore(ProjectedSelectPlan plan, sqlite3_stmt stmt, nint pStmt)
    {
        ReadRowHeader(stmt, pStmt, out var id, out var createdAt, out var updatedAt);
        if (plan.Mode == CollectionMode.Schemaless)
        {
            var dataSpan = ColBlob(stmt, pStmt, 3);
            if (IsEmptyJsonObject(dataSpan) || plan.ExtraWhitelist is null || plan.ExtraWhitelist.Count == 0) { return new StoredDocument(id, createdAt, updatedAt, RawJsonDocumentData.Empty); }
            var schemalessData = new Dictionary<string, JsonElement>(plan.ExtraWhitelist.Count, StringComparer.Ordinal);
            MergeSelectedJsonObjectUtf8(dataSpan, schemalessData, plan.ExtraWhitelist, overwrite: true);
            return new StoredDocument(id, createdAt, updatedAt, schemalessData);
        }
        var hasExtra = plan.IncludeExtra && plan.ExtraWhitelist is { Count: > 0 };
        var extraSpan = hasExtra ? ColBlob(stmt, pStmt, 3 + plan.TypedFields.Count) : default;
        if (hasExtra && !IsEmptyJsonObject(extraSpan))
        {
            var data = plan.TypedFields.Count == 0 ? new Dictionary<string, JsonElement>(plan.ExtraWhitelist!.Count, StringComparer.Ordinal) : ReadTypedFieldsMaterialized(plan.TypedFields, stmt, pStmt, colOffset: 3);
            MergeSelectedJsonObjectUtf8(extraSpan, data, plan.ExtraWhitelist!, overwrite: false);
            return new StoredDocument(id, createdAt, updatedAt, data);
        }
        if (plan.TypedFields.Count == 0) { return new StoredDocument(id, createdAt, updatedAt, RawJsonDocumentData.Empty); }
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try { return new StoredDocument(id, createdAt, updatedAt, WriteTypedFieldsToRawJson(plan.TypedFields, null, stmt, pStmt, colOffset: 3, buffer, writer)); }
        finally { EngineJson.ReleaseFastWriter(writer); EngineJson.ReleaseBuffer(buffer); }
    }

    public static int ReadRowsBatchRaw(
        CollectionDefinition schema, CompiledCollection? compiled, ProjectedSelectPlan? plan,
        sqlite3_stmt stmt, int capacityHint, int captureKeysAtCount, int keyOrdinal, int keyCount,
        int? totalOrdinal, out List<StoredDocument> docs, out object?[]? lastKeys, out long total) =>
        ReadRowsBatchRaw(schema, compiled, plan, stmt, 0, capacityHint, captureKeysAtCount, keyOrdinal, keyCount, totalOrdinal, out docs, out lastKeys, out total, null);

    public static int ReadRowsBatchRaw(
        CollectionDefinition schema, CompiledCollection? compiled, ProjectedSelectPlan? plan,
        sqlite3_stmt stmt, int capacityHint, int captureKeysAtCount, int keyOrdinal, int keyCount,
        int[]? keyColumnOrdinals, int? totalOrdinal, out List<StoredDocument> docs, out object?[]? lastKeys, out long total) =>
        ReadRowsBatchRaw(schema, compiled, plan, stmt, 0, capacityHint, captureKeysAtCount, keyOrdinal, keyCount, totalOrdinal, out docs, out lastKeys, out total, keyColumnOrdinals);

    public static int ReadRowsBatchRaw(
        CollectionDefinition schema, CompiledCollection? compiled, ProjectedSelectPlan? plan,
        sqlite3_stmt stmt, nint pStmt, int capacityHint, int captureKeysAtCount, int keyOrdinal, int keyCount,
        int? totalOrdinal, out List<StoredDocument> docs, out object?[]? lastKeys, out long total, int[]? keyColumnOrdinals = null, bool useFastStep = false)
    {
        var added = false;
        try
        {
            if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
            return ReadRowsBatchRawCore(schema, compiled, plan, stmt, pStmt, capacityHint, captureKeysAtCount, keyOrdinal, keyCount, keyColumnOrdinals, totalOrdinal, out docs, out lastKeys, out total, useFastStep);
        }
        finally { if (added) { stmt.DangerousRelease(); } }
    }

    private static int ReadRowsBatchRawCore(
        CollectionDefinition schema, CompiledCollection? compiled, ProjectedSelectPlan? plan,
        sqlite3_stmt stmt, nint pStmt, int capacityHint, int captureKeysAtCount, int keyOrdinal, int keyCount,
        int[]? keyColumnOrdinals, int? totalOrdinal, out List<StoredDocument> docs, out object?[]? lastKeys, out long total, bool useFastStep)
    {
        lastKeys = null; total = -1;
        var mode = plan?.Mode ?? schema.Mode;
        if (mode == CollectionMode.Schemaless)
        {
            docs = new List<StoredDocument>(Math.Min(capacityHint, 128));
            int rc;
            while ((rc = StepStmt(stmt, pStmt, useFastStep)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && docs.Count == 0) { total = ColInt64(stmt, pStmt, to); }
                if (keyCount > 0 && docs.Count + 1 == captureKeysAtCount) { lastKeys = ReadKeyArrayRaw(stmt, pStmt, keyOrdinal, keyCount, keyColumnOrdinals); }
                docs.Add(plan is not null ? ReadProjectedRowRawCore(plan, stmt, pStmt) : ReadRowRawCore(schema, null, null, stmt, pStmt));
            }
            return rc;
        }
        var fields = plan is not null ? plan.TypedFields : schema.Fields;
        var encodedNames = plan is null ? compiled?.EncodedFieldNames : null;
        var includeExtra = plan is not null ? plan.IncludeExtra : mode == CollectionMode.Hybrid;
        var extraWhitelist = plan?.ExtraWhitelist;
        var extraOrdinal = 3 + fields.Count;
        var fieldCount = fields.Count;
        if (fieldCount == 0 && !includeExtra)
        {
            docs = new List<StoredDocument>(Math.Min(capacityHint, 128));
            int rc;
            while ((rc = StepStmt(stmt, pStmt, useFastStep)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && docs.Count == 0) { total = ColInt64(stmt, pStmt, to); }
                if (keyCount > 0 && docs.Count + 1 == captureKeysAtCount) { lastKeys = ReadKeyArrayRaw(stmt, pStmt, keyOrdinal, keyCount, keyColumnOrdinals); }
                ReadRowHeader(stmt, pStmt, out var id, out var createdAt, out var updatedAt);
                docs.Add(new StoredDocument(id, createdAt, updatedAt, RawJsonDocumentData.Empty));
            }
            return rc;
        }
        if (plan is null && compiled is not null && fieldCount > 0 && pStmt != 0)
        {
            return ReadRowsBatchSharedSlabNative(compiled, includeExtra, extraOrdinal, pStmt, capacityHint, captureKeysAtCount, keyOrdinal, keyCount, keyColumnOrdinals, totalOrdinal, out docs, out lastKeys, out total, useFastStep);
        }
        docs = new List<StoredDocument>(Math.Min(capacityHint, 128));
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            int rc;
            while ((rc = StepStmt(stmt, pStmt, useFastStep)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && docs.Count == 0) { total = ColInt64(stmt, pStmt, to); }
                if (keyCount > 0 && docs.Count + 1 == captureKeysAtCount) { lastKeys = ReadKeyArrayRaw(stmt, pStmt, keyOrdinal, keyCount, keyColumnOrdinals); }
                ReadRowHeader(stmt, pStmt, out var id, out var createdAt, out var updatedAt);
                ReadOnlySpan<byte> extraSpan = includeExtra ? ColBlob(stmt, pStmt, extraOrdinal) : default;
                IReadOnlyDictionary<string, JsonElement> data;
                if (includeExtra && !IsEmptyJsonObject(extraSpan))
                {
                    var dict = fieldCount == 0 ? new Dictionary<string, JsonElement>(extraWhitelist?.Count ?? 2, StringComparer.Ordinal) : ReadTypedFieldsMaterialized(fields, stmt, pStmt, colOffset: 3);
                    if (extraWhitelist is not null) { MergeSelectedJsonObjectUtf8(extraSpan, dict, extraWhitelist, overwrite: false); }
                    else { MergeJsonObjectUtf8(extraSpan, dict, overwrite: false); }
                    data = dict;
                }
                else if (fieldCount == 0) { data = RawJsonDocumentData.Empty; }
                else { data = WriteTypedFieldsToRawJson(fields, encodedNames, stmt, pStmt, colOffset: 3, buffer, writer); }
                docs.Add(new StoredDocument(id, createdAt, updatedAt, data));
            }
            return rc;
        }
        finally { EngineJson.ReleaseFastWriter(writer); EngineJson.ReleaseBuffer(buffer); }
    }

    private static int ReadRowsBatchSharedSlabNative(
        CompiledCollection compiled, bool includeExtra, int extraOrdinal, nint pStmt,
        int capacityHint, int captureKeysAtCount, int keyOrdinal, int keyCount,
        int[]? keyColumnOrdinals, int? totalOrdinal, out List<StoredDocument> docs, out object?[]? lastKeys, out long total, bool useFastStep)
    {
        docs = []; lastKeys = null; total = -1;
        var specs = compiled.FieldReadSpecs;
        var fields = compiled.Schema.Fields;
        var buffer = EngineJson.AcquireBuffer();
        var pending = AcquireSlabRows(capacityHint);
        try
        {
            int rc;
            var rowCount = 0;
            while ((rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && rowCount == 0) { total = NativeSqlite.ColumnInt64(pStmt, to); }
                rowCount++;
                if (keyCount > 0 && rowCount == captureKeysAtCount) { lastKeys = ReadKeyArrayRaw(null!, pStmt, keyOrdinal, keyCount, keyColumnOrdinals); }
                ReadRowHeader(null!, pStmt, out var id, out var createdAt, out var updatedAt);
                if (includeExtra)
                {
                    var extraSpan = NativeSqlite.ColumnBlobSpan(pStmt, extraOrdinal);
                    if (!IsEmptyJsonObject(extraSpan))
                    {
                        var dict = ReadTypedFieldsMaterialized(fields, null!, pStmt, colOffset: 3);
                        MergeJsonObjectUtf8(extraSpan, dict, overwrite: false);
                        pending.Add(new PendingSlabRow(id, createdAt, updatedAt, 0, -1, dict));
                        continue;
                    }
                }
                var sliceStart = buffer.WrittenCount;
                WriteTypedFieldsDirectNative(specs, pStmt, colOffset: 3, buffer);
                pending.Add(new PendingSlabRow(id, createdAt, updatedAt, sliceStart, buffer.WrittenCount - sliceStart, null));
            }
            if (rc != raw.SQLITE_DONE) { return rc; }
            var count = pending.Count;
            if (count > 0)
            {
                var slab = buffer.WrittenCount > 0 ? buffer.WrittenSpan.ToArray() : null;
                docs = new List<StoredDocument>(count);
                for (var i = 0; i < count; i++)
                {
                    var row = pending[i];
                    docs.Add(new StoredDocument(row.Id, row.CreatedAt, row.UpdatedAt, row.SliceLength < 0 ? row.Materialized! : new RawJsonDocumentData(slab!, row.SliceStart, row.SliceLength)));
                }
            }
            return rc;
        }
        finally { ReleaseSlabRows(pending); EngineJson.ReleaseBuffer(buffer); }
    }

    public static bool TryWriteRowDirectUtf8(CompiledCollection compiled, sqlite3_stmt stmt, nint pStmt, IBufferWriter<byte> destination, bool idKnownSafe = false)
    {
        if (pStmt == 0 || compiled.Schema.Mode == CollectionMode.Schemaless || compiled.FieldReadSpecs.Length == 0) { return false; }
        var idSpan = NativeSqlite.ColumnBlobSpan(pStmt, 0);
        return (idKnownSafe || !idSpan.ContainsAnyExcept(StoredDocumentJsonConverter.SafeJsonStringBytes)) && TryWriteRowDirectUtf8WithKnownId(compiled, pStmt, idSpan, destination);
    }

    internal static bool TryWriteRowDirectUtf8WithKnownId(CompiledCollection compiled, nint pStmt, ReadOnlySpan<byte> knownIdUtf8, IBufferWriter<byte> destination)
    {
        var schema = compiled.Schema; var specs = compiled.FieldReadSpecs;
        if (pStmt == 0 || schema.Mode == CollectionMode.Schemaless) { return false; }
        if (schema.Mode == CollectionMode.Hybrid && !IsEmptyJsonObject(NativeSqlite.ColumnBlobSpan(pStmt, 3 + specs.Length))) { return false; }
        var dst = destination.GetSpan(Math.Max(128 + knownIdUtf8.Length, 1024)); var pos = 0;
        WriteSafeRowHeaderDirectUtf8(knownIdUtf8, NativeSqlite.ColumnBlobSpan(pStmt, 1), NativeSqlite.ColumnBlobSpan(pStmt, 2), true, destination, ref dst, ref pos);
        WriteTypedFieldsDirectBodyNative(specs, pStmt, 3, destination, ref dst, ref pos);
        EnsureSpan(destination, ref dst, ref pos, 2); dst[pos++] = (byte)'}'; dst[pos++] = (byte)'}';
        destination.Advance(pos);
        return true;
    }

    public static int WriteRowsBatchDirectUtf8(
        CompiledCollection compiled, sqlite3_stmt stmt, nint pStmt, int limit, int offset,
        int captureKeysAtCount, int keyOrdinal, IReadOnlyList<SortKey>? cursorKeys, int[]? keyColumnOrdinals,
        byte[]? cursorPrefixUtf8, IBufferWriter<byte> destination, out int itemCount, bool useFastStep = false) =>
        pStmt != 0
            ? WriteRowsBatchDirectUtf8Native(compiled, pStmt, limit, offset, captureKeysAtCount, keyOrdinal, cursorKeys, keyColumnOrdinals, cursorPrefixUtf8, destination, out itemCount, useFastStep)
            : WriteRowsBatchDirectUtf8Managed(compiled, stmt, limit, offset, captureKeysAtCount, keyOrdinal, cursorKeys?.Count ?? 0, keyColumnOrdinals, cursorPrefixUtf8, destination, out itemCount);

    private static int WriteRowsBatchDirectUtf8Native(
        CompiledCollection compiled, nint pStmt, int limit, int offset,
        int captureKeysAtCount, int keyOrdinal, IReadOnlyList<SortKey>? cursorKeys, int[]? keyColumnOrdinals,
        byte[]? cursorPrefixUtf8, IBufferWriter<byte> destination, out int itemCount, bool useFastStep = false)
    {
        itemCount = 0;
        var specs = compiled.FieldReadSpecs;
        var fields = compiled.Schema.Fields;
        var includeExtra = compiled.Schema.Mode == CollectionMode.Hybrid;
        var extraOrdinal = 3 + specs.Length;
        var dst = destination.GetSpan(limit > 0 ? (int)Math.Min(Math.Max((long)limit * 512, 1024), 32768) : 1024);
        var pos = 0;
        CopyBytes(dst, ref pos, "{\"items\":["u8);
        Span<byte> cursorStack = stackalloc byte[512];
        var cursorStackLen = 0;
        ArrayBufferWriter<byte>? cursorOverflow = null;
        try
        {
            int rc;
            while ((rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) == raw.SQLITE_ROW)
            {
                if (cursorKeys is not null && itemCount + 1 == captureKeysAtCount)
                {
                    var cb = EngineJson.AcquireBuffer();
                    try
                    {
                        QueryResponseJsonConverter.EncodeCursorDirectFromStmt(cursorKeys, pStmt, keyOrdinal, cb, keyColumnOrdinals, cursorPrefixUtf8);
                        var cw = cb.WrittenSpan;
                        if (cw.Length <= cursorStack.Length) { cw.CopyTo(cursorStack); cursorStackLen = cw.Length; }
                        else { cursorOverflow = cb; cb = null; }
                    }
                    finally { if (cb is not null) { EngineJson.ReleaseBuffer(cb); } }
                }
                if (itemCount > 0) { EnsureSpan(destination, ref dst, ref pos, 1); dst[pos++] = (byte)','; }
                if (includeExtra)
                {
                    var extraSpan = NativeSqlite.ColumnBlobSpan(pStmt, extraOrdinal);
                    if (!IsEmptyJsonObject(extraSpan))
                    {
                        WriteRowHeaderDirectUtf8(NativeSqlite.ColumnBlobSpan(pStmt, 0), NativeSqlite.ColumnBlobSpan(pStmt, 1), NativeSqlite.ColumnBlobSpan(pStmt, 2), false, destination, ref dst, ref pos);
                        if (pos > 0) { destination.Advance(pos); pos = 0; }
                        WriteHybridRowDataFallback(fields, extraSpan, null!, pStmt, destination);
                        dst = destination.GetSpan(4096); dst[pos++] = (byte)'}'; itemCount++; continue;
                    }
                }
                WriteRowHeaderDirectUtf8(NativeSqlite.ColumnBlobSpan(pStmt, 0), NativeSqlite.ColumnBlobSpan(pStmt, 1), NativeSqlite.ColumnBlobSpan(pStmt, 2), true, destination, ref dst, ref pos);
                WriteTypedFieldsDirectBodyNative(specs, pStmt, 3, destination, ref dst, ref pos);
                EnsureSpan(destination, ref dst, ref pos, 2);
                dst[pos++] = (byte)'}'; dst[pos++] = (byte)'}';
                itemCount++;
            }
            if (rc != raw.SQLITE_DONE) { return rc; }
            WriteBatchFooterStart(destination, ref dst, ref pos, limit, offset);
            if (cursorStackLen > 0) { EnsureSpan(destination, ref dst, ref pos, cursorStackLen + 1); CopyBytes(dst, ref pos, cursorStack.Slice(0, cursorStackLen)); }
            else if (cursorOverflow is not null) { var cw = cursorOverflow.WrittenSpan; EnsureSpan(destination, ref dst, ref pos, cw.Length + 1); CopyBytes(dst, ref pos, cw); }
            else { EnsureSpan(destination, ref dst, ref pos, 1); }
            dst[pos++] = (byte)'}';
            destination.Advance(pos);
            return rc;
        }
        finally { if (cursorOverflow is not null) { EngineJson.ReleaseBuffer(cursorOverflow); } }
    }

    private static int WriteRowsBatchDirectUtf8Managed(
        CompiledCollection compiled, sqlite3_stmt stmt, int limit, int offset,
        int captureKeysAtCount, int keyOrdinal, int keyCount, int[]? keyColumnOrdinals,
        byte[]? cursorPrefixUtf8, IBufferWriter<byte> destination, out int itemCount)
    {
        itemCount = 0; object?[]? lastKeys = null;
        var fields = compiled.Schema.Fields;
        var encodedNames = compiled.EncodedFieldNames;
        var includeExtra = compiled.Schema.Mode == CollectionMode.Hybrid;
        var extraOrdinal = 3 + fields.Count;
        var dst = destination.GetSpan(limit > 0 ? (int)Math.Min(Math.Max((long)limit * 512, 1024), 32768) : 1024);
        var pos = 0;
        CopyBytes(dst, ref pos, "{\"items\":["u8);
        var rowBuf = EngineJson.AcquireBuffer();
        var rowWriter = EngineJson.AcquireFastWriter(rowBuf);
        try
        {
            int rc;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                if (keyCount > 0 && itemCount + 1 == captureKeysAtCount) { lastKeys = ReadKeyArrayRaw(stmt, 0, keyOrdinal, keyCount, keyColumnOrdinals); }
                if (itemCount > 0) { EnsureSpan(destination, ref dst, ref pos, 1); dst[pos++] = (byte)','; }
                WriteRowHeaderDirectUtf8(raw.sqlite3_column_blob(stmt, 0), raw.sqlite3_column_blob(stmt, 1), raw.sqlite3_column_blob(stmt, 2), false, destination, ref dst, ref pos);
                if (includeExtra)
                {
                    var extraSpan = raw.sqlite3_column_blob(stmt, extraOrdinal);
                    if (!IsEmptyJsonObject(extraSpan))
                    {
                        if (pos > 0) { destination.Advance(pos); pos = 0; }
                        WriteHybridRowDataFallback(fields, extraSpan, stmt, 0, destination);
                        dst = destination.GetSpan(4096); dst[pos++] = (byte)'}'; itemCount++; continue;
                    }
                }
                WriteTypedFieldsToBuffer(fields, encodedNames, stmt, 0, 3, rowBuf, rowWriter);
                var dataBytes = rowBuf.WrittenSpan;
                EnsureSpan(destination, ref dst, ref pos, dataBytes.Length + 1);
                CopyBytes(dst, ref pos, dataBytes); dst[pos++] = (byte)'}'; itemCount++;
            }
            if (rc != raw.SQLITE_DONE) { return rc; }
            WriteBatchFooterStart(destination, ref dst, ref pos, limit, offset);
            if (lastKeys is not null && cursorPrefixUtf8 is not null) { QueryResponseJsonConverter.WriteNextCursorDirect(destination, ref dst, ref pos, cursorPrefixUtf8, lastKeys); }
            EnsureSpan(destination, ref dst, ref pos, 1); dst[pos++] = (byte)'}'; destination.Advance(pos);
            return rc;
        }
        finally { EngineJson.ReleaseFastWriter(rowWriter); EngineJson.ReleaseBuffer(rowBuf); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteBatchFooterStart(IBufferWriter<byte> destination, ref Span<byte> dst, ref int pos, int limit, int offset)
    {
        EnsureSpan(destination, ref dst, ref pos, 64);
        CopyBytes(dst, ref pos, "],\"total\":-1,\"limit\":"u8);
        if (!Utf8Formatter.TryFormat(limit, dst.Slice(pos), out var n)) { throw new UnreachableException(); }
        pos += n;
        CopyBytes(dst, ref pos, ",\"offset\":"u8);
        if (!Utf8Formatter.TryFormat(offset, dst.Slice(pos), out n)) { throw new UnreachableException(); }
        pos += n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteSafeRowHeaderDirectUtf8(ReadOnlySpan<byte> idSpan, ReadOnlySpan<byte> createdSpan, ReadOnlySpan<byte> updatedSpan, bool openDataObject, IBufferWriter<byte> destination, ref Span<byte> dst, ref int pos)
    {
        EnsureSpan(destination, ref dst, ref pos, 113 + idSpan.Length);
        CopyBytes(dst, ref pos, "{\"id\":\""u8); CopyBytes(dst, ref pos, idSpan); CopyBytes(dst, ref pos, "\",\"createdAt\":"u8);
        WriteTimestampsAndDataPrefix(createdSpan, updatedSpan, openDataObject, ref dst, ref pos);
    }

    private static void WriteRowHeaderDirectUtf8(ReadOnlySpan<byte> idSpan, ReadOnlySpan<byte> createdSpan, ReadOnlySpan<byte> updatedSpan, bool openDataObject, IBufferWriter<byte> destination, ref Span<byte> dst, ref int pos)
    {
        if (!idSpan.ContainsAnyExcept(StoredDocumentJsonConverter.SafeJsonStringBytes)) { WriteSafeRowHeaderDirectUtf8(idSpan, createdSpan, updatedSpan, openDataObject, destination, ref dst, ref pos); return; }
        EnsureSpan(destination, ref dst, ref pos, 6);
        CopyBytes(dst, ref pos, "{\"id\":"u8); destination.Advance(pos); pos = 0;
        WriteEscapedStringValue(destination, idSpan);
        dst = destination.GetSpan(4096);
        CopyBytes(dst, ref pos, ",\"createdAt\":"u8);
        WriteTimestampsAndDataPrefix(createdSpan, updatedSpan, openDataObject, ref dst, ref pos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteTimestampsAndDataPrefix(ReadOnlySpan<byte> createdSpan, ReadOnlySpan<byte> updatedSpan, bool openDataObject, ref Span<byte> dst, ref int pos)
    {
        var createdStart = pos;
        StoredDocumentJsonConverter.WriteStoredTimestampUtf8(createdSpan, ref dst, ref pos);
        var createdLen = pos - createdStart;
        CopyBytes(dst, ref pos, ",\"updatedAt\":"u8);
        if (updatedSpan.SequenceEqual(createdSpan)) { dst.Slice(createdStart, createdLen).CopyTo(dst.Slice(pos)); pos += createdLen; }
        else { StoredDocumentJsonConverter.WriteStoredTimestampUtf8(updatedSpan, ref dst, ref pos); }
        CopyBytes(dst, ref pos, openDataObject ? ",\"data\":{"u8 : ",\"data\":"u8);
    }

    private static void WriteHybridRowDataFallback(IReadOnlyList<FieldDefinition> fields, ReadOnlySpan<byte> extraSpan, sqlite3_stmt stmt, nint pStmt, IBufferWriter<byte> destination)
    {
        var dict = ReadTypedFieldsMaterialized(fields, stmt, pStmt, colOffset: 3);
        MergeJsonObjectUtf8(extraSpan, dict, overwrite: false);
        var writer = AcquireWriterFor(destination, out var temp);
        try { DocumentDataJsonConverter.WriteData(writer, dict); writer.Flush(); FlushTempIfNeeded(destination, temp); } finally { ReleaseWriterFor(writer, temp); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void CopyBytes(Span<byte> dst, ref int pos, ReadOnlySpan<byte> src) { src.CopyTo(dst.Slice(pos)); pos += src.Length; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void EnsureSpan(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, int needed) { if (dst.Length - pos < needed) { GrowSpan(buffer, ref dst, ref pos, needed); } }
    [MethodImpl(MethodImplOptions.NoInlining)] private static void GrowSpan(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, int needed) { if (pos > 0) { buffer.Advance(pos); pos = 0; } dst = buffer.GetSpan(Math.Max(needed, 4096)); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void WriteNullField(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix) { EnsureSpan(buffer, ref dst, ref pos, prefix.Length + 4); CopyBytes(dst, ref pos, prefix); CopyBytes(dst, ref pos, "null"u8); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void WriteWholeField(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, long val) { EnsureSpan(buffer, ref dst, ref pos, prefix.Length + 21); CopyBytes(dst, ref pos, prefix); if (!Utf8Formatter.TryFormat(val, dst.Slice(pos), out var w)) { throw new UnreachableException(); } pos += w; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void WriteBoolField(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, bool val) { ReadOnlySpan<byte> lit = val ? "true"u8 : "false"u8; EnsureSpan(buffer, ref dst, ref pos, prefix.Length + lit.Length); CopyBytes(dst, ref pos, prefix); CopyBytes(dst, ref pos, lit); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void FlushPrefix(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix) { EnsureSpan(buffer, ref dst, ref pos, prefix.Length); prefix.CopyTo(dst.Slice(pos)); buffer.Advance(pos + prefix.Length); pos = 0; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void WriteSafeUtf8StringField(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, ReadOnlySpan<byte> span) { EnsureSpan(buffer, ref dst, ref pos, prefix.Length + span.Length + 2); CopyBytes(dst, ref pos, prefix); dst[pos++] = (byte)'"'; CopyBytes(dst, ref pos, span); dst[pos++] = (byte)'"'; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRealField(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, double val)
    {
        EnsureSpan(buffer, ref dst, ref pos, prefix.Length + 32); CopyBytes(dst, ref pos, prefix);
        if (double.IsFinite(val) && Utf8Formatter.TryFormat(val, dst.Slice(pos), out var w)) { pos += w; return; }
        buffer.Advance(pos); pos = 0; WriteFallbackDoubleValue(buffer, val); dst = buffer.GetSpan(4096);
    }

    private static void WriteTypedFieldsDirectNative(CompiledFieldReadSpec[] specs, nint pStmt, int colOffset, ArrayBufferWriter<byte> buffer)
    {
        var dst = buffer.GetSpan(512); dst[0] = (byte)'{'; var pos = 1;
        WriteTypedFieldsDirectBodyNative(specs, pStmt, colOffset, buffer, ref dst, ref pos);
        EnsureSpan(buffer, ref dst, ref pos, 1); dst[pos++] = (byte)'}'; buffer.Advance(pos);
    }

    private static void WriteTypedFieldsDirectBodyNative(CompiledFieldReadSpec[] specs, nint pStmt, int colOffset, IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos)
    {
        for (var i = 0; i < specs.Length; i++)
        {
            ref readonly var spec = ref specs[i];
            var ord = colOffset + i;
            var prefix = spec.KeyPrefixUtf8;
            switch (spec.Type)
            {
                case FieldType.Text:
                    var ts = NativeSqlite.ColumnBlobSpan(pStmt, ord);
                    if (ts.IsEmpty && !spec.Required && NativeSqlite.ColumnType(pStmt, ord) == raw.SQLITE_NULL) { WriteNullField(buffer, ref dst, ref pos, prefix); break; }
                    if (!ts.ContainsAnyExcept(StoredDocumentJsonConverter.SafeJsonStringBytes)) { WriteSafeUtf8StringField(buffer, ref dst, ref pos, prefix, ts); break; }
                    FlushPrefix(buffer, ref dst, ref pos, prefix); WriteEscapedStringValue(buffer, ts); dst = buffer.GetSpan(4096); break;
                case FieldType.DateTime:
                case FieldType.Ref:
                    var ds = NativeSqlite.ColumnBlobSpan(pStmt, ord);
                    if (ds.IsEmpty && !spec.Required && NativeSqlite.ColumnType(pStmt, ord) == raw.SQLITE_NULL) { WriteNullField(buffer, ref dst, ref pos, prefix); break; }
                    WriteSafeUtf8StringField(buffer, ref dst, ref pos, prefix, ds); break;
                case FieldType.Whole:
                    if (!spec.Required && NativeSqlite.ColumnType(pStmt, ord) == raw.SQLITE_NULL) { WriteNullField(buffer, ref dst, ref pos, prefix); break; }
                    WriteWholeField(buffer, ref dst, ref pos, prefix, NativeSqlite.ColumnInt64(pStmt, ord)); break;
                case FieldType.Real:
                    if (!spec.Required && NativeSqlite.ColumnType(pStmt, ord) == raw.SQLITE_NULL) { WriteNullField(buffer, ref dst, ref pos, prefix); break; }
                    WriteRealField(buffer, ref dst, ref pos, prefix, NativeSqlite.ColumnDouble(pStmt, ord)); break;
                case FieldType.Bool:
                    if (!spec.Required && NativeSqlite.ColumnType(pStmt, ord) == raw.SQLITE_NULL) { WriteNullField(buffer, ref dst, ref pos, prefix); break; }
                    WriteBoolField(buffer, ref dst, ref pos, prefix, NativeSqlite.ColumnInt64(pStmt, ord) != 0); break;
                case FieldType.Json:
                    var js = NativeSqlite.ColumnBlobSpan(pStmt, ord);
                    if (js.IsEmpty && !spec.Required && NativeSqlite.ColumnType(pStmt, ord) == raw.SQLITE_NULL) { WriteNullField(buffer, ref dst, ref pos, prefix); }
                    else { FlushPrefix(buffer, ref dst, ref pos, prefix); WriteJsonFieldValue(buffer, js); dst = buffer.GetSpan(4096); }
                    break;
                default: throw new UnreachableException();
            }
        }
    }

    public static string EncodeCursorFast(byte[] cursorPrefixUtf8, object?[] values) => QueryResponseJsonConverter.EncodeCursorFast(cursorPrefixUtf8, values);
    private static Utf8JsonWriter AcquireWriterFor(IBufferWriter<byte> destination, out ArrayBufferWriter<byte>? temp) { if (destination is ArrayBufferWriter<byte> abw) { temp = null; return EngineJson.AcquireFastWriter(abw); } temp = EngineJson.AcquireBuffer(); return EngineJson.AcquireFastWriter(temp); }
    private static void FlushTempIfNeeded(IBufferWriter<byte> destination, ArrayBufferWriter<byte>? temp) { if (temp is null) { return; } var span = temp.WrittenSpan; if (!span.IsEmpty) { span.CopyTo(destination.GetSpan(span.Length)); destination.Advance(span.Length); } }
    private static void ReleaseWriterFor(Utf8JsonWriter writer, ArrayBufferWriter<byte>? temp) { EngineJson.ReleaseFastWriter(writer); if (temp is not null) { EngineJson.ReleaseBuffer(temp); } }
    private static void WriteEscapedStringValue(IBufferWriter<byte> buffer, ReadOnlySpan<byte> span) { var w = AcquireWriterFor(buffer, out var t); try { w.WriteStringValue(span); w.Flush(); FlushTempIfNeeded(buffer, t); } finally { ReleaseWriterFor(w, t); } }
    private static void WriteEscapedStringValue(ArrayBufferWriter<byte> buffer, string text) { var w = EngineJson.AcquireFastWriter(buffer); try { w.WriteStringValue(text); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); } }
    private static void WriteJsonFieldValue(IBufferWriter<byte> buffer, ReadOnlySpan<byte> span) { var w = AcquireWriterFor(buffer, out var t); try { DocumentEngine.WriteRawJsonOrString(w, span); w.Flush(); FlushTempIfNeeded(buffer, t); } finally { ReleaseWriterFor(w, t); } }
    private static void WriteJsonFieldValue(ArrayBufferWriter<byte> buffer, string text) { var w = EngineJson.AcquireFastWriter(buffer); try { WriteRawJsonOrString(w, text); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); } }
    private static void WriteFallbackDoubleValue(IBufferWriter<byte> buffer, double value) { var w = AcquireWriterFor(buffer, out var t); try { w.WriteNumberValue(value); w.Flush(); FlushTempIfNeeded(buffer, t); } finally { ReleaseWriterFor(w, t); } }

    private static void WriteTypedFieldsToBuffer(
        IReadOnlyList<FieldDefinition> fields, JsonEncodedText[]? encodedNames, sqlite3_stmt stmt, nint pStmt,
        int colOffset, ArrayBufferWriter<byte> buffer, Utf8JsonWriter writer)
    {
        buffer.ResetWrittenCount(); writer.Reset(buffer); writer.WriteStartObject();
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i]; var ord = colOffset + i; var fType = field.Type;
            if (encodedNames is not null) { writer.WritePropertyName(encodedNames[i]); } else { writer.WritePropertyName(field.Name); }
            if (fType is FieldType.Text or FieldType.DateTime or FieldType.Ref or FieldType.Json)
            {
                var span = ColBlob(stmt, pStmt, ord);
                if (span.IsEmpty && !field.Required && ColType(stmt, pStmt, ord) == raw.SQLITE_NULL) { writer.WriteNullValue(); }
                else if (fType == FieldType.Json) { DocumentEngine.WriteRawJsonOrString(writer, span); }
                else { writer.WriteStringValue(span); }
                continue;
            }
            if (!field.Required && ColType(stmt, pStmt, ord) == raw.SQLITE_NULL) { writer.WriteNullValue(); continue; }
            if (fType == FieldType.Bool) { writer.WriteBooleanValue(ColInt64(stmt, pStmt, ord) != 0); }
            else if (fType == FieldType.Whole) { writer.WriteNumberValue(ColInt64(stmt, pStmt, ord)); }
            else if (fType == FieldType.Real) { writer.WriteNumberValue(ColDouble(stmt, pStmt, ord)); }
            else { throw new UnreachableException(); }
        }
        writer.WriteEndObject(); writer.Flush();
    }

    private static RawJsonDocumentData WriteTypedFieldsToRawJson(IReadOnlyList<FieldDefinition> fields, JsonEncodedText[]? encodedNames, sqlite3_stmt stmt, nint pStmt, int colOffset, ArrayBufferWriter<byte> buffer, Utf8JsonWriter writer)
    { WriteTypedFieldsToBuffer(fields, encodedNames, stmt, pStmt, colOffset, buffer, writer); return new RawJsonDocumentData(buffer.WrittenSpan.ToArray()); }

    private static Dictionary<string, JsonElement> ReadTypedFieldsMaterialized(IReadOnlyList<FieldDefinition> fields, sqlite3_stmt stmt, nint pStmt, int colOffset)
    {
        var data = new Dictionary<string, JsonElement>(fields.Count + 2, StringComparer.Ordinal);
        if (fields.Count == 0) { return data; }
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteTypedFieldsToBuffer(fields, null, stmt, pStmt, colOffset, buffer, writer);
            var root = EngineJson.ParseStandalone(buffer.WrittenSpan);
            foreach (var prop in root.EnumerateObject()) { data[prop.Name] = EngineJson.NormalizeDetached(prop.Value); }
            return data;
        }
        finally { EngineJson.ReleaseFastWriter(writer); EngineJson.ReleaseBuffer(buffer); }
    }

    private static object?[] ReadKeyArrayRaw(sqlite3_stmt stmt, nint pStmt, int start, int count, int[]? keyColumnOrdinals)
    {
        var keys = new object?[count];
        for (var i = 0; i < count; i++)
        {
            var col = keyColumnOrdinals is not null ? keyColumnOrdinals[i] : start + i;
            keys[i] = ColType(stmt, pStmt, col) switch
            {
                raw.SQLITE_NULL => null,
                raw.SQLITE_INTEGER => ColInt64(stmt, pStmt, col),
                raw.SQLITE_FLOAT => ColDouble(stmt, pStmt, col),
                raw.SQLITE_TEXT => pStmt != 0 ? Encoding.UTF8.GetString(NativeSqlite.ColumnTextSpan(pStmt, col)) : raw.sqlite3_column_text(stmt, col).utf8_to_string(),
                raw.SQLITE_BLOB => ColBlob(stmt, pStmt, col).ToArray(),
                _ => null,
            };
        }
        return keys;
    }

    public static RawJsonDocumentData BuildRawJsonForPrepared(CompiledCollection compiled, PreparedDocument prepared)
    {
        var schema = compiled.Schema;
        if (schema.Mode == CollectionMode.Schemaless) { return string.IsNullOrEmpty(prepared.FullDataJson) || prepared.FullDataJson == "{}" ? RawJsonDocumentData.Empty : new RawJsonDocumentData(Encoding.UTF8.GetBytes(prepared.FullDataJson)); }
        var isHybrid = schema.Mode == CollectionMode.Hybrid;
        var hasExtrasDict = isHybrid && prepared.Extras is { Count: > 0 };
        var hasRawExtras = isHybrid && !hasExtrasDict && !string.IsNullOrEmpty(prepared.ExtraJson) && prepared.ExtraJson != "{}";
        if (schema.Fields.Count == 0 && !hasExtrasDict && !hasRawExtras) { return RawJsonDocumentData.Empty; }
        var buffer = EngineJson.AcquireBuffer();
        try
        {
            var dst = buffer.GetSpan(512); var pos = 0;
            WritePreparedDataToBuffer(compiled, prepared, buffer, ref dst, ref pos, appendClosingBrace: false, out _);
            return new RawJsonDocumentData(buffer.WrittenSpan.ToArray());
        }
        finally { EngineJson.ReleaseBuffer(buffer); }
    }

    internal static RawJsonDocumentData BuildSnapshotAndRawJsonForPrepared(
        CompiledCollection compiled, PreparedDocument prepared, ReadOnlySpan<byte> nowUtf8, out byte[] snapshotUtf8, out int dataBytes)
    {
        if (prepared.Id.Length > 128 || prepared.Id.AsSpan().ContainsAnyExcept(StoredDocumentJsonConverter.SafeIdChars))
        {
            var fallbackRaw = BuildRawJsonForPrepared(compiled, prepared);
            var nowText = Encoding.UTF8.GetString(nowUtf8);
            var snap = EngineJson.SerializeDocumentSnapshotUtf8(prepared.Id, nowText, nowText, fallbackRaw);
            snapshotUtf8 = snap.Utf8Json; dataBytes = (int)snap.DataBytes;
            return fallbackRaw;
        }
        Span<byte> idStack = stackalloc byte[128];
        Ascii.FromUtf16(prepared.Id.AsSpan(), idStack, out var idLen);
        var buffer = EngineJson.AcquireBuffer();
        try
        {
            var dst = buffer.GetSpan(Math.Max(EngineJson.SnapshotEnvelopePrefixOverhead + idLen + nowUtf8.Length * 2 + 256, 512));
            var pos = EngineJson.WriteSnapshotEnvelopePrefix(dst, idStack.Slice(0, idLen), nowUtf8, nowUtf8);
            var dataStart = pos;
            WritePreparedDataToBuffer(compiled, prepared, buffer, ref dst, ref pos, appendClosingBrace: true, out dataBytes);
            snapshotUtf8 = buffer.WrittenSpan.ToArray();
            return new RawJsonDocumentData(snapshotUtf8, dataStart, dataBytes);
        }
        finally { EngineJson.ReleaseBuffer(buffer); }
    }

    private static void WritePreparedDataToBuffer(
        CompiledCollection compiled, PreparedDocument prepared, ArrayBufferWriter<byte> buffer,
        ref Span<byte> dst, ref int pos, bool appendClosingBrace, out int dataBytes)
    {
        var schema = compiled.Schema;
        var dataStart = buffer.WrittenCount + pos;
        if (schema.Mode == CollectionMode.Schemaless)
        {
            if (string.IsNullOrEmpty(prepared.FullDataJson) || prepared.FullDataJson == "{}")
            {
                EnsureSpan(buffer, ref dst, ref pos, 3);
                CopyBytes(dst, ref pos, appendClosingBrace ? "{}}"u8 : "{}"u8);
                buffer.Advance(pos); pos = 0; dataBytes = 2; return;
            }
            if (pos > 0) { buffer.Advance(pos); pos = 0; }
            var span = buffer.GetSpan(Encoding.UTF8.GetMaxByteCount(prepared.FullDataJson.Length) + 1);
            var len = Encoding.UTF8.GetBytes(prepared.FullDataJson, span);
            if (appendClosingBrace) { span[len] = (byte)'}'; buffer.Advance(len + 1); } else { buffer.Advance(len); }
            dataBytes = len; return;
        }
        var isHybrid = schema.Mode == CollectionMode.Hybrid;
        var hasExtrasDict = isHybrid && prepared.Extras is { Count: > 0 };
        var hasRawExtras = isHybrid && !hasExtrasDict && !string.IsNullOrEmpty(prepared.ExtraJson) && prepared.ExtraJson != "{}";
        if (schema.Fields.Count == 0 && !hasExtrasDict && !hasRawExtras)
        {
            EnsureSpan(buffer, ref dst, ref pos, 3);
            CopyBytes(dst, ref pos, appendClosingBrace ? "{}}"u8 : "{}"u8);
            buffer.Advance(pos); pos = 0; dataBytes = 2; return;
        }
        if (!hasExtrasDict && !hasRawExtras)
        {
            WritePreparedDataDirect(compiled, prepared, buffer, ref dst, ref pos);
            if (appendClosingBrace) { EnsureSpan(buffer, ref dst, ref pos, 1); dst[pos++] = (byte)'}'; }
            buffer.Advance(pos); pos = 0;
            dataBytes = buffer.WrittenCount - (appendClosingBrace ? 1 : 0) - dataStart;
            return;
        }
        if (pos > 0) { buffer.Advance(pos); pos = 0; }
        WritePreparedDataWithWriter(compiled, prepared, hasExtrasDict, hasRawExtras, buffer);
        dataBytes = buffer.WrittenCount - dataStart;
        if (appendClosingBrace) { var tail = buffer.GetSpan(1); tail[0] = (byte)'}'; buffer.Advance(1); }
    }

    private static void WritePreparedDataDirect(CompiledCollection compiled, PreparedDocument prepared, ArrayBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos)
    {
        var specs = compiled.FieldReadSpecs;
        EnsureSpan(buffer, ref dst, ref pos, 1); dst[pos++] = (byte)'{';
        if (prepared.TypedValues is { } typedValues)
        {
            var rawPayload = prepared.GetSourceUtf8Span();
            for (var i = 0; i < specs.Length; i++)
            {
                ref readonly var spec = ref specs[i]; var prefix = spec.KeyPrefixUtf8; ref readonly var tv = ref typedValues[i];
                switch (tv.Kind)
                {
                    case TypedSqlValue.KindNull: WriteNullField(buffer, ref dst, ref pos, prefix); break;
                    case TypedSqlValue.KindInt64:
                        if (spec.Type == FieldType.Bool) { WriteBoolField(buffer, ref dst, ref pos, prefix, tv.IntValue != 0); } else { WriteWholeField(buffer, ref dst, ref pos, prefix, tv.IntValue); }
                        break;
                    case TypedSqlValue.KindDouble: WriteRealField(buffer, ref dst, ref pos, prefix, tv.DoubleValue); break;
                    case TypedSqlValue.KindUtf8Slice:
                        var slice = rawPayload.Slice(tv.RawStart, tv.RawLength);
                        if (spec.Type == FieldType.Json) { FlushPrefix(buffer, ref dst, ref pos, prefix); WriteJsonFieldValue(buffer, slice); dst = buffer.GetSpan(512); }
                        else if (spec.Type is FieldType.DateTime or FieldType.Ref || !slice.ContainsAnyExcept(StoredDocumentJsonConverter.SafeJsonStringBytes)) { WriteSafeUtf8StringField(buffer, ref dst, ref pos, prefix, slice); }
                        else { FlushPrefix(buffer, ref dst, ref pos, prefix); WriteEscapedStringValue(buffer, slice); dst = buffer.GetSpan(512); }
                        break;
                    default: WritePreparedStringField(buffer, ref dst, ref pos, prefix, spec.Type, tv.TextValue!); break;
                }
            }
        }
        else
        {
            var fields = compiled.Schema.Fields; var colValues = prepared.ColumnValues;
            for (var i = 0; i < specs.Length; i++)
            {
                ref readonly var spec = ref specs[i]; var prefix = spec.KeyPrefixUtf8;
                var val = colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(fields[i].Name);
                if (val is null) { WriteNullField(buffer, ref dst, ref pos, prefix); continue; }
                switch (spec.Type)
                {
                    case FieldType.Text or FieldType.DateTime or FieldType.Ref or FieldType.Json: WritePreparedStringField(buffer, ref dst, ref pos, prefix, spec.Type, (string)val); break;
                    case FieldType.Whole: WriteWholeField(buffer, ref dst, ref pos, prefix, (long)val); break;
                    case FieldType.Bool: WriteBoolField(buffer, ref dst, ref pos, prefix, (long)val != 0); break;
                    case FieldType.Real: WriteRealField(buffer, ref dst, ref pos, prefix, (double)val); break;
                    default: throw new UnreachableException();
                }
            }
        }
        EnsureSpan(buffer, ref dst, ref pos, 1); dst[pos++] = (byte)'}';
    }

    private static void WritePreparedStringField(ArrayBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, FieldType fType, string text)
    {
        if (fType == FieldType.Json) { FlushPrefix(buffer, ref dst, ref pos, prefix); WriteJsonFieldValue(buffer, text); dst = buffer.GetSpan(512); return; }
        var chars = text.AsSpan();
        if (fType is FieldType.DateTime or FieldType.Ref || !chars.ContainsAnyExcept(StoredDocumentJsonConverter.SafeIdChars))
        {
            EnsureSpan(buffer, ref dst, ref pos, prefix.Length + chars.Length + 2);
            CopyBytes(dst, ref pos, prefix); dst[pos++] = (byte)'"';
            if (!chars.IsEmpty) { Ascii.FromUtf16(chars, dst.Slice(pos, chars.Length), out _); pos += chars.Length; }
            dst[pos++] = (byte)'"'; return;
        }
        FlushPrefix(buffer, ref dst, ref pos, prefix); WriteEscapedStringValue(buffer, text); dst = buffer.GetSpan(512);
    }

    private static void WritePreparedDataWithWriter(CompiledCollection compiled, PreparedDocument prepared, bool hasExtrasDict, bool hasRawExtras, ArrayBufferWriter<byte> buffer)
    {
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            writer.WriteStartObject();
            var fields = compiled.Schema.Fields; var encodedNames = compiled.EncodedFieldNames;
            if (prepared.TypedValues is { } typedValues)
            {
                var rawPayload = prepared.GetSourceUtf8Span();
                for (var i = 0; i < fields.Count; i++)
                {
                    writer.WritePropertyName(encodedNames[i]); ref readonly var tv = ref typedValues[i]; var fType = fields[i].Type;
                    switch (tv.Kind)
                    {
                        case TypedSqlValue.KindNull: writer.WriteNullValue(); break;
                        case TypedSqlValue.KindInt64: if (fType == FieldType.Bool) { writer.WriteBooleanValue(tv.IntValue != 0); } else { writer.WriteNumberValue(tv.IntValue); } break;
                        case TypedSqlValue.KindDouble: writer.WriteNumberValue(tv.DoubleValue); break;
                        case TypedSqlValue.KindUtf8Slice:
                            var slice = rawPayload.Slice(tv.RawStart, tv.RawLength);
                            if (fType == FieldType.Json) { DocumentEngine.WriteRawJsonOrString(writer, slice); } else { writer.WriteStringValue(slice); }
                            break;
                        default: if (fType == FieldType.Json) { WriteRawJsonOrString(writer, tv.TextValue!); } else { writer.WriteStringValue(tv.TextValue!); } break;
                    }
                }
            }
            else
            {
                var colValues = prepared.ColumnValues;
                for (var i = 0; i < fields.Count; i++)
                {
                    var field = fields[i]; writer.WritePropertyName(encodedNames[i]);
                    var val = colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(field.Name);
                    if (val is null) { writer.WriteNullValue(); continue; }
                    switch (field.Type)
                    {
                        case FieldType.Bool: writer.WriteBooleanValue((long)val != 0); break;
                        case FieldType.Whole: writer.WriteNumberValue((long)val); break;
                        case FieldType.Real: writer.WriteNumberValue((double)val); break;
                        case FieldType.Text or FieldType.DateTime or FieldType.Ref: writer.WriteStringValue((string)val); break;
                        case FieldType.Json: WriteRawJsonOrString(writer, (string)val); break;
                        default: throw new UnreachableException();
                    }
                }
            }
            if (hasExtrasDict) { foreach (var kvp in prepared.Extras!) { if (!compiled.FieldMap.ContainsKey(kvp.Key)) { writer.WritePropertyName(kvp.Key); kvp.Value.WriteTo(writer); } } }
            else if (hasRawExtras) { DocumentEngine.WriteRawExtraProperties(writer, Encoding.UTF8.GetBytes(prepared.ExtraJson), compiled.FieldMap, whitelist: null); }
            writer.WriteEndObject(); writer.Flush();
        }
        finally { EngineJson.ReleaseFastWriter(writer); }
    }

    private static void WriteRawJsonOrString(Utf8JsonWriter writer, string text)
    { if (text.Length == 0) { writer.WriteStringValue(text); return; } try { writer.WriteRawValue(text, skipInputValidation: false); } catch (JsonException) { writer.WriteStringValue(text); } }
}
