using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed partial class AppScopedData
{
    private readonly union OwnedFetchOutcome(StoredDocument, DocumentNotFound, CollectionNotFound, HostFailure);

    public async ValueTask<AppScopedWriteOutcome> InsertAsync(
        string collection,
        JsonElement data,
        string? explicitId,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            var rawOutcome = await _engine.InsertDocumentAsync(_target.EngineKey, collection, data, explicitId, cancellationToken).ConfigureAwait(false);
            return await MapUnscopedWriteAsync(collection, explicitId, data, rawOutcome, cancellationToken).ConfigureAwait(false);
        }

        if (AppRowScoping.ScopeWritePayload(scope, data, out var scopedData, out _) is { } payloadError)
        {
            return payloadError;
        }

        var validated = await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false);
        if (validated is not CollectionDefinition schema)
        {
            return validated switch
            {
                CollectionNotFound missing => missing,
                HostFailure failure => failure,
                CollectionDefinition => HostFailure.Internal(),
            };
        }

        if (await ValidateSinglePayloadRefsAsync(schema, scopedData, scope, operationIndex: null, cancellationToken).ConfigureAwait(false) is { } refFailure)
        {
            return refFailure;
        }

        var outcome = await _engine.InsertDocumentAsync(_target.EngineKey, collection, scopedData, explicitId, cancellationToken).ConfigureAwait(false);
        return MapScopedWrite(outcome);
    }

    public async ValueTask<AppScopedWriteOutcome> UpdateAsync(
        string collection,
        string id,
        JsonElement data,
        bool partial,
        string? expectedUpdatedAt,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            if (expectedUpdatedAt is not null)
            {
                var cond = await _engine.UpdateDocumentConditionalAsync(_target.EngineKey, collection, id, data, partial, expectedUpdatedAt, cancellationToken).ConfigureAwait(false);
                return await MapUnscopedConditionalWriteAsync(collection, id, data, cond, cancellationToken).ConfigureAwait(false);
            }

            var rawOutcome = await _engine.UpdateDocumentAsync(_target.EngineKey, collection, id, data, partial, cancellationToken).ConfigureAwait(false);
            return await MapUnscopedWriteAsync(collection, id, data, rawOutcome, cancellationToken).ConfigureAwait(false);
        }

        DateTimeOffset? parsedExpected = null;
        if (expectedUpdatedAt is not null)
        {
            if (!TryParseExpectedTimestamp(expectedUpdatedAt, out var parsed))
            {
                return HostFailure.Invalid("expectedUpdatedAt / If-Match must be the document's ISO-8601 updatedAt value.");
            }

            parsedExpected = parsed;
        }

        if (AppRowScoping.ScopeWritePayload(scope, data, out var scopedData, out _) is { } payloadError)
        {
            return payloadError;
        }

        var validated = await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false);
        if (validated is not CollectionDefinition schema)
        {
            return validated switch
            {
                CollectionNotFound missing => missing,
                HostFailure failure => failure,
                CollectionDefinition => HostFailure.Internal(),
            };
        }

        if (await ValidateSinglePayloadRefsAsync(schema, scopedData, scope, operationIndex: null, cancellationToken).ConfigureAwait(false) is { } refFailure)
        {
            return refFailure;
        }

        return await AtomicScopedUpdateAsync(collection, id, scopedData, partial, parsedExpected, scope, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AppScopedWriteOutcome> UpsertAsync(
        string collection,
        string id,
        JsonElement data,
        string? expectedUpdatedAt,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            if (expectedUpdatedAt is not null)
            {
                var cond = await _engine.UpdateDocumentConditionalAsync(_target.EngineKey, collection, id, data, partial: false, expectedUpdatedAt, cancellationToken).ConfigureAwait(false);
                return await MapUnscopedConditionalWriteAsync(collection, id, data, cond, cancellationToken).ConfigureAwait(false);
            }

            var rawOutcome = await _engine.UpsertDocumentAsync(_target.EngineKey, collection, id, data, cancellationToken).ConfigureAwait(false);
            return await MapUnscopedWriteAsync(collection, id, data, rawOutcome, cancellationToken).ConfigureAwait(false);
        }

        DateTimeOffset? parsedExpected = null;
        if (expectedUpdatedAt is not null)
        {
            if (!TryParseExpectedTimestamp(expectedUpdatedAt, out var parsed))
            {
                return HostFailure.Invalid("expectedUpdatedAt / If-Match must be the document's ISO-8601 updatedAt value.");
            }

            parsedExpected = parsed;
        }

        if (AppRowScoping.ScopeWritePayload(scope, data, out var scopedData, out _) is { } payloadError)
        {
            return payloadError;
        }

        var validated = await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false);
        if (validated is not CollectionDefinition schema)
        {
            return validated switch
            {
                CollectionNotFound missing => missing,
                HostFailure failure => failure,
                CollectionDefinition => HostFailure.Internal(),
            };
        }

        if (await ValidateSinglePayloadRefsAsync(schema, scopedData, scope, operationIndex: null, cancellationToken).ConfigureAwait(false) is { } refFailure)
        {
            return refFailure;
        }

        if (parsedExpected is not null)
        {
            return await AtomicScopedUpdateAsync(collection, id, scopedData, partial: false, parsedExpected, scope, cancellationToken).ConfigureAwait(false);
        }

        for (var attempt = 0; attempt < MaxAtomicRetries; attempt++)
        {
            var existing = await FetchOwnedDocumentAsync(collection, id, scope, cancellationToken).ConfigureAwait(false);
            switch (existing)
            {
                case CollectionNotFound missing:
                    return missing;
                case HostFailure failure:
                    return failure;
                case StoredDocument owned:
                    var updated = await _engine.UpdateDocumentConditionalAsync(
                        _target.EngineKey,
                        collection,
                        id,
                        scopedData,
                        partial: false,
                        FormatTimestamp(owned.UpdatedAt),
                        cancellationToken).ConfigureAwait(false);
                    switch (updated)
                    {
                        case StoredDocument doc:
                            return doc;
                        case PreconditionFailed or DocumentNotFound:
                            continue;
                        case CollectionNotFound missing:
                            return missing;
                        case EngineValidationFailure invalid:
                            return DbWrites.MapValidation(invalid);
                        case UniqueConstraintFailure:
                            return AppRowScoping.SanitizeScopedUnique();
                        case ForeignKeyFailure:
                            return AppRowScoping.SanitizeScopedForeignKey();
                        case StorageFailure storage:
                            return DbWrites.MapStorage(storage);
                    }

                    break;
                case DocumentNotFound:
                    var inserted = await _engine.InsertDocumentAsync(
                        _target.EngineKey,
                        collection,
                        scopedData,
                        explicitId: id,
                        cancellationToken).ConfigureAwait(false);
                    switch (inserted)
                    {
                        case StoredDocument doc:
                            return doc;
                        case UniqueConstraintFailure:
                            var recheck = await FetchOwnedDocumentAsync(collection, id, scope, cancellationToken).ConfigureAwait(false);
                            if (recheck is StoredDocument)
                            {
                                continue;
                            }

                            return AppRowScoping.SanitizeScopedUnique();
                        case CollectionNotFound missing:
                            return missing;
                        case DocumentNotFound missing:
                            return DbWrites.MapDocumentNotFound(missing);
                        case EngineValidationFailure invalid:
                            return DbWrites.MapValidation(invalid);
                        case ForeignKeyFailure:
                            return AppRowScoping.SanitizeScopedForeignKey();
                        case StorageFailure storage:
                            return DbWrites.MapStorage(storage);
                    }

                    break;
            }
        }

        return HostFailure.Conflict("The document changed concurrently; retry the write.");
    }

    public async ValueTask<AppScopedDeleteOutcome> DeleteAsync(
        string collection,
        string id,
        string? expectedUpdatedAt,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            if (expectedUpdatedAt is not null)
            {
                var cond = await _engine.DeleteDocumentConditionalAsync(_target.EngineKey, collection, id, expectedUpdatedAt, cancellationToken).ConfigureAwait(false);
                return await MapUnscopedConditionalDeleteAsync(collection, id, cond, cancellationToken).ConfigureAwait(false);
            }

            var rawOutcome = await _engine.DeleteDocumentAsync(_target.EngineKey, collection, id, cancellationToken).ConfigureAwait(false);
            return await MapUnscopedDeleteAsync(collection, id, rawOutcome, cancellationToken).ConfigureAwait(false);
        }

        DateTimeOffset? parsedExpected = null;
        if (expectedUpdatedAt is not null)
        {
            if (!TryParseExpectedTimestamp(expectedUpdatedAt, out var parsed))
            {
                return HostFailure.Invalid("expectedUpdatedAt / If-Match must be the document's ISO-8601 updatedAt value.");
            }

            parsedExpected = parsed;
        }

        switch (await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false))
        {
            case CollectionNotFound missing:
                return missing;
            case HostFailure failure:
                return failure;
            case CollectionDefinition:
                break;
        }

        if (parsedExpected is null)
        {
            var bulkDelete = await _engine.DeleteManyAsync(
                _target.EngineKey,
                collection,
                new BulkDeleteRequest(AppRowScoping.TenantAndId(scope, id)),
                tryReserve: null,
                cancellationToken).ConfigureAwait(false);
            return bulkDelete switch
            {
                BulkWriteResponse { Affected: > 0 } => new DocumentDeleted(collection, id),
                BulkWriteResponse => DbWrites.MapDocumentNotFound(new DocumentNotFound(collection, id)),
                BulkWriteLimitExceeded => HostFailure.Internal(),
                CollectionNotFound missing => missing,
                EngineValidationFailure invalid => DbWrites.MapValidation(invalid),
                UniqueConstraintFailure => AppRowScoping.SanitizeScopedUnique(),
                ForeignKeyFailure => AppRowScoping.SanitizeScopedForeignKey(),
                StorageFailure storage => DbWrites.MapStorage(storage),
            };
        }

        var existing = await FetchOwnedDocumentAsync(collection, id, scope, cancellationToken).ConfigureAwait(false);
        if (existing is not StoredDocument owned)
        {
            return existing switch
            {
                CollectionNotFound missing => missing,
                HostFailure failure => failure,
                DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing),
                StoredDocument => HostFailure.Internal(),
            };
        }

        if (owned.UpdatedAt != parsedExpected.Value)
        {
            return DbWrites.MapPrecondition(new PreconditionFailed(collection, id, owned.UpdatedAt));
        }

        var deleted = await _engine.DeleteDocumentConditionalAsync(
            _target.EngineKey,
            collection,
            id,
            FormatTimestamp(owned.UpdatedAt),
            cancellationToken).ConfigureAwait(false);
        return deleted switch
        {
            DocumentDeleted done => done,
            PreconditionFailed => await ResolveScopedPreconditionDeleteAsync(collection, id, scope, cancellationToken).ConfigureAwait(false),
            DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing),
            CollectionNotFound missing => missing,
            EngineValidationFailure invalid => DbWrites.MapValidation(invalid),
            ForeignKeyFailure => AppRowScoping.SanitizeScopedForeignKey(),
            StorageFailure storage => DbWrites.MapStorage(storage),
        };
    }

    private async ValueTask<AppScopedWriteOutcome> AtomicScopedUpdateAsync(
        string collection,
        string id,
        JsonElement scopedData,
        bool partial,
        DateTimeOffset? parsedExpected,
        AppRowScope scope,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxAtomicRetries; attempt++)
        {
            var existing = await FetchOwnedDocumentAsync(collection, id, scope, cancellationToken).ConfigureAwait(false);
            if (existing is not StoredDocument owned)
            {
                return existing switch
                {
                    CollectionNotFound missing => missing,
                    HostFailure failure => failure,
                    DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing),
                    StoredDocument => HostFailure.Internal(),
                };
            }

            if (parsedExpected is { } want && owned.UpdatedAt != want)
            {
                return DbWrites.MapPrecondition(new PreconditionFailed(collection, id, owned.UpdatedAt));
            }

            var updated = await _engine.UpdateDocumentConditionalAsync(
                _target.EngineKey,
                collection,
                id,
                scopedData,
                partial,
                FormatTimestamp(owned.UpdatedAt),
                cancellationToken).ConfigureAwait(false);
            switch (updated)
            {
                case StoredDocument doc:
                    return doc;
                case PreconditionFailed when parsedExpected is not null:
                    return await ResolveScopedPreconditionWriteAsync(collection, id, scope, cancellationToken).ConfigureAwait(false);
                case PreconditionFailed:
                    continue;
                case DocumentNotFound missing:
                    return DbWrites.MapDocumentNotFound(missing);
                case CollectionNotFound missing:
                    return missing;
                case EngineValidationFailure invalid:
                    return DbWrites.MapValidation(invalid);
                case UniqueConstraintFailure:
                    return AppRowScoping.SanitizeScopedUnique();
                case ForeignKeyFailure:
                    return AppRowScoping.SanitizeScopedForeignKey();
                case StorageFailure storage:
                    return DbWrites.MapStorage(storage);
            }
        }

        return HostFailure.Conflict("The document changed concurrently; retry the write.");
    }

    private async ValueTask<AppScopedWriteOutcome> ResolveScopedPreconditionWriteAsync(
        string collection,
        string id,
        AppRowScope scope,
        CancellationToken cancellationToken) =>
        await FetchOwnedDocumentAsync(collection, id, scope, cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument stillOwned => DbWrites.MapPrecondition(new PreconditionFailed(collection, id, stillOwned.UpdatedAt)),
            DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing),
            CollectionNotFound missing => missing,
            HostFailure failure => failure,
        };

    private async ValueTask<AppScopedDeleteOutcome> ResolveScopedPreconditionDeleteAsync(
        string collection,
        string id,
        AppRowScope scope,
        CancellationToken cancellationToken) =>
        await FetchOwnedDocumentAsync(collection, id, scope, cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument stillOwned => DbWrites.MapPrecondition(new PreconditionFailed(collection, id, stillOwned.UpdatedAt)),
            DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing),
            CollectionNotFound missing => missing,
            HostFailure failure => failure,
        };

    private async ValueTask<OwnedFetchOutcome> FetchOwnedDocumentAsync(
        string collection,
        string id,
        AppRowScope scope,
        CancellationToken cancellationToken)
    {
        var query = new QueryRequest(
            Where: AppRowScoping.TenantAndId(scope, id),
            Select: [scope.TenantField],
            Limit: 1,
            Offset: 0,
            IncludeTotal: false);
        var outcome = await _engine.QueryAsync(_target.EngineKey, collection, query, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            QueryResponse { Items: [var doc] } => doc,
            QueryResponse => new DocumentNotFound(collection, id),
            CollectionNotFound missing => missing,
            EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
            StorageFailure failure => AppDataAccess.MapStorage(failure),
        };
    }

    private static AppScopedWriteOutcome MapScopedWrite(WriteDocumentOutcome outcome) => outcome switch
    {
        StoredDocument doc => doc,
        CollectionNotFound missing => missing,
        DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing),
        EngineValidationFailure invalid => DbWrites.MapValidation(invalid),
        UniqueConstraintFailure => AppRowScoping.SanitizeScopedUnique(),
        ForeignKeyFailure => AppRowScoping.SanitizeScopedForeignKey(),
        StorageFailure storage => DbWrites.MapStorage(storage),
    };

    private async ValueTask<AppScopedWriteOutcome> MapUnscopedWriteAsync(
        string collection,
        string? documentId,
        JsonElement payload,
        WriteDocumentOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        StoredDocument doc => doc,
        CollectionNotFound missing => missing,
        DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing),
        EngineValidationFailure invalid => DbWrites.MapValidation(invalid),
        UniqueConstraintFailure unique => DbWrites.MapUnique(unique),
        ForeignKeyFailure fk => await DbWrites.MapForeignKeyAsync(_engine, _target.EngineKey, collection, documentId, payload, isDelete: false, fk, operationIndex: null, cancellationToken).ConfigureAwait(false),
        StorageFailure storage => DbWrites.MapStorage(storage),
    };

    private async ValueTask<AppScopedWriteOutcome> MapUnscopedConditionalWriteAsync(
        string collection,
        string documentId,
        JsonElement payload,
        ConditionalWriteOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        StoredDocument doc => doc,
        CollectionNotFound missing => missing,
        DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing),
        PreconditionFailed failed => DbWrites.MapPrecondition(failed),
        EngineValidationFailure invalid => DbWrites.MapValidation(invalid),
        UniqueConstraintFailure unique => DbWrites.MapUnique(unique),
        ForeignKeyFailure fk => await DbWrites.MapForeignKeyAsync(_engine, _target.EngineKey, collection, documentId, payload, isDelete: false, fk, operationIndex: null, cancellationToken).ConfigureAwait(false),
        StorageFailure storage => DbWrites.MapStorage(storage),
    };

    private async ValueTask<AppScopedDeleteOutcome> MapUnscopedDeleteAsync(
        string collection,
        string documentId,
        DeleteDocumentOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        DocumentDeleted deleted => deleted,
        CollectionNotFound missing => missing,
        DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing),
        ForeignKeyFailure fk => await DbWrites.MapForeignKeyAsync(_engine, _target.EngineKey, collection, documentId, payload: null, isDelete: true, fk, operationIndex: null, cancellationToken).ConfigureAwait(false),
        StorageFailure storage => DbWrites.MapStorage(storage),
    };

    private async ValueTask<AppScopedDeleteOutcome> MapUnscopedConditionalDeleteAsync(
        string collection,
        string documentId,
        ConditionalDeleteOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        DocumentDeleted deleted => deleted,
        CollectionNotFound missing => missing,
        DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing),
        PreconditionFailed failed => DbWrites.MapPrecondition(failed),
        EngineValidationFailure invalid => DbWrites.MapValidation(invalid),
        ForeignKeyFailure fk => await DbWrites.MapForeignKeyAsync(_engine, _target.EngineKey, collection, documentId, payload: null, isDelete: true, fk, operationIndex: null, cancellationToken).ConfigureAwait(false),
        StorageFailure storage => DbWrites.MapStorage(storage),
    };
}
