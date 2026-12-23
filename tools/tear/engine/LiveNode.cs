using System.Runtime.CompilerServices;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.TearHost;

internal sealed record LiveNode(string Name, DocumentEngine Engine, TrialClock Clock, LiveWatch Live)
{
    public Dictionary<string, long> Cursors { get; } = new(StringComparer.Ordinal);

    public string? Backup { get; set; }

    public async Task SendAsync(LiveNode to, int limit)
    {
        while (limit > 0)
        {
            var known = to.Cursors.GetValueOrDefault(Name);
            var pulled = await Engine.PullOpLogBatchAsync(EngineHelpers.DatabaseKey, known, Math.Min(limit, 1000), 1 << 24).ConfigureAwait(false);
            RequireServed(pulled, "read log");
            if (pulled is not OpLogBatch { Entries.Count: > 0 } batch)
            {
                return;
            }

            var applied = await to.Engine.ApplyRemoteBatchAsync(EngineHelpers.DatabaseKey, batch.Entries, batch.RestoreEpoch, Name).ConfigureAwait(false);
            RequireServed(applied, "apply log");
            if (applied is not ApplyRemoteBatchResult result || result.LastProcessedSourceSeq <= known)
            {
                return;
            }

            to.Cursors[Name] = result.LastProcessedSourceSeq;
            limit -= batch.Entries.Count;
        }
    }

    public async Task StoreAsync(string collection, string id, string body)
    {
        Clock.Advance(1);
        _ = EngineHelpers.RequireStored(
            await Engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, collection, EngineHelpers.ParseElement(body), id).ConfigureAwait(false),
            $"insert {collection}/{id} on {Name}");
    }

    public async Task DeleteAsync(string collection, string id)
    {
        Clock.Advance(1);
        _ = EngineHelpers.RequireDeleted(
            await Engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, collection, id).ConfigureAwait(false),
            $"delete {collection}/{id} on {Name}");
    }

    public static void RequireServed(IUnion outcome, string what)
    {
        if (outcome.Value is StorageFailure failure)
        {
            throw new DefectException($"{what}: {failure.Detail}");
        }
    }
}
