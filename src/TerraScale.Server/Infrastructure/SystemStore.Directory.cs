using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public readonly record struct OrdinaryDirectoryMode;

public readonly record struct TenantDirectoryMode(string TenantId, string? Environment, string? Service);

public readonly record struct ExactHandleDirectoryMode(string Handle, string? TenantId, string? Environment, string? Service);

public readonly union DatabaseDirectoryMode(OrdinaryDirectoryMode, TenantDirectoryMode, ExactHandleDirectoryMode);

public sealed record DatabaseDirectorySpec(
    DatabaseDirectoryMode Mode,
    string? Search,
    int Limit,
    string? Cursor,
    bool IncludeSystem);

public sealed record DatabaseDirectorySlice(
    IReadOnlyList<DatabaseInfo> Items,
    string? NextCursor,
    long? Total);

public readonly union DatabaseDirectoryListOutcome(DatabaseDirectorySlice, SystemValidation, SystemStorageError);

public readonly record struct DatabaseStorageSummary(long? StorageBytes, string? Tier);

public readonly record struct StorageSummarySkipped;

public readonly union DatabaseStorageSummaryBatchOutcome(
    IReadOnlyDictionary<string, DatabaseStorageSummary>,
    StorageSummarySkipped);

internal sealed record DecodedDirectoryCursor(IReadOnlyList<string> Keys);

internal readonly union DirectoryCursorOutcome(DecodedDirectoryCursor, SystemValidation);

internal static class DatabaseDirectoryCursorCodec
{
    private const int CurrentVersion = 1;
    private const int MaxCursorLength = 2048;
    private const int MaxKeyValueLength = 128;

    internal static string ComputeScopeHash(
        string projectId,
        DatabaseDirectoryMode mode,
        string? search,
        bool includeSystem)
    {
        var (modeTag, tenantId, environment, service, handle) = mode switch
        {
            OrdinaryDirectoryMode => ("ord", string.Empty, string.Empty, string.Empty, string.Empty),
            TenantDirectoryMode tenant => (
                "ten",
                tenant.TenantId,
                tenant.Environment ?? string.Empty,
                tenant.Service ?? string.Empty,
                string.Empty),
            ExactHandleDirectoryMode exact => (
                "hdl",
                exact.TenantId ?? string.Empty,
                exact.Environment ?? string.Empty,
                exact.Service ?? string.Empty,
                exact.Handle),
        };
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(projectId);
            writer.WriteStringValue(modeTag);
            writer.WriteStringValue(tenantId);
            writer.WriteStringValue(environment);
            writer.WriteStringValue(service);
            writer.WriteStringValue(handle);
            writer.WriteStringValue(search ?? string.Empty);
            writer.WriteBooleanValue(includeSystem);
            writer.WriteEndArray();
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(buffer.WrittenSpan, digest);
        return Convert.ToHexStringLower(digest[..16]);
    }

    internal static string Encode(string scopeHash, IReadOnlyList<string> keys)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v"u8, CurrentVersion);
            writer.WriteString("h"u8, scopeHash);
            writer.WriteStartArray("k"u8);
            for (var i = 0; i < keys.Count; i++)
            {
                writer.WriteStringValue(keys[i]);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Base64Url.EncodeToString(buffer.WrittenSpan);
    }

    internal static DirectoryCursorOutcome Decode(string rawCursor, string expectedScopeHash, int expectedArity)
    {
        if (rawCursor.Length is 0 or > MaxCursorLength || !Base64Url.IsValid(rawCursor))
        {
            return new SystemValidation("cursor is invalid.");
        }

        var maxDecoded = Base64Url.GetMaxDecodedLength(rawCursor.Length);
        byte[]? rented = null;
        Span<byte> decoded = maxDecoded <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(maxDecoded));
        try
        {
            if (!Base64Url.TryDecodeFromChars(rawCursor, decoded, out var written))
            {
                return new SystemValidation("cursor is invalid.");
            }

            JsonElement root;
            try
            {
                var reader = new Utf8JsonReader(decoded[..written]);
                root = JsonElement.ParseValue(ref reader);
                if (reader.Read())
                {
                    return new SystemValidation("cursor is invalid.");
                }
            }
            catch (JsonException)
            {
                return new SystemValidation("cursor is invalid.");
            }

            return ParsePayload(root, expectedScopeHash, expectedArity);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static DirectoryCursorOutcome ParsePayload(JsonElement root, string expectedScopeHash, int expectedArity)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("v", out var version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var versionValue)
            || versionValue != CurrentVersion
            || !root.TryGetProperty("h", out var scope)
            || scope.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("k", out var keysElement)
            || keysElement.ValueKind != JsonValueKind.Array)
        {
            return new SystemValidation("cursor is invalid.");
        }

        if (!string.Equals(scope.GetString(), expectedScopeHash, StringComparison.Ordinal))
        {
            return new SystemValidation("cursor does not match this directory query.");
        }

        if (keysElement.GetArrayLength() != expectedArity)
        {
            return new SystemValidation("cursor is invalid.");
        }

        var keys = new string[expectedArity];
        var index = 0;
        foreach (var item in keysElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String
                || item.GetString() is not { Length: > 0 and <= MaxKeyValueLength } value)
            {
                return new SystemValidation("cursor is invalid.");
            }

            keys[index++] = value;
        }

        return new DecodedDirectoryCursor(keys);
    }
}

public sealed partial class SystemStore
{
    public const int MaxDirectorySummaryBatch = 100;

    private const string DirectoryPrefixBound = "\U0010FFFF";

    private static readonly string[] ProtectedPlatformDatabaseNames =
    [
        PlatformIdentity.SystemDatabaseName,
        PlatformIdentity.AuthDatabaseName,
        PlatformIdentity.DashboardDatabaseName,
    ];

    private static readonly string[] ResidencySummaryFields =
    [
        "database_key",
        "tier",
        "raw_bytes",
        "compressed_bytes",
    ];

    private static readonly SortSpec[] OrdinaryDirectorySort =
    [
        new("name"),
        new("id"),
    ];

    private static readonly SortSpec[] TenantNameDirectorySort =
    [
        new("tenant_name"),
        new("id"),
    ];

    private static readonly SortSpec[] TenantServiceDirectorySort =
    [
        new("tenant_service"),
        new("tenant_name"),
        new("id"),
    ];

    private static readonly SortSpec[] TenantFullDirectorySort =
    [
        new("tenant_environment"),
        new("tenant_service"),
        new("tenant_name"),
        new("id"),
    ];

    private static readonly IReadOnlyDictionary<string, DatabaseStorageSummary> EmptyStorageSummaries =
        new Dictionary<string, DatabaseStorageSummary>(0, StringComparer.Ordinal);

    private static readonly Dictionary<string, ResidencyMetadata> EmptyResidency = new(0, StringComparer.Ordinal);

    private readonly record struct ResidencyMetadata(string Tier, long RawBytes, long CompressedBytes);

    public ValueTask<DatabaseDirectoryListOutcome> QueryDatabaseDirectoryAsync(
        string projectId,
        DatabaseDirectorySpec spec,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Limit is < 1 or > 999)
        {
            return ValueTask.FromResult<DatabaseDirectoryListOutcome>(new SystemValidation("limit is out of range."));
        }

        return spec.Mode switch
        {
            ExactHandleDirectoryMode exact => QueryExactHandleDirectoryAsync(projectId, exact, spec, cancellationToken),
            OrdinaryDirectoryMode => QueryOrdinaryDirectoryAsync(projectId, spec, cancellationToken),
            TenantDirectoryMode tenant => QueryTenantDirectoryAsync(projectId, tenant, spec, cancellationToken),
        };
    }

    public async ValueTask<DatabaseStorageSummaryBatchOutcome> BatchDatabaseStorageSummariesAsync(
        string projectId,
        IReadOnlyList<DatabaseInfo> databases,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(databases);
        if (databases.Count == 0)
        {
            return EmptyStorageSummaries;
        }

        if (databases.Count > MaxDirectorySummaryBatch)
        {
            return new StorageSummarySkipped();
        }

        var summaries = new Dictionary<string, DatabaseStorageSummary>(databases.Count, StringComparer.Ordinal);
        List<int>? unresolved = null;
        var engineKeys = new string[databases.Count];
        for (var i = 0; i < databases.Count; i++)
        {
            var db = databases[i];
            var engineKey = ResolveEngineKey(projectId, db.Name);
            engineKeys[i] = engineKey;
            var slot = engine.HotCache.Peek(engineKey);
            if (slot is { State: HotState.Hot } && PositiveOrNull(slot.DiskBytes) is { } hotBytes)
            {
                summaries[db.Name] = new DatabaseStorageSummary(hotBytes, StorageTier.Hot);
                continue;
            }

            (unresolved ??= new List<int>(databases.Count - i)).Add(i);
        }

        if (unresolved is null)
        {
            return summaries;
        }

        var residencyIds = new string[unresolved.Count];
        for (var i = 0; i < unresolved.Count; i++)
        {
            residencyIds[i] = TieredStorageStore.DocumentId(engine.NodeId, engineKeys[unresolved[i]]);
        }

        var residencyQuery = await engine.QueryAsync(
            SystemDb,
            TieredStorageStore.Collection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.In, "id", ToStringArrayElement(residencyIds)),
                Select: ResidencySummaryFields,
                Limit: residencyIds.Length,
                IncludeTotal: false),
            cancellationToken);

        Dictionary<string, ResidencyMetadata>? residencyByKey = residencyQuery switch
        {
            QueryResponse response => ReadResidencyMetadata(response.Items),
            CollectionNotFound => EmptyResidency,
            EngineValidationFailure => null,
            StorageFailure => null,
        };
        if (residencyByKey is null)
        {
            return new StorageSummarySkipped();
        }

        for (var i = 0; i < unresolved.Count; i++)
        {
            var idx = unresolved[i];
            var db = databases[idx];
            var engineKey = engineKeys[idx];
            var slot = engine.HotCache.Peek(engineKey);
            var hasResidency = residencyByKey.TryGetValue(engineKey, out var residency);
            if (slot is { State: HotState.Hot })
            {
                var bytes = PositiveOrNull(slot.DiskBytes)
                    ?? (hasResidency ? PositiveOrNull(residency.RawBytes) : null);
                summaries[db.Name] = new DatabaseStorageSummary(bytes, StorageTier.Hot);
            }
            else if (hasResidency)
            {
                var bytes = string.Equals(residency.Tier, StorageTier.Cold, StringComparison.Ordinal)
                    ? PositiveOrNull(residency.RawBytes) ?? PositiveOrNull(residency.CompressedBytes)
                    : PositiveOrNull(residency.RawBytes);
                summaries[db.Name] = new DatabaseStorageSummary(bytes, residency.Tier);
            }
            else
            {
                summaries[db.Name] = new DatabaseStorageSummary(null, null);
            }
        }

        return summaries;
    }

    private async ValueTask<DatabaseDirectoryListOutcome> QueryExactHandleDirectoryAsync(
        string projectId,
        ExactHandleDirectoryMode exact,
        DatabaseDirectorySpec spec,
        CancellationToken cancellationToken)
    {
        if (spec.Cursor is not null)
        {
            return new SystemValidation("cursor is invalid for an exact database handle lookup.");
        }

        var where = new FilterNode(
            FilterOperator.And,
            Children:
            [
                EqFilter("project_id", projectId),
                EqFilter("name", exact.Handle),
            ]);
        var res = await engine.QueryAsync(
            SystemDb,
            DatabasesCol,
            new QueryRequest(Where: where, Limit: 1, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse page => BuildExactHandleSlice(projectId, exact, spec.IncludeSystem, page.Items),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemValidation(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static DatabaseDirectorySlice BuildExactHandleSlice(
        string projectId,
        ExactHandleDirectoryMode exact,
        bool includeSystem,
        IReadOnlyList<StoredDocument> docs)
    {
        if (docs.Count == 0)
        {
            return new DatabaseDirectorySlice([], null, 0);
        }

        var db = ToDatabaseInfo(docs[0]);
        if (!includeSystem && (db.IsPlatform || PlatformIdentity.IsProtectedDatabase(projectId, db.Name)))
        {
            return new DatabaseDirectorySlice([], null, 0);
        }

        if (exact.TenantId is { } tenantId)
        {
            if (db.Tenant is not { } binding
                || !string.Equals(binding.TenantId, tenantId, StringComparison.Ordinal))
            {
                return new DatabaseDirectorySlice([], null, 0);
            }

            if (exact.Environment is { } environment
                && !string.Equals(binding.Environment, environment, StringComparison.Ordinal))
            {
                return new DatabaseDirectorySlice([], null, 0);
            }

            if (exact.Service is { } service
                && !string.Equals(binding.Service, service, StringComparison.Ordinal))
            {
                return new DatabaseDirectorySlice([], null, 0);
            }
        }

        return new DatabaseDirectorySlice([db], null, 1);
    }

    private ValueTask<DatabaseDirectoryListOutcome> QueryOrdinaryDirectoryAsync(
        string projectId,
        DatabaseDirectorySpec spec,
        CancellationToken cancellationToken)
    {
        var scopeHash = DatabaseDirectoryCursorCodec.ComputeScopeHash(projectId, spec.Mode, spec.Search, spec.IncludeSystem);
        if (spec.Cursor is { } rawCursor)
        {
            return DatabaseDirectoryCursorCodec.Decode(rawCursor, scopeHash, expectedArity: 2) switch
            {
                SystemValidation invalid => ValueTask.FromResult<DatabaseDirectoryListOutcome>(invalid),
                DecodedDirectoryCursor cursor => ExecuteOrdinaryDirectoryAsync(projectId, spec, scopeHash, cursor.Keys, cancellationToken),
            };
        }

        return ExecuteOrdinaryDirectoryAsync(projectId, spec, scopeHash, null, cancellationToken);
    }

    private async ValueTask<DatabaseDirectoryListOutcome> ExecuteOrdinaryDirectoryAsync(
        string projectId,
        DatabaseDirectorySpec spec,
        string scopeHash,
        IReadOnlyList<string>? afterKeys,
        CancellationToken cancellationToken)
    {
        List<FilterNode> filters =
        [
            EqFilter("project_id", projectId),
            new FilterNode(FilterOperator.IsNull, "tenant_id"),
        ];
        if (!spec.IncludeSystem)
        {
            filters.Add(new FilterNode(FilterOperator.NotIn, "name", ToStringArrayElement(ProtectedPlatformDatabaseNames)));
        }

        if (spec.Search is { Length: > 0 } prefix)
        {
            filters.Add(GteFilter("name", prefix));
            filters.Add(LteFilter("name", prefix + DirectoryPrefixBound));
        }

        if (afterKeys is not null)
        {
            filters.Add(GtFilter("name", afterKeys[0]));
        }

        var res = await engine.QueryAsync(
            SystemDb,
            DatabasesCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: filters),
                Sort: OrdinaryDirectorySort,
                Limit: spec.Limit + 1,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse page => BuildOrdinarySlice(page.Items, spec.Limit, scopeHash, afterKeys is null),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemValidation(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static DatabaseDirectorySlice BuildOrdinarySlice(
        IReadOnlyList<StoredDocument> docs,
        int limit,
        string scopeHash,
        bool isFirstPage)
    {
        var hasMore = docs.Count > limit;
        var count = hasMore ? limit : docs.Count;
        var items = new DatabaseInfo[count];
        for (var i = 0; i < count; i++)
        {
            items[i] = ToDatabaseInfo(docs[i]);
        }

        var nextCursor = hasMore && count > 0
            ? DatabaseDirectoryCursorCodec.Encode(scopeHash, [items[^1].Name, items[^1].Id])
            : null;
        var total = !hasMore && isFirstPage ? count : (long?)null;
        return new DatabaseDirectorySlice(items, nextCursor, total);
    }

    private ValueTask<DatabaseDirectoryListOutcome> QueryTenantDirectoryAsync(
        string projectId,
        TenantDirectoryMode tenant,
        DatabaseDirectorySpec spec,
        CancellationToken cancellationToken)
    {
        var hasEnv = tenant.Environment is { Length: > 0 };
        var hasSvc = tenant.Service is { Length: > 0 };
        var expectedArity = hasEnv ? (hasSvc ? 2 : 3) : 4;
        var scopeHash = DatabaseDirectoryCursorCodec.ComputeScopeHash(projectId, spec.Mode, spec.Search, spec.IncludeSystem);

        if (spec.Cursor is { } rawCursor)
        {
            return DatabaseDirectoryCursorCodec.Decode(rawCursor, scopeHash, expectedArity) switch
            {
                SystemValidation invalid => ValueTask.FromResult<DatabaseDirectoryListOutcome>(invalid),
                DecodedDirectoryCursor cursor => ExecuteTenantDirectoryAsync(
                    projectId,
                    tenant,
                    spec,
                    scopeHash,
                    hasEnv,
                    hasSvc,
                    cursor.Keys,
                    cancellationToken),
            };
        }

        return ExecuteTenantDirectoryAsync(projectId, tenant, spec, scopeHash, hasEnv, hasSvc, null, cancellationToken);
    }

    private async ValueTask<DatabaseDirectoryListOutcome> ExecuteTenantDirectoryAsync(
        string projectId,
        TenantDirectoryMode tenant,
        DatabaseDirectorySpec spec,
        string scopeHash,
        bool hasEnv,
        bool hasSvc,
        IReadOnlyList<string>? afterKeys,
        CancellationToken cancellationToken)
    {
        List<FilterNode> filters =
        [
            EqFilter("project_id", projectId),
            EqFilter("tenant_id", tenant.TenantId),
        ];
        if (hasEnv)
        {
            filters.Add(EqFilter("tenant_environment", tenant.Environment!));
        }

        if (hasSvc)
        {
            filters.Add(EqFilter("tenant_service", tenant.Service!));
        }

        if (spec.Search is { Length: > 0 } prefix)
        {
            filters.Add(GteFilter("tenant_name", prefix));
            filters.Add(LteFilter("tenant_name", prefix + DirectoryPrefixBound));
        }

        SortSpec[] sort;
        if (hasEnv && hasSvc)
        {
            sort = TenantNameDirectorySort;
            if (afterKeys is not null)
            {
                filters.Add(GteFilter("tenant_name", afterKeys[0]));
                filters.Add(KeysetAfter2("tenant_name", afterKeys[0], "id", afterKeys[1]));
            }
        }
        else if (hasEnv)
        {
            sort = TenantServiceDirectorySort;
            if (afterKeys is not null)
            {
                filters.Add(GteFilter("tenant_service", afterKeys[0]));
                filters.Add(KeysetAfter3("tenant_service", afterKeys[0], "tenant_name", afterKeys[1], "id", afterKeys[2]));
            }
        }
        else
        {
            sort = TenantFullDirectorySort;
            if (afterKeys is not null)
            {
                filters.Add(GteFilter("tenant_environment", afterKeys[0]));
                filters.Add(KeysetAfter4(
                    "tenant_environment", afterKeys[0],
                    "tenant_service", afterKeys[1],
                    "tenant_name", afterKeys[2],
                    "id", afterKeys[3]));
            }
        }

        var res = await engine.QueryAsync(
            SystemDb,
            DatabasesCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: filters),
                Sort: sort,
                Limit: spec.Limit + 1,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse page => BuildTenantSlice(page.Items, spec.Limit, scopeHash, hasEnv, hasSvc, afterKeys is null),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemValidation(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static DatabaseDirectorySlice BuildTenantSlice(
        IReadOnlyList<StoredDocument> docs,
        int limit,
        string scopeHash,
        bool hasEnv,
        bool hasSvc,
        bool isFirstPage)
    {
        var hasMore = docs.Count > limit;
        var count = hasMore ? limit : docs.Count;
        var items = new DatabaseInfo[count];
        for (var i = 0; i < count; i++)
        {
            items[i] = ToDatabaseInfo(docs[i]);
        }

        string? nextCursor = null;
        if (hasMore && count > 0)
        {
            var last = items[^1];
            var binding = last.Tenant;
            string[] cursorKeys = hasEnv && hasSvc
                ? [binding?.Name ?? last.Name, last.Id]
                : hasEnv
                    ? [binding?.Service ?? string.Empty, binding?.Name ?? last.Name, last.Id]
                    : [binding?.Environment ?? string.Empty, binding?.Service ?? string.Empty, binding?.Name ?? last.Name, last.Id];
            nextCursor = DatabaseDirectoryCursorCodec.Encode(scopeHash, cursorKeys);
        }

        var total = !hasMore && isFirstPage ? count : (long?)null;
        return new DatabaseDirectorySlice(items, nextCursor, total);
    }

    private static Dictionary<string, ResidencyMetadata> ReadResidencyMetadata(IReadOnlyList<StoredDocument> docs)
    {
        var map = new Dictionary<string, ResidencyMetadata>(docs.Count, StringComparer.Ordinal);
        for (var i = 0; i < docs.Count; i++)
        {
            var doc = docs[i];
            if (GetOptionalString(doc, "database_key") is not { Length: > 0 } key)
            {
                continue;
            }

            var tier = GetOptionalString(doc, "tier") ?? StorageTier.Hot;
            var rawBytes = GetOptionalLong(doc, "raw_bytes");
            var compressedBytes = GetOptionalLong(doc, "compressed_bytes");
            map[key] = new ResidencyMetadata(tier, rawBytes, compressedBytes);
        }

        return map;
    }

    private static long GetOptionalLong(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value)
            ? value
            : 0L;

    private static long? PositiveOrNull(long value) => value > 0 ? value : null;

    private static FilterNode EqFilter(string field, string value) =>
        new(FilterOperator.Eq, field, ToElement(value));

    private static FilterNode GtFilter(string field, string value) =>
        new(FilterOperator.Gt, field, ToElement(value));

    private static FilterNode GteFilter(string field, string value) =>
        new(FilterOperator.Gte, field, ToElement(value));

    private static FilterNode LteFilter(string field, string value) =>
        new(FilterOperator.Lte, field, ToElement(value));

    private static FilterNode KeysetAfter2(string f0, string v0, string f1, string v1) =>
        new(
            FilterOperator.Or,
            Children:
            [
                GtFilter(f0, v0),
                new FilterNode(FilterOperator.And, Children: [EqFilter(f0, v0), GtFilter(f1, v1)]),
            ]);

    private static FilterNode KeysetAfter3(string f0, string v0, string f1, string v1, string f2, string v2) =>
        new(
            FilterOperator.Or,
            Children:
            [
                GtFilter(f0, v0),
                new FilterNode(FilterOperator.And, Children: [EqFilter(f0, v0), KeysetAfter2(f1, v1, f2, v2)]),
            ]);

    private static FilterNode KeysetAfter4(
        string f0,
        string v0,
        string f1,
        string v1,
        string f2,
        string v2,
        string f3,
        string v3) =>
        new(
            FilterOperator.Or,
            Children:
            [
                GtFilter(f0, v0),
                new FilterNode(FilterOperator.And, Children: [EqFilter(f0, v0), KeysetAfter3(f1, v1, f2, v2, f3, v3)]),
            ]);

    private static JsonElement ToStringArrayElement(string[] values)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(64, values.Length * 48));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            for (var i = 0; i < values.Length; i++)
            {
                writer.WriteStringValue(values[i]);
            }

            writer.WriteEndArray();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }
}
