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

    private static readonly SearchValues<byte> SafeJsonStringBytes =
        SearchValues.Create(" !#$%()*,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|}~"u8);

    private static readonly SearchValues<char> SafeJsonStringChars =
        SearchValues.Create(" !#$%()*,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|}~");

    [ThreadStatic]
    private static List<PendingSlabRow>? _slabRows;

    private readonly struct PendingSlabRow(
        string id, DateTimeOffset createdAt, DateTimeOffset updatedAt,
        int sliceStart, int sliceLength, IReadOnlyDictionary<string, JsonElement>? materialized)
    {
        public readonly string Id = id;
        public readonly DateTimeOffset CreatedAt = createdAt;
        public readonly DateTimeOffset UpdatedAt = updatedAt;
        public readonly int SliceStart = sliceStart;
        public readonly int SliceLength = sliceLength;
        public readonly IReadOnlyDictionary<string, JsonElement>? Materialized = materialized;
    }

    private static List<PendingSlabRow> AcquireSlabRows(int capacityHint)
    {
        var list = _slabRows;
        if (list is null) { return new List<PendingSlabRow>(Math.Min(capacityHint, 128)); }
        _slabRows = null;
        return list;
    }

    private static void ReleaseSlabRows(List<PendingSlabRow> list)
    {
        list.Clear();
        if (list.Capacity <= MaxRetainedSlabRowsCapacity) { _slabRows = list; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int StepStmt(sqlite3_stmt stmt, nint pStmt) => pStmt != 0 ? NativeSqlite.Step(pStmt) : raw.sqlite3_step(stmt);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> ColBlob(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, col) : raw.sqlite3_column_blob(stmt, col);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ColType(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnType(pStmt, col) : raw.sqlite3_column_type(stmt, col);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ColInt64(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, col) : raw.sqlite3_column_int64(stmt, col);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double ColDouble(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnDouble(pStmt, col) : raw.sqlite3_column_double(stmt, col);

    private static void ReadRowHeader(sqlite3_stmt stmt, nint pStmt, out string id, out DateTimeOffset createdAt, out DateTimeOffset updatedAt)
    {
        id = Encoding.UTF8.GetString(ColBlob(stmt, pStmt, 0));
        var createdSpan = ColBlob(stmt, pStmt, 1);
        createdAt = QueryCompiler.ParseTimestampUtf8(createdSpan);
        var updatedSpan = ColBlob(stmt, pStmt, 2);
        updatedAt = updatedSpan.SequenceEqual(createdSpan) ? createdAt : QueryCompiler.ParseTimestampUtf8(updatedSpan);
    }

    public static StoredDocument ReadRowRaw(CollectionDefinition schema, sqlite3_stmt stmt) =>
        ReadRowRaw(schema, fieldReadSpecs: null, encodedNames: null, stmt, pStmt: 0);

    public static StoredDocument ReadRowRaw(CompiledCollection compiled, sqlite3_stmt stmt) =>
        ReadRowRaw(compiled.Schema, compiled.FieldReadSpecs, compiled.EncodedFieldNames, stmt, pStmt: 0);

    public static StoredDocument ReadRowRaw(CompiledCollection compiled, sqlite3_stmt stmt, nint pStmt) =>
        ReadRowRaw(compiled.Schema, compiled.FieldReadSpecs, compiled.EncodedFieldNames, stmt, pStmt);

    private static StoredDocument ReadRowRaw(
        CollectionDefinition schema, CompiledFieldReadSpec[]? fieldReadSpecs, JsonEncodedText[]? encodedNames, sqlite3_stmt stmt, nint pStmt)
    {
        var added = false;
        try
        {
            if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
            return ReadRowRawCore(schema, fieldReadSpecs, encodedNames, stmt, pStmt);
        }
        finally { if (added) { stmt.DangerousRelease(); } }
    }

    private static StoredDocument ReadRowRawCore(
        CollectionDefinition schema, CompiledFieldReadSpec[]? fieldReadSpecs, JsonEncodedText[]? encodedNames, sqlite3_stmt stmt, nint pStmt)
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

        if (fieldReadSpecs is not null)
        {
            var fastBuffer = EngineJson.AcquireBuffer();
            try { WriteTypedFieldsDirect(fieldReadSpecs, stmt, pStmt, colOffset: 3, fastBuffer); return new StoredDocument(id, createdAt, updatedAt, new RawJsonDocumentData(fastBuffer.WrittenSpan.ToArray())); }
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
        try
        {
            if (NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
            return ReadProjectedRowRawCore(plan, stmt, pStmt);
        }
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
            var data = plan.TypedFields.Count == 0
                ? new Dictionary<string, JsonElement>(plan.ExtraWhitelist!.Count, StringComparer.Ordinal)
                : ReadTypedFieldsMaterialized(plan.TypedFields, stmt, pStmt, colOffset: 3);
            MergeSelectedJsonObjectUtf8(extraSpan, data, plan.ExtraWhitelist!, overwrite: false);
            return new StoredDocument(id, createdAt, updatedAt, data);
        }

        if (plan.TypedFields.Count == 0) { return new StoredDocument(id, createdAt, updatedAt, RawJsonDocumentData.Empty); }

        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try { return new StoredDocument(id, createdAt, updatedAt, WriteTypedFieldsToRawJson(plan.TypedFields, encodedNames: null, stmt, pStmt, colOffset: 3, buffer, writer)); }
        finally { EngineJson.ReleaseFastWriter(writer); EngineJson.ReleaseBuffer(buffer); }
    }

    public static int ReadRowsBatchRaw(
        CollectionDefinition schema, CompiledCollection? compiled, ProjectedSelectPlan? plan,
        sqlite3_stmt stmt, int capacityHint, int captureKeysAtCount, int keyOrdinal, int keyCount,
        int? totalOrdinal, out List<StoredDocument> docs, out object?[]? lastKeys, out long total) =>
        ReadRowsBatchRaw(schema, compiled, plan, stmt, pStmt: 0, capacityHint, captureKeysAtCount, keyOrdinal, keyCount,
            totalOrdinal, out docs, out lastKeys, out total, keyColumnOrdinals: null);

    public static int ReadRowsBatchRaw(
        CollectionDefinition schema, CompiledCollection? compiled, ProjectedSelectPlan? plan,
        sqlite3_stmt stmt, int capacityHint, int captureKeysAtCount, int keyOrdinal, int keyCount,
        int[]? keyColumnOrdinals, int? totalOrdinal, out List<StoredDocument> docs, out object?[]? lastKeys, out long total) =>
        ReadRowsBatchRaw(schema, compiled, plan, stmt, pStmt: 0, capacityHint, captureKeysAtCount, keyOrdinal, keyCount,
            totalOrdinal, out docs, out lastKeys, out total, keyColumnOrdinals);

    public static int ReadRowsBatchRaw(
        CollectionDefinition schema, CompiledCollection? compiled, ProjectedSelectPlan? plan,
        sqlite3_stmt stmt, nint pStmt, int capacityHint, int captureKeysAtCount, int keyOrdinal, int keyCount,
        int? totalOrdinal, out List<StoredDocument> docs, out object?[]? lastKeys, out long total,
        int[]? keyColumnOrdinals = null)
    {
        var added = false;
        try
        {
            if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
            return ReadRowsBatchRawCore(schema, compiled, plan, stmt, pStmt, capacityHint, captureKeysAtCount,
                keyOrdinal, keyCount, keyColumnOrdinals, totalOrdinal, out docs, out lastKeys, out total);
        }
        finally { if (added) { stmt.DangerousRelease(); } }
    }

    private static int ReadRowsBatchRawCore(
        CollectionDefinition schema, CompiledCollection? compiled, ProjectedSelectPlan? plan,
        sqlite3_stmt stmt, nint pStmt, int capacityHint, int captureKeysAtCount, int keyOrdinal, int keyCount,
        int[]? keyColumnOrdinals, int? totalOrdinal, out List<StoredDocument> docs, out object?[]? lastKeys, out long total)
    {
        lastKeys = null;
        total = -1;
        var mode = plan?.Mode ?? schema.Mode;

        if (mode == CollectionMode.Schemaless)
        {
            docs = new List<StoredDocument>(Math.Min(capacityHint, 128));
            int rc;
            while ((rc = StepStmt(stmt, pStmt)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && docs.Count == 0) { total = ColInt64(stmt, pStmt, to); }
                if (keyCount > 0 && docs.Count + 1 == captureKeysAtCount) { lastKeys = ReadKeyArrayRaw(stmt, pStmt, keyOrdinal, keyCount, keyColumnOrdinals); }
                docs.Add(plan is not null ? ReadProjectedRowRawCore(plan, stmt, pStmt) : ReadRowRawCore(schema, fieldReadSpecs: null, encodedNames: null, stmt, pStmt));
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
            while ((rc = StepStmt(stmt, pStmt)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && docs.Count == 0) { total = ColInt64(stmt, pStmt, to); }
                if (keyCount > 0 && docs.Count + 1 == captureKeysAtCount) { lastKeys = ReadKeyArrayRaw(stmt, pStmt, keyOrdinal, keyCount, keyColumnOrdinals); }
                ReadRowHeader(stmt, pStmt, out var id, out var createdAt, out var updatedAt);
                docs.Add(new StoredDocument(id, createdAt, updatedAt, RawJsonDocumentData.Empty));
            }
            return rc;
        }

        if (plan is null && compiled is not null && fieldCount > 0)
        {
            return ReadRowsBatchSharedSlabRaw(compiled, includeExtra, extraOrdinal, stmt, pStmt, capacityHint,
                captureKeysAtCount, keyOrdinal, keyCount, keyColumnOrdinals, totalOrdinal, out docs, out lastKeys, out total);
        }

        docs = new List<StoredDocument>(Math.Min(capacityHint, 128));
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            int rc;
            while ((rc = StepStmt(stmt, pStmt)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && docs.Count == 0) { total = ColInt64(stmt, pStmt, to); }
                if (keyCount > 0 && docs.Count + 1 == captureKeysAtCount) { lastKeys = ReadKeyArrayRaw(stmt, pStmt, keyOrdinal, keyCount, keyColumnOrdinals); }
                ReadRowHeader(stmt, pStmt, out var id, out var createdAt, out var updatedAt);

                ReadOnlySpan<byte> extraSpan = includeExtra ? ColBlob(stmt, pStmt, extraOrdinal) : default;
                IReadOnlyDictionary<string, JsonElement> data;
                if (includeExtra && !IsEmptyJsonObject(extraSpan))
                {
                    var dict = fieldCount == 0
                        ? new Dictionary<string, JsonElement>(extraWhitelist?.Count ?? 2, StringComparer.Ordinal)
                        : ReadTypedFieldsMaterialized(fields, stmt, pStmt, colOffset: 3);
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

    private static int ReadRowsBatchSharedSlabRaw(
        CompiledCollection compiled, bool includeExtra, int extraOrdinal, sqlite3_stmt stmt, nint pStmt,
        int capacityHint, int captureKeysAtCount, int keyOrdinal, int keyCount,
        int[]? keyColumnOrdinals, int? totalOrdinal, out List<StoredDocument> docs, out object?[]? lastKeys, out long total)
    {
        docs = [];
        lastKeys = null;
        total = -1;
        var specs = compiled.FieldReadSpecs;
        var fields = compiled.Schema.Fields;
        var buffer = EngineJson.AcquireBuffer();
        var pending = AcquireSlabRows(capacityHint);
        try
        {
            int rc;
            var rowCount = 0;
            while ((rc = StepStmt(stmt, pStmt)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && rowCount == 0) { total = ColInt64(stmt, pStmt, to); }
                rowCount++;
                if (keyCount > 0 && rowCount == captureKeysAtCount) { lastKeys = ReadKeyArrayRaw(stmt, pStmt, keyOrdinal, keyCount, keyColumnOrdinals); }
                ReadRowHeader(stmt, pStmt, out var id, out var createdAt, out var updatedAt);
                if (includeExtra)
                {
                    var extraSpan = ColBlob(stmt, pStmt, extraOrdinal);
                    if (!IsEmptyJsonObject(extraSpan))
                    {
                        var dict = ReadTypedFieldsMaterialized(fields, stmt, pStmt, colOffset: 3);
                        MergeJsonObjectUtf8(extraSpan, dict, overwrite: false);
                        pending.Add(new PendingSlabRow(id, createdAt, updatedAt, 0, -1, dict));
                        continue;
                    }
                }
                var sliceStart = buffer.WrittenCount;
                WriteTypedFieldsDirect(specs, stmt, pStmt, colOffset: 3, buffer);
                pending.Add(new PendingSlabRow(id, createdAt, updatedAt, sliceStart, buffer.WrittenCount - sliceStart, materialized: null));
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
                    IReadOnlyDictionary<string, JsonElement> data = row.SliceLength < 0 ? row.Materialized! : new RawJsonDocumentData(slab!, row.SliceStart, row.SliceLength);
                    docs.Add(new StoredDocument(row.Id, row.CreatedAt, row.UpdatedAt, data));
                }
            }
            return rc;
        }
        finally { ReleaseSlabRows(pending); EngineJson.ReleaseBuffer(buffer); }
    }

    public static bool TryWriteRowDirectUtf8(CompiledCollection compiled, sqlite3_stmt stmt, nint pStmt, IBufferWriter<byte> destination)
    {
        var schema = compiled.Schema;
        var specs = compiled.FieldReadSpecs;
        if (schema.Mode == CollectionMode.Schemaless || specs.Length == 0) { return false; }
        if (schema.Mode == CollectionMode.Hybrid && !IsEmptyJsonObject(ColBlob(stmt, pStmt, 3 + specs.Length))) { return false; }
        var idSpan = ColBlob(stmt, pStmt, 0);
        if (idSpan.ContainsAnyExcept(SafeJsonStringBytes)) { return false; }

        var dst = destination.GetSpan(Math.Max(128 + idSpan.Length, 512));
        var pos = 0;
        WriteRowHeaderDirectUtf8(stmt, pStmt, destination, ref dst, ref pos);
        WriteTypedFieldsDirectCore(specs, stmt, pStmt, colOffset: 3, destination, ref dst, ref pos);
        EnsureSpan(destination, ref dst, ref pos, 1);
        dst[pos++] = (byte)'}';
        destination.Advance(pos);
        return true;
    }

    public static int WriteRowsBatchDirectUtf8(
        CompiledCollection compiled, sqlite3_stmt stmt, nint pStmt, int limit, int offset,
        int captureKeysAtCount, int keyOrdinal, int keyCount, int[]? keyColumnOrdinals,
        byte[]? cursorPrefixUtf8, IBufferWriter<byte> destination, out int itemCount)
    {
        itemCount = 0;
        object?[]? lastKeys = null;
        var specs = compiled.FieldReadSpecs;
        var fields = compiled.Schema.Fields;
        var includeExtra = compiled.Schema.Mode == CollectionMode.Hybrid;
        var extraOrdinal = 3 + specs.Length;

        var initialHint = limit > 0 ? (int)Math.Min(Math.Max((long)limit * 512, 1024), 32768) : 1024;
        var dst = destination.GetSpan(initialHint);
        var openItems = "{\"items\":["u8;
        openItems.CopyTo(dst);
        var pos = openItems.Length;

        int rc;
        while ((rc = StepStmt(stmt, pStmt)) == raw.SQLITE_ROW)
        {
            if (keyCount > 0 && itemCount + 1 == captureKeysAtCount) { lastKeys = ReadKeyArrayRaw(stmt, pStmt, keyOrdinal, keyCount, keyColumnOrdinals); }
            if (itemCount > 0) { EnsureSpan(destination, ref dst, ref pos, 1); dst[pos++] = (byte)','; }

            WriteRowHeaderDirectUtf8(stmt, pStmt, destination, ref dst, ref pos);
            if (includeExtra)
            {
                var extraSpan = ColBlob(stmt, pStmt, extraOrdinal);
                if (!IsEmptyJsonObject(extraSpan))
                {
                    if (pos > 0) { destination.Advance(pos); pos = 0; }
                    WriteHybridRowDataFallback(fields, extraSpan, stmt, pStmt, destination);
                    dst = destination.GetSpan(4096);
                    dst[pos++] = (byte)'}';
                    itemCount++;
                    continue;
                }
            }

            WriteTypedFieldsDirectCore(specs, stmt, pStmt, colOffset: 3, destination, ref dst, ref pos);
            EnsureSpan(destination, ref dst, ref pos, 1);
            dst[pos++] = (byte)'}';
            itemCount++;
        }

        if (rc != raw.SQLITE_DONE) { return rc; }

        EnsureSpan(destination, ref dst, ref pos, 64);
        CopyBytes(dst, ref pos, "],\"total\":-1,\"limit\":"u8);
        if (!Utf8Formatter.TryFormat(limit, dst.Slice(pos), out var n)) { throw new UnreachableException(); }
        pos += n;
        CopyBytes(dst, ref pos, ",\"offset\":"u8);
        if (!Utf8Formatter.TryFormat(offset, dst.Slice(pos), out n)) { throw new UnreachableException(); }
        pos += n;
        if (lastKeys is not null && cursorPrefixUtf8 is not null) { QueryResponseJsonConverter.WriteNextCursorDirect(destination, ref dst, ref pos, cursorPrefixUtf8, lastKeys); }
        EnsureSpan(destination, ref dst, ref pos, 1);
        dst[pos++] = (byte)'}';
        destination.Advance(pos);
        return rc;
    }

    private static void WriteRowHeaderDirectUtf8(sqlite3_stmt stmt, nint pStmt, IBufferWriter<byte> destination, ref Span<byte> dst, ref int pos)
    {
        var idSpan = ColBlob(stmt, pStmt, 0);
        var createdSpan = ColBlob(stmt, pStmt, 1);
        var updatedSpan = ColBlob(stmt, pStmt, 2);
        if (!idSpan.ContainsAnyExcept(SafeJsonStringBytes))
        {
            EnsureSpan(destination, ref dst, ref pos, 113 + idSpan.Length);
            CopyBytes(dst, ref pos, "{\"id\":\""u8);
            CopyBytes(dst, ref pos, idSpan);
            CopyBytes(dst, ref pos, "\",\"createdAt\":"u8);
        }
        else
        {
            EnsureSpan(destination, ref dst, ref pos, 6);
            CopyBytes(dst, ref pos, "{\"id\":"u8);
            destination.Advance(pos);
            pos = 0;
            WriteEscapedStringValue(destination, idSpan);
            dst = destination.GetSpan(4096);
            CopyBytes(dst, ref pos, ",\"createdAt\":"u8);
        }

        var createdStart = pos;
        StoredDocumentJsonConverter.WriteStoredTimestampUtf8(createdSpan, ref dst, ref pos);
        var createdLen = pos - createdStart;
        CopyBytes(dst, ref pos, ",\"updatedAt\":"u8);
        if (updatedSpan.SequenceEqual(createdSpan)) { dst.Slice(createdStart, createdLen).CopyTo(dst.Slice(pos)); pos += createdLen; }
        else { StoredDocumentJsonConverter.WriteStoredTimestampUtf8(updatedSpan, ref dst, ref pos); }
        CopyBytes(dst, ref pos, ",\"data\":"u8);
    }

    private static void WriteHybridRowDataFallback(
        IReadOnlyList<FieldDefinition> fields, ReadOnlySpan<byte> extraSpan, sqlite3_stmt stmt, nint pStmt, IBufferWriter<byte> destination)
    {
        var dict = ReadTypedFieldsMaterialized(fields, stmt, pStmt, colOffset: 3);
        MergeJsonObjectUtf8(extraSpan, dict, overwrite: false);
        var writer = AcquireWriterFor(destination, out var temp);
        try { DocumentDataJsonConverter.WriteData(writer, dict); writer.Flush(); FlushTempIfNeeded(destination, temp); } finally { ReleaseWriterFor(writer, temp); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyBytes(Span<byte> dst, ref int pos, ReadOnlySpan<byte> src) { src.CopyTo(dst.Slice(pos)); pos += src.Length; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureSpan(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, int needed)
    {
        if (dst.Length - pos < needed) { if (pos > 0) { buffer.Advance(pos); pos = 0; } dst = buffer.GetSpan(Math.Max(needed, 4096)); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteNullField(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix)
    {
        EnsureSpan(buffer, ref dst, ref pos, prefix.Length + 4);
        CopyBytes(dst, ref pos, prefix);
        CopyBytes(dst, ref pos, "null"u8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteWholeField(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, long val)
    {
        EnsureSpan(buffer, ref dst, ref pos, prefix.Length + 21);
        CopyBytes(dst, ref pos, prefix);
        if (!Utf8Formatter.TryFormat(val, dst.Slice(pos), out var written)) { throw new UnreachableException(); }
        pos += written;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteBoolField(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, bool val)
    {
        ReadOnlySpan<byte> lit = val ? "true"u8 : "false"u8;
        EnsureSpan(buffer, ref dst, ref pos, prefix.Length + lit.Length);
        CopyBytes(dst, ref pos, prefix);
        CopyBytes(dst, ref pos, lit);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRealField(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, double val)
    {
        EnsureSpan(buffer, ref dst, ref pos, prefix.Length + 32);
        CopyBytes(dst, ref pos, prefix);
        if (double.IsFinite(val) && Utf8Formatter.TryFormat(val, dst.Slice(pos), out var written)) { pos += written; return; }
        buffer.Advance(pos);
        pos = 0;
        WriteFallbackDoubleValue(buffer, val);
        dst = buffer.GetSpan(4096);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FlushPrefix(IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix)
    {
        EnsureSpan(buffer, ref dst, ref pos, prefix.Length);
        prefix.CopyTo(dst.Slice(pos));
        buffer.Advance(pos + prefix.Length);
        pos = 0;
    }

    private static void WriteTypedFieldsDirect(CompiledFieldReadSpec[] specs, sqlite3_stmt stmt, nint pStmt, int colOffset, ArrayBufferWriter<byte> buffer)
    {
        var dst = buffer.GetSpan(512);
        var pos = 0;
        WriteTypedFieldsDirectCore(specs, stmt, pStmt, colOffset, buffer, ref dst, ref pos);
        buffer.Advance(pos);
    }

    private static void WriteTypedFieldsDirectCore(
        CompiledFieldReadSpec[] specs, sqlite3_stmt stmt, nint pStmt, int colOffset, IBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos)
    {
        EnsureSpan(buffer, ref dst, ref pos, 1);
        dst[pos++] = (byte)'{';
        for (var i = 0; i < specs.Length; i++)
        {
            ref readonly var spec = ref specs[i];
            var ordinal = colOffset + i;
            var prefix = spec.KeyPrefixUtf8;
            var fType = spec.Type;
            if (fType is FieldType.Text or FieldType.DateTime or FieldType.Ref)
            {
                var span = ColBlob(stmt, pStmt, ordinal);
                if (span.IsEmpty && !spec.Required && ColType(stmt, pStmt, ordinal) == raw.SQLITE_NULL) { WriteNullField(buffer, ref dst, ref pos, prefix); continue; }
                if (!span.ContainsAnyExcept(SafeJsonStringBytes))
                {
                    EnsureSpan(buffer, ref dst, ref pos, prefix.Length + span.Length + 2);
                    CopyBytes(dst, ref pos, prefix);
                    dst[pos++] = (byte)'"';
                    CopyBytes(dst, ref pos, span);
                    dst[pos++] = (byte)'"';
                    continue;
                }
                FlushPrefix(buffer, ref dst, ref pos, prefix);
                WriteEscapedStringValue(buffer, span);
                dst = buffer.GetSpan(4096);
                continue;
            }
            if (fType == FieldType.Json)
            {
                var span = ColBlob(stmt, pStmt, ordinal);
                if (span.IsEmpty && !spec.Required && ColType(stmt, pStmt, ordinal) == raw.SQLITE_NULL) { WriteNullField(buffer, ref dst, ref pos, prefix); }
                else { FlushPrefix(buffer, ref dst, ref pos, prefix); WriteJsonFieldValue(buffer, span); dst = buffer.GetSpan(4096); }
                continue;
            }
            if (!spec.Required && ColType(stmt, pStmt, ordinal) == raw.SQLITE_NULL) { WriteNullField(buffer, ref dst, ref pos, prefix); continue; }
            if (fType == FieldType.Whole) { WriteWholeField(buffer, ref dst, ref pos, prefix, ColInt64(stmt, pStmt, ordinal)); }
            else if (fType == FieldType.Bool) { WriteBoolField(buffer, ref dst, ref pos, prefix, ColInt64(stmt, pStmt, ordinal) != 0); }
            else if (fType == FieldType.Real) { WriteRealField(buffer, ref dst, ref pos, prefix, ColDouble(stmt, pStmt, ordinal)); }
            else { throw new UnreachableException(); }
        }
        EnsureSpan(buffer, ref dst, ref pos, 1);
        dst[pos++] = (byte)'}';
    }

    public static string EncodeCursorFast(byte[] cursorPrefixUtf8, object?[] values) => QueryResponseJsonConverter.EncodeCursorFast(cursorPrefixUtf8, values);

    private static Utf8JsonWriter AcquireWriterFor(IBufferWriter<byte> destination, out ArrayBufferWriter<byte>? temp)
    {
        if (destination is ArrayBufferWriter<byte> abw) { temp = null; return EngineJson.AcquireFastWriter(abw); }
        temp = EngineJson.AcquireBuffer();
        return EngineJson.AcquireFastWriter(temp);
    }

    private static void FlushTempIfNeeded(IBufferWriter<byte> destination, ArrayBufferWriter<byte>? temp)
    {
        if (temp is null) { return; }
        var span = temp.WrittenSpan;
        if (!span.IsEmpty) { span.CopyTo(destination.GetSpan(span.Length)); destination.Advance(span.Length); }
    }

    private static void ReleaseWriterFor(Utf8JsonWriter writer, ArrayBufferWriter<byte>? temp) { EngineJson.ReleaseFastWriter(writer); if (temp is not null) { EngineJson.ReleaseBuffer(temp); } }

    private static void WriteEscapedStringValue(IBufferWriter<byte> buffer, ReadOnlySpan<byte> span) { var w = AcquireWriterFor(buffer, out var t); try { w.WriteStringValue(span); w.Flush(); FlushTempIfNeeded(buffer, t); } finally { ReleaseWriterFor(w, t); } }

    private static void WriteEscapedStringValue(ArrayBufferWriter<byte> buffer, string text) { var w = EngineJson.AcquireFastWriter(buffer); try { w.WriteStringValue(text); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); } }

    private static void WriteJsonFieldValue(IBufferWriter<byte> buffer, ReadOnlySpan<byte> span) { var w = AcquireWriterFor(buffer, out var t); try { DocumentEngine.WriteRawJsonOrString(w, span); w.Flush(); FlushTempIfNeeded(buffer, t); } finally { ReleaseWriterFor(w, t); } }

    private static void WriteJsonFieldValue(ArrayBufferWriter<byte> buffer, string text) { var w = EngineJson.AcquireFastWriter(buffer); try { WriteRawJsonOrString(w, text); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); } }

    private static void WriteFallbackDoubleValue(IBufferWriter<byte> buffer, double value) { var w = AcquireWriterFor(buffer, out var t); try { w.WriteNumberValue(value); w.Flush(); FlushTempIfNeeded(buffer, t); } finally { ReleaseWriterFor(w, t); } }

    private static RawJsonDocumentData WriteTypedFieldsToRawJson(
        IReadOnlyList<FieldDefinition> fields, JsonEncodedText[]? encodedNames, sqlite3_stmt stmt, nint pStmt,
        int colOffset, ArrayBufferWriter<byte> buffer, Utf8JsonWriter writer)
    {
        buffer.ResetWrittenCount();
        writer.Reset(buffer);
        writer.WriteStartObject();

        var count = fields.Count;
        for (var i = 0; i < count; i++)
        {
            var field = fields[i];
            var ordinal = colOffset + i;
            var fType = field.Type;
            if (encodedNames is not null) { writer.WritePropertyName(encodedNames[i]); }
            else { writer.WritePropertyName(field.Name); }

            if (fType is FieldType.Text or FieldType.DateTime or FieldType.Ref or FieldType.Json)
            {
                var span = ColBlob(stmt, pStmt, ordinal);
                if (span.IsEmpty && ColType(stmt, pStmt, ordinal) == raw.SQLITE_NULL) { writer.WriteNullValue(); }
                else if (fType == FieldType.Json) { DocumentEngine.WriteRawJsonOrString(writer, span); }
                else { writer.WriteStringValue(span); }
                continue;
            }
            if (ColType(stmt, pStmt, ordinal) == raw.SQLITE_NULL) { writer.WriteNullValue(); continue; }
            if (fType == FieldType.Bool) { writer.WriteBooleanValue(ColInt64(stmt, pStmt, ordinal) != 0); }
            else if (fType == FieldType.Whole) { writer.WriteNumberValue(ColInt64(stmt, pStmt, ordinal)); }
            else if (fType == FieldType.Real) { writer.WriteNumberValue(ColDouble(stmt, pStmt, ordinal)); }
            else { throw new UnreachableException(); }
        }

        writer.WriteEndObject();
        writer.Flush();
        return new RawJsonDocumentData(buffer.WrittenSpan.ToArray());
    }

    private static Dictionary<string, JsonElement> ReadTypedFieldsMaterialized(IReadOnlyList<FieldDefinition> fields, sqlite3_stmt stmt, nint pStmt, int colOffset)
    {
        var count = fields.Count;
        var data = new Dictionary<string, JsonElement>(count + 2, StringComparer.Ordinal);
        if (count == 0) { return data; }

        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            var rawData = WriteTypedFieldsToRawJson(fields, encodedNames: null, stmt, pStmt, colOffset, buffer, writer);
            var root = EngineJson.ParseStandalone(rawData.Utf8Json);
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
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return string.IsNullOrEmpty(prepared.FullDataJson) || prepared.FullDataJson == "{}"
                ? RawJsonDocumentData.Empty
                : new RawJsonDocumentData(Encoding.UTF8.GetBytes(prepared.FullDataJson));
        }

        var fields = schema.Fields;
        var fieldCount = fields.Count;
        var isHybrid = schema.Mode == CollectionMode.Hybrid;
        var hasExtrasDict = isHybrid && prepared.Extras is { Count: > 0 };
        var hasRawExtras = isHybrid && !hasExtrasDict && !string.IsNullOrEmpty(prepared.ExtraJson) && prepared.ExtraJson != "{}";
        if (fieldCount == 0 && !hasExtrasDict && !hasRawExtras) { return RawJsonDocumentData.Empty; }

        if (!hasExtrasDict && !hasRawExtras && fieldCount > 0) { return BuildRawJsonForPreparedDirect(compiled, prepared); }

        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            writer.WriteStartObject();
            var encodedNames = compiled.EncodedFieldNames;
            var colValues = prepared.ColumnValues;
            for (var i = 0; i < fieldCount; i++)
            {
                var field = fields[i];
                writer.WritePropertyName(encodedNames[i]);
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

            if (hasExtrasDict)
            {
                foreach (var kvp in prepared.Extras!) { if (!compiled.FieldMap.ContainsKey(kvp.Key)) { writer.WritePropertyName(kvp.Key); kvp.Value.WriteTo(writer); } }
            }
            else if (hasRawExtras) { DocumentEngine.WriteRawExtraProperties(writer, Encoding.UTF8.GetBytes(prepared.ExtraJson), compiled.FieldMap, whitelist: null); }

            writer.WriteEndObject();
            writer.Flush();
            return new RawJsonDocumentData(buffer.WrittenSpan.ToArray());
        }
        finally { EngineJson.ReleaseFastWriter(writer); EngineJson.ReleaseBuffer(buffer); }
    }

    private static RawJsonDocumentData BuildRawJsonForPreparedDirect(CompiledCollection compiled, PreparedDocument prepared)
    {
        var specs = compiled.FieldReadSpecs;
        var fields = compiled.Schema.Fields;
        var colValues = prepared.ColumnValues;
        var buffer = EngineJson.AcquireBuffer();
        try
        {
            var dst = buffer.GetSpan(512);
            dst[0] = (byte)'{';
            var pos = 1;
            for (var i = 0; i < specs.Length; i++)
            {
                ref readonly var spec = ref specs[i];
                var prefix = spec.KeyPrefixUtf8;
                var val = colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(fields[i].Name);
                if (val is null) { WriteNullField(buffer, ref dst, ref pos, prefix); continue; }
                var fType = spec.Type;
                if (fType is FieldType.Text or FieldType.DateTime or FieldType.Ref)
                {
                    var text = (string)val;
                    var chars = text.AsSpan();
                    if (!chars.ContainsAnyExcept(SafeJsonStringChars))
                    {
                        EnsureSpan(buffer, ref dst, ref pos, prefix.Length + chars.Length + 2);
                        CopyBytes(dst, ref pos, prefix);
                        dst[pos++] = (byte)'"';
                        if (!chars.IsEmpty) { Ascii.FromUtf16(chars, dst.Slice(pos, chars.Length), out _); pos += chars.Length; }
                        dst[pos++] = (byte)'"';
                        continue;
                    }
                    FlushPrefix(buffer, ref dst, ref pos, prefix);
                    WriteEscapedStringValue(buffer, text);
                    dst = buffer.GetSpan(512);
                }
                else if (fType == FieldType.Whole) { WriteWholeField(buffer, ref dst, ref pos, prefix, (long)val); }
                else if (fType == FieldType.Bool) { WriteBoolField(buffer, ref dst, ref pos, prefix, (long)val != 0); }
                else if (fType == FieldType.Real) { WriteRealField(buffer, ref dst, ref pos, prefix, (double)val); }
                else if (fType == FieldType.Json) { FlushPrefix(buffer, ref dst, ref pos, prefix); WriteJsonFieldValue(buffer, (string)val); dst = buffer.GetSpan(512); }
                else { throw new UnreachableException(); }
            }
            EnsureSpan(buffer, ref dst, ref pos, 1);
            dst[pos++] = (byte)'}';
            buffer.Advance(pos);
            return new RawJsonDocumentData(buffer.WrittenSpan.ToArray());
        }
        finally { EngineJson.ReleaseBuffer(buffer); }
    }

    private static void WriteRawJsonOrString(Utf8JsonWriter writer, string text)
    {
        if (text.Length == 0) { writer.WriteStringValue(text); return; }
        try { writer.WriteRawValue(text, skipInputValidation: false); }
        catch (JsonException) { writer.WriteStringValue(text); }
    }
}
