using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Schema;

internal readonly struct SimpleScalarValue(byte kind, long intValue, double doubleValue, JsonElement jsonValue = default)
{
    public const byte NullKind = 0;
    public const byte TextKind = 1;
    public const byte Int64Kind = 2;
    public const byte DoubleKind = 3;
    public const byte BoolKind = 4;

    public readonly byte Kind = kind;
    public readonly long IntValue = intValue;
    public readonly double DoubleValue = doubleValue;
    public readonly JsonElement JsonValue = jsonValue;

    public string? TextValue => Kind == TextKind ? JsonValue.GetString() ?? string.Empty : null;

    public static bool TryFromJson(JsonElement? maybeValue, out SimpleScalarValue value)
    {
        if (maybeValue is { } elem)
        {
            if (elem.ValueKind == JsonValueKind.String) { value = new SimpleScalarValue(TextKind, 0, 0, elem); return true; }
            if (elem.ValueKind is JsonValueKind.True or JsonValueKind.False) { value = new SimpleScalarValue(Int64Kind, elem.ValueKind == JsonValueKind.True ? 1L : 0L, 0); return true; }
            if (elem.ValueKind == JsonValueKind.Number)
            {
                if (elem.TryGetInt64(out var intVal)) { value = new SimpleScalarValue(Int64Kind, intVal, 0); return true; }
                if (elem.TryGetDouble(out var doubleVal) && double.IsFinite(doubleVal)) { value = new SimpleScalarValue(DoubleKind, 0, doubleVal); return true; }
            }
        }
        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void BindNative(nint pStmt, int paramIndex, Span<byte> scratch, ref int scratchOffset)
    {
        if (Kind == TextKind)
        {
            var raw = JsonMarshal.GetRawUtf8Value(JsonValue);
            if (raw.Length >= 2 && raw[0] == (byte)'"' && raw[^1] == (byte)'"')
            {
                var inner = raw[1..^1];
                if (!inner.Contains((byte)'\\'))
                {
                    if (inner.Length <= scratch.Length - scratchOffset) { var dest = scratch.Slice(scratchOffset, inner.Length); inner.CopyTo(dest); scratchOffset += inner.Length; _ = NativeSqlite.BindUtf8Static(pStmt, paramIndex, dest); return; }
                    _ = NativeSqlite.BindUtf8(pStmt, paramIndex, inner); return;
                }
            }
            _ = NativeSqlite.BindText(pStmt, paramIndex, JsonValue.GetString() ?? string.Empty);
        }
        else if (Kind == Int64Kind) { _ = NativeSqlite.BindInt64(pStmt, paramIndex, IntValue); }
        else if (Kind == DoubleKind) { _ = NativeSqlite.BindDouble(pStmt, paramIndex, DoubleValue); }
        else if (Kind == BoolKind) { _ = NativeSqlite.BindInt64(pStmt, paramIndex, IntValue != 0 ? 1L : 0L); }
        else { _ = NativeSqlite.BindNull(pStmt, paramIndex); }
    }
}

internal readonly struct CompiledFieldReadSpec(FieldType type, bool required, JsonEncodedText encodedName, byte[] keyPrefixUtf8)
{
    public readonly FieldType Type = type;
    public readonly bool Required = required;
    public readonly JsonEncodedText EncodedName = encodedName;
    public readonly byte[] KeyPrefixUtf8 = keyPrefixUtf8;
}

internal readonly record struct SimpleQueryPlanKey(int Field0, int Field1, int Field2, int Field3, int Sort0, int Sort1, uint Flags, bool IncludeTotal);

internal sealed class CompiledSimpleQueryPlan(
    SimpleQueryPlanKey key, string sql, SortKey[] keys, int keyOrdinal, int keyCount, int[]? keyColumnOrdinals,
    byte[] cursorPrefixUtf8, int limitParamIndex, int offsetParamIndex)
{
    internal SimpleQueryPlanKey Key { get; } = key;
    public string Sql { get; } = sql;
    public SortKey[] Keys { get; } = keys;
    public int KeyOrdinal { get; } = keyOrdinal;
    public int KeyCount { get; } = keyCount;
    public int[]? KeyColumnOrdinals { get; } = keyColumnOrdinals;
    public int? TotalOrdinal { get; } = key.IncludeTotal ? keyOrdinal + (keyColumnOrdinals is null ? keyCount : 0) : null;
    public byte[] CursorPrefixUtf8 { get; } = cursorPrefixUtf8;
    public int LimitParamIndex { get; } = limitParamIndex;
    public int OffsetParamIndex { get; } = offsetParamIndex;
}

internal readonly record struct SimpleAggregateFilterKey(int Count, int F0, int F1, int F2, int F3, uint OpFlags);

internal sealed class CompiledSimpleAggregatePlan(
    string sql, string[] outputNames, byte[][] keyPrefixesUtf8, bool[] isBool, string[] groupBy, AggregateMetric[] metrics, SimpleAggregateFilterKey filterKey)
{
    private readonly string[] _groupBy = groupBy;
    private readonly AggregateMetric[] _metrics = metrics;
    private readonly SimpleAggregateFilterKey _filterKey = filterKey;
    private readonly bool _isDefaultCount = metrics.Length == 1
        && metrics[0].Function == AggregateFunction.Count
        && metrics[0].Field is null
        && string.Equals(metrics[0].As, "count", StringComparison.Ordinal);

    public string Sql { get; } = sql;
    public string[] OutputNames { get; } = outputNames;
    public byte[][] KeyPrefixesUtf8 { get; } = keyPrefixesUtf8;
    public bool[] IsBool { get; } = isBool;

    internal bool Matches(IReadOnlyList<string>? groupBy, IReadOnlyList<AggregateMetric>? metrics, in SimpleAggregateFilterKey filterKey)
    {
        if (_filterKey != filterKey) { return false; }
        var gCount = groupBy?.Count ?? 0;
        if (gCount != _groupBy.Length) { return false; }
        for (var i = 0; i < gCount; i++) { if (!string.Equals(groupBy![i], _groupBy[i], StringComparison.Ordinal)) { return false; } }
        if (metrics is null || metrics.Count == 0) { return _isDefaultCount; }
        if (metrics.Count != _metrics.Length) { return false; }
        for (var i = 0; i < metrics.Count; i++)
        {
            var m = metrics[i];
            var c = _metrics[i];
            if (m is null || m.Function != c.Function || !string.Equals(m.As, c.As, StringComparison.Ordinal)) { return false; }
            if (m.Function == AggregateFunction.Count && c.Field is null) { if (!string.IsNullOrEmpty(m.Field)) { return false; } }
            else if (!string.Equals(m.Field, c.Field, StringComparison.Ordinal)) { return false; }
        }
        return true;
    }
}
