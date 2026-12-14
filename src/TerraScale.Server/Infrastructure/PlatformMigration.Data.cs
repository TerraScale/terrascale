using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private const int SampleLimit = 20;

    private readonly record struct StepFailure(string Detail);

    private readonly record struct CollectionMissing;

    private readonly record struct CursorEnd;

    private readonly union PageRead(IReadOnlyList<StoredDocument>, CollectionMissing, StepFailure);

    private readonly union CursorStep(StoredDocument, CursorEnd, StepFailure);

    private readonly union CollectionsRead(IReadOnlyList<CollectionDefinition>, StepFailure);

    private readonly union LongRead(long, StepFailure);

    private readonly union IdsRead(HashSet<string>, StepFailure);

    private readonly union ComparisonRead(CollectionComparison, StepFailure);

    private readonly union SummaryRead(DatabaseReplicationSummary, StepFailure);

    private readonly union FeedRead(ChangeFeedPage, StepFailure);

    private readonly record struct Applied(int Count, int Deferred);

    private readonly union ApplyRead(Applied, StepFailure);

    private static async ValueTask<PageRead> ReadPageAsync(
        DocumentEngine engine,
        string databaseKey,
        string collection,
        string? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        var where = afterId is null ? null : new FilterNode(FilterOperator.Gt, "id", JsonSerializer.SerializeToElement(afterId, ServerJson.Options));
        var request = new QueryRequest(Where: where, Sort: [new SortSpec("id")], Limit: limit, IncludeTotal: false);
        var result = await engine.QueryAsync(databaseKey, collection, request, cancellationToken);
        return result switch
        {
            QueryResponse page => (IReadOnlyList<StoredDocument>)page.Items,
            CollectionNotFound => new CollectionMissing(),
            EngineValidationFailure invalid => new StepFailure($"{databaseKey}.{collection}: {invalid.Message}"),
            StorageFailure failure => new StepFailure($"{databaseKey}.{collection}: {failure.Detail}"),
        };
    }

    private sealed class DocumentCursor(DocumentEngine engine, string databaseKey, string collection, int batch)
    {
        private IReadOnlyList<StoredDocument> _page = [];
        private int _index;
        private string? _lastId;
        private bool _exhausted;

        public async ValueTask<CursorStep> NextAsync(CancellationToken cancellationToken)
        {
            while (_index >= _page.Count)
            {
                if (_exhausted)
                {
                    return new CursorEnd();
                }

                var read = await ReadPageAsync(engine, databaseKey, collection, _lastId, batch, cancellationToken);
                var (page, failure) = Split(read);
                if (failure is not null)
                {
                    return new StepFailure(failure);
                }

                _page = page;
                _index = 0;
                _exhausted = page.Count < batch;
                if (page.Count > 0)
                {
                    _lastId = page[^1].Id;
                }
            }

            return _page[_index++];
        }
    }

    private static async ValueTask<CollectionsRead> ListCollectionsAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken)
    {
        var listed = await engine.ListCollectionsAsync(databaseKey, cancellationToken);
        return listed switch
        {
            IReadOnlyList<CollectionDefinition> collections => (IReadOnlyList<CollectionDefinition>)collections
                .Where(static collection => !string.Equals(collection.Name, PlatformMigrationLayout.LayoutCollection, StringComparison.Ordinal))
                .OrderBy(static collection => collection.Name, StringComparer.Ordinal)
                .ToArray(),
            StorageFailure failure => new StepFailure($"{databaseKey}: {failure.Detail}"),
        };
    }

    private static async ValueTask<LongRead> CountAsync(DocumentEngine engine, string databaseKey, string collection, CancellationToken cancellationToken)
    {
        var counted = await engine.CountDocumentsAsync(databaseKey, collection, cancellationToken: cancellationToken);
        return counted switch
        {
            long total => total,
            CollectionNotFound => 0L,
            EngineValidationFailure invalid => new StepFailure(invalid.Message),
            StorageFailure failure => new StepFailure(failure.Detail),
        };
    }

    private static async ValueTask<SummaryRead> SummaryAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken)
    {
        var summary = await engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary current => current,
            StorageFailure failure => new StepFailure($"{databaseKey}: {failure.Detail}"),
        };
    }

    private static async ValueTask<LongRead> LastSeqAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken) =>
        await SummaryAsync(engine, databaseKey, cancellationToken) switch
        {
            DatabaseReplicationSummary summary => summary.LastSeq,
            StepFailure failure => failure,
        };

    private async ValueTask<IdsRead> CollectIdsAsync(DocumentEngine engine, string databaseKey, string collection, CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var cursor = new DocumentCursor(engine, databaseKey, collection, _options.BatchSize);
        while (true)
        {
            var step = await cursor.NextAsync(cancellationToken);
            var (document, failure) = Unpack(step);
            if (failure is not null)
            {
                return new StepFailure(failure);
            }

            if (document is null)
            {
                return ids;
            }

            ids.Add(document.Id);
        }
    }

    private async ValueTask<IdsRead> CollectFieldValuesAsync(
        DocumentEngine engine,
        string databaseKey,
        string collection,
        string field,
        CancellationToken cancellationToken)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        var cursor = new DocumentCursor(engine, databaseKey, collection, _options.BatchSize);
        while (true)
        {
            var step = await cursor.NextAsync(cancellationToken);
            var (document, failure) = Unpack(step);
            if (failure is not null)
            {
                return new StepFailure(failure);
            }

            if (document is null)
            {
                return values;
            }

            if (ReadString(document, field) is { Length: > 0 } value)
            {
                values.Add(value);
            }
        }
    }

    private static string? ReadString(StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private async ValueTask<ComparisonRead> CompareCollectionAsync(
        DocumentEngine sourceEngine,
        string sourceDb,
        DocumentEngine targetEngine,
        string targetDb,
        string collection,
        CancellationToken cancellationToken)
    {
        var source = new DocumentCursor(sourceEngine, sourceDb, collection, _options.BatchSize);
        var target = new DocumentCursor(targetEngine, targetDb, collection, _options.BatchSize);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var samples = new List<string>();
        long sourceCount = 0, targetCount = 0, missing = 0, extra = 0, different = 0;
        var left = await source.NextAsync(cancellationToken);
        var right = await target.NextAsync(cancellationToken);
        while (true)
        {
            var (leftDoc, leftFailure) = Unpack(left);
            var (rightDoc, rightFailure) = Unpack(right);
            if ((leftFailure ?? rightFailure) is { } failure)
            {
                return new StepFailure(failure);
            }

            if (leftDoc is null && rightDoc is null)
            {
                break;
            }

            var order = (leftDoc, rightDoc) switch
            {
                (null, _) => 1,
                (_, null) => -1,
                ({ } l, { } r) => string.CompareOrdinal(l.Id, r.Id),
            };
            if (order < 0)
            {
                missing++;
                sourceCount++;
                Sample(samples, leftDoc!.Id);
                left = await source.NextAsync(cancellationToken);
                continue;
            }

            if (order > 0)
            {
                extra++;
                targetCount++;
                Sample(samples, rightDoc!.Id);
                right = await target.NextAsync(cancellationToken);
                continue;
            }

            sourceCount++;
            targetCount++;
            var leftHash = DocumentHash(leftDoc!);
            var rightHash = DocumentHash(rightDoc!);
            digest.AppendData(rightHash);
            if (!leftHash.AsSpan().SequenceEqual(rightHash))
            {
                different++;
                Sample(samples, rightDoc!.Id);
            }

            left = await source.NextAsync(cancellationToken);
            right = await target.NextAsync(cancellationToken);
        }

        return new CollectionComparison(
            collection,
            sourceDb,
            targetDb,
            sourceCount,
            targetCount,
            missing,
            extra,
            different,
            samples,
            Convert.ToHexStringLower(digest.GetHashAndReset()));
    }

    private static (StoredDocument? Document, string? Failure) Unpack(CursorStep step) =>
        step switch
        {
            StoredDocument document => (document, null),
            CursorEnd => (null, null),
            StepFailure failure => (null, failure.Detail),
        };

    private static void Sample(List<string> samples, string id)
    {
        if (samples.Count < SampleLimit)
        {
            samples.Add(id);
        }
    }

    private static string CombinedDigest(IEnumerable<CollectionComparison> comparisons)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var comparison in comparisons.OrderBy(static comparison => comparison.Collection, StringComparer.Ordinal))
        {
            digest.AppendData(Encoding.UTF8.GetBytes($"{comparison.Collection}\n{comparison.TargetDocuments}\n{comparison.Digest}\n"));
        }

        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }

    private static byte[] DocumentHash(StoredDocument document)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", document.Id);
            writer.WriteString("createdAt", Timestamp(document.CreatedAt));
            writer.WriteString("updatedAt", Timestamp(document.UpdatedAt));
            writer.WritePropertyName("data");
            writer.WriteStartObject();
            foreach (var key in document.Data.Keys.Order(StringComparer.Ordinal))
            {
                if (document.Data[key].ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                writer.WritePropertyName(key);
                WriteCanonical(writer, document.Data[key]);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return SHA256.HashData(buffer.WrittenSpan);
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject().OrderBy(static property => property.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonical(writer, property.Value);
            }

            writer.WriteEndObject();
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray())
            {
                WriteCanonical(writer, item);
            }

            writer.WriteEndArray();
            return;
        }

        element.WriteTo(writer);
    }

    private static string Timestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static string SnapshotPayload(StoredDocument document)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", document.Id);
            writer.WriteString("createdAt", Timestamp(document.CreatedAt));
            writer.WriteString("updatedAt", Timestamp(document.UpdatedAt));
            writer.WritePropertyName("data");
            writer.WriteStartObject();
            foreach (var (key, value) in document.Data)
            {
                writer.WritePropertyName(key);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static async ValueTask<ApplyRead> ApplyEntriesAsync(
        DocumentEngine engine,
        string databaseKey,
        OpLogEntry[] entries,
        CancellationToken cancellationToken)
    {
        if (entries.Length == 0)
        {
            return new Applied(0, 0);
        }

        var epoch = await engine.GetRestoreEpochAsync(databaseKey, cancellationToken);
        var (restoreEpoch, epochFailure) = Split(epoch);
        if (epochFailure is not null)
        {
            return new StepFailure($"{databaseKey}: {epochFailure}");
        }

        var applied = await engine.ApplyRemoteBatchAsync(databaseKey, entries, restoreEpoch, cancellationToken: cancellationToken);
        return applied switch
        {
            ApplyRemoteBatchResult result when result.AppliedCount + result.DuplicateCount + result.SupersededCount + result.DeferredCount != entries.Length => new StepFailure(
                $"{databaseKey}: only {result.AppliedCount + result.DuplicateCount + result.SupersededCount + result.DeferredCount} of {entries.Length} changes were accounted for."),
            ApplyRemoteBatchResult result => new Applied(result.AppliedCount, result.DeferredCount),
            ApplyRemoteBatchPartial partial => new StepFailure($"{databaseKey}: {partial.Failure.Detail}"),
            StorageFailure failure => new StepFailure($"{databaseKey}: {failure.Detail}"),
        };
    }

    private async ValueTask<FeedRead> ReadFeedAsync(DocumentEngine engine, string databaseKey, long afterSeq, CancellationToken cancellationToken)
    {
        var feed = await engine.ReadChangeFeedSinceAsync(databaseKey, null, afterSeq, _options.BatchSize, cancellationToken);
        return feed switch
        {
            ChangeFeedPage page when page.CompactedThrough > afterSeq => new StepFailure(
                $"{databaseKey}: the change log is compacted through {page.CompactedThrough}, past the capture position {afterSeq}; take a new snapshot."),
            ChangeFeedPage page => page,
            StorageFailure failure => new StepFailure($"{databaseKey}: {failure.Detail}"),
        };
    }
}
