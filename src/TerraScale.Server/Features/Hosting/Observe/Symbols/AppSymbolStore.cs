using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Symbols;

public sealed class AppSymbolStore(
    DocumentEngine engine,
    HostingDatabase database,
    IAppBlobs blobs,
    TimeProvider time)
{
    public const string Collection = "hosted_app_symbols";
    private static readonly SemaphoreSlim ValidationSlots = new(2, 2);
    private const int MaxListedReleases = 1000;

    public static CreateCollectionRequest Definitions(FieldDefinition project) =>
        new(
            Collection,
            CollectionMode.Schema,
            [
                project,
                new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: HostingSchema.Apps, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("app_name", FieldType.Text, Required: true, MinLength: 1, MaxLength: 63),
                new FieldDefinition("version", FieldType.Text, Required: true, MinLength: 64, MaxLength: 64),
                new FieldDefinition("symbols", FieldType.Json, Required: true),
                new FieldDefinition("created_at", FieldType.DateTime, Required: true),
            ],
            [
                new IndexDefinition("hosted_app_symbols_project", ["project_id"]),
                new IndexDefinition("hosted_app_symbols_app", ["app_id"]),
            ]);

    public static string DocumentId(AppKey key, string version) => $"{key.Id}_{version}";

    public async ValueTask<AppReleaseSymbolsResult> PutAsync(
        AppKey key,
        string version,
        IReadOnlyList<AppSymbolEntry> symbols,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name) || !AppOrigins.IsValidVersion(version))
        {
            return HostingError.Invalid("Invalid application or release version.");
        }

        if (symbols is null)
        {
            return HostingError.Invalid("Supply a list of symbol entries.");
        }

        if (symbols.Count > AppSymbolLimits.MaxSymbolsPerRelease)
        {
            return HostingError.Invalid($"A release may attach at most {AppSymbolLimits.MaxSymbolsPerRelease} symbol files.");
        }

        long totalBytes = 0;
        var seenTargets = new HashSet<(AppSymbolKind, string)>();
        var digests = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new AppSymbolEntry[symbols.Count];

        for (var i = 0; i < symbols.Count; i++)
        {
            var entry = symbols[i];
            if (entry is null)
            {
                return HostingError.Invalid("Symbol entries must not be null.");
            }

            if (!AppOrigins.IsValidVersion(entry.Sha256))
            {
                return HostingError.Invalid("Symbol digest must be a lowercase SHA-256 string.");
            }

            if (!SymbolPathRules.IsValidTarget(entry.Target))
            {
                return HostingError.Invalid($"Invalid symbol target '{entry.Target}'.");
            }

            if (entry.Bytes <= 0 || entry.Bytes > AppSymbolLimits.MaxSymbolFileBytes)
            {
                return new HostingError(413, "symbol_too_large", $"Each symbol file must be between 1 and {AppSymbolLimits.MaxSymbolFileBytes} bytes.");
            }

            if (totalBytes > AppSymbolLimits.MaxSymbolBundleBytes - entry.Bytes)
            {
                return new HostingError(413, "symbols_too_large", $"Total symbol size per release must not exceed {AppSymbolLimits.MaxSymbolBundleBytes} bytes.");
            }

            if (!seenTargets.Add((entry.Kind, entry.Target)))
            {
                return HostingError.Invalid($"Duplicate symbol entry for '{entry.Target}'.");
            }

            totalBytes += entry.Bytes;
            digests.Add(entry.Sha256);
            normalized[i] = entry;
        }

        if (digests.Count > 0)
        {
            var missing = await blobs.MissingAsync(key, digests.ToArray(), cancellationToken).ConfigureAwait(false);
            switch (missing)
            {
                case IReadOnlyList<string> missingList when missingList.Count > 0:
                    return new HostingError(400, "missing_blobs", "Upload all symbol blobs before attaching them to a release.");
                case IReadOnlyList<string>:
                    break;
                case HostingError error:
                    return error;
            }
        }

        for (var i = 0; i < normalized.Length; i++)
        {
            HostingResult check;
            await ValidationSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                check = await ValidateBlobAsync(key, normalized[i], cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ValidationSlots.Release();
            }

            if (check is HostingError invalidError)
            {
                return invalidError;
            }
        }

        var now = time.GetUtcNow();
        var docId = DocumentId(key, version);
        var serializedSymbols = JsonSerializer.SerializeToElement(normalized, HostingJson.Options);
        var payload = JsonSerializer.SerializeToElement(
            new
            {
                project_id = key.ProjectId,
                app_id = key.Id,
                app_name = key.Name,
                version,
                symbols = serializedSymbols,
                created_at = now.ToString("O", CultureInfo.InvariantCulture),
            },
            HostingJson.Options);

        var existing = await engine.GetDocumentAsync(database.DatabaseKey, Collection, docId, cancellationToken: cancellationToken).ConfigureAwait(false);
        var saved = existing switch
        {
            StoredDocument => await engine.UpdateDocumentAsync(database.DatabaseKey, Collection, docId, payload, partial: false, cancellationToken).ConfigureAwait(false),
            DocumentNotFound => await engine.InsertDocumentAsync(database.DatabaseKey, Collection, payload, docId, cancellationToken).ConfigureAwait(false),
            CollectionNotFound or EngineValidationFailure or StorageFailure => null,
        };

        if (saved is null)
        {
            return HostingError.Storage();
        }

        return saved switch
        {
            StoredDocument doc => ReadRecord(doc, key, version),
            UniqueConstraintFailure => HostingError.Conflict(),
            ForeignKeyFailure => HostingError.Missing(),
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppReleaseSymbolsResult> GetAsync(AppKey key, string version, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name) || !AppOrigins.IsValidVersion(version))
        {
            return HostingError.Invalid("Invalid application or release version.");
        }

        var docId = DocumentId(key, version);
        return await engine.GetDocumentAsync(database.DatabaseKey, Collection, docId, cancellationToken: cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument doc => ReadRecord(doc, key, version),
            DocumentNotFound => HostingError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<HostingResult> DeleteReleaseAsync(AppKey key, string version, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name) || !AppOrigins.IsValidVersion(version))
        {
            return HostingError.Invalid("Invalid application or release version.");
        }

        var docId = DocumentId(key, version);
        var deleted = await engine.DeleteDocumentAsync(database.DatabaseKey, Collection, docId, cancellationToken).ConfigureAwait(false);
        switch (deleted)
        {
            case DocumentDeleted or DocumentNotFound:
                break;
            case CollectionNotFound or ForeignKeyFailure or StorageFailure:
                return HostingError.Storage();
        }

        return new HostingSuccess();
    }

    public async ValueTask<HostingResult> DeleteAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return HostingError.Invalid("Invalid application key.");
        }

        if (await ListAppRecordsAsync(key, cancellationToken).ConfigureAwait(false) is not { } records)
        {
            return HostingError.Storage();
        }

        foreach (var record in records)
        {
            var deleted = await engine.DeleteDocumentAsync(database.DatabaseKey, Collection, DocumentId(key, record.Version), cancellationToken).ConfigureAwait(false);
            switch (deleted)
            {
                case DocumentDeleted or DocumentNotFound:
                    break;
                case CollectionNotFound or ForeignKeyFailure or StorageFailure:
                    return HostingError.Storage();
            }
        }

        return new HostingSuccess();
    }

    public async ValueTask<HashSet<string>?> ReferencedDigestsAsync(
        AppKey key,
        IReadOnlyCollection<string>? keptVersions,
        CancellationToken cancellationToken)
    {
        if (await ListAppRecordsAsync(key, cancellationToken).ConfigureAwait(false) is not { } records)
        {
            return null;
        }

        var digests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (keptVersions is not null && !keptVersions.Contains(record.Version))
            {
                continue;
            }

            foreach (var entry in record.Symbols)
            {
                digests.Add(entry.Sha256);
            }
        }

        return digests;
    }

    private async ValueTask<List<AppReleaseSymbols>?> ListAppRecordsAsync(AppKey key, CancellationToken cancellationToken)
    {
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.Eq, "app_id", JsonSerializer.SerializeToElement(key.Id, HostingJson.Options)),
            Limit: MaxListedReleases,
            IncludeTotal: false);
        var response = await engine.QueryAsync(database.DatabaseKey, Collection, query, cancellationToken).ConfigureAwait(false);
        if (response is not QueryResponse { NextCursor: null } page)
        {
            return null;
        }

        var result = new List<AppReleaseSymbols>();
        foreach (var doc in page.Items)
        {
            if (!doc.Data.TryGetValue("version", out var stored) || stored.ValueKind != JsonValueKind.String
                || stored.GetString() is not { } version
                || ReadRecord(doc, key, version) is not AppReleaseSymbols parsed)
            {
                return null;
            }

            result.Add(parsed);
        }

        return result;
    }

    private async ValueTask<HostingResult> ValidateBlobAsync(AppKey key, AppSymbolEntry entry, CancellationToken cancellationToken)
    {
        var opened = await blobs.OpenAsync(key, entry.Sha256, 0, null, cancellationToken).ConfigureAwait(false);
        if (opened is HostingError openError)
        {
            return openError;
        }

        await using var content = opened switch
        {
            AppBlobContent blob => blob,
            HostingError => throw new InvalidOperationException(),
        };

        if (content.Bytes != entry.Bytes || content.Bytes > AppSymbolLimits.MaxSymbolFileBytes)
        {
            return new HostingError(413, "symbol_too_large", $"Symbol blob '{entry.Target}' size does not match or exceeds {AppSymbolLimits.MaxSymbolFileBytes} bytes.");
        }

        var buffer = new byte[content.Bytes];
        var read = await content.Content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read != buffer.Length)
        {
            return HostingError.Storage();
        }

        return entry.Kind switch
        {
            AppSymbolKind.Wasm => WasmSymbolTable.Parse(buffer) switch
            {
                WasmSymbolTable => new HostingSuccess(),
                SymbolParseFailure fail => HostingError.Invalid($"Invalid Wasm symbol file '{entry.Target}': {fail.Message}"),
            },
            AppSymbolKind.GuestSourceMap or AppSymbolKind.BrowserSourceMap => SourceMapReader.Parse(buffer) switch
            {
                SourceMapReader => new HostingSuccess(),
                SymbolParseFailure fail => HostingError.Invalid($"Invalid source map '{entry.Target}': {fail.Message}"),
            },
            _ => HostingError.Invalid($"Unsupported symbol kind for '{entry.Target}'."),
        };
    }

    private static AppReleaseSymbolsResult ReadRecord(StoredDocument doc, AppKey key, string version)
    {
        if (!doc.Data.TryGetValue("project_id", out var projectEl) || projectEl.ValueKind != JsonValueKind.String
            || !projectEl.ValueEquals(key.ProjectId)
            || !doc.Data.TryGetValue("app_name", out var appEl) || appEl.ValueKind != JsonValueKind.String
            || !appEl.ValueEquals(key.Name)
            || !doc.Data.TryGetValue("symbols", out var symbolsEl) || symbolsEl.ValueKind != JsonValueKind.Array
            || !doc.Data.TryGetValue("created_at", out var createdEl) || createdEl.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(createdEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var createdAt))
        {
            return HostingError.Storage();
        }

        try
        {
            var entries = JsonSerializer.Deserialize<AppSymbolEntry[]>(symbolsEl.GetRawText(), HostingJson.Options);
            if (entries is null)
            {
                return HostingError.Storage();
            }

            return new AppReleaseSymbols(key, version, entries, createdAt);
        }
        catch (JsonException)
        {
            return HostingError.Storage();
        }
    }
}
