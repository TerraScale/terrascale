using System.Buffers;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Sdk;

namespace TerraScale.Cli;

internal sealed class MigrationSink : IDisposable
{
    private readonly MigrationOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly long _startTimestamp;
    private readonly TerraScaleClient? _client;
    private readonly DatabaseClient? _database;
    private readonly Dictionary<string, CollectionTracker> _trackers = new(StringComparer.Ordinal);
    private readonly List<CollectionTracker> _ordered = [];
    private readonly List<BufferedDocument> _batch;
    private readonly ArrayBufferWriter<byte> _batchJson;
    private bool _databaseChecked;
    private bool _databaseCreated;
    private int _batchBytes;
    private long _totalDocuments;
    private long _totalBatches;
    private long _totalBytes;

    internal MigrationSink(MigrationOptions options, TimeProvider? timeProvider = null)
    {
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _startTimestamp = _timeProvider.GetTimestamp();
        _batch = new List<BufferedDocument>(options.BatchSize);
        _batchJson = new ArrayBufferWriter<byte>(64 * 1024);
        if (!options.DryRun && options.Remote is { } remote && options.Database is { } database)
        {
            _client = new TerraScaleClient(remote.Endpoint, remote.Token);
            _database = remote.ProjectId is { Length: > 0 } projectId
                ? _client.Database(projectId, database)
                : _client.Database(database);
        }
    }

    internal async Task<MigrationStepOutcome> RegisterCollectionAsync(
        string collection,
        string sourceName,
        CancellationToken ct)
    {
        if (!Identifiers.IsValidName(collection))
        {
            return new MigrationError($"Collection name '{collection}' is invalid. Use 1-63 lowercase letters, digits or underscores starting with a letter.");
        }

        if (_trackers.TryGetValue(collection, out var existing))
        {
            if (!string.Equals(existing.SourceName, sourceName, StringComparison.Ordinal))
            {
                return new MigrationError(
                    $"Sources '{existing.SourceName}' and '{sourceName}' both map to collection '{collection}'. Use --only SOURCE --collection TARGET to migrate them separately.");
            }
            return new MigrationSuccess();
        }

        var tracker = new CollectionTracker(collection, sourceName);
        if (!_options.DryRun)
        {
            if (await EnsureDatabaseAsync(ct) is MigrationError dbError)
            {
                return dbError;
            }
            if (await EnsureCollectionAsync(tracker, ct) is MigrationError colError)
            {
                return colError;
            }
        }

        _trackers.Add(collection, tracker);
        _ordered.Add(tracker);
        return new MigrationSuccess();
    }

    internal void RecordSkippedNull(string collection)
    {
        if (_trackers.TryGetValue(collection, out var tracker))
        {
            tracker.SkippedNulls++;
        }
    }

    internal void RecordWrappedScalar(string collection)
    {
        if (_trackers.TryGetValue(collection, out var tracker))
        {
            tracker.WrappedScalars++;
        }
    }

    internal void RecordEncodedBlobs(string collection, int count)
    {
        if (count > 0 && _trackers.TryGetValue(collection, out var tracker))
        {
            tracker.EncodedBlobs += count;
        }
    }

    internal void RecordDroppedIdField(string collection)
    {
        if (_trackers.TryGetValue(collection, out var tracker))
        {
            tracker.DroppedIdFields++;
        }
    }

    internal async Task<MigrationStepOutcome> AddDocumentAsync(
        string collection,
        string id,
        bool normalizedId,
        ReadOnlyMemory<byte> payloadUtf8,
        string location,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new MigrationError($"Invalid document id '{id}' at {location}.");
        }

        if (payloadUtf8.Length > MigrationLimits.MaxDocumentBytes)
        {
            return new MigrationError(
                $"Document '{id}' at {location} is {payloadUtf8.Length} bytes, exceeding the {MigrationLimits.MaxDocumentBytes}-byte migration limit.");
        }

        if (payloadUtf8.Length < 2 || payloadUtf8.Span[0] != (byte)'{' || payloadUtf8.Span[^1] != (byte)'}')
        {
            return new MigrationError($"Document '{id}' at {location} must serialize to a JSON object.");
        }

        var tracker = _trackers[collection];
        var estimatedBytes = payloadUtf8.Length + id.Length + collection.Length + 64;
        if (_batch.Count >= _options.BatchSize
            || (_batch.Count > 0 && _batchBytes + estimatedBytes > MigrationLimits.MaxBatchBytes)
            || (_batch.Count > 0 && !string.Equals(_batch[0].Tracker.Collection, collection, StringComparison.Ordinal)))
        {
            var flushed = await FlushAsync(ct);
            if (flushed is MigrationError flushError)
            {
                return flushError;
            }
        }

        var sep = _batchJson.GetSpan(1);
        sep[0] = _batch.Count == 0 ? (byte)'[' : (byte)',';
        _batchJson.Advance(1);
        _batchJson.Write(payloadUtf8.Span);

        _batch.Add(new BufferedDocument(tracker, id, normalizedId, payloadUtf8.Length));
        _batchBytes += estimatedBytes;
        return new MigrationSuccess();
    }

    internal async Task<MigrationStepOutcome> FlushAsync(CancellationToken ct)
    {
        if (_batch.Count == 0)
        {
            return new MigrationSuccess();
        }

        var collectionTracker = _batch[0].Tracker;
        var batchCount = _batch.Count;
        long batchPayloadBytes = 0;
        var normalizedCount = 0;

        try
        {
            var close = _batchJson.GetSpan(1);
            close[0] = (byte)']';
            _batchJson.Advance(1);

            JsonDocument batchDoc;
            try
            {
                batchDoc = JsonDocument.Parse(
                    _batchJson.WrittenMemory,
                    new JsonDocumentOptions
                    {
                        MaxDepth = MigrationLimits.MaxJsonDepth + 1,
                        AllowDuplicateProperties = false,
                    });
            }
            catch (JsonException error)
            {
                return new MigrationError($"Invalid JSON payload in batch {collectionTracker.Batches + 1} for collection '{collectionTracker.Collection}': {error.Message}");
            }

            using (batchDoc)
            {
                var tx = !_options.DryRun && _database is not null ? _database.Transaction() : null;
                var index = 0;
                foreach (var element in batchDoc.RootElement.EnumerateArray())
                {
                    var item = _batch[index++];
                    if (element.ValueKind != JsonValueKind.Object)
                    {
                        return new MigrationError($"Document '{item.Id}' in collection '{item.Tracker.Collection}' must serialize to a JSON object.");
                    }
                    if (tx is not null)
                    {
                        if (_options.Mode == MigrationWriteMode.Upsert)
                        {
                            tx.Upsert(item.Tracker.Collection, item.Id, element);
                        }
                        else
                        {
                            tx.Create(item.Tracker.Collection, element, item.Id);
                        }
                    }
                }

                if (tx is not null)
                {
                    var outcome = await tx.CommitAsync(ct);
                    if (outcome is ApiFailure failure)
                    {
                        return MapApiError(failure, $"batch {collectionTracker.Batches + 1} for collection '{collectionTracker.Collection}' (committed {_totalDocuments} documents so far)");
                    }
                }
            }

            for (var i = 0; i < _batch.Count; i++)
            {
                var item = _batch[i];
                batchPayloadBytes += item.PayloadBytes;
                if (item.NormalizedId)
                {
                    normalizedCount++;
                }
                if (item.Tracker.SampleIds.Count < MigrationLimits.MaxSampleIds)
                {
                    item.Tracker.SampleIds.Add(item.Id);
                }
            }

            collectionTracker.Documents += batchCount;
            collectionTracker.Batches++;
            collectionTracker.Bytes += batchPayloadBytes;
            collectionTracker.NormalizedIds += normalizedCount;

            _totalDocuments += batchCount;
            _totalBatches++;
            _totalBytes += batchPayloadBytes;
            return new MigrationSuccess();
        }
        finally
        {
            ClearBatch();
        }
    }

    internal MigrationReport BuildReport()
    {
        var elapsed = _timeProvider.GetElapsedTime(_startTimestamp);
        var summaries = new List<MigrationCollectionSummary>(_ordered.Count);
        foreach (var tracker in _ordered)
        {
            summaries.Add(new MigrationCollectionSummary(
                tracker.Collection,
                tracker.SourceName,
                tracker.Created,
                tracker.Documents,
                tracker.Batches,
                tracker.Bytes,
                tracker.NormalizedIds,
                tracker.SkippedNulls,
                tracker.WrappedScalars,
                tracker.EncodedBlobs,
                tracker.DroppedIdFields,
                tracker.SampleIds));
        }

        return new MigrationReport(
            _options.Source,
            _options.InputPath,
            _options.Database,
            _databaseCreated,
            _options.DryRun,
            _options.Mode,
            _options.BatchSize,
            _totalDocuments,
            _totalBatches,
            _totalBytes,
            (long)elapsed.TotalMilliseconds,
            summaries);
    }

    public void Dispose()
    {
        ClearBatch();
        _client?.Dispose();
    }

    private void ClearBatch()
    {
        _batch.Clear();
        _batchBytes = 0;
        _batchJson.ResetWrittenCount();
    }

    private async Task<MigrationStepOutcome> EnsureDatabaseAsync(CancellationToken ct)
    {
        if (_databaseChecked)
        {
            return new MigrationSuccess();
        }

        var remote = _options.Remote!;
        var dbName = _options.Database!;
        var getOutcome = remote.ProjectId is { Length: > 0 } projectId
            ? await _client!.Projects.GetDatabaseAsync(projectId, dbName, ct)
            : await _client!.Databases.GetAsync(dbName, ct);

        return getOutcome switch
        {
            DatabaseDetails => MarkDatabaseExisting(),
            ApiFailure failure when failure is NotFound => await CreateDatabaseAsync(remote, dbName, ct),
            ApiFailure failure => MapApiError(failure, $"checking database '{dbName}'"),
        };
    }

    private async Task<MigrationStepOutcome> CreateDatabaseAsync(MigrationRemoteConfig remote, string dbName, CancellationToken ct)
    {
        var createOutcome = remote.ProjectId is { Length: > 0 } createProjectId
            ? await _client!.Projects.CreateDatabaseAsync(createProjectId, dbName, ct)
            : await _client!.Databases.CreateAsync(dbName, ct);
        return createOutcome switch
        {
            DatabaseInfo => MarkDatabaseCreated(),
            ApiFailure createFailure when createFailure is Conflict => MarkDatabaseExisting(),
            ApiFailure createFailure => MapApiError(createFailure, $"creating database '{dbName}'"),
        };
    }

    private MigrationStepOutcome MarkDatabaseCreated()
    {
        _databaseChecked = true;
        _databaseCreated = true;
        return new MigrationSuccess();
    }

    private MigrationStepOutcome MarkDatabaseExisting()
    {
        _databaseChecked = true;
        return new MigrationSuccess();
    }

    private async Task<MigrationStepOutcome> EnsureCollectionAsync(CollectionTracker tracker, CancellationToken ct)
    {
        var outcome = await _database!.CreateCollectionAsync(tracker.Collection, CollectionMode.Schemaless, ct);
        return outcome switch
        {
            CollectionDefinition => MarkCollectionCreated(tracker),
            ApiFailure failure when failure is Conflict => new MigrationSuccess(),
            ApiFailure failure => MapApiError(failure, $"ensuring collection '{tracker.Collection}'"),
        };
    }

    private static MigrationStepOutcome MarkCollectionCreated(CollectionTracker tracker)
    {
        tracker.Created = true;
        return new MigrationSuccess();
    }

    private MigrationError MapApiError(ApiFailure failure, string context)
    {
        var baseMessage = failure switch
        {
            ValidationFailed v => $"Validation failed while {context}: {v.Message}",
            Unauthorized => $"Authentication failed while {context}. Check TS_API_KEY.",
            Forbidden => $"Access denied while {context}. Check TS_PROJECT_ID and token permissions.",
            PlanLimitExceeded p => $"Plan limit reached while {context}: {p.Message}",
            NotFound n => $"Resource not found while {context}: {n.Message}",
            Conflict c when _options.Mode == MigrationWriteMode.Insert =>
                $"Conflict while {context}: {c.Message} Re-run with --mode upsert to overwrite existing IDs idempotently.",
            Conflict c => $"Conflict while {context}: {c.Message}",
            PayloadTooLarge => $"Batch payload exceeded server size limit while {context}. Retry with a smaller --batch-size.",
            RateLimited r => r.RetryAfterSeconds is { } seconds
                ? $"Rate limit reached while {context}. Wait {seconds}s and retry."
                : $"Rate limit reached while {context}. Wait and retry.",
            ServiceUnavailable s => $"Service unavailable while {context}: {s.Message}",
            ServerFailure s => $"Server error ({s.StatusCode}) while {context}: {s.Message}",
            UnexpectedResponse u => $"Unexpected server response ({u.StatusCode}) while {context}. Check TS_API_URL.",
            TransportFailure t => $"Network error while {context}: {t.Message}",
            RequestTimedOut => $"Request timed out while {context}. Check the connection or lower --batch-size.",
        };

        if (failure.OutcomeUnknown)
        {
            var guidance = _options.Mode == MigrationWriteMode.Upsert
                ? "Because upsert mode uses deterministic IDs, re-running this command is safe."
                : "Check destination data or re-run with --mode upsert to resume safely.";
            return new MigrationError($"{baseMessage} Outcome is unknown. {guidance}", Code: failure.Code, RequestId: failure.RequestId);
        }

        return new MigrationError(baseMessage, Code: failure.Code, RequestId: failure.RequestId);
    }

    private sealed class CollectionTracker(string collection, string sourceName)
    {
        internal string Collection { get; } = collection;
        internal string SourceName { get; } = sourceName;
        internal bool Created { get; set; }
        internal long Documents { get; set; }
        internal long Batches { get; set; }
        internal long Bytes { get; set; }
        internal long NormalizedIds { get; set; }
        internal long SkippedNulls { get; set; }
        internal long WrappedScalars { get; set; }
        internal long EncodedBlobs { get; set; }
        internal long DroppedIdFields { get; set; }
        internal List<string> SampleIds { get; } = [];
    }

    private readonly record struct BufferedDocument(
        CollectionTracker Tracker,
        string Id,
        bool NormalizedId,
        int PayloadBytes);
}
