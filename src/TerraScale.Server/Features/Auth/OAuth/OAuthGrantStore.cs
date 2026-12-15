using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.OAuth;

public readonly record struct OAuthGrantMissing(string Id);

public readonly record struct OAuthGrantStale(string Id);

public readonly record struct OAuthGrantSaved(string Id);

public readonly union OAuthGrantSaveOutcome(OAuthGrantSaved, OAuthGrantMissing, OAuthGrantStale, SystemStorageError);

public readonly union OAuthGrantDeleteOutcome(OAuthGrantSaved, OAuthGrantMissing, SystemStorageError);

public readonly union OAuthGrantCountOutcome(long, SystemStorageError);

public sealed record OAuthGrantFilter(
    string? Subject = null,
    string? ApplicationId = null,
    string? AuthorizationId = null,
    string? Status = null,
    string? Type = null);

public sealed partial class OAuthGrantStore(
    DocumentEngine engine,
    AuthLedger ledger,
    ServerConfig config,
    TimeProvider timeProvider) : IServerInitializer
{
    public const string AuthorizationsCol = "oauth_authorizations";
    public const string TokensCol = "oauth_tokens";

    private static string AuthDb => PlatformStorage.AuthDb;
    private const string UsersCol = "users";
    public const string ApplicationIdField = "application_id";
    private const string ClientIdField = "client_id";
    private const string AuthorizationIdField = "authorization_id";
    private const string SubjectField = "subject";
    private const string StatusField = "status";
    private const string TypeField = "type";
    private const string ScopesField = "scopes";
    private const string PropertiesField = "properties";
    private const string CreationDateField = "creation_date";
    private const string ExpirationDateField = "expiration_date";
    private const string RedemptionDateField = "redemption_date";
    private const string PayloadField = "payload";
    private const string ReferenceIdField = "reference_id";
    private const string IssuedHlcField = "issued_hlc";
    private const string CredentialFingerprintField = "cred_fp";
    private const string EngineTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffffffZ";
    private const int PageSize = 500;
    private const int MaxPages = 200;

    private readonly union DocumentLookup(StoredDocument, OAuthGrantMissing, SystemStorageError);

    private readonly union DocumentsLookup(IReadOnlyList<StoredDocument>, SystemStorageError);

    int IServerInitializer.Order => 15;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        foreach (var request in Definitions())
        {
            var created = await engine.CreateCollectionAsync(AuthDb, request, cancellationToken);
            var failure = created switch
            {
                CollectionDefinition => null,
                CollectionAlreadyExists => null,
                EngineValidationFailure v => $"Collection '{request.Name}' schema is invalid: {v.Message}",
                StorageFailure s => $"Collection '{request.Name}' storage failed: {s.Detail}",
            };
            if (failure is not null)
            {
                return new StartupFailed(nameof(OAuthGrantStore), failure);
            }
        }

        return new StartupReady();
    }

    private static CreateCollectionRequest[] Definitions() =>
    [
        new(
            AuthorizationsCol,
            CollectionMode.Schema,
            [
                new FieldDefinition(ApplicationIdField, FieldType.Text, Required: true),
                new FieldDefinition(ClientIdField, FieldType.Text, Required: true),
                new FieldDefinition(SubjectField, FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition(StatusField, FieldType.Text, Required: true),
                new FieldDefinition(TypeField, FieldType.Text, Required: true),
                new FieldDefinition(ScopesField, FieldType.Json, Required: true),
                new FieldDefinition(PropertiesField, FieldType.Json),
                new FieldDefinition(CreationDateField, FieldType.DateTime, Required: true),
                new FieldDefinition(IssuedHlcField, FieldType.Whole, Required: true),
                new FieldDefinition(CredentialFingerprintField, FieldType.Text),
            ],
            [
                new IndexDefinition("oauth_authorizations_application", [ApplicationIdField]),
                new IndexDefinition("oauth_authorizations_subject", [SubjectField]),
                new IndexDefinition("oauth_authorizations_created", [CreationDateField]),
            ]),
        new(
            TokensCol,
            CollectionMode.Schema,
            [
                new FieldDefinition(ApplicationIdField, FieldType.Text),
                new FieldDefinition(AuthorizationIdField, FieldType.Text),
                new FieldDefinition(SubjectField, FieldType.Ref, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition(StatusField, FieldType.Text, Required: true),
                new FieldDefinition(TypeField, FieldType.Text, Required: true),
                new FieldDefinition(CreationDateField, FieldType.DateTime),
                new FieldDefinition(ExpirationDateField, FieldType.DateTime),
                new FieldDefinition(RedemptionDateField, FieldType.DateTime),
                new FieldDefinition(PayloadField, FieldType.Text),
                new FieldDefinition(ReferenceIdField, FieldType.Text),
                new FieldDefinition(PropertiesField, FieldType.Json),
            ],
            [
                new IndexDefinition("oauth_tokens_application", [ApplicationIdField]),
                new IndexDefinition("oauth_tokens_authorization", [AuthorizationIdField]),
                new IndexDefinition("oauth_tokens_subject", [SubjectField]),
                new IndexDefinition("oauth_tokens_reference", [ReferenceIdField]),
                new IndexDefinition("oauth_tokens_expiration", [ExpirationDateField]),
            ]),
    ];

    private async ValueTask<DocumentLookup> GetAsync(string collection, string id, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(AuthDb, collection, id, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => doc,
            DocumentNotFound => new OAuthGrantMissing(id),
            EngineValidationFailure => new OAuthGrantMissing(id),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DocumentsLookup> QueryAsync(string collection, QueryRequest query, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(AuthDb, collection, query, cancellationToken);
        return found switch
        {
            QueryResponse response => (DocumentsLookup)response.Items,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<OAuthGrantCountOutcome> CountAsync(string collection, FilterNode? filter, CancellationToken cancellationToken)
    {
        var counted = await engine.CountDocumentsAsync(AuthDb, collection, filter, cancellationToken);
        return counted switch
        {
            long count => count,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<OAuthGrantSaveOutcome> InsertAsync(string collection, JsonElement payload, CancellationToken cancellationToken)
    {
        var inserted = await engine.InsertDocumentAsync(AuthDb, collection, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => new OAuthGrantSaved(doc.Id),
            DocumentNotFound dnf => new OAuthGrantMissing(dnf.Id),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<(OAuthGrantSaveOutcome Outcome, StoredDocument? Document)> UpdateAsync(
        string collection,
        string id,
        string? version,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        var updated = await engine.UpdateDocumentConditionalAsync(AuthDb, collection, id, payload, partial: true, version, cancellationToken);
        return updated switch
        {
            StoredDocument doc => (new OAuthGrantSaved(doc.Id), doc),
            DocumentNotFound => (new OAuthGrantMissing(id), null),
            PreconditionFailed => (new OAuthGrantStale(id), null),
            CollectionNotFound nf => (new SystemStorageError($"Collection '{nf.Name}' not found."), null),
            EngineValidationFailure v => (new SystemStorageError(v.Message), null),
            UniqueConstraintFailure u => (new SystemStorageError(u.Detail), null),
            ForeignKeyFailure fk => (new SystemStorageError(fk.Detail), null),
            StorageFailure s => (new SystemStorageError(s.Detail), null),
        };
    }

    private async ValueTask<OAuthGrantDeleteOutcome> DeleteAsync(string collection, string id, CancellationToken cancellationToken)
    {
        var removed = await engine.DeleteDocumentAsync(AuthDb, collection, id, cancellationToken);
        return removed switch
        {
            DocumentDeleted => new OAuthGrantSaved(id),
            DocumentNotFound => new OAuthGrantMissing(id),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<OAuthGrantCountOutcome> DeleteApplicationGrantsAsync(string applicationId, CancellationToken cancellationToken)
    {
        var filter = Eq(ApplicationIdField, applicationId);
        return await DeleteWhereAsync(TokensCol, filter, cancellationToken) switch
        {
            long tokens => await DeleteWhereAsync(AuthorizationsCol, filter, cancellationToken) switch
            {
                long authorizations => tokens + authorizations,
                SystemStorageError failure => failure,
            },
            SystemStorageError failure => failure,
        };
    }

    private ValueTask<OAuthGrantCountOutcome> SetStatusWhereAsync(string collection, FilterNode filter, string status, CancellationToken cancellationToken) =>
        WriteBatchesAsync(collection, filter, Json(writer => writer.WriteString(StatusField, status)), cancellationToken);

    private ValueTask<OAuthGrantCountOutcome> DeleteWhereAsync(string collection, FilterNode filter, CancellationToken cancellationToken, int limit = int.MaxValue) =>
        WriteBatchesAsync(collection, filter, null, cancellationToken, limit);

    private async ValueTask<OAuthGrantCountOutcome> WriteBatchesAsync(string collection, FilterNode filter, JsonElement? set, CancellationToken cancellationToken, int limit = int.MaxValue)
    {
        long affected = 0;
        while (true)
        {
            var found = await engine.QueryAsync(AuthDb, collection,
                new QueryRequest(Where: filter, Select: ["id"], Limit: PageSize, IncludeTotal: false), cancellationToken);
            if (found is CollectionNotFound && LegacyCollections.Contains(collection, StringComparer.Ordinal))
            {
                return affected;
            }

            DocumentsLookup batch = found switch
            {
                QueryResponse response => (DocumentsLookup)response.Items,
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (batch is SystemStorageError failure)
            {
                return failure;
            }

            var docs = batch is IReadOnlyList<StoredDocument> listed ? listed : [];
            if (docs.Count == 0)
            {
                return affected;
            }

            var where = And(filter, InBatch("id", [.. docs.Select(static doc => doc.Id)]));
            var result = set is { } fields
                ? await engine.UpdateManyAsync(AuthDb, collection, new BulkUpdateRequest(where, fields), cancellationToken)
                : await engine.DeleteManyAsync(AuthDb, collection, new BulkDeleteRequest(where), cancellationToken);
            var error = result switch
            {
                BulkWriteResponse => null,
                BulkWriteLimitExceeded => "OAuth batch exceeds the engine write limit.",
                CollectionNotFound nf => $"Collection '{nf.Name}' not found.",
                EngineValidationFailure v => v.Message,
                UniqueConstraintFailure u => u.Detail,
                ForeignKeyFailure fk => fk.Detail,
                StorageFailure s => s.Detail,
            };
            if (error is not null)
            {
                return new SystemStorageError(error);
            }

            affected += result is BulkWriteResponse written ? written.Affected : 0;
            if (docs.Count < PageSize || affected >= limit)
            {
                return affected;
            }
        }
    }

    private static FilterNode Where(string? subject, string? applicationId, string? authorizationId, string? status, string? type)
    {
        var children = new List<FilterNode>(5);
        AddEq(children, SubjectField, subject);
        AddEq(children, ApplicationIdField, applicationId);
        AddEq(children, AuthorizationIdField, authorizationId);
        AddEq(children, StatusField, status);
        AddEq(children, TypeField, type);
        return children.Count switch
        {
            0 => new FilterNode(FilterOperator.IsNull, "id", JsonSerializer.SerializeToElement(false, ServerJson.Options)),
            1 => children[0],
            _ => new FilterNode(FilterOperator.And, Children: children),
        };
    }

    private static void AddEq(List<FilterNode> children, string field, string? value)
    {
        if (value is not null)
        {
            children.Add(Eq(field, value));
        }
    }

    private static FilterNode Eq(string field, string value) => new(FilterOperator.Eq, field, SystemDocuments.ToElement(value));

    private static FilterNode Before(string field, DateTimeOffset instant) =>
        new(FilterOperator.Lt, field, SystemDocuments.ToElement(instant.UtcDateTime.ToString(EngineTimestampFormat, CultureInfo.InvariantCulture)));

    private static FilterNode And(params FilterNode[] children) => new(FilterOperator.And, Children: children);

    private static string Version(StoredDocument doc) => SystemDocuments.Timestamp(doc.UpdatedAt);

    private static ImmutableArray<string> ReadStrings(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Array
            ? [.. element.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.String).Select(static item => item.GetString() ?? string.Empty)]
            : [];

    private static ImmutableDictionary<string, JsonElement> ReadProperties(StoredDocument doc) =>
        doc.Data.TryGetValue(PropertiesField, out var element) && element.ValueKind == JsonValueKind.Object
            ? element.EnumerateObject().ToImmutableDictionary(static property => property.Name, static property => property.Value.Clone(), StringComparer.Ordinal)
            : ImmutableDictionary.Create<string, JsonElement>(StringComparer.Ordinal);

    private static void WriteOptional(Utf8JsonWriter writer, string field, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(field);
        }
        else
        {
            writer.WriteString(field, value);
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string field, DateTimeOffset? value) =>
        WriteOptional(writer, field, value is { } instant ? SystemDocuments.Timestamp(instant) : null);

    private static void WriteProperties(Utf8JsonWriter writer, ImmutableDictionary<string, JsonElement> properties)
    {
        if (properties.IsEmpty)
        {
            writer.WriteNull(PropertiesField);
            return;
        }

        writer.WriteStartObject(PropertiesField);
        foreach (var (name, value) in properties)
        {
            writer.WritePropertyName(name);
            value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    private static JsonElement Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
