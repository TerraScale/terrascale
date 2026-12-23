using System.Collections.Concurrent;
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
    private readonly ConcurrentDictionary<string, DateTimeOffset> _keyUsage = new(StringComparer.Ordinal);
    private DateTimeOffset _keyUsageSweepAt;

    private static FieldDefinition[] ApiKeyLifecycleFields =>
    [
        new FieldDefinition(ApiKeyScopesField, FieldType.Text),
        new FieldDefinition(ApiKeyExpiresAtField, FieldType.DateTime),
        new FieldDefinition(ApiKeyLastUsedAtField, FieldType.DateTime),
        new FieldDefinition(CredentialAttribution.Field, FieldType.Text),
        .. CredentialAuthor.Fields.Select(static name => new FieldDefinition(name, FieldType.Text)),
    ];

    private static CreateIndexRequest[] ApiKeyIndexes =>
    [
        new("api_keys_project_created_by", ["project_id", CredentialAttribution.Field]),
        new("api_keys_project_grant_user", ["project_id", CredentialAuthor.UserField]),
    ];

    private async ValueTask EnsureApiKeyLifecycleFieldsAsync(CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemDb, ApiKeysCol, cancellationToken);
        var definition = existing switch
        {
            CollectionDefinition found => found,
            CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
            StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
        };
        var present = definition.Fields.Select(static field => field.Name).ToHashSet(StringComparer.Ordinal);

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

        var existingIndexes = definition.Indexes.Select(static index => index.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var index in ApiKeyIndexes)
        {
            if (existingIndexes.Contains(index.Name))
            {
                continue;
            }

            var created = await engine.CreateIndexAsync(SystemDb, ApiKeysCol, index, cancellationToken);
            _ = created switch
            {
                CollectionDefinition => 0,
                CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
                EngineValidationFailure v => throw new InvalidOperationException($"System schema invalid: {v.Message}"),
                UniqueConstraintFailure u => throw new InvalidOperationException($"System schema invalid: {u.Detail}"),
                ForeignKeyFailure fk => throw new InvalidOperationException($"System schema invalid: {fk.Detail}"),
                StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
            };
        }

        await EnsureApiKeyLedgerAsync(cancellationToken);
    }

    public async ValueTask<ApiKeyCreateOutcome> CreateApiKeyAsync(string projectId, string name, CancellationToken cancellationToken) =>
        await CreateApiKeyAsync(projectId, new CreateApiKeyRequest(name), null, cancellationToken);

    public async ValueTask<ApiKeyCreateOutcome> CreateApiKeyAsync(
        string projectId,
        CreateApiKeyRequest request,
        CredentialAuthor? createdBy,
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
        CredentialAuthor? createdBy,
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

        if (createdBy is { } author)
        {
            fields[CredentialAttribution.Field] = author.Actor;
            author.WriteTo(fields);
        }

        var inserted = await engine.InsertDocumentAsync(SystemDb, ApiKeysCol, BuildJson(fields), cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => new CreatedApiKeyResponse(ToScopedApiKeyInfo(doc, null), secret),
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
            QueryResponse r => await ToApiKeyPageAsync(r, page, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<ApiKeyPageOutcome> ToApiKeyPageAsync(QueryResponse response, PageRequest page, CancellationToken cancellationToken)
    {
        var ledger = await ReadKeyLedgerPageAsync([.. response.Items.Select(static doc => doc.Id)], cancellationToken);
        return ledger switch
        {
            ApiKeyLedgerPage entries => new ItemPage<ApiKeyInfo>(
                response.Items
                    .Where(doc => !entries.Revoked.Contains(doc.Id))
                    .Select(doc => ToScopedApiKeyInfo(doc, entries.LastUsed.TryGetValue(doc.Id, out var used) ? used : null))
                    .ToArray(),
                CursorPagination.NextCursor(page, response.Items.Count, response.Total)),
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<ApiKeyRevokeOutcome> RevokeApiKeyAsync(string projectId, string keyId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken: cancellationToken);
        if (found is StoredDocument doc && GetString(doc, "project_id") == projectId)
        {
            if (await RecordKeyRevocationAsync(RevokedEntryId(keyId), keyId, cancellationToken) is { } revocationFailure)
            {
                return revocationFailure;
            }

            var del = await engine.DeleteDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken);
            ForgetKeyUsage(keyId);
            _ = await DeleteDocQuietlyAsync(ApiKeyLedgerCol, UsageEntryId(keyId), cancellationToken);
            return del switch
            {
                DocumentDeleted => new ApiKeyRevoked(GetString(doc, "name"), GetString(doc, "prefix")),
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

    public async ValueTask<ApiKeyRotateOutcome> RotateApiKeyAsync(string projectId, string keyId, CredentialAuthor? rotatedBy, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when GetString(doc, "project_id") == projectId => await RotateLiveApiKeyAsync(doc, rotatedBy, cancellationToken),
            StoredDocument => new SystemNotFound($"API key '{keyId}' not found."),
            DocumentNotFound => new SystemNotFound($"API key '{keyId}' not found."),
            EngineValidationFailure => new SystemNotFound($"API key '{keyId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<ApiKeyRotateOutcome> RotateLiveApiKeyAsync(StoredDocument doc, CredentialAuthor? rotatedBy, CancellationToken cancellationToken)
    {
        var ledger = await ReadKeyLedgerAsync(doc.Id, null, cancellationToken);
        return ledger switch
        {
            ApiKeyLedgerState { Revoked: true } => new SystemNotFound($"API key '{doc.Id}' not found."),
            ApiKeyLedgerState when OptionalInstant(doc, ApiKeyExpiresAtField) is { } expiry && expiry <= timeProvider.GetUtcNow() =>
                new SystemConflict("This API key has expired. Create a new key instead."),
            ApiKeyLedgerState state => await ReplaceApiKeySecretAsync(doc, state.LastUsedAt, rotatedBy, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<ApiKeyRotateOutcome> ReplaceApiKeySecretAsync(
        StoredDocument doc,
        DateTimeOffset? lastUsed,
        CredentialAuthor? rotatedBy,
        CancellationToken cancellationToken)
    {
        var secret = crypto.GenerateSecretToken("ts_key");
        var fields = new Dictionary<string, object?>
        {
            ["prefix"] = secret[..14],
            ["key_hash"] = crypto.HashToken(secret),
        };
        if (rotatedBy is { } author)
        {
            fields[CredentialAttribution.Field] = author.Actor;
            author.WriteTo(fields);
        }

        var request = new TransactionRequest(
        [
            CreateKeyRevocationLedgerOperation(RetiredEntryId(GetString(doc, "key_hash")), doc.Id),
            new TransactionOperation(TransactionOpKind.Update, ApiKeysCol, doc.Id, BuildJson(fields)),
        ]);
        var updated = await engine.ExecuteTransactionAsync(SystemDb, request, cancellationToken);
        return updated switch
        {
            TransactionResponse { Results: [_, { Document: { } rotated }] } =>
                new CreatedApiKeyResponse(ToScopedApiKeyInfo(rotated, lastUsed), secret),
            TransactionResponse => new SystemStorageError("API key rotation returned no updated key."),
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
            FilterOperator.Or,
            Children:
            [
                new FilterNode(
                    FilterOperator.And,
                    Children:
                    [
                        new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                        new FilterNode(FilterOperator.Eq, CredentialAttribution.Field, ToElement(createdBy)),
                    ]),
                new FilterNode(
                    FilterOperator.And,
                    Children:
                    [
                        new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                        new FilterNode(FilterOperator.Eq, CredentialAuthor.UserField, ToElement(createdBy)),
                    ]),
            ]);
        var keys = new List<ApiKeyInfo>();
        while (true)
        {
            var res = await engine.QueryAsync(
                SystemDb,
                ApiKeysCol,
                new QueryRequest(Where: filter, Sort: [new SortSpec("id")], Limit: CursorPagination.MaxLimit, Offset: keys.Count, IncludeTotal: false),
                cancellationToken);
            var outcome = res switch
            {
                QueryResponse r => AppendKeys(keys, r),
                CollectionNotFound nf => new SystemStorageError(nf.Name),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (outcome is { } done)
            {
                return done;
            }
        }
    }

    private static ApiKeyListOutcome? AppendKeys(List<ApiKeyInfo> keys, QueryResponse response)
    {
        foreach (var doc in response.Items)
        {
            keys.Add(ToScopedApiKeyInfo(doc, null));
        }

        return response.Items.Count < CursorPagination.MaxLimit ? (ApiKeyListOutcome)keys.ToArray() : null;
    }

    public ValueTask<bool> IsApiKeyActiveForReadAsync(
        string projectId,
        string keyId,
        long tokenExpiresAtUnix,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(keyId))
        {
            return ValueTask.FromResult(false);
        }

        if (authCache.FindReadKey(keyId) is { } cached)
        {
            return ValueTask.FromResult(EvaluateReadKey(cached, projectId, tokenExpiresAtUnix));
        }

        return IsApiKeyActiveForReadSlowAsync(projectId, keyId, tokenExpiresAtUnix, cancellationToken);
    }

    private async ValueTask<bool> IsApiKeyActiveForReadSlowAsync(
        string projectId,
        string keyId,
        long tokenExpiresAtUnix,
        CancellationToken cancellationToken)
    {
        var epoch = authCache.Epoch;
        var found = await engine.GetDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => await EvaluateStoredReadKeyAsync(doc, projectId, keyId, tokenExpiresAtUnix, epoch, cancellationToken),
            DocumentNotFound => RememberInactiveReadKey(keyId, epoch),
            CollectionNotFound => RememberInactiveReadKey(keyId, epoch),
            EngineValidationFailure => RememberInactiveReadKey(keyId, epoch),
            StorageFailure => false,
        };
    }

    private async ValueTask<bool> EvaluateStoredReadKeyAsync(
        StoredDocument doc,
        string projectId,
        string keyId,
        long tokenExpiresAtUnix,
        AuthCacheEpoch epoch,
        CancellationToken cancellationToken)
    {
        var ledger = await ReadKeyLedgerAsync(doc.Id, null, cancellationToken);
        return ledger switch
        {
            ApiKeyLedgerState state => EvaluateReadKey(
                authCache.RememberReadKey(
                    keyId,
                    new CachedReadKey(
                        GetString(doc, "project_id"),
                        ApiKeyScopePolicy.FromStored(OptionalString(doc, ApiKeyScopesField)),
                        OptionalInstant(doc, ApiKeyExpiresAtField),
                        doc.CreatedAt,
                        doc.UpdatedAt,
                        Active: !state.Revoked),
                    epoch),
                projectId,
                tokenExpiresAtUnix),
            SystemStorageError => false,
        };
    }

    private bool RememberInactiveReadKey(string keyId, AuthCacheEpoch epoch)
    {
        authCache.RememberReadKey(keyId, new CachedReadKey(string.Empty, ApiKeyScopes.None, null, default, default, Active: false), epoch);
        return false;
    }

    private bool EvaluateReadKey(CachedReadKey key, string projectId, long tokenExpiresAtUnix)
    {
        if (!key.Active
            || !string.Equals(key.ProjectId, projectId, StringComparison.Ordinal)
            || (key.Scopes & ApiKeyScopes.Read) != ApiKeyScopes.Read)
        {
            return false;
        }

        if (key.ExpiresAt is { } expiresAt && expiresAt <= timeProvider.GetUtcNow())
        {
            return false;
        }

        if (key.UpdatedAt > key.CreatedAt)
        {
            var issuedAtUnix = tokenExpiresAtUnix - config.EdgeReadTokenTtlSeconds;
            if (issuedAtUnix < key.UpdatedAt.ToUnixTimeSeconds())
            {
                return false;
            }
        }

        return true;
    }

    private readonly union ApiKeyResolution(CachedApiKey, UnknownApiKey, UnauthorizedCaller);

    private async ValueTask<ApiKeyResolution> ResolveApiKeyAsync(string token, string tokenHash, CancellationToken cancellationToken)
    {
        var current = await ResolveApiKeyHashAsync(tokenHash, cancellationToken);
        return current switch
        {
            UnknownApiKey => await ResolveApiKeyHashAsync(crypto.LegacyHashToken(token), cancellationToken),
            CachedApiKey key => key,
            UnauthorizedCaller failure => failure,
        };
    }

    private async ValueTask<ApiKeyResolution> ResolveApiKeyHashAsync(string keyHash, CancellationToken cancellationToken)
    {
        var keyQuery = await engine.QueryAsync(
            SystemDb,
            ApiKeysCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "key_hash", ToElement(keyHash)), Limit: 1, IncludeTotal: false),
            cancellationToken);
        return keyQuery switch
        {
            QueryResponse resp when resp.Items.Count == 1 => await ReadApiKeyStateAsync(resp.Items[0], keyHash, cancellationToken),
            QueryResponse => new UnknownApiKey("Invalid API key."),
            CollectionNotFound => new UnauthorizedCaller("Auth store unavailable."),
            EngineValidationFailure => new UnauthorizedCaller("Auth validation failed."),
            StorageFailure => new UnauthorizedCaller("Auth storage unavailable."),
        };
    }

    private async ValueTask<ApiKeyResolution> ReadApiKeyStateAsync(StoredDocument doc, string keyHash, CancellationToken cancellationToken)
    {
        var ledger = await ReadKeyLedgerAsync(doc.Id, keyHash, cancellationToken);
        return ledger switch
        {
            ApiKeyLedgerState { Revoked: true } => new UnknownApiKey("Invalid API key."),
            ApiKeyLedgerState state => new CachedApiKey(
                doc.Id,
                GetString(doc, "project_id"),
                GetString(doc, "name"),
                ApiKeyScopePolicy.FromStored(OptionalString(doc, ApiKeyScopesField)),
                GetOptionalString(doc, "prefix"),
                OptionalInstant(doc, ApiKeyExpiresAtField),
                Latest(state.LastUsedAt, OptionalInstant(doc, ApiKeyLastUsedAtField))),
            SystemStorageError => new UnauthorizedCaller("Auth storage unavailable."),
        };
    }

    private CallerIdentity AdmitApiKey(CachedApiKey key)
    {
        var now = timeProvider.GetUtcNow();
        if (PlatformIdentity.IsPlatformProject(key.ProjectId))
        {
            return new UnauthorizedCaller("The platform project requires an owner session.");
        }

        if (key.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            return new UnauthorizedCaller("API key expired.");
        }

        if (key.Scopes == ApiKeyScopes.None)
        {
            return new UnauthorizedCaller("API key has no scopes.");
        }

        TrackKeyUsage(key.KeyId, key.LastUsedAt, now);
        return key.Identity;
    }

    private void TrackKeyUsage(string keyId, DateTimeOffset? storedLastUsed, DateTimeOffset now)
    {
        if (storedLastUsed is { } stored && now - stored < KeyUsageInterval)
        {
            return;
        }

        if (_keyUsage.TryGetValue(keyId, out var seen) && now - seen < KeyUsageInterval)
        {
            return;
        }

        lock (_keyUsageGate)
        {
            var tracked = _keyUsage.TryGetValue(keyId, out var recorded);
            if (tracked && now - recorded < KeyUsageInterval)
            {
                return;
            }

            if (!tracked && _keyUsage.Count >= MaxTrackedKeyUsage && !SweepKeyUsage(now))
            {
                return;
            }

            _keyUsage[keyId] = now;
        }

        _ = RecordKeyUsageAsync(keyId, now);
    }

    private bool SweepKeyUsage(DateTimeOffset now)
    {
        if (now < _keyUsageSweepAt)
        {
            return false;
        }

        var oldest = now;
        foreach (var (keyId, usedAt) in _keyUsage)
        {
            if (now - usedAt >= KeyUsageInterval)
            {
                _keyUsage.TryRemove(keyId, out _);
            }
            else if (usedAt < oldest)
            {
                oldest = usedAt;
            }
        }

        _keyUsageSweepAt = oldest + KeyUsageInterval;
        return _keyUsage.Count < MaxTrackedKeyUsage;
    }

    public void ForgetApiKeyUsage(IReadOnlyList<ApiKeyInfo> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        lock (_keyUsageGate)
        {
            foreach (var key in keys)
            {
                _keyUsage.TryRemove(key.Id, out _);
            }
        }
    }

    private void ForgetKeyUsage(string keyId)
    {
        lock (_keyUsageGate)
        {
            _keyUsage.TryRemove(keyId, out _);
        }
    }

    private static ApiKeyInfo ToScopedApiKeyInfo(StoredDocument doc, DateTimeOffset? ledgerLastUsed) =>
        new(
            doc.Id,
            GetString(doc, "project_id"),
            GetString(doc, "name"),
            GetString(doc, "prefix"),
            doc.CreatedAt,
            ApiKeyScopePolicy.ToNames(ApiKeyScopePolicy.FromStored(OptionalString(doc, ApiKeyScopesField))),
            OptionalInstant(doc, ApiKeyExpiresAtField),
            Latest(ledgerLastUsed, OptionalInstant(doc, ApiKeyLastUsedAtField)));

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
