using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;

namespace TerraScale.Engine.Storage;

internal static partial class QueryCompiler
{
    private const string LocalFormat = "'%Y-%m-%dT%H:%M:%S'";

    private static readonly ConcurrentDictionary<string, ZoneTable> ZoneTables = new(StringComparer.Ordinal);

    private sealed record ZoneTable(string[] Starts, int[] Offsets);

    private readonly record struct TimeZoneSpec(int FixedSeconds, ZoneTable? Table);

    private static bool IsConstantArg(ExprFunction function, int index) => (function, index) switch
    {
        (ExprFunction.Round, 1) => true,
        (ExprFunction.Year or ExprFunction.Month or ExprFunction.Day or ExprFunction.Hour or ExprFunction.Minute or ExprFunction.Weekday, 1) => true,
        (ExprFunction.DateTrunc, 1 or 2) => true,
        (ExprFunction.DateAdd or ExprFunction.DateDiff, 2) => true,
        _ => false,
    };

    private static string? ConstantText(ExprNode node) =>
        node is { Kind: ExprKind.Value, Value: { ValueKind: JsonValueKind.String } value } ? value.GetString() : null;

    private static ExprOutcome ResolveZone(IReadOnlyList<ExprNode> args, int index, string path, ExprScope scope, out TimeZoneSpec zone)
    {
        zone = new TimeZoneSpec(0, null);
        if (args.Count <= index)
        {
            return new CompiledExpr(string.Empty, ExprType.Null);
        }
        var name = ConstantText(args[index])?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return ExprError($"{path}.args[{index}]", "The time zone must be a text value such as \"UTC\", \"+03:00\" or \"America/Sao_Paulo\".");
        }
        if (name is "UTC" or "Z" or "+00:00" or "-00:00")
        {
            return new CompiledExpr(string.Empty, ExprType.Null);
        }
        if (name.Length == 6 && name[0] is '+' or '-' && name[3] == ':'
            && int.TryParse(name.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            && int.TryParse(name.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            && hours <= 14 && minutes < 60)
        {
            var seconds = (hours * 3600) + (minutes * 60);
            zone = new TimeZoneSpec(name[0] == '-' ? -seconds : seconds, null);
            return new CompiledExpr(string.Empty, ExprType.Null);
        }
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(name, out var info))
        {
            return ExprError($"{path}.args[{index}]", $"Unknown time zone '{name}'; use an IANA name such as \"Europe/Lisbon\" or an offset such as \"-03:00\".");
        }
        scope.Counter.UsesZone = true;
        zone = new TimeZoneSpec(0, ZoneTables.GetOrAdd(info.Id, static (_, tz) => BuildZoneTable(tz), info));
        return new CompiledExpr(string.Empty, ExprType.Null);
    }

    private static ZoneTable BuildZoneTable(TimeZoneInfo zone)
    {
        var starts = new List<string>();
        var offsets = new List<int>();
        var day = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var current = (int)zone.GetUtcOffset(day).TotalSeconds;
        offsets.Add(current);
        while (day < end)
        {
            var next = day.AddDays(1);
            var offset = (int)zone.GetUtcOffset(next).TotalSeconds;
            if (offset != current)
            {
                var lo = day;
                var hi = next;
                while ((hi - lo).TotalSeconds > 1)
                {
                    var mid = lo.AddSeconds(Math.Floor((hi - lo).TotalSeconds / 2));
                    if ((int)zone.GetUtcOffset(mid).TotalSeconds == current)
                    {
                        lo = mid;
                    }
                    else
                    {
                        hi = mid;
                    }
                }
                starts.Add(hi.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
                offsets.Add(offset);
                current = offset;
            }
            day = next;
        }
        return new ZoneTable([.. starts], [.. offsets]);
    }

    private static string OffsetSql(TimeZoneSpec zone, string utc)
    {
        if (zone.Table is not { } table)
        {
            return zone.FixedSeconds.ToString(CultureInfo.InvariantCulture);
        }
        var sb = new StringBuilder();
        AppendOffsetTree(sb, table, utc, 0, table.Offsets.Length - 1);
        return sb.ToString();
    }

    private static void AppendOffsetTree(StringBuilder sb, ZoneTable table, string utc, int lo, int hi)
    {
        if (lo == hi)
        {
            sb.Append(table.Offsets[lo].ToString(CultureInfo.InvariantCulture));
            return;
        }
        var mid = (lo + hi + 1) / 2;
        sb.Append("CASE WHEN ").Append(utc).Append(" < '").Append(table.Starts[mid - 1]).Append("' THEN ");
        AppendOffsetTree(sb, table, utc, lo, mid - 1);
        sb.Append(" ELSE ");
        AppendOffsetTree(sb, table, utc, mid, hi);
        sb.Append(" END");
    }

    private static string Shift(string local, string seconds) =>
        $"strftime({LocalFormat}, {local}, printf('%+d seconds', {seconds}))";

    private static string LocalSql(TimeZoneSpec zone, string utc) =>
        zone is { Table: null, FixedSeconds: 0 } ? utc : Shift(utc, OffsetSql(zone, utc));

    private static string InUtcParts(string source, Func<string, string> body) =>
        $"(SELECT {body("_xs")} FROM (SELECT substr({source}, 1, 19) AS _xs))";

    private static ExprOutcome CompileDatePart(ExprFunction function, CompiledExpr[] compiled, IReadOnlyList<ExprNode> args, string path, ExprScope scope)
    {
        var op = function.ToString();
        if (AsDateTime(compiled[0], $"{path}.args[0]", op, scope) is not CompiledExpr dt)
        {
            return ErrorOf(AsDateTime(compiled[0], $"{path}.args[0]", op, scope));
        }
        if (ResolveZone(args, 1, path, scope, out var zone) is QueryCompileError zoneError)
        {
            return zoneError;
        }
        var format = function switch
        {
            ExprFunction.Year => "%Y",
            ExprFunction.Month => "%m",
            ExprFunction.Day => "%d",
            ExprFunction.Hour => "%H",
            ExprFunction.Minute => "%M",
            ExprFunction.Weekday => "%w",
            _ => throw new UnreachableException(),
        };
        string Part(string utc)
        {
            var value = $"CAST(strftime('{format}', {LocalSql(zone, utc)}) AS INTEGER)";
            return function == ExprFunction.Weekday ? $"(({value} + 6) % 7 + 1)" : value;
        }
        var sql = zone.Table is null ? Part($"substr({dt.Sql}, 1, 19)") : InUtcParts(dt.Sql, Part);
        return new CompiledExpr(sql, ExprType.Whole);
    }

    private static ExprOutcome CompileDateTrunc(CompiledExpr[] compiled, IReadOnlyList<ExprNode> args, string path, ExprScope scope)
    {
        if (AsDateTime(compiled[0], $"{path}.args[0]", "DateTrunc", scope) is not CompiledExpr dt)
        {
            return ErrorOf(AsDateTime(compiled[0], $"{path}.args[0]", "DateTrunc", scope));
        }
        var unit = ConstantText(args[1])?.Trim().ToLowerInvariant();
        string Truncate(string local) => unit switch
        {
            "year" => $"strftime('%Y-01-01T00:00:00', {local})",
            "month" => $"strftime('%Y-%m-01T00:00:00', {local})",
            "week" => $"strftime('%Y-%m-%dT00:00:00', {local}, '-6 days', 'weekday 1')",
            "day" => $"strftime('%Y-%m-%dT00:00:00', {local})",
            "hour" => $"strftime('%Y-%m-%dT%H:00:00', {local})",
            "minute" => $"strftime('%Y-%m-%dT%H:%M:00', {local})",
            _ => string.Empty,
        };
        if (Truncate("x").Length == 0)
        {
            return ExprError($"{path}.args[1]", "DateTrunc takes the unit as text: year, month, week, day, hour or minute.");
        }
        if (ResolveZone(args, 2, path, scope, out var zone) is QueryCompileError zoneError)
        {
            return zoneError;
        }

        string body;
        if (zone.Table is null)
        {
            var back = (-zone.FixedSeconds).ToString(CultureInfo.InvariantCulture);
            body = InUtcParts(dt.Sql, s =>
            {
                var truncated = Truncate(LocalSql(zone, s));
                return zone.FixedSeconds == 0 ? truncated : Shift(truncated, back);
            });
        }
        else
        {
            var local = InUtcParts(dt.Sql, s => Truncate(LocalSql(zone, s)));
            body = $"(SELECT {Shift("_xt", $"-({OffsetSql(zone, "_xu")})")} FROM (SELECT _xt, {Shift("_xt", $"-({OffsetSql(zone, "_xt")})")} AS _xu FROM (SELECT {local} AS _xt)))";
        }
        return new CompiledExpr($"({body} || '.0000000Z')", ExprType.DateTime);
    }

    private static ExprOutcome CompileDateAdd(CompiledExpr[] compiled, IReadOnlyList<ExprNode> args, string path, ExprScope scope)
    {
        if (AsDateTime(compiled[0], $"{path}.args[0]", "DateAdd", scope) is not CompiledExpr dt)
        {
            return ErrorOf(AsDateTime(compiled[0], $"{path}.args[0]", "DateAdd", scope));
        }
        if (AsWhole(compiled[1], $"{path}.args[1]", "DateAdd") is not CompiledExpr amount)
        {
            return ErrorOf(AsWhole(compiled[1], $"{path}.args[1]", "DateAdd"));
        }
        var unit = ConstantText(args[2])?.Trim().ToLowerInvariant();
        var modifier = unit switch
        {
            "second" => "printf('%+d seconds', _xn)",
            "minute" => "printf('%+d seconds', _xn * 60)",
            "hour" => "printf('%+d seconds', _xn * 3600)",
            "day" => "printf('%+d days', _xn)",
            "week" => "printf('%+d days', _xn * 7)",
            "month" => "printf('%+d months', _xn), 'floor'",
            "year" => "printf('%+d years', _xn), 'floor'",
            _ => null,
        };
        if (modifier is null)
        {
            return ExprError($"{path}.args[2]", "DateAdd takes the unit as text: second, minute, hour, day, week, month or year.");
        }
        return new CompiledExpr(
            $"(SELECT CASE WHEN abs(_xn) > 100000000000 THEN {OverflowSql} ELSE strftime({LocalFormat}, substr(_xd, 1, 19), {modifier}) || substr(_xd, 20) END FROM (SELECT {dt.Sql} AS _xd, {amount.Sql} AS _xn))",
            ExprType.DateTime);
    }

    private static ExprOutcome CompileDateDiff(CompiledExpr[] compiled, IReadOnlyList<ExprNode> args, string path, ExprScope scope)
    {
        if (AsDateTime(compiled[0], $"{path}.args[0]", "DateDiff", scope) is not CompiledExpr from)
        {
            return ErrorOf(AsDateTime(compiled[0], $"{path}.args[0]", "DateDiff", scope));
        }
        if (AsDateTime(compiled[1], $"{path}.args[1]", "DateDiff", scope) is not CompiledExpr to)
        {
            return ErrorOf(AsDateTime(compiled[1], $"{path}.args[1]", "DateDiff", scope));
        }
        var unit = ConstantText(args[2])?.Trim().ToLowerInvariant();
        var divisor = unit switch
        {
            "second" => 1,
            "minute" => 60,
            "hour" => 3600,
            "day" => 86400,
            "week" => 604800,
            "month" or "year" => 0,
            _ => -1,
        };
        if (divisor < 0)
        {
            return ExprError($"{path}.args[2]", "DateDiff takes the unit as text: second, minute, hour, day, week, month or year.");
        }
        var pair = $"(SELECT substr({from.Sql}, 1, 19) AS _xa, substr({to.Sql}, 1, 19) AS _xb)";
        if (divisor > 0)
        {
            var seconds = "(unixepoch(_xb) - unixepoch(_xa))";
            return new CompiledExpr($"(SELECT {(divisor == 1 ? seconds : $"{seconds} / {divisor}")} FROM {pair})", ExprType.Whole);
        }
        const string monthIndex = "(CAST(substr({0}, 1, 4) AS INTEGER) * 12 + CAST(substr({0}, 6, 2) AS INTEGER))";
        var months = $"({string.Format(CultureInfo.InvariantCulture, monthIndex, "_xb")} - {string.Format(CultureInfo.InvariantCulture, monthIndex, "_xa")})";
        var full = "(_xm - CASE WHEN _xm > 0 AND substr(_xb, 9) < substr(_xa, 9) THEN 1 WHEN _xm < 0 AND substr(_xb, 9) > substr(_xa, 9) THEN -1 ELSE 0 END)";
        var result = unit == "year" ? $"({full} / 12)" : full;
        return new CompiledExpr(
            $"(SELECT CASE WHEN _xa IS NULL OR _xb IS NULL THEN NULL ELSE {result} END FROM (SELECT _xa, _xb, {months} AS _xm FROM {pair}))",
            ExprType.Whole);
    }
}
