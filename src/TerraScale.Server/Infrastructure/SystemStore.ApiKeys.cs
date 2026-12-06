using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const string ApiKeyScopesField = "scopes";
    private const string ApiKeyExpiresAtField = "expires_at";
    private const string ApiKeyLastUsedAtField = "last_used_at";
    private const int MaxApiKeyNameLength = 80;
    private const int MaxTrackedKeyUsage = 10_000;

    private static readonly TimeSpan KeyUsageInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _keyUsageGate = new();
    private readonly Dictionary<string, DateTimeOffset> _keyUsage = new(StringComparer.Ordinal);

    private static FieldDefinition[] ApiKeyLifecycleFields =>
    [
        new FieldDefinition(ApiKeyScopesField, FieldType.Text),
        new FieldDefinition(ApiKeyExpiresAtField, FieldType.DateTime),
        new FieldDefinition(ApiKeyLastUsedAtField, FieldType.DateTime),
        new FieldDefinition(CredentialAttribution.Field, FieldType.Text),
    ];

    private async ValueTask EnsureApiKeyLifecycleFieldsAsync(CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemDb, ApiKeysCol, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Fields.Select(static field => field.Name).ToHashSet(StringComparer.Ordinal),
            CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
            StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
        };

        foreach (var field in ApiKeyLifecycleFields)
        {
            if (present.Contains(field.Name))
            {
                continue;
            }

            var added = await engine.AddFieldAsync(SystemDb, ApiKeysCol, field, cancellationToken);
            _ = added switch
            {
                CollectionDefinition => 0,
                CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
                EngineValidationFailure v => throw new InvalidOperationException($"System schema invalid: {v.Message}"),
                UniqueConstraintFailure u => throw new InvalidOperationException($"System schema invalid: {u.Detail}"),
                ForeignKeyFailure fk => throw new InvalidOperationException($"System schema invalid: {fk.Detail}"),
                StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
            };
        }
    }

    public async ValueTask<ApiKeyCreateOutcome> CreateApiKeyAsync(string projectId, string name, CancellationToken cancellationToken) =>
        await CreateApiKeyAsync(projectId, new CreateApiKeyRequest(name), null, cancellationToken);

    public async ValueTask<ApiKeyCreateOutcome> CreateApiKeyAsync(
        string projectId,
        CreateApiKeyRequest request,
        string? createdBy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var trimmed = request.Name is { } rawName ? rawName.Trim() : string.Empty;
        if (trimmed.Length is < 1 or > MaxApiKeyNameLength || trimmed.Any(char.IsControl))
        {
            return new SystemValidation($"API key name must be between 1 and {MaxApiKeyNameLength} printable characters.");
        }

        var scopes = ApiKeyScopePolicy.Parse(request.Scopes);
        return scopes switch
        {
            ApiKeyScopesParsed parsed => await InsertApiKeyAsync(projectId, trimmed, parsed.Scopes, request.ExpiresAt, createdBy, cancellationToken),
            ApiKeyScopesInvalid invalid => new SystemValidation(invalid.Message),
        };
    }

    private async ValueTask<ApiKeyCreateOutcome> InsertApiKeyAsync(
        string projectId,
        string name,
        ApiKeyScopes scopes,
        DateTimeOffset? expiresAt,
        string? createdBy,
        CancellationToken cancellationToken)
    {
        if (expiresAt is { } expiry && expiry <= timeProvider.GetUtcNow())
        {
            return new SystemValidation("expiresAt must be in the future.");
        }

        var secret = crypto.GenerateSecretToken("ts_key");
        var fields = new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["name"] = name,
            ["prefix"] = secret[..14],
            ["key_hash"] = crypto.HashToken(secret),
            [ApiKeyScopesField] = ApiKeyScopePolicy.ToStored(scopes),
        };
        if (expiresAt is { } expires)
        {
            fields[ApiKeyExpiresAtField] = FormatInstant(expires);
        }

        if (createdBy is { Length: > 0 })
        {
            fields[CredentialAttribution.Field] = createdBy;
        }

        var inserted = await engine.InsertDocumentAsync(SystemDb, ApiKeysCol, BuildJson(fields), cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => new CreatedApiKeyResponse(ToScopedApiKeyInfo(doc), secret),
            EngineValidationFailure v => new SystemValidation(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ApiKeyListOutcome> ListApiKeysAsync(string projectId, CancellationToken cancellationToken)
    {
        var page = await ListApiKeysAsync(projectId, new PageRequest(CursorPagination.MaxLimit, 0), cancellationToken);
        return page switch
        {
            ItemPage<ApiKeyInfo> items => (ApiKeyListOutcome)items.Items,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<ApiKeyPageOutcome> ListApiKeysAsync(string projectId, PageRequest page, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemDb,
            ApiKeysCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                Sort: [new SortSpec("id")],
                Limit: page.Limit,
                Offset: page.Offset),
            cancellationToken);
        return res switch
        {
            QueryResponse r => new ItemPage<ApiKeyInfo>(
                r.Items.Select(ToScopedApiKeyInfo).ToArray(),
                CursorPagination.NextCursor(page, r.Items.Count, r.Total)),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DeleteRecordOutcome> RevokeApiKeyAsync(string projectId, string keyId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken: cancellationToken);
        if (found is StoredDocument doc && GetString(doc, "project_id") == projectId)
        {
            var del = await engine.DeleteDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken);
            ForgetKeyUsage(keyId);
            return del switch
            {
                DocumentDeleted => true,
                DocumentNotFound => new SystemNotFound($"API key '{keyId}' not found."),
                CollectionNotFound nf => new SystemStorageError(nf.Name),
                ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
        }

        return found switch
        {
            StorageFailure s => new SystemStorageError(s.Detail),
            StoredDocument => new SystemNotFound($"API key '{keyId}' not found."),
            CollectionNotFound => new SystemNotFound($"API key '{keyId}' not found."),
            DocumentNotFound => new SystemNotFound($"API key '{keyId}' not found."),
            EngineValidationFailure => new SystemNotFound($"API key '{keyId}' not found."),
        };
    }

    public async ValueTask<ApiKeyRotateOutcome> RotateApiKeyAsync(string projectId, string keyId, string? rotatedBy, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when GetString(doc, "project_id") == projectId => await ReplaceApiKeySecretAsync(doc, rotatedBy, cancellationToken),
            StoredDocument => new SystemNotFound($"API key '{keyId}' not found."),
            DocumentNotFound => new SystemNotFound($"API key '{keyId}' not found."),
            EngineValidationFailure => new SystemNotFound($"API key '{keyId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<ApiKeyRotateOutcome> ReplaceApiKeySecretAsync(StoredDocument doc, string? rotatedBy, CancellationToken cancellationToken)
    {
        var secret = crypto.GenerateSecretToken("ts_key");
        var fields = new Dictionary<string, object?>
        {
            ["prefix"] = secret[..14],
            ["key_hash"] = crypto.HashToken(secret),
        };
        if (rotatedBy is { Length: > 0 })
        {
            fields[CredentialAttribution.Field] = rotatedBy;
        }

        var patch = BuildJson(fields);
        var updated = await engine.UpdateDocumentAsync(SystemDb, ApiKeysCol, doc.Id, patch, partial: true, cancellationToken);
        return updated switch
        {
            StoredDocument rotated => new CreatedApiKeyResponse(ToScopedApiKeyInfo(rotated), secret),
            DocumentNotFound => new SystemNotFound($"API key '{doc.Id}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ApiKeyListOutcome> ListApiKeysCreatedByAsync(string projectId, string createdBy, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                new FilterNode(FilterOperator.Eq, CredentialAttribution.Field, ToElement(createdBy)),
            ]);
        var keys = new List<ApiKeyInfo>();
        while (true)
        {
            var res = await engine.QueryAsync(
                SystemDb,
                ApiKeysCol,
                new QueryRequest(Where: filter, Sort: [new SortSpec("id")], Limit: CursorPagination.MaxLimit, Offset: keys.Count, IncludeTotal: false),
                cancellationToken);
            var page = res switch
            {
                QueryResponse r => (ApiKeyListOutcome)r.Items.Select(ToScopedApiKeyInfo).ToArray(),
                CollectionNotFound nf => new SystemStorageError(nf.Name),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (page is SystemStorageError failure)
            {
                return failure;
            }

            var items = page is IReadOnlyList<ApiKeyInfo> found ? found : [];
            keys.AddRange(items);
            if (items.Count < CursorPagination.MaxLimit)
            {
                return keys.ToArray();
            }
        }
    }

    private async ValueTask<CallerIdentity> AuthenticateApiKeyAsync(string tokenHash, CancellationToken cancellationToken)
    {
        var keyQuery = await engine.QueryAsync(
            SystemDb,
            ApiKeysCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "key_hash", ToElement(tokenHash)), Limit: 1),
            cancellationToken);
        return keyQuery switch
        {
            QueryResponse resp when resp.Items.Count == 1 => AcceptApiKey(resp.Items[0]),
            QueryResponse => new UnauthorizedCaller("Invalid API key."),
            CollectionNotFound => new UnauthorizedCaller("Auth store unavailable."),
            EngineValidationFailure => new UnauthorizedCaller("Auth validation failed."),
            StorageFailure => new UnauthorizedCaller("Auth storage unavailable."),
        };
    }

    private CallerIdentity AcceptApiKey(StoredDocument doc)
    {
        var now = timeProvider.GetUtcNow();
        if (OptionalInstant(doc, ApiKeyExpiresAtField) is { } expiresAt && expiresAt <= now)
        {
            return new UnauthorizedCaller("API key expired.");
        }

        var scopes = ApiKeyScopePolicy.FromStored(OptionalString(doc, ApiKeyScopesField));
        if (scopes == ApiKeyScopes.None)
        {
            return new UnauthorizedCaller("API key has no scopes.");
        }

        TrackKeyUsage(doc.Id, OptionalInstant(doc, ApiKeyLastUsedAtField), now);
        return new AuthenticatedApiKey(doc.Id, GetString(doc, "project_id"), GetString(doc, "name"), scopes, GetOptionalString(doc, "prefix"));
    }

    private void TrackKeyUsage(string keyId, DateTimeOffset? storedLastUsed, DateTimeOffset now)
    {
        if (storedLastUsed is { } stored && now - stored < KeyUsageInterval)
        {
            return;
        }

        lock (_keyUsageGate)
        {
            if (_keyUsage.TryGetValue(keyId, out var recorded) && now - recorded < KeyUsageInterval)
            {
                return;
            }

            if (_keyUsage.Count >= MaxTrackedKeyUsage)
            {
                foreach (var stale in _keyUsage.Where(entry => now - entry.Value >= KeyUsageInterval).Select(static entry => entry.Key).ToArray())
                {
                    _keyUsage.Remove(stale);
                }

                if (_keyUsage.Count >= MaxTrackedKeyUsage)
                {
                    return;
                }
            }

            _keyUsage[keyId] = now;
        }

        _ = RecordKeyUsageAsync(keyId, now);
    }

    private void ForgetKeyUsage(string keyId)
    {
        lock (_keyUsageGate)
        {
            _keyUsage.Remove(keyId);
        }
    }

    private async Task RecordKeyUsageAsync(string keyId, DateTimeOffset usedAt)
    {
        await Task.Yield();
        var patch = BuildJson(new Dictionary<string, object?> { [ApiKeyLastUsedAtField] = FormatInstant(usedAt) });
        var updated = await engine.UpdateDocumentAsync(SystemDb, ApiKeysCol, keyId, patch, partial: true, CancellationToken.None);
        var recorded = updated switch
        {
            StoredDocument => true,
            DocumentNotFound => false,
            CollectionNotFound => false,
            EngineValidationFailure => false,
            UniqueConstraintFailure => false,
            ForeignKeyFailure => false,
            StorageFailure => false,
        };
        if (!recorded)
        {
            ForgetKeyUsage(keyId);
        }
    }

    private static ApiKeyInfo ToScopedApiKeyInfo(StoredDocument doc) =>
        new(
            doc.Id,
            GetString(doc, "project_id"),
            GetString(doc, "name"),
            GetString(doc, "prefix"),
            doc.CreatedAt,
            ApiKeyScopePolicy.ToNames(ApiKeyScopePolicy.FromStored(OptionalString(doc, ApiKeyScopesField))),
            OptionalInstant(doc, ApiKeyExpiresAtField),
            OptionalInstant(doc, ApiKeyLastUsedAtField));

    private static string FormatInstant(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static string? OptionalString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static DateTimeOffset? OptionalInstant(StoredDocument doc, string field) =>
        OptionalString(doc, field) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;
}
