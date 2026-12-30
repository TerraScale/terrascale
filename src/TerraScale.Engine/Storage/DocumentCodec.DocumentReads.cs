using System.Buffers;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal sealed class CompiledDocumentProjection(
    string[] fields, ProjectedSelectPlan plan, string sql, CompiledFieldReadSpec[] specs)
{
    public ProjectedSelectPlan Plan { get; } = plan;
    public string Sql { get; } = sql;
    public CompiledFieldReadSpec[] Specs { get; } = specs;
    public string[]? ExtraFields { get; } = plan.ExtraWhitelist is { Count: > 0 and <= DocumentCodec.MaxDirectSelectFields } extras
        ? [.. extras] : null;

    public bool Matches(IReadOnlyList<string> select)
    {
        if (fields.Length != select.Count) { return false; }
        for (var i = 0; i < fields.Length; i++)
        {
            if (!string.Equals(fields[i], select[i], StringComparison.Ordinal)) { return false; }
        }
        return true;
    }
}

internal static partial class DocumentCodec
{
    internal const int MaxDirectSelectFields = 8;

    internal static string SelectByIdSql(CompiledCollection compiled, ProjectedSelectPlan? projection)
    {
        if (projection is null || projection is { Mode: CollectionMode.Schemaless, ExtraWhitelist.Count: > 0 })
        {
            return compiled.SelectByIdPositionalSql;
        }

        return $"SELECT {BuildProjectedSelectColumns(projection, "t0")} FROM {compiled.QuotedTable} t0 WHERE t0.id = ?1 LIMIT 1;";
    }

    internal static CompiledDocumentProjection CompileDocumentProjection(CompiledCollection compiled, IReadOnlyList<string> select)
    {
        var last = Volatile.Read(ref compiled.LastDocumentProjection);
        if (last is not null && last.Matches(select)) { return last; }

        var recent = Volatile.Read(ref compiled.RecentDocumentProjections);
        if (recent is not null)
        {
            for (var i = 0; i < recent.Length; i++)
            {
                var candidate = Volatile.Read(ref recent[i]);
                if (candidate is not null && !ReferenceEquals(candidate, last) && candidate.Matches(select))
                {
                    Volatile.Write(ref compiled.LastDocumentProjection, candidate);
                    return candidate;
                }
            }
        }

        var plan = DocumentEngine.ResolveProjection(compiled, compiled.Schema, select, includes: null, schemas: null)!;
        var cache = select.Count <= MaxDirectSelectFields && select.All(static name => name.Length <= 128);
        var projection = new CompiledDocumentProjection(cache ? [.. select] : [], plan,
            SelectByIdSql(compiled, plan), ProjectReadSpecs(compiled, plan.TypedFields));
        if (cache)
        {
            recent ??= LazyInitializer.EnsureInitialized(ref compiled.RecentDocumentProjections, static () => new CompiledDocumentProjection?[4]);
            var slot = Interlocked.Increment(ref compiled.NextDocumentProjection) & (recent.Length - 1);
            Volatile.Write(ref recent[slot], projection);
            Volatile.Write(ref compiled.LastDocumentProjection, projection);
        }
        return projection;
    }

    internal static void WriteDocumentById(
        CompiledCollection compiled, CompiledDocumentProjection? projection, sqlite3_stmt stmt, nint pStmt,
        ReadOnlySpan<byte> idUtf8, IBufferWriter<byte> destination)
    {
        if (pStmt != 0 && TryWriteRowDirectUtf8WithKnownId(compiled, projection, pStmt, idUtf8, destination))
        {
            return;
        }

        var document = projection is null ? ReadRowRaw(compiled, stmt, pStmt) : ReadProjectedRowRaw(projection.Plan, stmt, pStmt);
        StoredDocumentJsonConverter.WriteDocumentUtf8(destination, document);
    }

    internal static bool TryWriteRowDirectUtf8(CompiledCollection compiled, nint pStmt, IBufferWriter<byte> destination)
    {
        if (pStmt == 0) { return false; }
        var id = NativeSqlite.ColumnBlobSpan(pStmt, 0);
        return !id.ContainsAnyExcept(StoredDocumentJsonConverter.SafeJsonStringBytes)
            && TryWriteRowDirectUtf8WithKnownId(compiled, null, pStmt, id, destination);
    }

    private static bool TryWriteRowDirectUtf8WithKnownId(
        CompiledCollection compiled, CompiledDocumentProjection? projection, nint pStmt,
        ReadOnlySpan<byte> id, IBufferWriter<byte> destination)
    {
        var specs = projection?.Specs ?? compiled.FieldReadSpecs;
        var mode = compiled.Schema.Mode;
        if (projection is null && mode == CollectionMode.Schemaless)
        {
            var data = NativeSqlite.ColumnBlobSpan(pStmt, 3);
            if (data.IsEmpty) { data = "{}"u8; }
            var output = destination.GetSpan(128 + id.Length + data.Length);
            var written = 0;
            WriteSafeRowHeaderDirectUtf8(id, NativeSqlite.ColumnBlobSpan(pStmt, 1), NativeSqlite.ColumnBlobSpan(pStmt, 2),
                false, destination, ref output, ref written);
            CopyBytes(output, ref written, data);
            output[written++] = (byte)'}';
            destination.Advance(written);
            return true;
        }

        if (projection is null && mode == CollectionMode.Hybrid && !IsEmptyJsonObject(NativeSqlite.ColumnBlobSpan(pStmt, 3 + specs.Length)))
        {
            return false;
        }
        if (projection?.Plan.ExtraWhitelist is { Count: > MaxDirectSelectFields }) { return false; }

        var dst = destination.GetSpan(1024);
        var pos = 0;
        WriteSafeRowHeaderDirectUtf8(id, NativeSqlite.ColumnBlobSpan(pStmt, 1), NativeSqlite.ColumnBlobSpan(pStmt, 2),
            true, destination, ref dst, ref pos);
        WriteTypedFieldsDirectBodyNative(specs, pStmt, 3, destination, ref dst, ref pos);
        if (projection?.ExtraFields is { } fields)
        {
            var data = NativeSqlite.ColumnBlobSpan(pStmt, 3 + specs.Length);
            var reader = new Utf8JsonReader(data);
            var pending = IsEmptyJsonObject(data) ? 0 : (1 << fields.Length) - 1;
            var comma = specs.Length != 0;
            while (pending != 0 && NextSelectedProperty(ref reader, fields, ref pending) is { } range)
            {
                var property = data[range];
                EnsureSpan(destination, ref dst, ref pos, property.Length + 3);
                if (comma) { dst[pos++] = (byte)','; }
                CopyBytes(dst, ref pos, property);
                comma = true;
            }
        }
        EnsureSpan(destination, ref dst, ref pos, 2);
        dst[pos++] = (byte)'}';
        dst[pos++] = (byte)'}';
        destination.Advance(pos);
        return true;
    }

    private static RawJsonDocumentData ReadSelectedProperty(ReadOnlySpan<byte> data, string field)
    {
        var reader = new Utf8JsonReader(data);
        var pending = 1;
        if (NextSelectedProperty(ref reader, [field], ref pending) is not { } range) { return RawJsonDocumentData.Empty; }
        var property = data[range];
        var json = GC.AllocateUninitializedArray<byte>(property.Length + 2);
        json[0] = (byte)'{';
        property.CopyTo(json.AsSpan(1));
        json[^1] = (byte)'}';
        return new RawJsonDocumentData(json);
    }

    private static Range? NextSelectedProperty(ref Utf8JsonReader reader, scoped ReadOnlySpan<string> fields, ref int pending)
    {
        try
        {
            if (reader.TokenType == JsonTokenType.None && (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)) { return null; }
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var start = (int)reader.TokenStartIndex;
                for (var i = 0; i < fields.Length; i++)
                {
                    if ((pending & (1 << i)) == 0 || !reader.ValueTextEquals(fields[i])) { continue; }
                    reader.Skip();
                    pending &= ~(1 << i);
                    return start..(int)reader.BytesConsumed;
                }
                reader.Skip();
            }
        }
        catch (JsonException) { }
        return null;
    }
}
