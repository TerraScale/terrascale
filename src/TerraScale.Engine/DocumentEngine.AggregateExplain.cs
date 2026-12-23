using System.Buffers;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string ReadsDocumentsMessage =
        "This aggregate reads every matching document, because no index holds all the fields it uses. An index whose fields are the filtered fields followed by the aggregated fields lets it read the index only.";

    private const string ScansCollectionMessage =
        "This aggregate reads the whole collection, because no index starts with the fields it filters on. Create an index whose first fields are the filtered fields.";

    private const string CoveringSummary = "This aggregate reads only the index, which holds every field it uses.";

    private const string UnfilteredSummary = "This aggregate reads every document, because it has no filter.";

    private const string IndexedSummary = "This aggregate uses the index to find the documents it reads.";

    internal const string EmptySummary = "This database has no documents yet, so the aggregate reads nothing.";

    private static AggregateResponse AttachExplain(
        sqlite3 db, CollectionDefinition schema, AggregateRequest request, string sql, AggregateResponse answered)
    {
        var details = ReadQueryPlan(db, sql);
        return answered with { Plan = ExplainFromPlan(schema, request, details) };
    }

    private static List<string> ReadQueryPlan(sqlite3 db, string sql)
    {
        var details = new List<string>(4);
        if (raw.sqlite3_prepare_v2(db, string.Concat("EXPLAIN QUERY PLAN ", sql), out var stmt) != raw.SQLITE_OK)
        {
            stmt?.Dispose();
            return details;
        }
        using (stmt)
        {
            while (raw.sqlite3_step(stmt) == raw.SQLITE_ROW)
            {
                details.Add(raw.sqlite3_column_text(stmt, 3).utf8_to_string() ?? string.Empty);
            }
        }
        return details;
    }

    internal static ReadPlan ExplainFromPlan(CollectionDefinition schema, AggregateRequest request, IReadOnlyList<string> details)
    {
        var access = ReadPlan.ScanAccess;
        string? index = null;
        var covering = false;
        var sorted = false;
        foreach (var detail in details)
        {
            if (detail.Contains("TEMP B-TREE FOR GROUP BY", StringComparison.Ordinal)) { sorted = true; continue; }
            var isSearch = detail.StartsWith("SEARCH t0", StringComparison.Ordinal);
            if (!isSearch && !detail.StartsWith("SCAN t0", StringComparison.Ordinal)) { continue; }
            covering = detail.Contains("COVERING INDEX", StringComparison.Ordinal);
            var name = IndexNameInPlan(detail);
            if (detail.Contains("PRIMARY KEY", StringComparison.Ordinal) || (name is not null && name.StartsWith("sqlite_autoindex_", StringComparison.Ordinal)))
            {
                access = ReadPlan.IdAccess;
                index = "id";
            }
            else
            {
                access = name is null ? ReadPlan.ScanAccess : isSearch ? ReadPlan.IndexSearchAccess : ReadPlan.IndexScanAccess;
                index = name is null ? null : PublicIndexName(schema.Name, name);
            }
        }
        var readsFields = request.Metrics is { } metrics && metrics.Any(m => !string.IsNullOrEmpty(m.Field));
        var (warning, message) = request.Where is not null && !covering && (access is ReadPlan.ScanAccess or ReadPlan.IndexScanAccess)
            ? (ReadPlan.ScansCollectionWarning, ScansCollectionMessage)
            : readsFields && !covering
                ? (ReadPlan.ReadsDocumentsWarning, ReadsDocumentsMessage)
                : ((string?)null, covering ? CoveringSummary : access == ReadPlan.ScanAccess ? UnfilteredSummary : IndexedSummary);
        return new ReadPlan(access, index, covering, sorted, warning, message);
    }

    private static string? IndexNameInPlan(string detail)
    {
        const string Marker = "INDEX ";
        var at = detail.IndexOf(Marker, StringComparison.Ordinal);
        if (at < 0) { return null; }
        var start = at + Marker.Length;
        var end = detail.IndexOf(" (", start, StringComparison.Ordinal);
        return end < 0 ? detail[start..] : detail[start..end];
    }

    private static string PublicIndexName(string collection, string name)
    {
        var declared = Identifiers.IndexName(collection, string.Empty);
        if (name.StartsWith(declared, StringComparison.Ordinal)) { return name[declared.Length..]; }
        var unique = Identifiers.UniqueFieldIndexName(collection, string.Empty);
        return name.StartsWith(unique, StringComparison.Ordinal) ? string.Concat("unique:", name.AsSpan(unique.Length)) : "system";
    }

    private static DirectJsonReadOutcome WriteAnnotatedAggregate(IBufferWriter<byte> destination, AggregateResponse resp)
    {
        using var writer = new Utf8JsonWriter(destination, EngineJson.FastWriterOptions);
        writer.WriteStartObject();
        writer.WritePropertyName("rows"u8);
        AggregateRowsJsonConverter.WriteRows(writer, resp.Rows);
        if (resp.Numbers == AggregateNumbers.Text)
        {
            writer.WriteString("numbers"u8, "Text"u8);
        }
        if (resp.Plan is { } plan)
        {
            writer.WritePropertyName("plan"u8);
            ReadPlan.Write(writer, plan);
        }
        if (resp.NextCursor is { } cursor)
        {
            writer.WriteString("nextCursor"u8, cursor);
        }
        writer.WriteEndObject();
        writer.Flush();
        return new DirectJsonWritten(resp.Rows?.Count ?? 0);
    }
}
