using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public IReadOnlyList<string> GetGivenUpDatabases()
    {
        var keys = new List<string>();
        foreach (var (databaseKey, backlog) in _databaseBacklogs)
        {
            if (backlog.DeadLetters > 0 && !string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
            {
                keys.Add(databaseKey);
            }
        }

        keys.Add(SystemDatabaseKey);
        return keys;
    }

    public async ValueTask<ListGivenUpChangesOutcome> ListGivenUpChangesAsync(string databaseKey, int limit, CancellationToken cancellationToken = default)
    {
        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            DatabaseNotLocal => Array.Empty<GivenUpChange>(),
            SqliteConnection conn => await ReadGivenUpChangesAsync(conn, databaseKey, limit, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ListGivenUpChangesOutcome> ReadGivenUpChangesAsync(SqliteConnection conn, string databaseKey, int limit, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                """
                SELECT letter_id, kind, collection, reason_code, reason, origin_node, hlc, first_attempt_at, attempts
                FROM _ts_dead_letters ORDER BY last_attempt_at DESC, letter_id ASC LIMIT @limit;
                """,
                [("@limit", limit)],
                reader => ReadGivenUpChange(reader, databaseKey),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<GivenUpChange> found => (ListGivenUpChangesOutcome)found,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private static GivenUpChange ReadGivenUpChange(SqliteDataReader reader, string databaseKey)
    {
        var letterId = reader.GetString(0);
        var code = reader.GetString(3);
        var kind = NullableString(reader, 1);
        return new GivenUpChange(
            letterId,
            string.Equals(code, DeadLetterReasons.DatabaseNewerOps, StringComparison.Ordinal) ? letterId[(code.Length + 1)..] : databaseKey,
            OpLogApplier.IsKnownKind(kind) ? kind! : "unknown",
            NullableString(reader, 2) is { } collection && Identifiers.IsValidName(collection) ? collection : "-",
            code,
            GivenUpReason(reader.GetString(4)),
            NullableString(reader, 5) ?? "-",
            QueryCompiler.FormatTimestamp(DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, reader.GetInt64(6)) >> 16)),
            reader.GetString(7),
            reader.GetInt32(8));
    }

    private static string GivenUpReason(string reason) =>
        reason.StartsWith(GivenUpDeletePrefix, StringComparison.Ordinal) ? reason[GivenUpDeletePrefix.Length..].Split('.', 2)[0]
        : reason.StartsWith("Unique ", StringComparison.OrdinalIgnoreCase) ? "unique"
        : reason.Contains("constraint", StringComparison.OrdinalIgnoreCase) ? "constraint"
        : reason.StartsWith("Unknown op kind", StringComparison.Ordinal) ? "unknown_kind"
        : "other";
}
