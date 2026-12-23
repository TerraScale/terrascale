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

    private static AggregateResponse AttachExplain(
        sqlite3 db, CollectionDefinition schema, AggregateRequest request, string sql, AggregateResponse answered)
    {
        var details = ReadQueryPlan(db, sql);
        return answered with { Explain = ExplainFromPlan(schema, request, details) };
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

    internal static AggregateExplain ExplainFromPlan(CollectionDefinition schema, AggregateRequest request, IReadOnlyList<string> details)
    {
        var access = AggregateExplain.ScanAccess;
        string? index = null;
        var covering = false;
        var sortsGroups = false;
        foreach (var detail in details)
        {
            if (detail.Contains("TEMP B-TREE FOR GROUP BY", StringComparison.Ordinal)) { sortsGroups = true; continue; }
            var isSearch = detail.StartsWith("SEARCH t0", StringComparison.Ordinal);
            if (!isSearch && !detail.StartsWith("SCAN t0", StringComparison.Ordinal)) { continue; }
            covering = detail.Contains("COVERING INDEX", StringComparison.Ordinal);
            var name = IndexNameInPlan(detail);
            if (detail.Contains("PRIMARY KEY", StringComparison.Ordinal) || (name is not null && name.StartsWith("sqlite_autoindex_", StringComparison.Ordinal)))
            {
                access = AggregateExplain.IdAccess;
                index = "id";
            }
            else
            {
                access = name is null ? AggregateExplain.ScanAccess : isSearch ? AggregateExplain.IndexSearchAccess : AggregateExplain.IndexScanAccess;
                index = name is null ? null : PublicIndexName(schema.Name, name);
            }
        }
        var readsFields = request.Metrics is { } metrics && metrics.Any(m => !string.IsNullOrEmpty(m.Field));
        var (warning, message) = request.Where is not null && !covering && (access is AggregateExplain.ScanAccess or AggregateExplain.IndexScanAccess)
            ? (AggregateExplain.ScansCollectionWarning, ScansCollectionMessage)
            : readsFields && !covering
                ? (AggregateExplain.ReadsDocumentsWarning, ReadsDocumentsMessage)
                : ((string?)null, (string?)null);
        return new AggregateExplain(access, index, covering, sortsGroups, warning, message);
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

    private static DirectJsonReadOutcome WriteExplainedAggregate(IBufferWriter<byte> destination, AggregateResponse resp, AggregateExplain explain)
    {
        using var writer = new Utf8JsonWriter(destination, EngineJson.FastWriterOptions);
        writer.WriteStartObject();
        writer.WritePropertyName("rows"u8);
        AggregateRowsJsonConverter.WriteRows(writer, resp.Rows);
        writer.WritePropertyName("explain"u8);
        AggregateExplain.Write(writer, explain);
        writer.WriteEndObject();
        writer.Flush();
        return new DirectJsonWritten(resp.Rows?.Count ?? 0);
    }
}
