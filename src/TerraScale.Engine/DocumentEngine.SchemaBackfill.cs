using System.Globalization;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int DateTimeBackfillBatch = 500;

    private static async ValueTask<SchemaDdlOutcome?> NormalizeHybridDateTimesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collectionName,
        FieldDefinition field,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
        var path = $"$.{field.Name}";
        long after = long.MinValue;
        while (true)
        {
            var batch = await SqliteAdapter.QueryAsync(
                conn,
                tx,
                $"SELECT rowid, json_extract(ts_json(_extra), @path) FROM {table} WHERE rowid > @after AND json_type(ts_json(_extra), @path) = 'text' ORDER BY rowid ASC LIMIT @limit;",
                [("@path", path), ("@after", after), ("@limit", DateTimeBackfillBatch)],
                static reader => (Rowid: reader.GetInt64(0), Value: reader.GetString(1)),
                cancellationToken).ConfigureAwait(false);
            var rows = batch switch
            {
                IReadOnlyList<(long Rowid, string Value)> found => found,
                SqliteBusy => null,
                SqliteStorageFailure => null,
            };
            if (rows is null)
            {
                return batch switch
                {
                    SqliteBusy b => b,
                    SqliteStorageFailure f => f,
                    IReadOnlyList<(long Rowid, string Value)> => null,
                };
            }

            for (var i = 0; i < rows.Count; i++)
            {
                after = rows[i].Rowid;
                if (!DateTimeOffset.TryParse(rows[i].Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                {
                    return new SchemaValidationError($"An existing document stores '{field.Name}' as '{rows[i].Value}', which is not an ISO-8601 date-time.");
                }

                var normalized = QueryCompiler.FormatTimestamp(parsed);
                if (string.Equals(normalized, rows[i].Value, StringComparison.Ordinal))
                {
                    continue;
                }

                var written = await SqliteAdapter.ExecuteAsync(
                    conn,
                    tx,
                    $"UPDATE {table} SET _extra = json_set(_extra, @path, @value) WHERE rowid = @rowid;",
                    [("@path", path), ("@value", normalized), ("@rowid", rows[i].Rowid)],
                    cancellationToken).ConfigureAwait(false);
                if (written is not int)
                {
                    return FromWrite(written);
                }
            }

            if (rows.Count < DateTimeBackfillBatch)
            {
                return null;
            }
        }
    }
}
