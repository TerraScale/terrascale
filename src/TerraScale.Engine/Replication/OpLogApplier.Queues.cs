using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TerraScale.Engine.Replication;

internal static partial class OpLogApplier
{
    private static async ValueTask<ApplyRemoteOpOutcome> StageQueueAsync(SqliteConnection conn, SqliteTransaction tx,
        OpLogEntry entry, string now, string nodeId, WatermarkAccumulator? watermarks, bool compactStorage, CancellationToken cancellationToken)
    {
        try
        {
            var delta = JsonSerializer.Deserialize<QueueStore.Delta>(entry.Payload, EngineJson.Options);
            if (entry.Collection != "ts_queues" || delta is not { Settings: { Version: > 0 }, Changes.Count: <= 250 }
                || !QueueStore.ValidName(delta.Settings.Name) || delta.Changes.Any(static change => change is null || !Identifiers.IsValidDocumentId(change.Id)))
            {
                return Invalid(entry, "Invalid queue operation.");
            }
            var store = new QueueStore(conn, tx, delta.Timestamp, compactStorage);
            store.EnsureSchema();
            store.EnsureMergeSchema();
            var prior = store.Load(delta.Settings.Name);
            var priorOrigin = store.LoadOriginState(delta.Settings.Name);
            if (delta.Settings.Version <= prior.Version && store.WasApplied(delta.Settings.Name, entry.OriginNode, delta.Settings.Version, entry.Hlc, nodeId, in priorOrigin))
            {
                return await RecordAppliedAsync(conn, tx, entry, now, watermarks, cancellationToken).ConfigureAwait(false);
            }
            if (delta.Settings.Version > prior.Version + 1) { return new RemoteOpDeferred(entry.OpId, "Earlier queue operations are missing."); }
            var sameOrigin = priorOrigin.Origin.Length == 0 || string.Equals(priorOrigin.Origin, entry.OriginNode, StringComparison.Ordinal);
            if (delta.Settings.Version == prior.Version + 1 && !priorOrigin.Forked && sameOrigin && entry.Hlc >= priorOrigin.LastHlc)
            {
                store.ApplySequentialTracked(delta, entry.Hlc, entry.OriginNode, nodeId, prior.Version, in priorOrigin);
            }
            else
            {
                var priorRef = new QueueStore.QueueMetaRef(prior.Version, prior.Attempts, prior.Visibility, prior.Enqueued, prior.Acknowledged, prior.Deleted);
                var advance = delta.Settings.Version == prior.Version + 1;
                var forked = priorOrigin.Forked || delta.Settings.Version <= prior.Version || (!sameOrigin && !advance);
                store.ApplyMerge(delta, in priorRef, entry.Hlc, entry.OriginNode, nodeId, in priorOrigin, advance, forked);
            }
            return await RecordAppliedAsync(conn, tx, entry, now, watermarks, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Invalid(entry, "Malformed queue operation.");
        }
        catch (SqliteException ex)
        {
            return new StorageFailure(ex.Message);
        }
    }
}
