using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Secrets;

public sealed partial class AppSecretStore : IAppSecrets, IDisposable
{
    public const string Collection = "hosted_app_secrets";
    public const string PreviewCollection = "hosted_preview_secrets";
    private readonly AppLogStream? _logs;

    private static string StoreName(AppKey key) => key.Preview is null ? Collection : PreviewCollection;
    private static string ScopeName(AppKey key, string name) => key.Preview is null ? name : "preview/" + name;
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(30);
    public const int DefaultMaxCacheEntries = 1024;

    private const int MaxWriteAttempts = 5;
    private const int ListPageSize = 200;

    private static readonly string[] MetadataFields =
    [
        "project_id",
        "app_id",
        "name",
        "kind",
        "version",
        "byte_length",
        "cert_not_after",
        "updated_at",
        "updated_by",
    ];

    private static readonly string[] OpenHeaderFields =
    [
        "project_id",
        "app_id",
        "name",
        "kind",
        "version",
    ];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly DocumentEngine _engine;
    private readonly HostingDatabase _database;
    private readonly AppSecretCipher _cipher;
    private readonly TimeProvider _time;
    private readonly ILogger<AppSecretStore> _logger;
    private readonly ITimer _sweep;
    private readonly TimeSpan _cacheTtl;
    private readonly int _maxCacheEntries;
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<CacheKey, CacheEntry> _cache = [];
    private readonly Dictionary<string, CacheKey> _activeByDocId = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheKey> _lru = new();
    private readonly IDisposable _localSub;
    private readonly IDisposable _remoteSub;
    private readonly IDisposable _restoreSub;
    private readonly IDisposable _deleteSub;
    private bool _disposed;

    public AppSecretStore(
        DocumentEngine engine,
        HostingDatabase database,
        AppSecretCipher cipher,
        TimeProvider time,
        ILogger<AppSecretStore> logger,
        AppSecretStoreOptions? options = null,
        AppLogStream? logs = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(cipher);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _logs = logs;
        _engine = engine;
        _database = database;
        _cipher = cipher;
        _time = time;
        _logger = logger;
        _cacheTtl = options?.CacheTtl is { } ttl && ttl > TimeSpan.Zero ? ttl : DefaultCacheTtl;
        _maxCacheEntries = options?.MaxCacheEntries is { } max && max > 0 ? max : DefaultMaxCacheEntries;
        _localSub = engine.AddLocalCommitListener(OnBatch);
        _remoteSub = engine.AddRemoteApplyListener(OnBatch);
        _restoreSub = engine.AddDatabaseRestoredListener(OnRestored);
        _deleteSub = engine.AddDatabaseDeletedListener(OnDeleted);
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(_cacheTtl.TotalMilliseconds, 1, 5000));
        _sweep = time.CreateTimer(static state => ((AppSecretStore)state!).EvictExpired(), this, interval, interval);
    }

    public static CreateCollectionRequest Definitions(FieldDefinition project) => Definitions(project, Collection);
    public static CreateCollectionRequest PreviewDefinitions(FieldDefinition project) => Definitions(project, PreviewCollection);

    private static CreateCollectionRequest Definitions(FieldDefinition project, string collection) =>
        new(
            collection,
            CollectionMode.Schema,
            [
                project,
                new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: HostingSchema.Apps, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("name", FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
                new FieldDefinition("kind", FieldType.Text, Required: true, AllowedValues: [AppSecretKinds.Text, AppSecretKinds.Pkcs12, AppSecretKinds.Pem]),
                new FieldDefinition("version", FieldType.Whole, Required: true, Min: 1),
                new FieldDefinition("key_id", FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
                new FieldDefinition("sealed", FieldType.Text, Required: true),
                new FieldDefinition("byte_length", FieldType.Whole, Required: true, Min: 1, Max: AppSecretLimits.MaxPlainBytes),
                new FieldDefinition("cert_not_after", FieldType.DateTime),
                new FieldDefinition("updated_at", FieldType.DateTime, Required: true),
                new FieldDefinition("updated_by", FieldType.Text, Required: true, MinLength: 1, MaxLength: AppSecretLimits.MaxUpdatedByLength),
            ],
            [
                new IndexDefinition(collection + "_project", ["project_id"]),
                new IndexDefinition(collection + "_app_name", ["app_id", "name"], Unique: true),
            ]);

    public static string SecretId(string projectId, string appId, string name)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"app-secret\n{projectId}\n{appId}\n{name}"));
        return Convert.ToHexStringLower(digest.AsSpan(0, 16));
    }

    public async ValueTask<AppSecretMetaResult> SetAsync(
        AppKey key,
        string name,
        AppSecretInput input,
        string updatedBy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(input);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return HostingError.Invalid("Invalid application identifier.");
        }

        if (!AppSecretNames.IsValid(name))
        {
            return HostingError.Invalid("Secret names match ^[A-Z_][A-Z0-9_]{0,63}$.");
        }

        if (string.IsNullOrWhiteSpace(updatedBy) || updatedBy.Length > AppSecretLimits.MaxUpdatedByLength)
        {
            return HostingError.Invalid("Invalid secret actor identifier.");
        }

        if (!TryPreparePlaintext(input, out var plaintext, out var certNotAfter, out var validationError))
        {
            return HostingError.Invalid(validationError);
        }

        try
        {
            var appId = key.Id;
            var id = SecretId(key.ProjectId, appId, ScopeName(key, name));
            var kindText = AppSecretKinds.Format(input.Kind);
            var now = _time.GetUtcNow();

            for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
            {
                var existing = await _engine.GetDocumentAsync(_database.DatabaseKey, StoreName(key), id, cancellationToken: cancellationToken).ConfigureAwait(false);
                switch (existing)
                {
                    case DocumentNotFound:
                    {
                        var counted = await _engine.CountDocumentsAsync(
                            _database.DatabaseKey,
                            StoreName(key),
                            Eq("app_id", appId),
                            cancellationToken).ConfigureAwait(false);
                        switch (counted)
                        {
                            case long count when count >= AppSecretLimits.MaxPerApp:
                                return new HostingError(409, "secret_limit_exceeded", $"An app holds at most {AppSecretLimits.MaxPerApp} secrets.");
                            case long:
                                break;
                            case CollectionNotFound or EngineValidationFailure or StorageFailure:
                                return HostingError.Storage();
                        }

                        const long version = 1;
                        var sealedSecret = _cipher.Seal(plaintext, new AppSecretAad(key.ProjectId, appId, ScopeName(key, name), input.Kind, version));
                        var payload = BuildPayload(key.ProjectId, appId, name, kindText, version, sealedSecret, plaintext.Length, certNotAfter, now, updatedBy);
                        var inserted = await _engine.InsertDocumentAsync(_database.DatabaseKey, StoreName(key), payload, id, cancellationToken).ConfigureAwait(false);
                        switch (inserted)
                        {
                            case StoredDocument document:
                                EvictByDocId(id);
                                return ToMetadata(document, key.Preview is not null);
                            case UniqueConstraintFailure:
                                continue;
                            case ForeignKeyFailure:
                                return HostingError.Missing();
                            case CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure:
                                return HostingError.Storage();
                        }

                        break;
                    }
                    case StoredDocument current:
                    {
                        if (!MatchesOwner(current, key.ProjectId, appId, name) || !TryReadLong(current, "version", out var currentVersion) || currentVersion < 1)
                        {
                            return HostingError.Storage();
                        }

                        if (currentVersion == long.MaxValue)
                        {
                            return HostingError.Conflict();
                        }

                        var nextVersion = currentVersion + 1;
                        var sealedSecret = _cipher.Seal(plaintext, new AppSecretAad(key.ProjectId, appId, ScopeName(key, name), input.Kind, nextVersion));
                        var payload = BuildPayload(key.ProjectId, appId, name, kindText, nextVersion, sealedSecret, plaintext.Length, certNotAfter, now, updatedBy);
                        var expectedUpdatedAt = current.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);
                        var updated = await _engine.UpdateDocumentConditionalAsync(
                            _database.DatabaseKey,
                            StoreName(key),
                            id,
                            payload,
                            partial: false,
                            expectedUpdatedAt,
                            cancellationToken).ConfigureAwait(false);
                        switch (updated)
                        {
                            case StoredDocument document:
                                EvictByDocId(id);
                                return ToMetadata(document, key.Preview is not null);
                            case PreconditionFailed or UniqueConstraintFailure or DocumentNotFound:
                                continue;
                            case ForeignKeyFailure:
                                return HostingError.Missing();
                            case CollectionNotFound or EngineValidationFailure or StorageFailure:
                                return HostingError.Storage();
                        }

                        break;
                    }
                    case CollectionNotFound or EngineValidationFailure or StorageFailure:
                        return HostingError.Storage();
                }
            }

            return HostingError.Conflict();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async ValueTask<AppSecretListResult> ListAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return HostingError.Invalid("Invalid application identifier.");
        }

        var appId = key.Id;
        var items = new List<AppSecretMetadata>();
        string? cursor = null;
        do
        {
            var request = new QueryRequest(
                Where: Eq("app_id", appId),
                Sort: [new SortSpec("name")],
                Limit: ListPageSize,
                Cursor: cursor,
                Select: MetadataFields,
                IncludeTotal: false);
            switch (await _engine.QueryAsync(_database.DatabaseKey, StoreName(key), request, cancellationToken).ConfigureAwait(false))
            {
                case QueryResponse page:
                    foreach (var document in page.Items)
                    {
                        if (!MatchesProjectAndApp(document, key.ProjectId, appId) || ReadMetadata(document) is not { } meta)
                        {
                            return HostingError.Storage();
                        }

                        items.Add(meta with { Preview = key.Preview is not null });
                    }

                    cursor = page.Items.Count == ListPageSize ? page.NextCursor : null;
                    break;
                case CollectionNotFound or EngineValidationFailure or StorageFailure:
                    return HostingError.Storage();
            }
        }
        while (cursor is not null);

        return new AppSecretListResponse(items);
    }

    public async ValueTask<AppSecretMetaResult> GetMetadataAsync(AppKey key, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return HostingError.Invalid("Invalid application identifier.");
        }

        if (!AppSecretNames.IsValid(name))
        {
            return HostingError.Invalid("Secret names match ^[A-Z_][A-Z0-9_]{0,63}$.");
        }

        var appId = key.Id;
        var id = SecretId(key.ProjectId, appId, ScopeName(key, name));
        return await _engine.GetDocumentAsync(_database.DatabaseKey, StoreName(key), id, select: MetadataFields, cancellationToken: cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument document when MatchesOwner(document, key.ProjectId, appId, name) && ReadMetadata(document) is { } meta => meta with { Preview = key.Preview is not null },
            StoredDocument => HostingError.Storage(),
            DocumentNotFound => SecretMissing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppSecretDeleteResult> DeleteAsync(AppKey key, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return HostingError.Invalid("Invalid application identifier.");
        }

        if (!AppSecretNames.IsValid(name))
        {
            return HostingError.Invalid("Secret names match ^[A-Z_][A-Z0-9_]{0,63}$.");
        }

        var appId = key.Id;
        var id = SecretId(key.ProjectId, appId, ScopeName(key, name));
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var existing = await _engine.GetDocumentAsync(_database.DatabaseKey, StoreName(key), id, select: OpenHeaderFields, cancellationToken: cancellationToken).ConfigureAwait(false);
            switch (existing)
            {
                case DocumentNotFound:
                    return SecretMissing();
                case StoredDocument current:
                    if (!MatchesOwner(current, key.ProjectId, appId, name))
                    {
                        return HostingError.Storage();
                    }

                    var expectedUpdatedAt = current.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);
                    var deleted = await _engine.DeleteDocumentConditionalAsync(_database.DatabaseKey, StoreName(key), id, expectedUpdatedAt, cancellationToken).ConfigureAwait(false);
                    switch (deleted)
                    {
                        case DocumentDeleted:
                            EvictByDocId(id);
                            return new AppSecretDeletedResponse(name, true);
                        case DocumentNotFound:
                            EvictByDocId(id);
                            return SecretMissing();
                        case PreconditionFailed:
                            continue;
                        case CollectionNotFound or EngineValidationFailure or ForeignKeyFailure or StorageFailure:
                            return HostingError.Storage();
                    }

                    break;
                case CollectionNotFound or EngineValidationFailure or StorageFailure:
                    return HostingError.Storage();
            }
        }

        return HostingError.Conflict();
    }

    public async ValueTask<AppSecretResult> OpenAsync(AppKey key, string name, CancellationToken cancellationToken)
    {
        if (key.Preview is not { } scope)
        {
            return await OpenValueAsync(key, name, cancellationToken);
        }
        if (scope.Secrets == "production")
        {
            return await OpenValueAsync(key with { Preview = null }, name, cancellationToken);
        }
        var result = await OpenValueAsync(key, name, cancellationToken);
        if (result is HostFailure { Code: "not_found" })
        {
            if (scope.Secrets == "fallback")
            {
                return await OpenValueAsync(key with { Preview = null }, name, cancellationToken);
            }
            _logs?.RecordGuestLine(key, AppLogLevel.Warn, $"{name} has no preview value. Run ts secrets set {name} --preview.",
                null, scope.Id, string.Empty);
        }
        return result;
    }

    private async ValueTask<AppSecretResult> OpenValueAsync(AppKey key, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name) || !AppSecretNames.IsValid(name))
        {
            return HostFailure.Invalid("Invalid secret name.");
        }

        var appId = key.Id;
        var id = SecretId(key.ProjectId, appId, ScopeName(key, name));
        try
        {
            var header = await _engine.GetDocumentAsync(_database.DatabaseKey, StoreName(key), id, select: OpenHeaderFields, cancellationToken: cancellationToken).ConfigureAwait(false);
            switch (header)
            {
                case DocumentNotFound:
                    EvictByDocId(id);
                    return HostFailure.Missing("The secret was not found.");
                case StoredDocument meta:
                    if (!MatchesOwner(meta, key.ProjectId, appId, name)
                        || !TryReadKind(meta, out var kind)
                        || !TryReadLong(meta, "version", out var version)
                        || version < 1)
                    {
                        return HostFailure.Internal();
                    }

                    var cacheKey = new CacheKey(id, version);
                    if (TryGetCached(cacheKey, kind, out var cachedBytes))
                    {
                        return new AppSecret(name, kind, version, cachedBytes) { Preview = key.Preview is not null };
                    }

                    break;
                case CollectionNotFound or EngineValidationFailure or StorageFailure:
                    return HostFailure.Unavailable("The secret store is unavailable.");
            }

            var full = await _engine.GetDocumentAsync(_database.DatabaseKey, StoreName(key), id, cancellationToken: cancellationToken).ConfigureAwait(false);
            switch (full)
            {
                case DocumentNotFound:
                    EvictByDocId(id);
                    return HostFailure.Missing("The secret was not found.");
                case StoredDocument doc:
                {
                    if (!MatchesOwner(doc, key.ProjectId, appId, name)
                        || !TryReadKind(doc, out var kind)
                        || !TryReadLong(doc, "version", out var version)
                        || version < 1
                        || ReadString(doc, "key_id") is not { } keyId
                        || ReadString(doc, "sealed") is not { } ciphertext)
                    {
                        return HostFailure.Internal();
                    }

                    var cacheKey = new CacheKey(id, version);
                    if (TryGetCached(cacheKey, kind, out var cachedBytes))
                    {
                        return new AppSecret(name, kind, version, cachedBytes) { Preview = key.Preview is not null };
                    }

                    var aad = new AppSecretAad(key.ProjectId, appId, ScopeName(key, name), kind, version);
                    var opened = _cipher.Open(new SealedAppSecret(keyId, ciphertext), aad);
                    switch (opened)
                    {
                        case byte[] plain:
                            var copy = plain.ToArray();
                            StoreCached(cacheKey, kind, plain);
                            return new AppSecret(name, kind, version, copy) { Preview = key.Preview is not null };
                        case AppSecretDecryptFailed failed:
                            LogOpenFailed(_logger, key.ProjectId, key.Name, name, failed.Reason);
                            return HostFailure.Internal();
                    }

                    return HostFailure.Internal();
                }
                case CollectionNotFound or EngineValidationFailure or StorageFailure:
                    return HostFailure.Unavailable("The secret store is unavailable.");
            }

            return HostFailure.Internal();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    public void Dispose()
    {
        lock (_cacheLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ClearCacheLocked();
        }

        _sweep.Dispose();
        _localSub.Dispose();
        _remoteSub.Dispose();
        _restoreSub.Dispose();
        _deleteSub.Dispose();
    }
    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to open app secret {SecretName} for project {ProjectId} app {AppName}: {Reason}.")]
    private static partial void LogOpenFailed(ILogger logger, string projectId, string appName, string secretName, string reason);
}
