using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed partial class AppDataAccess : IDisposable
{
    private const int MaxCachedSchemas = 4096;

    internal readonly union SchemaLookupOutcome(CollectionDefinition, CollectionNotFound, HostFailure);

    private readonly ConcurrentDictionary<(string EngineKey, string Collection), CollectionDefinition> _schemas = new();
    private readonly byte[] _cursorKey = AppRowScoping.DeriveCursorKey(config.MasterKey);
    private readonly Lock _listenerInitLock = new();
    private IDisposable? _localListener;
    private IDisposable? _remoteListener;
    private IDisposable? _restoredListener;
    private IDisposable? _deletedListener;
    private bool _listenersAttached;

    public void Dispose()
    {
        _localListener?.Dispose();
        _remoteListener?.Dispose();
        _restoredListener?.Dispose();
        _deletedListener?.Dispose();
    }

    public async ValueTask<AppScopedFilterResult> ScopeWatchAsync(
        AppDataTarget target,
        string collection,
        FilterNode? where,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        if (string.IsNullOrWhiteSpace(collection) || !Identifiers.IsValidName(collection))
        {
            return HostFailure.Invalid("collection must be a valid collection name.");
        }

        if (target.RowScope is not { } scope)
        {
            return new AppScopedFilter(where, null);
        }

        var validated = await ValidateScopedCollectionAsync(target, template: null, collection, scope, cancellationToken).ConfigureAwait(false);
        if (validated is CollectionNotFound missing)
        {
            return MapCollectionNotFound(missing);
        }

        if (validated is HostFailure schemaFailure)
        {
            return schemaFailure;
        }

        return AppRowScoping.ScopeWatchFilter(target, where);
    }

    internal AppScopedData CreateScopedData(AppInvocation invocation, AppDataTarget target, TemplateDatabaseRead? template) =>
        new(this, invocation.Key, target, engine, template);

    internal string SealCursor(
        AppKey appKey,
        string engineKey,
        string collection,
        string kind,
        AppRowScope scope,
        string rawCursor) =>
        AppRowScoping.SealCursor(_cursorKey, appKey, engineKey, collection, kind, scope, rawCursor);

    internal bool TryUnsealCursor(
        AppKey appKey,
        string engineKey,
        string collection,
        string kind,
        AppRowScope scope,
        string sealedCursor,
        out string rawCursor) =>
        AppRowScoping.TryUnsealCursor(_cursorKey, appKey, engineKey, collection, kind, scope, sealedCursor, out rawCursor);

    internal async ValueTask<SchemaLookupOutcome> ValidateScopedCollectionAsync(
        AppDataTarget target,
        TemplateDatabaseRead? template,
        string collection,
        AppRowScope scope,
        CancellationToken cancellationToken)
    {
        var loaded = await GetCollectionSchemaAsync(target, template, collection, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            CollectionDefinition def => AppRowScoping.ValidateCollectionSchema(def, scope) is { } failure ? failure : def,
            CollectionNotFound missing => missing,
            HostFailure failure => failure,
        };
    }

    internal async ValueTask<SchemaLookupOutcome> GetCollectionSchemaAsync(
        AppDataTarget target,
        TemplateDatabaseRead? template,
        string collection,
        CancellationToken cancellationToken)
    {
        if (template is not null)
        {
            return template.Find(collection) is { } templated
                ? templated
                : new CollectionNotFound(collection);
        }

        EnsureSchemaListeners();
        var cacheKey = (target.EngineKey, collection);
        if (_schemas.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var loaded = await engine.GetCollectionAsync(target.EngineKey, collection, cancellationToken).ConfigureAwait(false);
        switch (loaded)
        {
            case CollectionDefinition def:
                if (_schemas.Count >= MaxCachedSchemas)
                {
                    _schemas.Clear();
                }

                _schemas[cacheKey] = def;
                return def;
            case CollectionNotFound missing:
                return missing;
            case StorageFailure failure:
                return MapStorage(failure);
        }

        return HostFailure.Internal();
    }

    private void EnsureSchemaListeners()
    {
        if (Volatile.Read(ref _listenersAttached))
        {
            return;
        }

        lock (_listenerInitLock)
        {
            if (_listenersAttached)
            {
                return;
            }

            _localListener = engine.AddLocalCommitListener(OnCommitBatch);
            _remoteListener = engine.AddRemoteApplyListener(OnCommitBatch);
            _restoredListener = engine.AddDatabaseRestoredListener(OnDatabaseRestored);
            _deletedListener = engine.AddDatabaseDeletedListener(OnDatabaseDeleted);
            Volatile.Write(ref _listenersAttached, true);
        }
    }

    private void OnCommitBatch(CommittedOpBatch batch)
    {
        if (_schemas.IsEmpty)
        {
            return;
        }

        var entries = batch.Entries;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (IsDocumentOp(entry.Kind))
            {
                continue;
            }

            if (string.IsNullOrEmpty(entry.Collection))
            {
                InvalidateDatabase(batch.DatabaseKey);
                return;
            }

            _schemas.TryRemove((batch.DatabaseKey, entry.Collection), out _);
        }
    }

    private void OnDatabaseRestored(DatabaseRestoredEvent ev) => InvalidateDatabase(ev.DatabaseKey);

    private void OnDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent ev) => InvalidateDatabase(ev.DatabaseKey);

    private void InvalidateDatabase(string databaseKey)
    {
        if (_schemas.IsEmpty)
        {
            return;
        }

        foreach (var key in _schemas.Keys)
        {
            if (string.Equals(key.EngineKey, databaseKey, StringComparison.Ordinal))
            {
                _schemas.TryRemove(key, out _);
            }
        }
    }

    private static bool IsDocumentOp(string kind) =>
        string.Equals(kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal)
        || string.Equals(kind, OpLogKinds.DocumentUpdate, StringComparison.Ordinal)
        || string.Equals(kind, OpLogKinds.DocumentUpsert, StringComparison.Ordinal)
        || string.Equals(kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal);

    public static HostFailure MapCollectionNotFound(CollectionNotFound missing) =>
        HostFailure.Missing($"Collection '{missing.Name}' was not found.");

    public static HostFailure MapDocumentNotFound(DocumentNotFound missing) =>
        HostFailure.Missing($"Document '{missing.Id}' was not found.");

    public static HostFailure MapValidation(EngineValidationFailure failure) => failure.Kind switch
    {
        InvalidRequest or ExpressionOverflow => HostFailure.Invalid(RequestAuth.SanitizeValidationMessage(failure.Message)),
        ResponseBudgetExceeded => HostFailure.Limit(RequestAuth.SanitizeValidationMessage(failure.Message)),
    };

    public static HostFailure MapUnique(UniqueConstraintFailure _) =>
        HostFailure.Conflict("A document with this unique value already exists.");

    public static HostFailure MapForeignKey(ForeignKeyFailure failure) =>
        HostFailure.Conflict(RequestAuth.SanitizeForeignKeyMessage(failure.Detail));

    public static HostFailure MapPrecondition(PreconditionFailed failed) =>
        HostFailure.Precondition($"Document '{failed.Id}' was modified; current updatedAt is {failed.CurrentUpdatedAt:O}.");

    public static HostFailure MapStorage(StorageFailure failure) =>
        DocumentEngine.AsExpressionOverflow(failure) is { } overflow
            ? MapValidation(overflow)
            : failure.Kind switch
            {
                StorageTimedOut or StorageWriteTimedOut or StorageTransactionTimedOut or StorageStrongUndecided => HostFailure.Timeout(),
                StorageStrongUnavailable or StorageContended => HostFailure.Unavailable("The database is temporarily busy. Retry shortly."),
                StorageNodeRetiring => HostFailure.Unavailable("This server is draining writes. Retry shortly."),
                StorageFault => HostFailure.Internal(),
            };

    public static int StatusCodeFor(HostFailure failure) => failure.Code switch
    {
        "invalid_request" => StatusCodes.Status400BadRequest,
        "not_found" => StatusCodes.Status404NotFound,
        "forbidden" => StatusCodes.Status403Forbidden,
        "conflict" or "wrong_region" or DatabaseReadiness.Code => StatusCodes.Status409Conflict,
        "precondition_failed" => StatusCodes.Status412PreconditionFailed,
        "quota_exceeded" => StatusCodes.Status402PaymentRequired,
        "limit_exceeded" => StatusCodes.Status422UnprocessableEntity,
        "unavailable" => StatusCodes.Status503ServiceUnavailable,
        "timeout" => StatusCodes.Status504GatewayTimeout,
        _ => StatusCodes.Status500InternalServerError,
    };

    public static bool TryReadBinding(JsonElement meta, out string? bindingName, out HostFailure? error)
    {
        if (meta.ValueKind != JsonValueKind.Object)
        {
            bindingName = null;
            error = HostFailure.Invalid("Request metadata must be a JSON object.");
            return false;
        }

        if (!meta.TryGetProperty("database", out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            bindingName = null;
            error = null;
            return true;
        }

        if (prop.ValueKind != JsonValueKind.String || prop.GetString() is not { Length: > 0 } value || string.IsNullOrWhiteSpace(value))
        {
            bindingName = null;
            error = HostFailure.Invalid("database must be a non-empty string.");
            return false;
        }

        bindingName = value;
        error = null;
        return true;
    }

    public static bool TryReadCollection(JsonElement meta, out string collection, out HostFailure? error)
    {
        if (meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("collection", out var prop)
            || prop.ValueKind != JsonValueKind.String
            || prop.GetString() is not { Length: > 0 } value
            || !Identifiers.IsValidName(value))
        {
            collection = string.Empty;
            error = HostFailure.Invalid("collection must be a valid collection name.");
            return false;
        }

        collection = value;
        error = null;
        return true;
    }

    public static bool TryReadDocumentId(JsonElement meta, out string id, out HostFailure? error)
    {
        if (meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("id", out var prop)
            || prop.ValueKind != JsonValueKind.String
            || prop.GetString() is not { Length: > 0 } value
            || !Identifiers.IsValidDocumentId(value))
        {
            id = string.Empty;
            error = HostFailure.Invalid("id must be a valid document id.");
            return false;
        }

        id = value;
        error = null;
        return true;
    }

    public static long EstimateInputBytes(HostRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var metaBytes = request.Meta.ValueKind == JsonValueKind.Undefined ? 0L : Encoding.UTF8.GetByteCount(request.Meta.GetRawText());
        return metaBytes + request.Body.Length;
    }

    public static JsonElement ToJsonElement<T>(T value, out long bytesOut)
    {
        var buffer = SerializeBounded(value);
        bytesOut = buffer.Length;
        using var doc = JsonDocument.Parse(buffer);
        return doc.RootElement.Clone();
    }

    public static JsonElement ToJsonElement(StoredDocument document, out long bytesOut)
    {
        try
        {
            var result = ToJsonElement<StoredDocument>(document, out bytesOut);
            if (bytesOut <= AppPlatformLimits.MaxMetaBytes - 128)
            {
                return result;
            }
        }
        catch (HostResponseTooLargeException)
        {
        }

        return ToJsonElement(new { document.Id, document.CreatedAt, document.UpdatedAt }, out bytesOut);
    }

    public static JsonElement ToJsonElement(TransactionResponse response, out long bytesOut)
    {
        try
        {
            var result = ToJsonElement<TransactionResponse>(response, out bytesOut);
            if (bytesOut <= AppPlatformLimits.MaxMetaBytes - 128)
            {
                return result;
            }
        }
        catch (HostResponseTooLargeException)
        {
        }

        var stripped = response.Results.Select(item => item with
        {
            Document = null,
            UpdatedAt = item.Document?.UpdatedAt ?? item.UpdatedAt,
        }).ToArray();
        return ToJsonElement<TransactionResponse>(new TransactionResponse(stripped), out bytesOut);
    }

    internal static AppDataReadResult? TryReadPageJson(QueryResponse page)
    {
        var buffer = new ResponseBuffer();
        return QueryResponseJsonConverter.TryWriteDirect(buffer, page, includeTotal: page.Total >= 0)
            ? new AppDataReadResult(HostAnswer.FromJson(buffer.Written), page.Items.Count, buffer.Written.Length)
            : null;
    }

    internal static AppDataReadResult ReadJson<T>(T value, long rowsRead)
    {
        var json = SerializeBounded(value);
        return new AppDataReadResult(HostAnswer.FromJson(json), rowsRead, json.Length);
    }

    private static ReadOnlyMemory<byte> SerializeBounded<T>(T value)
    {
        var buffer = new ResponseBuffer();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = ServerJson.Options.Encoder }))
        {
            JsonSerializer.Serialize(writer, value, ServerJson.Options);
        }

        return buffer.Written;
    }

    private sealed class ResponseBuffer : IBufferWriter<byte>
    {
        private byte[] buffer = [];
        private int position;
        public ReadOnlyMemory<byte> Written => buffer.AsMemory(0, position);

        public void Advance(int count)
        {
            if ((uint)count > buffer.Length - position)
            {
                throw new HostResponseTooLargeException();
            }
            position += count;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            var requested = Math.Max(1, sizeHint);
            if (requested > AppPlatformLimits.MaxHostCallBytes - position)
            {
                throw new HostResponseTooLargeException();
            }
            if (requested > buffer.Length - position)
            {
                Array.Resize(ref buffer, Math.Min(AppPlatformLimits.MaxHostCallBytes, Math.Max(position + requested, buffer.Length * 2)));
            }
            return buffer.AsMemory(position);
        }
    }

    public static JsonElement NullJsonElement() => CachedNullElement;

    private static JsonElement CreateNullElement()
    {
        using var doc = JsonDocument.Parse("null");
        return doc.RootElement.Clone();
    }
}
