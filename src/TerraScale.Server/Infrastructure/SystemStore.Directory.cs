using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public readonly record struct OrdinaryDirectoryMode;

public readonly record struct TenantDirectoryMode(
    string TenantId,
    string? Environment,
    string? Service,
    string? Template = null,
    int? Version = null,
    string? State = null);

public readonly record struct CrossTenantDirectoryMode(
    string? Environment,
    string? Service,
    string? Template,
    int? Version,
    string? State);

public readonly record struct ExactHandleDirectoryMode(
    string Handle,
    string? TenantId,
    string? Environment,
    string? Service,
    bool AcrossTenants = false,
    string? Template = null,
    int? Version = null,
    string? State = null);

public readonly union DatabaseDirectoryMode(
    OrdinaryDirectoryMode,
    TenantDirectoryMode,
    CrossTenantDirectoryMode,
    ExactHandleDirectoryMode);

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

public static class DatabaseStorageStates
{
    public const string Measured = "measured";

    public const string Remote = "remote";

    public const string Unavailable = "unavailable";

    public const string Empty = "empty";
}

public readonly record struct DatabaseStorageSummary(long? StorageBytes, string? Tier, string StorageState);

public readonly record struct StorageSummarySkipped;

public readonly union DatabaseStorageSummaryBatchOutcome(
    IReadOnlyDictionary<string, DatabaseStorageSummary>,
    StorageSummarySkipped);

public readonly record struct TenantDirectorySummary(string DisplayName, string Type);

public readonly record struct TenantSummarySkipped;

public readonly union TenantDirectorySummaryBatchOutcome(
    IReadOnlyDictionary<string, TenantDirectorySummary>,
    TenantSummarySkipped);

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
        var (modeTag, tenantId, environment, service, template, version, state, handle, acrossTenants) = mode switch
        {
            OrdinaryDirectoryMode => (
                "ord",
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                (int?)null,
                string.Empty,
                string.Empty,
                false),
            TenantDirectoryMode tenant => (
                "ten",
                tenant.TenantId,
                tenant.Environment ?? string.Empty,
                tenant.Service ?? string.Empty,
                tenant.Template ?? string.Empty,
                tenant.Version,
                tenant.State ?? string.Empty,
                string.Empty,
                false),
            CrossTenantDirectoryMode cross => (
                "xten",
                string.Empty,
                cross.Environment ?? string.Empty,
                cross.Service ?? string.Empty,
                cross.Template ?? string.Empty,
                cross.Version,
                cross.State ?? string.Empty,
                string.Empty,
                true),
            ExactHandleDirectoryMode exact => (
                "hdl",
                exact.TenantId ?? string.Empty,
                exact.Environment ?? string.Empty,
                exact.Service ?? string.Empty,
                exact.Template ?? string.Empty,
                exact.Version,
                exact.State ?? string.Empty,
                exact.Handle,
                exact.AcrossTenants),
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
            writer.WriteStringValue(template);
            if (version is { } versionNumber)
            {
                writer.WriteNumberValue(versionNumber);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WriteStringValue(state);
            writer.WriteStringValue(handle);
            writer.WriteBooleanValue(acrossTenants);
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

    public const int MaxDirectoryTenantBatch = 200;

    public const int MaxResolveHandles = 32;

    private const string DirectoryPrefixBound = "\U0010FFFF";

    private static readonly JsonElement FalseElement = CreateFalseElement();

    private static readonly string[] ProtectedPlatformDatabaseNames =
    [
        PlatformIdentity.SystemDatabaseName,
        PlatformIdentity.AuthDatabaseName,
        PlatformIdentity.DashboardDatabaseName,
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

    private static readonly SortSpec[] CrossTenantLogicalNameSort =
    [
        new("tenant_name"),
        new("name"),
        new("id"),
    ];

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
            CrossTenantDirectoryMode cross => QueryCrossTenantDirectoryAsync(projectId, cross, spec, cancellationToken),
        };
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
        if (Features.UserPools.PoolNames.IsPoolDatabase(db.Name))
        {
            return new DatabaseDirectorySlice([], null, 0);
        }

        var isProtected = db.IsPlatform || PlatformIdentity.IsProtectedDatabase(projectId, db.Name);
        if ((exact.AcrossTenants || !includeSystem) && isProtected)
        {
            return new DatabaseDirectorySlice([], null, 0);
        }

        if (exact.AcrossTenants && db.Tenant is null)
        {
            return new DatabaseDirectorySlice([], null, 0);
        }

        var hasBindingFilter = exact.TenantId is not null
            || exact.Environment is not null
            || exact.Service is not null
            || exact.Template is not null
            || exact.Version is not null
            || exact.State is not null;
        if (hasBindingFilter)
        {
            if (db.Tenant is not { } binding)
            {
                return new DatabaseDirectorySlice([], null, 0);
            }

            if (exact.TenantId is { } tenantId
                && !string.Equals(binding.TenantId, tenantId, StringComparison.Ordinal))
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

            if (exact.Template is { } template
                && !string.Equals(binding.Template, template, StringComparison.Ordinal))
            {
                return new DatabaseDirectorySlice([], null, 0);
            }

            if (exact.Version is { } version && binding.Version != version)
            {
                return new DatabaseDirectorySlice([], null, 0);
            }

            if (exact.State is { } state
                && !string.Equals(binding.State, state, StringComparison.Ordinal))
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
            new FilterNode(FilterOperator.IsNull, KindField),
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

        if (tenant.Template is { Length: > 0 } template)
        {
            filters.Add(EqFilter("tenant_template", template));
        }

        if (tenant.Version is { } version)
        {
            filters.Add(EqFilter("tenant_version", version));
        }

        if (tenant.State is { Length: > 0 } state)
        {
            filters.Add(EqFilter("tenant_state", state));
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

    private static FilterNode NotNullFilter(string field) =>
        new(FilterOperator.IsNull, field, FalseElement);

    private static FilterNode EqFilter(string field, string value) =>
        new(FilterOperator.Eq, field, ToElement(value));

    private static FilterNode EqFilter(string field, int value) =>
        new(FilterOperator.Eq, field, ToNumberElement(value));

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

    private static JsonElement ToStringArrayElement(IReadOnlyList<string> values)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(64, values.Count * 48));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            for (var i = 0; i < values.Count; i++)
            {
                writer.WriteStringValue(values[i]);
            }

            writer.WriteEndArray();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static JsonElement CreateFalseElement()
    {
        using var doc = JsonDocument.Parse("false");
        return doc.RootElement.Clone();
    }
}
