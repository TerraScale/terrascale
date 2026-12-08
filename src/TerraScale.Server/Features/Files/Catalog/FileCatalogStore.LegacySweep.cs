using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const int LegacySweepPage = 1_000;
    private const string LegacyOriginFilterSql = "origin_node LIKE 'legacy:%'";
    private static readonly string[] LegacySweepCollections = [LegacyObjectsCollection, LegacyBucketsCollection];

    private async ValueTask<CatalogUnitOutcome> SweepLegacyDeletesAsync(CancellationToken cancellationToken)
    {
        var hasLegacy = await HasLegacyOriginRowsAsync(cancellationToken);
        return hasLegacy switch
        {
            FileCatalogStorageError failure => failure,
            bool found when !found => true,
            bool => await SweepLegacyCollectionsAsync(cancellationToken),
        };
    }

    private async ValueTask<CatalogUnitOutcome> SweepLegacyCollectionsAsync(CancellationToken cancellationToken)
    {
        var swept = 0;
        foreach (var collection in LegacySweepCollections)
        {
            var afterSeq = 0L;
            while (true)
            {
                var read = await _engine.ReadChangeFeedSinceAsync(SystemStore.SystemDb, collection, afterSeq, LegacySweepPage, cancellationToken);
                var feed = UnwrapChangeFeed(read, collection);
                if (feed is FileCatalogStorageError readFailure)
                {
                    return readFailure;
                }

                var entries = feed switch
                {
                    IReadOnlyList<OpLogEntry> page => page,
                    FileCatalogStorageError => [],
                };

                if (entries.Count == 0)
                {
                    break;
                }

                afterSeq = entries[^1].Seq;
                var deletes = new Dictionary<string, OpLogEntry>(StringComparer.Ordinal);
                for (var i = 0; i < entries.Count; i++)
                {
                    if (entries[i].DocId is { Length: > 0 } docId)
                    {
                        if (string.Equals(entries[i].Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
                        {
                            deletes[docId] = entries[i];
                        }
                        else
                        {
                            deletes.Remove(docId);
                        }
                    }
                }

                var pageResult = await SweepLegacyPageAsync(collection, deletes, cancellationToken);
                var pageFailure = pageResult switch
                {
                    FileCatalogStorageError failure => failure,
                    int => (FileCatalogStorageError?)null,
                };
                if (pageFailure is { } failed)
                {
                    return failed;
                }

                swept += pageResult switch
                {
                    int count => count,
                    FileCatalogStorageError => 0,
                };

                if (entries.Count < LegacySweepPage)
                {
                    break;
                }
            }
        }

        if (swept > 0)
        {
            LogLegacyDeletesSwept(_logger, swept);
        }

        return true;
    }

    private static ChangeFeedOutcome UnwrapChangeFeed(TerraScale.Engine.Replication.ChangeFeedOutcome read, string collection) =>
        read switch
        {
            ChangeFeedPage page => (IReadOnlyList<OpLogEntry>)page.Entries,
            StorageFailure failure => new FileCatalogStorageError($"Failed to read legacy {collection} delete records: {failure.Detail}"),
        };

    private async ValueTask<CatalogCountOutcome> SweepLegacyPageAsync(
        string collection,
        Dictionary<string, OpLogEntry> deletes,
        CancellationToken cancellationToken)
    {
        if (deletes.Count == 0)
        {
            return 0;
        }

        var isBucket = string.Equals(collection, LegacyBucketsCollection, StringComparison.Ordinal);
        var found = await FindLegacyOriginRowsAsync(isBucket, deletes.Keys, cancellationToken);
        if (found is FileCatalogStorageError findFailure)
        {
            return findFailure;
        }

        var matches = found switch
        {
            List<LegacyOriginRow> rows => rows,
            FileCatalogStorageError => [],
        };

        var confirmed = new List<LegacyFileDelete>(matches.Count);
        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            var legacy = await ReadLegacyDocumentAsync(collection, match.DocId, cancellationToken);
            var readError = legacy switch
            {
                FileCatalogStorageError failure => failure,
                StoredDocument => (FileCatalogStorageError?)null,
                FileCatalogNotFound => (FileCatalogStorageError?)null,
            };
            if (readError is { } failed)
            {
                return failed;
            }

            var isAbsent = legacy switch
            {
                FileCatalogNotFound => true,
                StoredDocument => false,
                FileCatalogStorageError => false,
            };
            if (isAbsent)
            {
                var evidence = deletes[match.DocId];
                confirmed.Add(new LegacyFileDelete(match.ProjectId, match.BucketName, match.ObjectKey, evidence.Hlc, evidence.OriginNode));
            }
        }

        var applied = await ApplyLegacyDeletesAsync(confirmed, cancellationToken);
        return applied switch
        {
            bool => confirmed.Count,
            FileCatalogStorageError failure => failure,
        };
    }

    private ValueTask<CatalogFlagOutcome> HasLegacyOriginRowsAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogFlagOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT EXISTS (SELECT 1 FROM objects WHERE {LegacyOriginFilterSql}) OR EXISTS (SELECT 1 FROM buckets WHERE {LegacyOriginFilterSql});";
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) != 0;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    private ValueTask<LegacyOriginRowsOutcome> FindLegacyOriginRowsAsync(
        bool buckets,
        IEnumerable<string> docIds,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<LegacyOriginRowsOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                var names = new StringBuilder();
                var index = 0;
                foreach (var docId in docIds)
                {
                    var name = "@o" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    names.Append(index == 0 ? name : "," + name);
                    cmd.Parameters.AddWithValue(name, LegacyOriginPrefix + docId);
                    index++;
                }

                cmd.CommandText = buckets
                    ? $"SELECT b.origin_node, b.project_id, b.name, NULL FROM buckets b WHERE b.{LegacyOriginFilterSql} AND b.origin_node IN ({names}) AND NOT {BucketCoveredSql};"
                    : $"SELECT o.origin_node, b.project_id, b.name, o.object_key FROM objects o JOIN buckets b ON b.id = o.bucket_id WHERE o.{LegacyOriginFilterSql} AND o.origin_node IN ({names}) AND NOT {ObjectCoveredSql};";
                var rows = new List<LegacyOriginRow>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(new LegacyOriginRow(
                        reader.GetString(0)[LegacyOriginPrefix.Length..],
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3)));
                }

                return rows;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    private sealed record LegacyOriginRow(string DocId, string ProjectId, string BucketName, string? ObjectKey);

    [LoggerMessage(EventId = 4198, Level = LogLevel.Information, Message = "Legacy file sweep removed {Count} catalog rows whose legacy documents carry a delete record")]
    private static partial void LogLegacyDeletesSwept(ILogger logger, int count);
}
